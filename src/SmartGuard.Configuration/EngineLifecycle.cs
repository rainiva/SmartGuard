using System.Diagnostics;

namespace SmartGuard.Configuration;

public static class EngineLifecycle
{
  public static void EndAndDisableScheduledTasks()
  {
    foreach (var taskName in ScheduledTaskRegistrar.TaskNames)
    {
      TryRunSchtasks($"/Change /TN \"{taskName}\" /Disable");
      TryRunSchtasks($"/End /TN \"{taskName}\"");
    }
  }

  public static void StopProcesses()
  {
    var currentProcessId = Environment.ProcessId;
    foreach (var processName in SmartGuardPaths.ProcessImageNames)
      TryKillProcess(processName, currentProcessId);
  }

  public static void DeleteScheduledTasks()
  {
    foreach (var taskName in ScheduledTaskRegistrar.TaskNames)
      TryDeleteScheduledTask(taskName);
  }

  public static void StopForUninstall()
  {
    // Let the Engine drain its logs and write its exit marker before /End or Kill terminate it.
    RequestEngineStopAndWait();
    EndAndDisableScheduledTasks();
    StopProcesses();
    WaitForProcessesToExit(TimeSpan.FromSeconds(3));
    DeleteScheduledTasks();
  }

  /// <summary>Upper bound for each wait on Engine exit (graceful request, then after the forced stop).</summary>
  internal static readonly TimeSpan GuardianRestartExitTimeout = TimeSpan.FromSeconds(5);

  /// <summary>ENGINE-INV-STOP-REQUEST: request a graceful stop and wait for it; false means a forced stop is needed.</summary>
  private static bool RequestEngineStopAndWait()
    => EngineStopSignal.TryRequestStop()
      && WaitForImageToExit(SmartGuardPaths.EngineExeFileName, GuardianRestartExitTimeout);

  /// <summary>
  /// 手动重启守护（托盘"重启守护服务"经 Cli <c>restart guardian</c> 调用）。Guardian 任务为 IgnoreNew 且
  /// Engine 持单实例锁，存活但不工作的 Engine 不会被"仅启动"替换：先请求 Engine 自行停止并有界等待，
  /// 再结束任务并只终止仍在的 Engine，确认其退出后才运行任务；未在时限内退出时不运行任务，直接报告失败。
  /// </summary>
  public static GuardianTaskRunResult RestartGuardian(string root)
    => RestartGuardian(root,
      requestStop: EngineStopSignal.TryRequestStop,
      endTask: task => TryRunSchtasks($"/End /TN \"{task}\""),
      stopImage: image => TryKillProcess(image, Environment.ProcessId),
      waitForImageExit: WaitForImageToExit,
      runTask: GuardianTaskRunner.RunDetailed);

  internal static GuardianTaskRunResult RestartGuardian(
    string root,
    Func<bool> requestStop,
    Action<string> endTask,
    Func<string, IReadOnlyList<int>> stopImage,
    Func<string, TimeSpan, bool> waitForImageExit,
    Func<GuardianTaskRunResult> runTask)
  {
    var graceful = requestStop() && waitForImageExit(SmartGuardPaths.EngineExeFileName, GuardianRestartExitTimeout);
    // Always reset the task instance and stop any Engine still alive; both are no-ops after a graceful exit.
    endTask(ScheduledTaskRegistrar.GuardianTaskName);
    var stopped = stopImage(SmartGuardPaths.EngineExeFileName);
    var result = waitForImageExit(SmartGuardPaths.EngineExeFileName, GuardianRestartExitTimeout)
      ? runTask()
      : new GuardianTaskRunResult(GuardianTaskRunOutcome.Failed, null, "engine-still-running");
    var level = result.Succeeded ? "INFO" : "WARN";
    SmartGuardLogWriter.TryAppendLine(SmartGuardPaths.StartupLogFile(root),
      $"[{DateTimeOffset.UtcNow:O}] [{level}] [GuardianRestart] graceful={graceful} stoppedPids={string.Join(",", stopped)} outcome={result.Outcome} exitCode={result.ExitCode?.ToString() ?? "null"} detail={result.ErrorDetail}");
    return result;
  }

  public static bool AnySmartGuardProcessRunning()
  {
    var currentProcessId = Environment.ProcessId;
    foreach (var processName in SmartGuardPaths.ProcessImageNames)
    {
      try
      {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(processName));
        var found = false;
        foreach (var process in processes)
        {
          using (process)
          {
            if (process.Id != currentProcessId)
              found = true;
          }
        }
        if (found)
          return true;
      }
      catch
      {
        // ignore probe failures
      }
    }

    return false;
  }

  private static void WaitForProcessesToExit(TimeSpan timeout)
  {
    var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
    while (Environment.TickCount64 < deadline)
    {
      if (!AnySmartGuardProcessRunning())
        return;
      Thread.Sleep(50);
    }
  }

  private static bool WaitForImageToExit(string processName, TimeSpan timeout)
  {
    var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
    while (true)
    {
      if (!IsImageRunning(processName))
        return true;
      if (Environment.TickCount64 >= deadline)
        return false;
      Thread.Sleep(50);
    }
  }

  private static bool IsImageRunning(string processName)
  {
    try
    {
      var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(processName));
      foreach (var process in processes)
        process.Dispose();
      return processes.Length > 0;
    }
    catch
    {
      // Unknown is not "exited": never run the task on an unconfirmed exit.
      return true;
    }
  }

  private static IReadOnlyList<int> TryKillProcess(string processName, int currentProcessId)
  {
    var stopped = new List<int>();
    try
    {
      var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(processName));
      foreach (var process in processes)
      {
        using (process)
        {
          if (process.Id == currentProcessId)
            continue;

          stopped.Add(process.Id);
          try
          {
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(5000))
              TryForceKillProcessById(process.Id);
          }
          catch
          {
            TryForceKillProcessById(process.Id);
          }
        }
      }
    }
    catch
    {
      // ignore
    }
    return stopped;
  }

  private static void TryDeleteScheduledTask(string taskName)
    => TryRunSchtasks($"/Delete /TN \"{taskName}\" /F");

  private static void TryForceKillProcessById(int processId)
    => TryRunProcess("taskkill.exe", $"/F /T /PID {processId}");

  private static void TryRunSchtasks(string arguments)
    => TryRunProcess("schtasks.exe", arguments);

  private static void TryRunProcess(string fileName, string arguments)
  {
    try
    {
      using var proc = Process.Start(new ProcessStartInfo
      {
        FileName = fileName,
        Arguments = arguments,
        UseShellExecute = false,
        CreateNoWindow = true,
      });
      // Bound wait: schtasks /End can stall indefinitely when a task process ignores stop.
      if (proc is not null && !proc.WaitForExit(15000))
      {
        try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
      }
    }
    catch
    {
      // task may already be absent
    }
  }
}
