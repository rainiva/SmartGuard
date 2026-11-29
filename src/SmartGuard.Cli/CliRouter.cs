using SmartGuard.Configuration;
using SmartGuard.Configuration.Cli;

namespace SmartGuard.Cli;

internal static class CliRouter
{
  public static int Run(string[] args, TextWriter output, TextWriter error)
  {
    if (args.Length == 0)
    {
      CliUsage.Print(error);
      return 1;
    }

    string? root = null;
    var positional = new List<string>();
    for (var i = 0; i < args.Length; i++)
    {
      if (args[i] is "--root" or "-r" && i + 1 < args.Length)
      {
        root = args[++i];
        continue;
      }

      positional.Add(args[i]);
    }

    try
    {
      root = InstallRootResolver.Resolve(root, args);
    }
    catch (Exception ex)
    {
      error.WriteLine(ex.Message);
      return 1;
    }

    if (positional.Count == 0)
    {
      CliUsage.Print(error);
      return 1;
    }

    return positional[0].ToLowerInvariant() switch
    {
      "install" => RunInstall(root, positional),
      "uninstall" => InstallCommands.RunUninstall(root),
      "start" => CliStartHandlers.Run(root, positional, args, output, error),
      "restart" => RunRestart(root, positional, args, output, error),
      "open" => CliOpenHandlers.Run(root, positional, error),
      "status" => RunStatus(root, output),
      "publish" => CliPublishHandlers.Run(root, positional, output, error),
      _ => CliUsage.UnknownCommand(positional[0], error),
    };
  }

  private static int RunInstall(string root, List<string> positional)
  {
    var skipPublish = positional.Contains("--skip-publish", StringComparer.OrdinalIgnoreCase);
    var createDesktopShortcut = positional.Contains("--create-desktop-shortcut", StringComparer.OrdinalIgnoreCase);
    var skipScheduledTasks = positional.Contains("--skip-scheduled-tasks", StringComparer.OrdinalIgnoreCase);
    return InstallCommands.RunInstall(root, skipPublish, createDesktopShortcut, skipScheduledTasks);
  }

  private static int RunRestart(string root, List<string> positional, string[] args, TextWriter output, TextWriter error)
  {
    var target = positional.Count < 2 ? string.Empty : positional[1].ToLowerInvariant();
    return target switch
    {
      "tray" => CliTrayHandlers.Restart(root, output, error),
      "guardian" => CliAdminRunner.RunElevatedIfNeeded(args,
        () => CliGuardianHandlers.Restart(() => EngineLifecycle.RestartGuardian(root), output, error)),
      _ => RestartUsage(error),
    };
  }

  private static int RestartUsage(TextWriter error)
  {
    error.WriteLine("Usage: SmartGuard.Cli restart tray|guardian [--root <dir>]");
    return 1;
  }

  private static int RunStatus(string root, TextWriter output)
  {
    output.Write(StatusReporter.FormatStatus(root));
    return 0;
  }
}
