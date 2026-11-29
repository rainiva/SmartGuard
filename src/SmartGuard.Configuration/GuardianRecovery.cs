using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SmartGuard.Configuration;

public enum GuardianRecoveryOutcome
{
  SkippedLiveEngine,
  Started,
  AccessDenied,
  TimedOut,
  Failed,
}

public static class GuardianRecovery
{
  public const int MissedStatusThreshold = 3;

  private const uint ProcessQueryLimitedInformation = 0x1000;
  private const uint StillActive = 259;

  public static bool ShouldAttemptStart(int consecutiveMissedReads)
    => consecutiveMissedReads >= MissedStatusThreshold;

  public static string GetEngineExecutablePath(string root)
    => SmartGuardPaths.EngineExe(root);

  public static bool ShouldSkipScheduledTaskRecovery(int enginePid)
  {
    if (enginePid <= 0)
      return false;

    if (EngineProcessCheckerForTests is not null)
      return EngineProcessCheckerForTests(enginePid);

    // 优先用 PROCESS_QUERY_LIMITED_INFORMATION：Medium IL Tray 可无障碍查询 High IL Engine 的退出码与映像名，
    // 避免 Process.HasExited 因权限不足抛出 Win32Exception (Access is denied) 造成误判。
    if (TryIsLiveEngineLimited(enginePid, out var isLive))
      return isLive;

    try
    {
      using var process = Process.GetProcessById(enginePid);
      return !process.HasExited
        && process.ProcessName.Equals("SmartGuard.Engine", StringComparison.OrdinalIgnoreCase);
    }
    catch
    {
      return false;
    }
  }

  internal static Func<int, bool>? EngineProcessCheckerForTests;

  internal static void ResetEngineProcessCheckerForTests() => EngineProcessCheckerForTests = null;

  public static bool ShouldSkipScheduledTaskRecovery(string root)
  {
    var status = StatusJsonReader.TryRead(SmartGuardPaths.StatusFile(root));
    return status is not null && ShouldSkipScheduledTaskRecovery(status.enginePid);
  }

  public static void TryStartGuardian(string root) => _ = TryStartGuardianDetailed(root);

  public static GuardianRecoveryOutcome TryStartGuardianDetailed(
    string root,
    Func<GuardianTaskRunResult>? runTask = null)
  {
    if (ShouldSkipScheduledTaskRecovery(root))
      return GuardianRecoveryOutcome.SkippedLiveEngine;

    var result = (runTask ?? GuardianTaskRunner.RunDetailed)();
    if (result.Succeeded)
      return GuardianRecoveryOutcome.Started;

    var outcome = result.Outcome switch
    {
      GuardianTaskRunOutcome.AccessDenied => GuardianRecoveryOutcome.AccessDenied,
      GuardianTaskRunOutcome.TimedOut => GuardianRecoveryOutcome.TimedOut,
      _ => GuardianRecoveryOutcome.Failed,
    };

    try
    {
      var reason = outcome switch
      {
        GuardianRecoveryOutcome.AccessDenied => "权限不足（AccessDenied），需管理员权限启动 Guardian 计划任务",
        GuardianRecoveryOutcome.TimedOut => "启动 Guardian 计划任务超时",
        _ => $"启动 Guardian 计划任务失败（exitCode={result.ExitCode?.ToString() ?? "null"}）",
      };
      var line = $"[{DateTimeOffset.UtcNow:O}] [WARN] [TrayRecovery] {reason}";
      SmartGuardLogWriter.TryAppendLine(SmartGuardPaths.StartupLogFile(root), line);
    }
    catch
    {
      // 日志记录失败不得逆转或抛出恢复结果。
    }

    return outcome;
  }

  private static bool TryIsLiveEngineLimited(int pid, out bool isLive)
  {
    isLive = false;
    var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
    if (handle == IntPtr.Zero)
    {
      // ERROR_INVALID_PARAMETER (87) 表示进程已不存在；其他错误交由回退路径处理。
      var error = Marshal.GetLastWin32Error();
      if (error == 87)
      {
        isLive = false;
        return true;
      }

      return false;
    }

    try
    {
      if (!GetExitCodeProcess(handle, out var exitCode) || exitCode != StillActive)
      {
        isLive = false;
        return true;
      }

      var buffer = new StringBuilder(512);
      var size = (uint)buffer.Capacity;
      if (!QueryFullProcessImageName(handle, 0, buffer, ref size))
        return false;

      var fileName = Path.GetFileName(buffer.ToString());
      isLive = fileName.Equals(SmartGuardPaths.EngineExeFileName, StringComparison.OrdinalIgnoreCase);
      return true;
    }
    finally
    {
      _ = CloseHandle(handle);
    }
  }

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool GetExitCodeProcess(IntPtr processHandle, out uint exitCode);

  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  private static extern bool QueryFullProcessImageName(IntPtr processHandle, uint flags, StringBuilder exeName, ref uint size);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool CloseHandle(IntPtr handle);
}
