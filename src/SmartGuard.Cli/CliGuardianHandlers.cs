using SmartGuard.Configuration;

namespace SmartGuard.Cli;

internal static class CliGuardianHandlers
{
  public static int Restart(Func<GuardianTaskRunResult> restart, TextWriter output, TextWriter error)
  {
    output.WriteLine("[SmartGuard] Restarting Guardian...");
    var result = restart();
    if (result.Succeeded)
    {
      output.WriteLine("Guardian restarted.");
      return 0;
    }

    error.WriteLine($"Failed to restart Guardian ({result.Outcome}, exitCode={result.ExitCode}): {result.ErrorDetail}");
    return result.ExitCode is > 0 ? result.ExitCode.Value : 1;
  }
}
