using FluentAssertions;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

/// <summary>
/// 手动重启守护：IgnoreNew 计划任务与 Engine 单实例锁使"仅启动"对存活但不工作的 Engine 无效，
/// 因此重启必须先结束任务并确认 Engine 退出，再运行任务；只针对 Engine，不触碰 Tray/Settings。
/// </summary>
public class EngineLifecycleRestartGuardianTests : IDisposable
{
  private readonly string _root = Path.Combine(Path.GetTempPath(), "sg-restart-" + Guid.NewGuid().ToString("N"));

  public EngineLifecycleRestartGuardianTests() => Directory.CreateDirectory(_root);

  public void Dispose()
  {
    try { Directory.Delete(_root, recursive: true); } catch { }
  }

  [Fact]
  public void Restart_ends_the_task_stops_only_the_engine_waits_for_exit_then_runs_the_task()
  {
    var calls = new List<string>();
    var started = new GuardianTaskRunResult(GuardianTaskRunOutcome.Started, 0, string.Empty);

    var result = EngineLifecycle.RestartGuardian(_root,
      endTask: task => calls.Add($"end:{task}"),
      stopImage: image => { calls.Add($"stop:{image}"); return [1234]; },
      waitForImageExit: (image, _) => { calls.Add($"wait:{image}"); return true; },
      runTask: () => { calls.Add("run"); return started; });

    result.Should().Be(started);
    calls.Should().Equal(
      $"end:{ScheduledTaskRegistrar.GuardianTaskName}",
      $"stop:{SmartGuardPaths.EngineExeFileName}",
      $"wait:{SmartGuardPaths.EngineExeFileName}",
      "run");
  }

  [Fact]
  public void Restart_does_not_run_the_task_while_the_old_engine_is_still_alive()
  {
    var ran = false;

    var result = EngineLifecycle.RestartGuardian(_root,
      endTask: _ => { },
      stopImage: _ => [1234],
      waitForImageExit: (_, _) => false,
      runTask: () => { ran = true; return new(GuardianTaskRunOutcome.Started, 0, string.Empty); });

    ran.Should().BeFalse("a run would be ignored by IgnoreNew and the single-instance lock");
    result.Succeeded.Should().BeFalse();
    result.ErrorDetail.Should().Be("engine-still-running");
  }

  [Fact]
  public void Restart_waits_for_engine_exit_within_a_bounded_time()
  {
    TimeSpan? waited = null;

    EngineLifecycle.RestartGuardian(_root,
      endTask: _ => { },
      stopImage: _ => [],
      waitForImageExit: (_, timeout) => { waited = timeout; return true; },
      runTask: () => new(GuardianTaskRunOutcome.Started, 0, string.Empty));

    waited.Should().NotBeNull();
    waited!.Value.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(10));
  }

  [Fact]
  public void Restart_records_the_stopped_processes_and_the_outcome_in_the_startup_log()
  {
    EngineLifecycle.RestartGuardian(_root,
      endTask: _ => { },
      stopImage: _ => [1234, 5678],
      waitForImageExit: (_, _) => true,
      runTask: () => new(GuardianTaskRunOutcome.AccessDenied, 1, "Access is denied"));

    var log = File.ReadAllText(SmartGuardPaths.StartupLogFile(_root), System.Text.Encoding.UTF8);
    log.Should().Contain("[GuardianRestart]").And.Contain("1234,5678").And.Contain("AccessDenied");
  }
}
