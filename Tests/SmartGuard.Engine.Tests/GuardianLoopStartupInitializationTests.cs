using System.Reflection;
using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Engine.Infrastructure;
using SmartGuard.Engine.Worker;

namespace SmartGuard.Engine.Tests;

[Collection("LoggingFallbackTests")]
public sealed class GuardianLoopStartupInitializationTests
{
  [Fact]
  public void Startup_initialization_updates_the_capability_the_runner_reads()
  {
    var root = Path.Combine(Path.GetTempPath(), "SmartGuardLoopStartup_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var marker = SmartGuardPaths.InitMarkerFile(root);
      // An existing install: only the read-only capability probe may run, never an alignment write.
      File.WriteAllText(marker, "2026-11-19T00:00:00");
      var loop = new GuardianLoop(root, SmartGuardPaths.ConfigFile(root), Path.Combine(root, "status.json"),
        marker, Path.Combine(root, "startup.log"), powerCfgBrightnessSupported: true);
      var startup = typeof(GuardianLoop).GetMethod("RunStartupInitialization", BindingFlags.NonPublic | BindingFlags.Instance);
      startup.Should().NotBeNull("RunAsync needs one startup entry for the capability probe");

      var native = new FakePowrProfNative { ReadValue = (_, _, _) => (2, 0) };
      PowerSchemeTestScope.WithNativeSync(native, () => startup!.Invoke(loop, [GuardConfig.CreateDefault(root)]));

      typeof(GuardianLoop).GetField("_powerCfgBrightnessSupported", BindingFlags.NonPublic | BindingFlags.Instance)!
        .GetValue(loop).Should().Be(false, "a confirmed absence switches the guardian to WMI-only mode");
      native.Calls.Should().NotContain(call => call.StartsWith("write-value", StringComparison.Ordinal));
    }
    finally { Directory.Delete(root, true); }
  }

  [Fact]
  public async Task RunAsync_enters_main_loop_and_publishes_config_unavailable_when_startup_config_is_corrupt()
  {
    var root = Path.Combine(Path.GetTempPath(), "SmartGuardLoopCorruptStart_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var configPath = SmartGuardPaths.ConfigFile(root);
    var statusPath = Path.Combine(root, "status.json");
    var marker = SmartGuardPaths.InitMarkerFile(root);
    var startupLog = Path.Combine(root, "startup.log");

    try
    {
      File.WriteAllText(configPath, "{ corrupt json");
      var native = new FakePowrProfNative();
      await PowerSchemeTestScope.WithNative(native, async () =>
      {
        var loop = new GuardianLoop(root, configPath, statusPath, marker, startupLog, powerCfgBrightnessSupported: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = Task.Run(() => loop.RunAsync(cts.Token));

        var published = await WaitForStatusAsync(statusPath, runTask, _ => true);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask)
          .WaitAsync(TimeSpan.FromSeconds(10));

        published.Should().NotBeNull("corrupt startup config must still reach the main loop and publish status");
        published!.guardReason.Should().Be(GuardStatusCodes.Reasons.ConfigUnavailable);
      });
    }
    finally { Directory.Delete(root, true); }
  }

  [Fact]
  public async Task RunAsync_cancellation_propagates_without_logging_iteration_error()
  {
    var root = Path.Combine(Path.GetTempPath(), "SmartGuardLoopCancel_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var configPath = SmartGuardPaths.ConfigFile(root);
    var statusPath = Path.Combine(root, "status.json");
    var marker = SmartGuardPaths.InitMarkerFile(root);
    var startupLog = Path.Combine(root, "startup.log");
    var mainLog = SmartGuardPaths.DefaultLogFile(root);

    try
    {
      File.WriteAllText(marker, "2026-11-19T00:00:00");
      var cfg = GuardConfig.CreateDefault(root);
      cfg.Paused = true;
      new GuardConfigRepository(configPath).Save(cfg);
      // The previous Engine was killed: its status remains, but it never wrote an exit marker.
      File.WriteAllText(statusPath, "{\"enginePid\":4242,\"timestamp\":\"2026-11-28T00:00:00.0000000+00:00\"}");

      var native = new FakePowrProfNative();
      await PowerSchemeTestScope.WithNative(native, async () =>
      {
        var loop = new GuardianLoop(root, configPath, statusPath, marker, startupLog, powerCfgBrightnessSupported: false);
        // A squatted stop channel must be visible at startup: stops will fall back to a forced kill.
        loop.NoteStopChannelUnavailable("already-exists");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = Task.Run(() => loop.RunAsync(cts.Token));

        await WaitForStatusAsync(statusPath, runTask, OwnStatus);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask)
          .WaitAsync(TimeSpan.FromSeconds(10));

        var logContent = File.Exists(mainLog) ? File.ReadAllText(mainLog) : string.Empty;
        logContent.Should().Contain(EventNameRegistry.AppStopping);
        logContent.Should().NotContain(EventNameRegistry.IterationError);

        // Startup attributes the previous run; the clean stop leaves a marker for the next start.
        var attribution = logContent.Split('\n').Single(line => line.Contains($"\"eventName\":\"{EventNameRegistry.PreviousRunExited}\""));
        attribution.Should().Contain("\"severity\":\"Warn\"").And.Contain("\"exitKind\":\"unclean\"").And.Contain("\"previousPid\":4242");
        logContent.Should().Contain("停止通道不可用（already-exists）");
        var exit = EngineExitRecord.Classify(SmartGuardPaths.EngineExitMarkerFile(root), Environment.ProcessId);
        exit.Kind.Should().Be(PreviousRunExitKind.Clean);
        exit.Reason.Should().Be(EngineExitReasons.Cancelled);
      });
    }
    finally { Directory.Delete(root, true); }
  }

  [Fact]
  public async Task Session_end_records_a_clean_exit_and_flushes_its_stop_event_before_the_process_ends()
  {
    var root = Path.Combine(Path.GetTempPath(), "SmartGuardLoopSessionEnd_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var configPath = SmartGuardPaths.ConfigFile(root);
    var statusPath = Path.Combine(root, "status.json");
    var mainLog = SmartGuardPaths.DefaultLogFile(root);

    try
    {
      File.WriteAllText(SmartGuardPaths.InitMarkerFile(root), "2026-11-19T00:00:00");
      var cfg = GuardConfig.CreateDefault(root);
      cfg.Paused = true;
      new GuardConfigRepository(configPath).Save(cfg);

      await PowerSchemeTestScope.WithNative(new FakePowrProfNative(), async () =>
      {
        var loop = new GuardianLoop(root, configPath, statusPath, SmartGuardPaths.InitMarkerFile(root),
          Path.Combine(root, "startup.log"), powerCfgBrightnessSupported: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = Task.Run(() => loop.RunAsync(cts.Token));
        await WaitForStatusAsync(statusPath, runTask, OwnStatus);

        // Windows may terminate the process as soon as the handler returns: both facts must already be durable.
        loop.HandleSessionEnded();
        var exit = EngineExitRecord.Classify(SmartGuardPaths.EngineExitMarkerFile(root), Environment.ProcessId);
        exit.Kind.Should().Be(PreviousRunExitKind.Clean);
        exit.Reason.Should().Be(EngineExitReasons.SessionEnding);
        File.ReadAllText(mainLog).Split('\n')
          .Should().Contain(line => line.Contains($"\"eventName\":\"{EventNameRegistry.AppStopping}\"") && line.Contains("注销或关机"));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask).WaitAsync(TimeSpan.FromSeconds(10));
      });
    }
    finally { Directory.Delete(root, true); }
  }

  private static bool OwnStatus(StatusPayload status) => status.enginePid == Environment.ProcessId;

  /// <summary>Polls until the running loop publishes a matching status (8 s anti-hang bound).</summary>
  private static async Task<StatusPayload?> WaitForStatusAsync(string statusPath, Task runTask, Func<StatusPayload, bool> matches)
  {
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
    while (DateTime.UtcNow < deadline && !runTask.IsCompleted)
    {
      if (StatusJsonReader.TryRead(statusPath) is { } status && matches(status)) return status;
      await Task.Delay(50);
    }
    return null;
  }
}
