using FluentAssertions;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

public class EngineLifecycleTests
{
  [Fact]
  public void StopForUninstall_source_orders_end_disable_before_process_stop_before_task_delete()
  {
    var source = ReadEngineLifecycleSource();
    var endDisableIndex = source.IndexOf("EndAndDisableScheduledTasks", StringComparison.Ordinal);
    var killProcessIndex = source.IndexOf("StopProcesses", StringComparison.Ordinal);
    var deleteTaskIndex = source.IndexOf("DeleteScheduledTasks", StringComparison.Ordinal);

    endDisableIndex.Should().BeGreaterThan(-1);
    killProcessIndex.Should().BeGreaterThan(-1);
    deleteTaskIndex.Should().BeGreaterThan(-1);
    endDisableIndex.Should().BeLessThan(killProcessIndex);
    killProcessIndex.Should().BeLessThan(deleteTaskIndex);
  }

  [Fact]
  public void StopForUninstall_source_orders_process_stop_before_task_delete()
  {
    var source = ReadEngineLifecycleSource();
    var killProcessIndex = source.IndexOf("StopProcesses", StringComparison.Ordinal);
    var deleteTaskIndex = source.IndexOf("DeleteScheduledTasks", StringComparison.Ordinal);

    killProcessIndex.Should().BeGreaterThan(-1);
    deleteTaskIndex.Should().BeGreaterThan(-1);
    killProcessIndex.Should().BeLessThan(deleteTaskIndex);
  }

  [Fact]
  public void StopProcesses_source_skips_the_current_uninstall_process()
  {
    var source = ReadEngineLifecycleSource();

    source.Should().Contain("Environment.ProcessId");
    source.Should().Contain("process.Id == currentProcessId");
  }

  [Fact]
  public void StopProcesses_source_uses_taskkill_fallback_inside_engine_lifecycle()
  {
    var source = ReadEngineLifecycleSource();

    source.Should().Contain("taskkill.exe");
    source.Should().Contain("/F /T /PID");
  }

  [Fact]
  public void TryRunProcess_source_bounds_WaitForExit_so_schtasks_end_cannot_hang_forever()
  {
    var source = ReadEngineLifecycleSource();
    var tryRunIndex = source.IndexOf("private static void TryRunProcess", StringComparison.Ordinal);
    tryRunIndex.Should().BeGreaterThan(-1);

    var tryRun = source[tryRunIndex..];
    // Infinite WaitForExit() hangs Installer PrepareToInstall when schtasks /End stalls.
    tryRun.Should().NotContain("WaitForExit()");
    tryRun.Should().MatchRegex(@"WaitForExit\s*\(\s*\d+\s*\)");
  }

  [Fact]
  public void EndAndDisableScheduledTasks_disables_before_ending_and_never_passes_invalid_force_flag_to_schtasks_end()
  {
    var source = ReadEngineLifecycleSource();
    var start = source.IndexOf("public static void EndAndDisableScheduledTasks", StringComparison.Ordinal);
    var end = source.IndexOf("public static void StopProcesses", StringComparison.Ordinal);
    start.Should().BeGreaterThan(-1);
    end.Should().BeGreaterThan(start);

    var method = source[start..end];
    method.Should().NotContain("/F", "schtasks /End 不接受 /F 参数，传 /F 会导致命令 100% 返回错误码 1");

    var disableIndex = method.IndexOf("/Disable", StringComparison.Ordinal);
    var endIndex = method.IndexOf("/End", StringComparison.Ordinal);
    disableIndex.Should().BeGreaterThan(-1);
    endIndex.Should().BeGreaterThan(-1);
    disableIndex.Should().BeLessThan(endIndex, "应先 /Disable 防止 RestartOnFailure 竞态拉起，再 /End 结束任务");
  }

  [Fact]
  public void StopForUninstall_requests_a_graceful_engine_stop_before_ending_tasks_and_killing()
  {
    var source = ReadEngineLifecycleSource();
    var start = source.IndexOf("public static void StopForUninstall", StringComparison.Ordinal);
    start.Should().BeGreaterThan(-1);
    var method = source[start..source.IndexOf('}', start)];

    var requestIndex = method.IndexOf("RequestEngineStopAndWait()", StringComparison.Ordinal);
    requestIndex.Should().BeGreaterThan(-1, "uninstall must let the Engine drain before /End or Kill terminate it");
    requestIndex.Should().BeLessThan(method.IndexOf("EndAndDisableScheduledTasks", StringComparison.Ordinal));
  }

  private static string ReadEngineLifecycleSource()
  {
    var root = Path.GetFullPath(AppContext.BaseDirectory);
    var projectRoot = Path.GetFullPath(Path.Combine(root, "..", "..", "..", ".."));
    var path = Path.Combine(projectRoot, "src", "SmartGuard.Configuration", "EngineLifecycle.cs");
    if (!File.Exists(path))
      path = Path.Combine(Path.GetFullPath(Path.Combine(root, "..", "..", "..", "..", "..")),
        "src", "SmartGuard.Configuration", "EngineLifecycle.cs");
    File.Exists(path).Should().BeTrue();
    return File.ReadAllText(path);
  }
}
