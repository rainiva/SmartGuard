using System.Diagnostics;

namespace SmartGuard.Configuration;

public enum GuardianTaskRunOutcome
{
  Started,
  AccessDenied,
  TimedOut,
  Failed,
}

public sealed record GuardianTaskRunResult(
  GuardianTaskRunOutcome Outcome,
  int? ExitCode,
  string ErrorDetail)
{
  public bool Succeeded => Outcome == GuardianTaskRunOutcome.Started;
}

public static class GuardianTaskRunner
{
  private const int SchTasksTimeoutMs = 15_000;

  public static string BuildSchTasksRunArguments()
    => $"/Run /TN \"{ScheduledTaskRegistrar.GuardianTaskName}\"";

  public static void Run() => _ = RunDetailed();

  public static GuardianTaskRunResult RunDetailed()
  {
    try
    {
      using var process = Process.Start(new ProcessStartInfo
      {
        FileName = "schtasks.exe",
        Arguments = BuildSchTasksRunArguments(),
        UseShellExecute = false,
        RedirectStandardError = true,
        CreateNoWindow = true,
      });
      if (process is null)
        return new GuardianTaskRunResult(GuardianTaskRunOutcome.Failed, null, "process-start-null");

      var stderrTask = process.StandardError.ReadToEndAsync();
      _ = stderrTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
      if (!process.WaitForExit(SchTasksTimeoutMs))
      {
        try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
        return new GuardianTaskRunResult(GuardianTaskRunOutcome.TimedOut, null, "schtasks-timed-out");
      }

      var stderr = stderrTask.Wait(1000) ? stderrTask.Result.Trim() : string.Empty;
      return ClassifyResult(process.ExitCode, timedOut: false, stderr);
    }
    catch (Exception ex)
    {
      return new GuardianTaskRunResult(GuardianTaskRunOutcome.Failed, null, ex.GetType().Name);
    }
  }

  internal static GuardianTaskRunResult ClassifyResult(int exitCode, bool timedOut, string? stderr)
  {
    if (timedOut)
      return new GuardianTaskRunResult(GuardianTaskRunOutcome.TimedOut, null, "schtasks-timed-out");

    if (exitCode == 0)
      return new GuardianTaskRunResult(GuardianTaskRunOutcome.Started, 0, string.Empty);

    var detail = (stderr ?? string.Empty).Trim();
    if (detail.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
      || detail.Contains("拒绝访问", StringComparison.OrdinalIgnoreCase)
      || detail.Contains("0x80070005", StringComparison.OrdinalIgnoreCase))
    {
      return new GuardianTaskRunResult(GuardianTaskRunOutcome.AccessDenied, exitCode, detail);
    }

    return new GuardianTaskRunResult(GuardianTaskRunOutcome.Failed, exitCode, detail);
  }
}
