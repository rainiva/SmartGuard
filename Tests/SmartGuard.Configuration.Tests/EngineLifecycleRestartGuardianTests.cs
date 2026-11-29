using FluentAssertions;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

/// <summary>
/// 手动重启守护：IgnoreNew 计划任务与 Engine 单实例锁使"仅启动"对存活但不工作的 Engine 无效，
/// 因此重启先请求 Engine 自行停止并有界等待，再结束任务、只终止仍在的 Engine、确认退出后运行任务；
/// 只针对 Engine，不触碰 Tray/Settings。
/// </summary>
public class EngineLifecycleRestartGuardianTests : IDisposable
{
  private static readonly GuardianTaskRunResult Started = new(GuardianTaskRunOutcome.Started, 0, string.Empty);
  private readonly string _root = Path.Combine(Path.GetTempPath(), "sg-restart-" + Guid.NewGuid().ToString("N"));

  public EngineLifecycleRestartGuardianTests() => Directory.CreateDirectory(_root);

  public void Dispose()
  {
    try { Directory.Delete(_root, recursive: true); } catch { }
  }

  [Fact]
  public void Restart_requests_a_graceful_stop_before_ending_the_task_and_killing()
  {
    var calls = new List<string>();

    var result = EngineLifecycle.RestartGuardian(_root,
      requestStop: () => { calls.Add("request"); return true; },
      endTask: task => calls.Add($"end:{task}"),
      stopImage: image => { calls.Add($"stop:{image}"); return [1234]; },
      waitForImageExit: (image, _) => { calls.Add($"wait:{image}"); return true; },
      runTask: () => { calls.Add("run"); return Started; });

    result.Should().Be(Started);
    calls.Should().Equal(
      "request",
      $"wait:{SmartGuardPaths.EngineExeFileName}",
      $"end:{ScheduledTaskRegistrar.GuardianTaskName}",
      $"stop:{SmartGuardPaths.EngineExeFileName}",
      $"wait:{SmartGuardPaths.EngineExeFileName}",
      "run");
  }

  [Fact]
  public void An_unanswered_request_still_ends_kills_and_restarts()
  {
    var calls = new List<string>();

    var result = EngineLifecycle.RestartGuardian(_root,
      requestStop: () => { calls.Add("request"); return false; },
      endTask: _ => calls.Add("end"),
      stopImage: _ => { calls.Add("stop"); return [1234]; },
      waitForImageExit: (_, _) => { calls.Add("wait"); return true; },
      runTask: () => { calls.Add("run"); return Started; });

    result.Should().Be(Started);
    calls.Should().Equal("request", "end", "stop", "wait", "run");
  }

  [Fact]
  public void Restart_does_not_run_the_task_while_the_old_engine_is_still_alive()
  {
    var ran = false;

    var result = EngineLifecycle.RestartGuardian(_root,
      requestStop: () => true,
      endTask: _ => { },
      stopImage: _ => [1234],
      waitForImageExit: (_, _) => false,
      runTask: () => { ran = true; return Started; });

    ran.Should().BeFalse("a run would be ignored by IgnoreNew and the single-instance lock");
    result.Succeeded.Should().BeFalse();
    result.ErrorDetail.Should().Be("engine-still-running");
  }

  [Fact]
  public void Restart_waits_for_engine_exit_within_a_bounded_time()
  {
    var waits = new List<TimeSpan>();

    EngineLifecycle.RestartGuardian(_root,
      requestStop: () => true,
      endTask: _ => { },
      stopImage: _ => [],
      waitForImageExit: (_, timeout) => { waits.Add(timeout); return false; },
      runTask: () => Started);

    waits.Should().NotBeEmpty().And.OnlyContain(t => t > TimeSpan.Zero && t <= TimeSpan.FromSeconds(10));
  }

  [Fact]
  public void Restart_records_the_stopped_processes_the_graceful_outcome_and_the_result()
  {
    EngineLifecycle.RestartGuardian(_root,
      requestStop: () => true,
      endTask: _ => { },
      stopImage: _ => [1234, 5678],
      waitForImageExit: (_, _) => true,
      runTask: () => new(GuardianTaskRunOutcome.AccessDenied, 1, "Access is denied"));

    var log = File.ReadAllText(SmartGuardPaths.StartupLogFile(_root), System.Text.Encoding.UTF8);
    log.Should().Contain("[GuardianRestart]").And.Contain("graceful=True").And.Contain("1234,5678").And.Contain("AccessDenied");
  }
}
