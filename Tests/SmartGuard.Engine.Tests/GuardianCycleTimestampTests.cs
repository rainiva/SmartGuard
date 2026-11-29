using FluentAssertions;
using SmartGuard.Configuration;
using SmartGuard.Engine.Domain;
using SmartGuard.Engine.Infrastructure;
using SmartGuard.Engine.Worker;

namespace SmartGuard.Engine.Tests;

public class GuardianCycleTimestampTests
{
  [Theory]
  [InlineData(1000)]
  [InlineData(10_000_000)]
  [InlineData(1_000_000_000)]
  public async Task Periodic_deadline_is_fifteen_seconds_at_any_timestamp_frequency(long frequency)
  {
    using var rig = new Rig(frequency);
    await rig.Cycle();
    rig.Coordinator.ComputeWaitDelay().Should().Be(TimeSpan.FromSeconds(15));
    rig.Time.Advance(TimeSpan.FromSeconds(14));
    await rig.Cycle();
    rig.Full.Should().Be(1);
    rig.Time.Advance(TimeSpan.FromSeconds(1));
    await rig.Cycle();
    rig.Full.Should().Be(2);
  }

  [Theory]
  [InlineData(1000)]
  [InlineData(10_000_000)]
  [InlineData(1_000_000_000)]
  public async Task Last_foreground_signal_waits_one_real_second_then_is_consumed(long frequency)
  {
    using var rig = new Rig(frequency);
    await rig.Cycle();
    rig.Time.Advance(TimeSpan.FromMilliseconds(250));
    rig.Coordinator.MarkForegroundSignal();
    await rig.Cycle();
    rig.Reads.Should().Be(1);
    rig.Time.Advance(TimeSpan.FromMilliseconds(500));
    rig.Coordinator.MarkForegroundSignal();
    await rig.Cycle();
    rig.Reads.Should().Be(1);
    rig.Coordinator.HasPendingForegroundSignal.Should().BeTrue();
    rig.Coordinator.ComputeWaitDelay().Should().Be(TimeSpan.FromMilliseconds(500));
    rig.Time.Advance(TimeSpan.FromMilliseconds(500));
    await rig.Cycle();
    rig.Reads.Should().Be(2);
    rig.Coordinator.HasPendingForegroundSignal.Should().BeFalse();
  }

  [Theory]
  [InlineData(1000)]
  [InlineData(10_000_000)]
  [InlineData(1_000_000_000)]
  public async Task Admission_transition_waits_for_five_real_seconds_before_full_work(long frequency)
  {
    using var rig = new Rig(frequency);
    await rig.Cycle();
    rig.Time.Advance(TimeSpan.FromSeconds(1));
    rig.Admitted = true;
    rig.Coordinator.MarkForegroundSignal();
    await rig.Cycle();
    rig.Full.Should().Be(1);
    rig.Coordinator.ComputeWaitDelay().Should().Be(TimeSpan.FromSeconds(4));
    rig.Time.Advance(TimeSpan.FromSeconds(4));
    await rig.Cycle();
    rig.Full.Should().Be(2);
  }

  [Theory]
  [InlineData(1000)]
  [InlineData(10_000_000)]
  [InlineData(1_000_000_000)]
  public async Task Failure_cools_down_for_a_complete_real_interval(long frequency)
  {
    using var rig = new Rig(frequency);
    await rig.Cycle();
    rig.Time.Advance(TimeSpan.FromSeconds(2));
    rig.Coordinator.NoteCycleFailure(15);
    rig.Coordinator.ComputeWaitDelay().Should().Be(TimeSpan.FromSeconds(15));
    rig.Time.Advance(TimeSpan.FromSeconds(14));
    await rig.Cycle();
    rig.Full.Should().Be(1);
    rig.Time.Advance(TimeSpan.FromSeconds(1));
    await rig.Cycle();
    rig.Full.Should().Be(2);
  }

  [Fact]
  public async Task Forced_recovery_directive_runs_full_evaluation_before_periodic_deadline_without_power_wake()
  {
    using var rig = new Rig(10_000_000);
    await rig.Coordinator.RunCycleAsync(new PowerLifecycleStateMachine().TakeDirective(), 60, CancellationToken.None);
    rig.Full.Should().Be(1);

    rig.Time.Advance(TimeSpan.FromSeconds(30));
    var forcedDirective = new PowerLifecycleDirective(
      PowerLifecyclePhase.ResumeStabilizing,
      RunIteration: true,
      AllowPolicyMutation: false,
      ResetIdleEpoch: true,
      ForcePowerRefresh: true,
      AbsorbCurrentPlanAsBaseline: true,
      TransitionsToLog: Array.Empty<PowerLifecycleSignal>(),
      RecoveryForced: true,
      TransitionOverflowed: false,
      ReevaluateAfter: TimeSpan.FromSeconds(5));

    // Periodic deadline is still 30s away and no HandlePowerEvent set _powerWakePending.
    await rig.Coordinator.RunCycleAsync(forcedDirective, 60, CancellationToken.None);

    rig.Full.Should().Be(2,
      "forced recovery directives carry one-shot ResetIdleEpoch/AbsorbCurrentPlanAsBaseline flags that must not be dropped");
  }

  [Fact]
  public async Task Runner_publishes_status_and_preserves_liveness_when_idle_api_throws_win32_exception()
  {
    var dir = Path.Combine(Path.GetTempPath(), "SmartGuardIdleWin32_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var statusPath = Path.Combine(dir, "SmartGuard.status.json");
    try
    {
      var time = new ManualTimeProvider();
      var config = GuardConfig.CreateDefault(dir);
      config.Paused = true;
      var idleTracker = new IdleTracker(time);
      var publisher = new StatusPublisher(statusPath, time);
      var state = new GuardianLoopIterationState
      {
        PlanCatalog = new Dictionary<Guid, string> { [config.BalancedPlanGuid] = "平衡" },
      };
      var runner = new GuardianIterationRunner(
        idleTracker,
        new BrightnessService(),
        publisher,
        () => GuardConfigReadResult.FromConfig(config),
        (_, _, _, _, _, _) => GuardianLogWriteResult.AcceptedByPipeline,
        _ => { },
        () => false,
        new HeartbeatSchedule(time),
        readIdleSeconds: () => throw new System.ComponentModel.Win32Exception(5, "Access denied on secure desktop"),
        readBatteryInfo: _ => (80, true),
        readCurrentPlan: () => new PowerPlanProbeResult(true, new PowerSchemeInfo(config.BalancedPlanGuid, "平衡"), PowerPlanFailureKind.None, string.Empty),
        timeProvider: time,
        readBrightness: () => 50);

      Func<Task> act = () => runner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);
      await act.Should().NotThrowAsync("a transient Win32Exception from GetLastInputInfo must not abort the guard round");

      var published = StatusJsonReader.TryRead(statusPath);
      published.Should().NotBeNull("status.json must still be published when GetLastInputInfo fails");
      published!.currentPlanGUID.Should().Be(config.BalancedPlanGuid.ToString());
      published.idleSeconds.Should().Be(0);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  private sealed class Clock(long frequency) : TimeProvider
  {
    private long _timestamp;
    public override long TimestampFrequency => frequency;
    public override long GetTimestamp() => _timestamp;
    public void Advance(TimeSpan elapsed) => _timestamp += (long)(elapsed.TotalSeconds * frequency);
  }

  private sealed class Rig : IDisposable
  {
    private const string Target = @"C:\Windows\System32\notepad.exe";
    private readonly SemaphoreSlim _wake = new(0);
    public readonly Clock Time;
    public readonly GuardianCycleCoordinator Coordinator;
    public int Full, Reads;
    public bool Admitted;

    public Rig(long frequency)
    {
      Time = new Clock(frequency);
      var config = GuardConfig.CreateDefault(Path.GetTempPath());
      config.ForegroundRestrictionEnabled = true;
      config.ForegroundProgramPaths = [Target];
      var state = new GuardianLoopIterationState { LastForegroundAdmitted = false };
      Coordinator = new GuardianCycleCoordinator(() => GuardConfigReadResult.FromConfig(config),
        () => { Reads++; return ForegroundObservation.Identified(Admitted ? Target : @"C:\outside.exe"); },
        state, _wake, (_, _) => { Full++; state.LastForegroundAdmitted = Admitted; return Task.CompletedTask; }, Time);
    }

    public Task Cycle() => Coordinator.RunCycleAsync(GuardianDirective(), 15, CancellationToken.None);
    private static PowerLifecycleDirective GuardianDirective() => new PowerLifecycleStateMachine().TakeDirective();
    public void Dispose() => _wake.Dispose();
  }
}
