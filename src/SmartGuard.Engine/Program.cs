using SmartGuard.Configuration;
using SmartGuard.Configuration.Cli;
using SmartGuard.Contracts;
using SmartGuard.Engine.Cli;
using SmartGuard.Engine.Worker;
using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine;

public static class Program
{
  public static int Main(string[] args)
  {
    // Children bypass configuration, logs and the guardian single-instance lock.
    if (WmiProbeCommand.TryRun(args, out var probeExitCode)) return probeExitCode;
    var parsed = CommandLineParser.Parse(args);
    var root = InstallRootResolver.Resolve(parsed.Root, args);
    var configPath = SmartGuardPaths.ConfigFile(root);
    GlobalExceptionHandlers.Register("Engine", root, new GuardConfigRepository(configPath).TryLoad());
    var statusPath = SmartGuardPaths.StatusFile(root);
    var initMarker = SmartGuardPaths.InitMarkerFile(root);
    var fallbackLog = SmartGuardPaths.StartupLogFile(root);

    return parsed.Mode switch
    {
      EngineCommandMode.Install => InstallCommands.RunInstall(
        root, parsed.SkipPublish, parsed.CreateDesktopShortcut, parsed.SkipScheduledTasks),
      EngineCommandMode.Uninstall => InstallCommands.RunUninstall(root),
      _ => RunGuardian(root, configPath, statusPath, initMarker, fallbackLog),
    };
  }

  private static int RunGuardian(
    string root,
    string configPath,
    string statusPath,
    string initMarker,
    string fallbackLog)
  {
    using var guard = SingleInstanceGuard.TryAcquire("Core");
    if (!guard.IsOwner)
    {
      Console.WriteLine("SmartGuard 核心服务已在后台运行。");
      SmartGuardLogWriter.TryAppendSupplementalLines(fallbackLog, [$"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 核心服务已在运行"]);
      return 0;
    }

    var loop = new GuardianLoop(root, configPath, statusPath, initMarker, fallbackLog);
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
      e.Cancel = true;
      loop.NoteStopReason(EngineExitReasons.ConsoleCancel);
      cts.Cancel();
    };
    // ENGINE-INV-STOP-REQUEST: owned only after the single-instance lock, so a second Engine never claims it.
    using var stopSignal = EngineStopSignal.TryCreateOwned(out var stopChannelFailure);
    if (stopSignal is null) loop.NoteStopChannelUnavailable(stopChannelFailure);
    using var stopRegistration = EngineStopRequests.Register(stopSignal, () =>
    {
      loop.NoteStopReason(EngineExitReasons.StopRequested);
      // Unregister does not wait for an in-flight callback, so it may run after cts is disposed.
      try { cts.Cancel(); } catch (ObjectDisposedException) { }
    });
    try
    {
      loop.RunAsync(cts.Token).GetAwaiter().GetResult();
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested)
    {
      // Graceful shutdown via Ctrl+C returns exit code 0 without invoking crash handlers.
    }
    return 0;
  }
}
