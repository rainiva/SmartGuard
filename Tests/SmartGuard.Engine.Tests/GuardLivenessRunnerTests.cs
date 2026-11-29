using System.Text.Json;
using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Engine.Domain;
using SmartGuard.Engine.Infrastructure;
using SmartGuard.Engine.Worker;

namespace SmartGuard.Engine.Tests;

// Shares the collection of the other round tests: PowerSchemeTestScope swaps a process-wide executor.
[Collection("LoggingFallbackTests")]
public sealed class GuardLivenessRunnerTests
{
  private static readonly TimeSpan Round = TimeSpan.FromSeconds(15);

  private sealed class Harness : IDisposable
  {
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SmartGuardLiveness_" + Guid.NewGuid().ToString("N"));
    internal readonly ManualTimeProvider Clock = new();
    internal readonly List<(string Name, IReadOnlyDictionary<string, JsonElement>? Properties)> Events = [];
    internal readonly GuardianLoopIterationState State = new() { PlanCatalog = new Dictionary<Guid, string>() };
    internal readonly GuardConfig Config;
    internal readonly GuardianIterationRunner Runner;
    internal bool ReadSucceeds;
    internal bool ApplySucceeds;
    internal bool ThrowAfterRead;
    internal int RoundFaults;
    private Guid _current;
    internal string StatusPath => Path.Combine(_root, "status.json");

    /// <param name="switching">Reads succeed on a plan other than the policy target, so every round attempts a switch.</param>
    internal Harness(bool paused = false, bool switching = false)
    {
      Directory.CreateDirectory(_root);
      Config = GuardConfig.CreateDefault(_root);
      Config.Paused = paused;
      // An empty program list keeps every round a non-switching decision unless the fixture asks for switching.
      Config.ForegroundRestrictionEnabled = !switching;
      Config.BrightnessRestoreMs = 0;
      ReadSucceeds = switching;
      _current = switching ? Config.BalancedPlanGuid : Config.ActivePlanGuid;
      Runner = new GuardianIterationRunner(new IdleTracker(), new BrightnessService(), new StatusPublisher(StatusPath, Clock),
        () => GuardConfigReadResult.FromConfig(Config),
        (_, _, _, eventName, properties, _) => { Events.Add((eventName, properties)); return GuardianLogWriteResult.AcceptedByPipeline; },
        _ => { }, () => true, new HeartbeatSchedule(), readIdleSeconds: () => 0,
        readBatteryInfo: _ => (90, true),
        readCurrentPlan: () => ReadSucceeds
          ? new(true, new PowerSchemeInfo(_current, null), PowerPlanFailureKind.None, "")
          : new(false, null, PowerPlanFailureKind.CallPending, ""),
        // Unknown brightness skips the brightness sync/restore so no physical WMI path is reached.
        readBrightness: () => ThrowAfterRead ? throw new InvalidOperationException("injected round fault") : switching ? -1 : 50,
        timeProvider: Clock,
        applyPlan: switching
          ? (target, _) =>
          {
            if (!ApplySucceeds)
              return Task.FromResult(new PowerPlanApplyResult(false, target, _current, PowerPlanFailureKind.ApiFailed, "fixture", 5));
            _current = target;
            return Task.FromResult(new PowerPlanApplyResult(true, target, target, PowerPlanFailureKind.None, ""));
          }
          : (_, _) => throw new InvalidOperationException("Fixture forbids physical plan writes"));
    }

    internal async Task RoundsAsync(TimeSpan span, GuardianIterationContext? context = null)
    {
      await RoundAsync(context);
      for (var elapsed = TimeSpan.Zero; elapsed < span; elapsed += Round)
      {
        Clock.Advance(Round);
        await RoundAsync(context);
      }
    }

    // GuardianLoop owns the convergence of a faulted round; the fixture only counts it.
    private async Task RoundAsync(GuardianIterationContext? context)
    {
      try { await Runner.RunAsync(State, context ?? GuardianIterationContext.Running, CancellationToken.None); }
      catch (InvalidOperationException) when (ThrowAfterRead) { RoundFaults++; }
    }

    internal StatusPayload Status()
      => JsonSerializer.Deserialize<StatusPayload>(File.ReadAllText(StatusPath))!;

    internal int Count(string name) => Events.Count(e => e.Name == name);

    public void Dispose() => Directory.Delete(_root, true);
  }

  private static Task InFakeNative(Func<Task> run) => PowerSchemeTestScope.WithNative(new FakePowrProfNative(), run);

  [Fact]
  public Task Ten_minutes_of_failed_reads_publish_one_stall_one_warning_and_one_notification() => InFakeNative(async () =>
  {
    using var h = new Harness();
    await h.RoundsAsync(GuardLivenessTracker.Threshold - Round);
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.Healthy);
    h.Count(EventNameRegistry.GuardStalled).Should().Be(0);

    // 跨过 10 分钟阈值：当轮发布停工状态、1 条警告与 1 条停工通知（60 秒保留期内可见）
    await h.RoundsAsync(Round);
    var entered = h.Status();
    entered.guardHealth!.Code.Should().Be(GuardHealthCodes.Stalled);
    entered.guardHealth.LastFailureKind.Should().Be(GuardHealthCodes.FailureKinds.CallPending);
    entered.guardReason.Should().Be(GuardStatusCodes.Reasons.ProbeFailed);
    entered.notificationEvent!.kind.Should().Be(NotificationKinds.GuardStalled);

    // 继续停工 2 分钟（超过 60 秒通知保留期）：保持停工态、不重复记警告、通知按保留期正常清除
    await h.RoundsAsync(TimeSpan.FromMinutes(2));
    var status = h.Status();
    status.guardHealth!.Code.Should().Be(GuardHealthCodes.Stalled);
    status.notificationEvent.Should().BeNull("停工通知在 60 秒保留期结束后应按单调时钟正常清除");
    h.Count(EventNameRegistry.GuardStalled).Should().Be(1, "one stall is logged once");
    h.Events.Single(e => e.Name == EventNameRegistry.GuardStalled).Properties!["lastFailureKind"].GetString()
      .Should().Be(GuardHealthCodes.FailureKinds.CallPending);
  });

  [Fact]
  public Task Stall_notification_tells_the_user_where_to_restart() => InFakeNative(async () =>
  {
    using var h = new Harness();
    await h.RoundsAsync(GuardLivenessTracker.Threshold);

    // GUARD-INV-MANUAL-RESTART：停工时补救入口在托盘右键菜单，通知必须指明位置。
    h.Status().notificationEvent!.body.Should().Contain("右键托盘图标").And.Contain("“重启守护服务（管理员）”");
  });

  [Fact]
  public Task Ten_minutes_of_failed_switches_stall_the_guard_once() => InFakeNative(async () =>
  {
    using var h = new Harness(switching: true);
    await h.RoundsAsync(GuardLivenessTracker.Threshold - Round);
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.Healthy, "a read that succeeds no longer proves the guard works");
    h.Count(EventNameRegistry.GuardStalled).Should().Be(0);

    await h.RoundsAsync(Round);
    var entered = h.Status();
    entered.guardHealth!.Code.Should().Be(GuardHealthCodes.Stalled);
    entered.guardHealth.LastFailureKind.Should().Be(GuardHealthCodes.FailureKinds.ApplyFailed);
    entered.notificationEvent!.kind.Should().Be(NotificationKinds.GuardStalled);
    entered.notificationEvent.body.Should().Contain("无法切换电源计划").And.Contain("右键托盘图标");

    await h.RoundsAsync(TimeSpan.FromMinutes(2));
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.Stalled);
    h.Count(EventNameRegistry.GuardStalled).Should().Be(1, "one stall is logged once");
    h.Events.Single(e => e.Name == EventNameRegistry.GuardStalled).Properties!["lastFailureKind"].GetString()
      .Should().Be(GuardHealthCodes.FailureKinds.ApplyFailed);
  });

  [Fact]
  public Task A_successful_switch_ends_an_apply_stall_once() => InFakeNative(async () =>
  {
    using var h = new Harness(switching: true);
    await h.RoundsAsync(GuardLivenessTracker.Threshold + Round);
    h.ApplySucceeds = true;
    await h.RoundsAsync(TimeSpan.FromMinutes(1));
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.Healthy);
    h.Count(EventNameRegistry.GuardStallRecovered).Should().Be(1);
    h.Count(EventNameRegistry.GuardStalled).Should().Be(1);
  });

  [Fact]
  public Task Rounds_that_switch_successfully_stay_healthy() => InFakeNative(async () =>
  {
    using var h = new Harness(switching: true) { ApplySucceeds = true };
    await h.RoundsAsync(TimeSpan.FromMinutes(30));
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.Healthy);
    h.Count(EventNameRegistry.GuardStalled).Should().Be(0);
  });

  [Fact]
  public Task Ten_minutes_of_faulted_rounds_log_one_stall_with_its_cause() => InFakeNative(async () =>
  {
    using var h = new Harness { ReadSucceeds = true };
    await h.RoundsAsync(Round);
    h.ThrowAfterRead = true;
    await h.RoundsAsync(GuardLivenessTracker.Threshold + TimeSpan.FromMinutes(2));

    h.RoundFaults.Should().BeGreaterThan(40, "every round faulted after its plan read succeeded");
    h.Count(EventNameRegistry.GuardStalled).Should().Be(1, "a successful read must not count a faulted round as healthy");
    var stalled = h.Events.Single(e => e.Name == EventNameRegistry.GuardStalled).Properties!;
    stalled["lastFailureKind"].GetString().Should().Be(GuardHealthCodes.FailureKinds.RoundError);
    stalled["exceptionType"].GetString().Should().Be(nameof(InvalidOperationException));
  });

  [Fact]
  public Task A_completed_round_ends_a_round_error_stall() => InFakeNative(async () =>
  {
    using var h = new Harness { ReadSucceeds = true, ThrowAfterRead = true };
    await h.RoundsAsync(GuardLivenessTracker.Threshold + Round);
    h.ThrowAfterRead = false;
    await h.RoundsAsync(Round);
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.Healthy);
    h.Count(EventNameRegistry.GuardStallRecovered).Should().Be(1);
  });

  [Fact]
  public Task Faults_while_paused_never_stall() => InFakeNative(async () =>
  {
    using var h = new Harness(paused: true) { ReadSucceeds = true, ThrowAfterRead = true };
    await h.RoundsAsync(TimeSpan.FromMinutes(30));
    h.Count(EventNameRegistry.GuardStalled).Should().Be(0);
  });

  [Fact]
  public Task A_successful_read_ends_the_stall_once() => InFakeNative(async () =>
  {
    using var h = new Harness();
    await h.RoundsAsync(GuardLivenessTracker.Threshold + Round);
    h.ReadSucceeds = true;
    await h.RoundsAsync(TimeSpan.FromMinutes(1));
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.Healthy);
    h.Count(EventNameRegistry.GuardStallRecovered).Should().Be(1);
    h.Count(EventNameRegistry.GuardStalled).Should().Be(1);
  });

  [Fact]
  public Task Paused_guarding_is_not_applicable_and_never_stalls() => InFakeNative(async () =>
  {
    using var h = new Harness(paused: true);
    await h.RoundsAsync(TimeSpan.FromMinutes(30));
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.NotApplicable);
    h.Count(EventNameRegistry.GuardStalled).Should().Be(0);
  });

  [Fact]
  public Task Lifecycle_blocked_rounds_are_not_applicable() => InFakeNative(async () =>
  {
    using var h = new Harness();
    await h.RoundsAsync(TimeSpan.FromMinutes(30),
      new GuardianIterationContext(false, false, false, false, PowerLifecyclePhase.ResumeStabilizing));
    h.Status().guardHealth!.Code.Should().Be(GuardHealthCodes.NotApplicable);
    h.Count(EventNameRegistry.GuardStalled).Should().Be(0);
  });

  [Theory]
  [InlineData("GuardStalled")]
  [InlineData("GuardStallRecovered")]
  public void Stall_events_are_registered_on_the_recovery_channel(string eventName)
  {
    EventNameRegistry.IsRegistered(eventName).Should().BeTrue();
    LogEventChannels.ForEventName(eventName).Should().Be(LogChannelRegistry.Recovery);
  }

  [Fact]
  public Task Stall_notification_uses_runner_monotonic_clock_across_wall_clock_offsets() => InFakeNative(async () =>
  {
    // 1) 模拟 UTC- 时区或时钟大幅领先：Clock 远超本机 DateTime.Now，如果停工通知误用 DateTime.Now，
    //    同一轮随后的 Advance(..., MonotonicNow(time)) 会当场判定过期把告警清空。
    using (var ahead = new Harness())
    {
      ahead.Clock.SetUtcNow(DateTimeOffset.UtcNow.AddHours(10));
      // 先创建使用新基准时间的 runner
      var aheadRunner = new GuardianIterationRunner(new IdleTracker(ahead.Clock), new BrightnessService(),
        new StatusPublisher(ahead.StatusPath, ahead.Clock),
        () => GuardConfigReadResult.FromConfig(ahead.Config),
        (_, _, _, eventName, properties, _) => { ahead.Events.Add((eventName, properties)); return GuardianLogWriteResult.AcceptedByPipeline; },
        _ => { }, () => true, new HeartbeatSchedule(ahead.Clock), readIdleSeconds: () => 0,
        readBatteryInfo: _ => (90, true),
        readCurrentPlan: () => new(false, null, PowerPlanFailureKind.CallPending, ""),
        readBrightness: () => 50, timeProvider: ahead.Clock,
        applyPlan: (_, _) => throw new InvalidOperationException("Fixture forbids physical plan writes"));

      var state = new GuardianLoopIterationState { PlanCatalog = new Dictionary<Guid, string>() };
      await aheadRunner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);
      for (var elapsed = TimeSpan.Zero; elapsed < GuardLivenessTracker.Threshold + Round; elapsed += Round)
      {
        ahead.Clock.Advance(Round);
        await aheadRunner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);
      }

      ahead.Status().notificationEvent.Should().NotBeNull("停工通知不得因墙钟与单调时钟偏差在同轮被清空");
      ahead.Status().notificationEvent!.kind.Should().Be(NotificationKinds.GuardStalled);
    }

    // 2) 模拟 UTC+ 时区（如 UTC+8）：Clock 滞后本机 DateTime.Now，停工通知必须在 60 秒单调保留后按时清除，不得滞留数小时。
    using (var behind = new Harness())
    {
      behind.Clock.SetUtcNow(DateTimeOffset.UtcNow.AddHours(-8));
      var behindRunner = new GuardianIterationRunner(new IdleTracker(behind.Clock), new BrightnessService(),
        new StatusPublisher(behind.StatusPath, behind.Clock),
        () => GuardConfigReadResult.FromConfig(behind.Config),
        (_, _, _, eventName, properties, _) => { behind.Events.Add((eventName, properties)); return GuardianLogWriteResult.AcceptedByPipeline; },
        _ => { }, () => true, new HeartbeatSchedule(behind.Clock), readIdleSeconds: () => 0,
        readBatteryInfo: _ => (90, true),
        readCurrentPlan: () => new(false, null, PowerPlanFailureKind.CallPending, ""),
        readBrightness: () => 50, timeProvider: behind.Clock,
        applyPlan: (_, _) => throw new InvalidOperationException("Fixture forbids physical plan writes"));

      var state = new GuardianLoopIterationState { PlanCatalog = new Dictionary<Guid, string>() };
      await behindRunner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);
      for (var elapsed = TimeSpan.Zero; elapsed < GuardLivenessTracker.Threshold + Round; elapsed += Round)
      {
        behind.Clock.Advance(Round);
        await behindRunner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);
      }

      behind.Status().notificationEvent!.kind.Should().Be(NotificationKinds.GuardStalled);

      // 再过 65 秒（超过 60 秒保留期）：停工通知必须正常过期清除
      behind.Clock.Advance(TimeSpan.FromSeconds(65));
      await behindRunner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);
      behind.Status().notificationEvent.Should().BeNull("停工通知保留期必须严格遵循 60 秒单调时间，不得因时区滞留 8 小时");
    }
  });
}
