using System.Text.Json;
using FluentAssertions;
using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Engine.Domain;
using SmartGuard.Engine.Infrastructure;
using SmartGuard.Engine.Worker;

namespace SmartGuard.Engine.Tests;

public class Phase4LongRunReliabilityTests : IDisposable
{
  private readonly string _tempDir;

  public Phase4LongRunReliabilityTests()
  {
    _tempDir = Path.Combine(Path.GetTempPath(), "SmartGuardPhase4Eng_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(_tempDir);
  }

  public void Dispose()
  {
    try { Directory.Delete(_tempDir, recursive: true); } catch { }
  }

  [Fact]
  public void WmiProbeProcess_unavailable_applies_long_cooldown_and_logs_info_level()
  {
    var clock = new ManualTimeProvider();
    var events = new List<WmiProbeObservation>();
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) =>
    {
      calls++;
      return Task.FromResult(new PowerCfgCommandResult(false, false, 3, "SGWMI1|error|unavailable", ""));
    }, clock, events.Add);

    // 首次探测返回 unavailable：记录一次
    probe.ReadBrightness().Should().Be(-1);
    calls.Should().Be(1);
    events.Should().ContainSingle();
    GuardianLoop.CreateNativeProbeEvent(events[0]).Severity.Should().Be(LogSeverity.Info,
      "明确无硬件能力（unavailable）应记录为 Info，避免每分钟以 Warn 挤爆 CrashRingBuffer");

    // 30 秒和 10 分钟后仍处于长冷却，不得反复冷启动 WMI 子进程，也不得每 60 秒刷日志
    clock.Advance(TimeSpan.FromSeconds(30));
    probe.ReadBrightness().Should().Be(-1);
    clock.Advance(TimeSpan.FromMinutes(10));
    probe.ReadBrightness().Should().Be(-1);
    calls.Should().Be(1, "unavailable 在 30 分钟长冷却期内不得重启子进程");
    events.Should().ContainSingle("unavailable 在长抑制窗口内不得每分钟重复上报");

    // 超过 30 分钟后允许重新探测一次
    clock.Advance(TimeSpan.FromMinutes(20));
    probe.ReadBrightness().Should().Be(-1);
    calls.Should().Be(2);
  }

  [Fact]
  public void StatusPublisher_log_health_write_does_not_defer_guard_freshness_refresh()
  {
    var statusPath = Path.Combine(_tempDir, "SmartGuard.status.json");
    var clock = new ManualTimeProvider();
    var publisher = new StatusPublisher(statusPath, clock, TimeSpan.FromSeconds(60));
    var planGuid = Guid.NewGuid().ToString();

    var t0 = clock.GetUtcNow().ToString("O");
    publisher.Publish(new StatusPayload
    {
      timestamp = t0,
      currentPlan = "平衡",
      currentPlanGUID = planGuid,
      expectedPlan = "平衡",
      idleSeconds = 0,
      isOnAC = true,
      batteryPercent = 90,
      brightness = 60,
      paused = false,
      logHealth = new LogHealthStatus(LogHealthCodes.Healthy, clock.GetUtcNow(), 1, 0, 0, 0, 0, 0),
    });

    // t=59s 日志健康变化触发轻路径写盘（携带的是旧 timestamp t0）
    clock.Advance(TimeSpan.FromSeconds(59));
    publisher.PublishLogHealth(new LogHealthStatus(LogHealthCodes.Degraded, clock.GetUtcNow(), 1, 1, 0, 0, 0, 0));

    // t=60s 守护轮次正常发布新 timestamp t60（其余业务字段不变）：不能被 t=59s 的轻路径写入推迟刷新
    clock.Advance(TimeSpan.FromSeconds(1));
    var t60 = clock.GetUtcNow().ToString("O");
    publisher.Publish(new StatusPayload
    {
      timestamp = t60,
      currentPlan = "平衡",
      currentPlanGUID = planGuid,
      expectedPlan = "平衡",
      idleSeconds = 0,
      isOnAC = true,
      batteryPercent = 90,
      brightness = 60,
      paused = false,
    });

    using var doc = JsonDocument.Parse(File.ReadAllText(statusPath));
    doc.RootElement.GetProperty("timestamp").GetString().Should().Be(t60);
  }

  [Fact]
  public async Task Runner_early_exit_advances_notification_retention_so_expired_event_clears()
  {
    var statusPath = Path.Combine(_tempDir, "SmartGuard.status.json");
    var clock = new ManualTimeProvider();
    var publisher = new StatusPublisher(statusPath, clock, TimeSpan.FromSeconds(60));
    var state = new GuardianLoopIterationState
    {
      PlanCatalog = new Dictionary<Guid, string>(),
      NotificationRetention = new NotificationEventRetentionState(
        new NotificationEvent { id = "old-evt", kind = NotificationKinds.PlanSwitch, title = "旧通知", body = "已切换" },
        clock.GetUtcNow().UtcDateTime.AddSeconds(30)),
    };

    var runner = new GuardianIterationRunner(
      new IdleTracker(clock),
      new BrightnessService(),
      publisher,
      () => GuardConfigReadResult.Unavailable,
      (_, _, _, _, _, _) => GuardianLogWriteResult.AcceptedByPipeline,
      _ => { },
      () => false,
      new HeartbeatSchedule(clock),
      readIdleSeconds: () => 0,
      readBatteryInfo: _ => (90, true),
      readCurrentPlan: () => new PowerPlanProbeResult(true, new PowerSchemeInfo(Guid.NewGuid(), "平衡"), PowerPlanFailureKind.None, string.Empty),
      readBrightness: () => 50,
      timeProvider: clock);

    // 推进超过通知保留窗口（60s+）
    clock.Advance(TimeSpan.FromMinutes(2));
    await runner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);

    state.NotificationRetention.Event.Should().BeNull("配置不可用早退分支也必须推进通知保留期以清除过期通知");
    var published = StatusJsonReader.TryRead(statusPath);
    published.Should().NotBeNull();
    published!.notificationEvent.Should().BeNull();
  }

  [Fact]
  public void Coordinator_ComputeWaitDelay_returns_zero_when_foreground_pending_and_light_cooldown_elapsed()
  {
    var clock = new ManualTimeProvider();
    var state = new GuardianLoopIterationState();
    using var wake = new SemaphoreSlim(0, int.MaxValue);
    var coordinator = new GuardianCycleCoordinator(
      () => GuardConfigReadResult.Unavailable,
      () => ForegroundObservation.Unknown,
      state,
      wake,
      (_, _) => Task.CompletedTask,
      clock,
      lightRecheckFloor: TimeSpan.FromSeconds(1),
      fullEvaluationFloor: TimeSpan.FromSeconds(5));

    // 先推进到下一次完整周期还有 15 秒
    coordinator.NoteCycleFailure(15);
    clock.Advance(TimeSpan.FromSeconds(2));

    // 此时 lightRecheckFloor 已过（lightRemaining <= 0），标记待处理前台信号
    coordinator.MarkForegroundSignal();

    coordinator.ComputeWaitDelay().Should().Be(TimeSpan.Zero,
      "待处理前台信号且轻路径冷却已到期时应立即唤醒，而非等待剩余的完整轮询周期");
  }

  [Fact]
  public void PowerEventWakeListener_delivers_later_resume_when_suspend_was_missed_while_deduping_same_wake_pair()
  {
    Action<uint>? native = null;
    var signals = new List<PowerLifecycleSignal>();
    var clock = new ManualTimeProvider();
    PowerEventWakeListener.SubscribeOverrideForTests = _ => { };
    PowerEventWakeListener.NativeRegisterOverrideForTests = callback =>
    {
      native = callback;
      return new DummyDisposable();
    };
    try
    {
      using var listener = PowerEventWakeListener.Create(signals.Add, clock);
      native.Should().NotBeNull();

      // 第一次唤醒：未先发 Suspend (4)，紧邻的 18 + 7 应合并为 1 次 Resumed
      native!(18);
      native(7);
      signals.Count(s => s.Kind == PowerLifecycleKind.Resumed).Should().Be(1);

      // 超过去抖窗口（10s）后再次唤醒（仍漏发 Suspend）：不得永久吞掉后续 Resumed
      clock.Advance(TimeSpan.FromSeconds(15));
      native(18);
      signals.Count(s => s.Kind == PowerLifecycleKind.Resumed).Should().Be(2);
    }
    finally
    {
      PowerEventWakeListener.SubscribeOverrideForTests = null;
      PowerEventWakeListener.NativeRegisterOverrideForTests = null;
    }
  }

  private sealed class DummyDisposable : IDisposable
  {
    public void Dispose() { }
  }

  [Fact]
  public async Task Runner_isolates_status_publish_failure_without_throwing_or_dropping_baseline()
  {
    var blockedStatusPath = Path.Combine(_tempDir, "blocked-status.json");
    Directory.CreateDirectory(blockedStatusPath); // 制造持久不可写的 status.json 路径
    var clock = new ManualTimeProvider();
    var config = GuardConfig.CreateDefault(_tempDir);
    config.ForegroundRestrictionEnabled = false;
    var planGuid = config.ActivePlanGuid;
    var logs = new List<(LogLevel Level, string EventName, string Message)>();
    var state = new GuardianLoopIterationState
    {
      PlanCatalog = new Dictionary<Guid, string> { [planGuid] = "高性能" },
      LastKnownGuid = planGuid,
    };

    var runner = new GuardianIterationRunner(
      new IdleTracker(clock),
      new BrightnessService(),
      new StatusPublisher(blockedStatusPath, clock),
      () => GuardConfigReadResult.FromConfig(config),
      (_, level, msg, evt, _, _) => { logs.Add((level, evt, msg)); return GuardianLogWriteResult.AcceptedByPipeline; },
      _ => { },
      () => true,
      new HeartbeatSchedule(clock),
      readIdleSeconds: () => 0,
      readBatteryInfo: _ => (95, true),
      readCurrentPlan: () => new PowerPlanProbeResult(true, new PowerSchemeInfo(planGuid, "高性能"), PowerPlanFailureKind.None, string.Empty),
      readBrightness: () => 50,
      timeProvider: clock);

    // 连续两轮发布均失败：不得向主循环抛异常，且限频仅记一次 Warn，基线保留
    Func<Task> run1 = () => runner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);
    await run1.Should().NotThrowAsync("状态文件写失败必须局部隔离，不能穿透主循环触发异常风暴");
    clock.Advance(TimeSpan.FromSeconds(15));
    Func<Task> run2 = () => runner.RunAsync(state, GuardianIterationContext.Running, CancellationToken.None);
    await run2.Should().NotThrowAsync();

    state.LastKnownGuid.Should().Be(planGuid);
    logs.Count(l => l.EventName == EventNameRegistry.IterationError && l.Message.Contains("状态文件更新失败"))
      .Should().Be(1, "状态发布失败日志应按 5 分钟窗口限频，避免每轮刷屏");
  }

  [Fact]
  public void Coordinator_NoteCycleFailure_clamps_extreme_interval_without_overflow()
  {
    var clock = new ManualTimeProvider();
    var state = new GuardianLoopIterationState();
    using var wake = new SemaphoreSlim(0, int.MaxValue);
    var coordinator = new GuardianCycleCoordinator(
      () => GuardConfigReadResult.Unavailable,
      () => ForegroundObservation.Unknown,
      state,
      wake,
      (_, _) => Task.CompletedTask,
      clock);

    Action act = () => coordinator.NoteCycleFailure(int.MaxValue);
    act.Should().NotThrow("极端轮询间隔不得在计算下次截止时间时引发算术溢出");
    coordinator.ComputeWaitDelay().Should().BeLessThanOrEqualTo(TimeSpan.FromHours(1));
  }

  [Fact]
  public void GuardianLoop_WriteConsumerBatch_isolates_MaintainSupplementalLogs_errors_so_consumer_never_poisons()
  {
    var root = Path.GetFullPath(AppContext.BaseDirectory);
    string? source = null;
    for (var i = 0; i < 8; i++)
    {
      var candidate = Path.Combine(root, "src", "SmartGuard.Engine", "Worker", "GuardianLoop.Logging.cs");
      if (File.Exists(candidate))
      {
        source = File.ReadAllText(candidate, System.Text.Encoding.UTF8);
        break;
      }
      root = Path.GetFullPath(Path.Combine(root, ".."));
    }

    source.Should().NotBeNull();
    var start = source!.IndexOf("private LogBatchWriteResult WriteConsumerBatch", StringComparison.Ordinal);
    var end = source.IndexOf("private void MaintainSupplementalLogs", StringComparison.Ordinal);
    start.Should().BeGreaterThan(-1);
    end.Should().BeGreaterThan(start);
    var batchMethod = source[start..end];
    batchMethod.Should().MatchRegex(@"try\s*\{\s*MaintainSupplementalLogs\(\);\s*\}",
      "MaintainSupplementalLogs 必须在消费批次内异常隔离，否则单次异常将永久毒化 LogPipeline._consumerFailed");
  }

  [Fact]
  public void GuardianExceptionStormHandler_scales_window_for_long_check_intervals()
  {
    var clock = new ManualTimeProvider();
    var state = new GuardianLoopIterationState
    {
      LastKnownGuid = Guid.NewGuid(),
      LastBrightness = 65,
      ScriptJustSwitched = true,
      LastLoggedExternalPlanGuid = Guid.NewGuid(),
    };
    var config = GuardConfig.CreateDefault(_tempDir);
    config.CheckIntervalSec = 60; // 大于 30 秒，旧硬编码 120 秒窗口下第 5 次永远跨窗口清零
    var messages = new List<string>();
    var handler = new GuardianExceptionStormHandler(state, (_, _, msg) => messages.Add(msg), clock);

    for (var i = 0; i < 5; i++)
    {
      if (i > 0) clock.Advance(TimeSpan.FromSeconds(60));
      handler.TrackAndLogException(new IOException("disk busy"), config);
    }

    state.LastKnownGuid.Should().BeNull("大轮询间隔下连续 5 次同类异常仍必须触发状态重置自愈");
    state.LastBrightness.Should().BeNull();
    state.ScriptJustSwitched.Should().BeFalse();
    state.LastLoggedExternalPlanGuid.Should().BeNull();
    messages.Last().Should().Contain("将重新初始化状态以恢复");
  }

  [Fact]
  public void ForegroundEventListener_defines_valid_win32_msg_point_and_all_input_wake_mask()
  {
    var source = ReadRepoFile("src/SmartGuard.Engine/Infrastructure/ForegroundEventListener.cs");
    source.Should().NotContain("public IntPtr Point;", "Win32 MSG 末尾为 POINT(int X, int Y)，不能声明为 IntPtr");
    source.Should().Contain("PointX").And.Contain("PointY");
    source.Should().Contain("0x04FF", "MsgWaitForMultipleObjectsEx 应使用 QS_ALLINPUT (0x04FF) 避免遗漏消息");
  }

  [Fact]
  public void IdleDetector_guards_micro_backwards_tick_drift_without_underflow_to_49_days()
  {
    var source = ReadRepoFile("src/SmartGuard.Configuration/IdleDetector.cs");
    source.Should().Contain("unchecked", "32 位 Tick 差值必须显式 unchecked 防止开启溢出检查后在 24.8 天崩溃");
    source.Should().Contain("0xFFFF_0000", "当 dwTime 因休眠/时钟微漂移略大于 TickCount 时必须钳位为 0 而非下溢成 49.7 天");

    // 正常前进
    IdleDetector.ComputeIdleSeconds(nowTick: 25_000u, lastInputTick: 10_000u).Should().Be(15u);
    // 跨 49.7 天 uint32 回绕
    IdleDetector.ComputeIdleSeconds(nowTick: 5_000u, lastInputTick: uint.MaxValue - 9_999u).Should().Be(15u);
    // 休眠/虚拟化时钟微倒退（dwTime 超前 500ms）必须钳位为 0，绝不下溢成 4,294,967 秒
    IdleDetector.ComputeIdleSeconds(nowTick: 10_000u, lastInputTick: 10_500u).Should().Be(0u);
  }

  private static string ReadRepoFile(string relativePath)
  {
    var root = Path.GetFullPath(AppContext.BaseDirectory);
    for (var i = 0; i < 8; i++)
    {
      var candidate = Path.Combine(root, relativePath);
      if (File.Exists(candidate))
        return File.ReadAllText(candidate, System.Text.Encoding.UTF8);
      root = Path.GetFullPath(Path.Combine(root, ".."));
    }

    throw new FileNotFoundException(relativePath);
  }
}
