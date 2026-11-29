using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Engine.Domain;
using SmartGuard.Engine.Infrastructure;
using System.Text.Json;

namespace SmartGuard.Engine.Worker;

internal sealed partial class GuardianLoopIterationState
{
  public IReadOnlyDictionary<Guid, string>? PlanCatalog;
  public Guid? LastKnownGuid;
  public string LastStatusLabel = string.Empty;
  public bool ScriptJustSwitched;
  // Observation acknowledgement is separate from the execution baseline:
  // pause/failure may retain that baseline while the same external plan persists.
  public Guid? LastLoggedExternalPlanGuid;

  /// <summary>
  /// 上一轮守护动作资格（自动决策是否 admitted）。有界运行状态，不是通用缓存：
  /// 从不干预恢复为 admitted 的那一轮先吸收当前计划为基线，避免把守护空窗期的
  /// 计划变化误报为刚发生的外部变更；null 表示尚无决策历史。
  /// </summary>
  public bool? LastForegroundAdmitted;

  public int? LastBrightness;
  public NotificationEventRetentionState NotificationRetention;
  public NotificationEvent? LastEmittedNotification;
  public DateTime LastEmittedNotificationAt = DateTime.MinValue;
}

internal sealed partial class GuardianIterationRunner(
  IdleTracker idleTracker,
  BrightnessService brightness,
  StatusPublisher publisher,
  Func<GuardConfigReadResult> loadConfig,
  Func<GuardConfig?, LogLevel, string, string, IReadOnlyDictionary<string, JsonElement>?, DateTimeOffset?, GuardianLogWriteResult> writeLog,
  Action<bool> observePowerSource,
  // Read on every switch: the capability is a startup fact owned by GuardianLoop, never a copy.
  Func<bool> powerCfgBrightnessSupported,
  HeartbeatSchedule heartbeatSchedule,
  Func<uint>? readIdleSeconds = null,
  Func<bool, (int Percent, bool IsOnAc)>? readBatteryInfo = null,
  Func<PowerPlanProbeResult>? readCurrentPlan = null,
  Func<Guid, CancellationToken, Task<PowerPlanApplyResult>>? applyPlan = null,
  Action<Guid, int>? syncPlanBrightness = null,
  TimeProvider? timeProvider = null,
  Func<ForegroundObservation>? readForeground = null,
  Func<bool?>? readForegroundEventsHealth = null,
  Func<int>? readBrightness = null,
  Func<bool>? canMutatePolicy = null,
  GuardObservationTracker? observationTracker = null,
  WmiProbeProcess? nativeProbe = null,
  Action<WmiProbeObservation>? observeNativeProbe = null)
{
  private readonly GuardObservationTracker _observations = observationTracker ?? new();
  private readonly DateTime _monotonicEpochUtc = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
  private readonly long _monotonicEpochTimestamp = (timeProvider ?? TimeProvider.System).GetTimestamp();
  private long? _lastStatusPublishFailureAt;

  private DateTime MonotonicNow(TimeProvider time)
    => _monotonicEpochUtc + time.GetElapsedTime(_monotonicEpochTimestamp);

  private void TryPublishStatus(GuardConfig? config, StatusPayload payload, TimeProvider time)
  {
    try
    {
      publisher.Publish(payload);
      _lastStatusPublishFailureAt = null;
    }
    catch (Exception ex)
    {
      // 状态文件是观测投影，写盘抖动必须局部收敛，不得穿透主循环重置观察期或触发异常风暴清空基线。
      var now = time.GetTimestamp();
      if (_lastStatusPublishFailureAt is null
          || time.GetElapsedTime(_lastStatusPublishFailureAt.Value, now) >= TimeSpan.FromMinutes(5))
      {
        _lastStatusPublishFailureAt = now;
        try
        {
          writeLog(config, LogLevel.Warn, $"状态文件更新失败（{ex.GetType().Name}）",
            EventNameRegistry.IterationError, null, null);
        }
        catch
        {
          // 告警日志写入失败不得反向中断守护轮次。
        }
      }
    }
  }

  public async Task RunAsync(
    GuardianLoopIterationState state,
    GuardianIterationContext context,
    CancellationToken cancellationToken)
  {
    BeginLivenessRound(context);
    try
    {
      await RunRoundAsync(state, context, cancellationToken);
    }
    catch (Exception ex) when (!LivenessObservedThisRound
      && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
    {
      // GUARD-INV-LIVENESS: a round that faults before its observation is a failed round, never a healthy one.
      ObserveRoundFault(state, ex);
      throw;
    }
  }

  private async Task RunRoundAsync(
    GuardianLoopIterationState state,
    GuardianIterationContext context,
    CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    OperationIdContext.GenerateNew();
    TraceIdContext.GenerateNew();
    var time = timeProvider ?? TimeProvider.System;
    bool PolicyMutationAllowed() => context.AllowPolicyMutation && (canMutatePolicy?.Invoke() ?? true);
    var configRead = loadConfig();
    GuardConfig? configOpt = configRead.Config;
    var configAvailable = configRead.IsValid && configOpt is not null;
    var applicable = configAvailable && !configOpt!.Paused && PolicyMutationAllowed();
    NoteRoundApplicable(applicable);
    var planCatalog = state.PlanCatalog ?? await LoadPlanCatalogAsync(state, time, cancellationToken);
    if (context.ResetIdleEpoch)
    {
      idleTracker.ResetAfterResume();
      state.ResetForegroundObservation();
    }
    var idle = SampleIdleSeconds();
    var (batteryPercent, isOnAc) = ReadBattery(context.ForcePowerRefresh, cancellationToken);
    observePowerSource(isOnAc);
    var planProbe = await ReadCurrentPlanAsync(cancellationToken);
    var activePlanInfo = planProbe.Plan;
    var current = activePlanInfo?.Guid;
    // GUARD-INV-LIVENESS: one observation per full round, on the round's whole outcome, before its branch publishes.

    if (!configAvailable)
    {
      ObserveRound(configOpt, state, applicable: false, ReadFailureKind(planProbe));
      state.ResetForegroundObservation();
      // 配置不可用（缺失/破损/访问异常）：禁止新动作，也不从默认值重建人工期限；
      // 继续观察当前计划并发布观测负载，观察到的计划吸收为基线（非守护期间不产生积压纠偏）。
      AbsorbPlanAsBaseline(state, current);
      state.LastForegroundAdmitted = false;
      state.NotificationRetention = NotificationEventRetention.Advance(null, state.NotificationRetention, MonotonicNow(time));
      var observedAt = time.GetUtcNow();
      ObserveUnavailable(configRead, current, GuardStatusCodes.Reasons.ConfigUnavailable, observedAt);
      var brightnessDuringDegrade = ReadBrightness(cancellationToken);
      TryPublishStatus(null, CreateDegradedObservationPayload(
        state, time.GetUtcNow(), current, planCatalog, idle, isOnAc, batteryPercent, brightnessDuringDegrade), time);
      return;
    }

    if (!planProbe.Succeeded)
    {
      ObserveRound(configOpt, state, applicable, ReadFailureKind(planProbe));
      state.ResetForegroundObservation();
      LogPlanProbeFailure(configOpt!, planProbe);
      state.NotificationRetention = NotificationEventRetention.Advance(null, state.NotificationRetention, MonotonicNow(time));
      ObserveUnavailable(configRead, current, GuardStatusCodes.Reasons.ProbeFailed, time.GetUtcNow());
      // 探测失败同样必须发布状态：否则 UI 停留在上一轮原因，无法解释守护暂停纠偏。
      TryPublishStatus(configOpt, CreateProbeFailedObservationPayload(
        state, configOpt!, time.GetUtcNow(), current, planCatalog, idle, isOnAc, batteryPercent, bright: ReadBrightness(cancellationToken)), time);
      return;
    }

    _lastPlanProbeFailure = null;
    _suppressedPlanProbeWarnings = 0;
    // 配置可用性已确认（configAvailable 为真），自此按有效配置执行全部决策与动作。
    var config = configOpt!;

    if (context.AbsorbCurrentPlanAsBaseline)
    {
      state.LastKnownGuid = current;
      state.ScriptJustSwitched = false;
    }

    var nowLocal = time.GetLocalNow().LocalDateTime;
    var foreground = ReadForegroundForDecision(config);
    state.UpdateForegroundObservation(configRead, PolicyEngine.EvaluateAdmission(foreground, config), foreground, time);
    var decision = PolicyEngine.Evaluate(idle, isOnAc, batteryPercent, foreground, config, nowLocal, state.IsForegroundObserving);
    var expected = decision.TargetPlanGuid;

    var bright = ReadBrightness(cancellationToken);
    var actionRecheckDenied = false;
    if (PolicyMutationAllowed() && decision.Source is not GuardDecisionSource.None
        && expected is not null && PolicyEngine.ShouldApplyPowerPlanSwitch(current, expected))
    {
      // WMI 查询期间用户可能切走或撤销配置。所有切前副作用和纠偏通知只能消费
      // 最新配置、空闲/供电与当前前台的同一决策；这里不承诺与系统切换绝对原子化。
      // 强制供电查询也可能回退 WMI，因此必须在最终授权读取之前完成所有慢探测。
      (batteryPercent, isOnAc) = ReadBattery(true, cancellationToken);
      observePowerSource(isOnAc);
      idle = SampleIdleSeconds();
      var latest = loadConfig();
      if (!latest.IsValid || latest.Config is null)
      {
        ObserveRound(null, state, applicable: false, failureKind: null);
        state.ResetForegroundObservation();
        AbsorbPlanAsBaseline(state, current);
        state.LastForegroundAdmitted = false;
        state.NotificationRetention = NotificationEventRetention.Advance(null, state.NotificationRetention, MonotonicNow(time));
        ObserveUnavailable(latest, current, GuardStatusCodes.Reasons.ConfigUnavailable, time.GetUtcNow());
        TryPublishStatus(null, CreateDegradedObservationPayload(
          state, time.GetUtcNow(), current, planCatalog, idle, isOnAc, batteryPercent, bright), time);
        return;
      }
      config = latest.Config;
      configRead = latest;
      foreground = ReadForegroundForDecision(config);
      state.UpdateForegroundObservation(configRead, PolicyEngine.EvaluateAdmission(foreground, config), foreground, time);
      decision = PolicyEngine.Evaluate(idle, isOnAc, batteryPercent, foreground, config,
        time.GetLocalNow().LocalDateTime, state.IsForegroundObserving);
      expected = decision.TargetPlanGuid;
      actionRecheckDenied = decision.Source is GuardDecisionSource.None;
    }

    // 限制族不干预：守护资格挂起，观察到的计划持续吸收为基线，禁止发“将纠偏”通知。
    var guardingHeld = decision.Source is GuardDecisionSource.None
      && decision.Reason is GuardDecisionReason.ForegroundListEmpty
        or GuardDecisionReason.ForegroundIdentityUnknown
        or GuardDecisionReason.WaitingForListedProgram
        or GuardDecisionReason.ForegroundObservation
        or GuardDecisionReason.ForegroundProgramPathsInvalid;

    if (guardingHeld)
    {
      AbsorbPlanAsBaseline(state, current);
      state.LastForegroundAdmitted = false;
    }
    else if (decision.Source is GuardDecisionSource.None)
    {
      // Paused：保持既有暂停行为（不吸收基线，外部变更判定照旧），仅推进准入跟踪。
      state.LastForegroundAdmitted = false;
    }
    else
    {
      var previouslyAdmitted = state.LastForegroundAdmitted;
      state.LastForegroundAdmitted = true;
      if (previouslyAdmitted == false)
      {
        // 从不干预进入守护：先吸收当前计划为基线，不补发守护空窗期的外部变更通知。
        AbsorbPlanAsBaseline(state, current);
      }
    }

    var externalChangeDetected = PolicyMutationAllowed() &&
      !context.AbsorbCurrentPlanAsBaseline &&
      !actionRecheckDenied &&
      !guardingHeld &&
      PolicyEngine.IsExternalPlanChange(
        state.LastKnownGuid, current, state.ScriptJustSwitched, expected);
    string? externalPlanNameForNotify = null;

    if (externalChangeDetected)
    {
      externalPlanNameForNotify = ResolvePlanName(current, config, planCatalog, activePlanInfo);
      if (state.LastLoggedExternalPlanGuid != current)
      {
        var result = writeLog(config, LogLevel.Warn, $"外部已将电源计划改为“{externalPlanNameForNotify}”", EventNameRegistry.ExternalPlanChange,
          new Dictionary<string, JsonElement> { ["actualPlanGuid"] = JsonSerializer.SerializeToElement(current) }, null);
        if (result.IsAccepted() || result == GuardianLogWriteResult.SuppressedByLevel)
          state.LastLoggedExternalPlanGuid = current;
      }
    }
    else state.LastLoggedExternalPlanGuid = null;
    state.ScriptJustSwitched = false;

    var label = PolicyEngine.GetStatusLabel(idle, config);
    LogBrightnessChangeIfNeeded(config, bright, state);

    var planSwitched = false;
    var planApplyFailed = false;
    string? applyFailureDetail = null;
    string? switchedPlanName = null;
    var switchBrightnessAfter = bright;
    var switchBrightnessBefore = bright;

    if (PolicyMutationAllowed() &&
        decision.Source is not GuardDecisionSource.None &&
        expected is not null &&
        PolicyEngine.ShouldApplyPowerPlanSwitch(current, expected))
    {
      var result = await SwitchWithBrightnessLockAsync(expected.Value, bright, config, PolicyMutationAllowed, cancellationToken);
      switchBrightnessBefore = result.Before;
      switchBrightnessAfter = result.After;
      // Once an action was attempted, every publication consumes the same final
      // observation. A missing readback must not reuse the pre-switch brightness.
      if (result.Apply is not null) bright = result.After;
      if (result.Apply is not PowerPlanApplyResult applied)
      {
        // 慢亮度同步期间暂停：尚未启动 setactive，保留观测状态等待恢复。
      }
      else if (!applied.Succeeded)
      {
        planApplyFailed = true;
        applyFailureDetail = PowerCfgExecutor.DescribeFailure(applied.FailureKind, applied.Win32Error);
        // 最终验证失败仍携带最新观测；不得继续发布切换前读数或瞬时成功读数。
        current = applied.ObservedGuid;
        activePlanInfo = current is Guid finalObserved ? new PowerSchemeInfo(finalObserved, null) : null;
        writeLog(
          config,
          LogLevel.Warn,
          $"切换电源计划失败：{applyFailureDetail}",
          EventNameRegistry.PowerPlanApplyFailed, ActionProperties(expected, current, "failed"), null);
      }
      else
      {
        state.ScriptJustSwitched = true;
        planSwitched = true;
        if (applied.ObservedGuid is Guid observedGuid)
        {
          current = observedGuid;
          activePlanInfo = new PowerSchemeInfo(observedGuid, null);
        }

        var pwr = isOnAc ? "插电" : "电池";
        switchedPlanName = ResolvePlanName(expected, config, planCatalog, activePlanInfo);
        if (result.Before >= 0 && result.After >= 0)
        {
          var brightnessPart = result.After == result.Before
            ? $"亮度保持 {result.After}%"
            : $"亮度 {result.Before}% → {result.After}%";
          writeLog(config, LogLevel.Info, $"已切换至“{switchedPlanName}”计划，{brightnessPart}（当前{label}，电量 {batteryPercent}%，{pwr}）", EventNameRegistry.PowerPlanSwitched, ActionProperties(expected, current, "verified"), null);
          if (result.After != result.Before)
            writeLog(config, LogLevel.Warn, $"重试 {config.BrightnessRetryCount} 次后仍未能恢复原屏幕亮度", EventNameRegistry.IterationError, null, null);
        }
        else
        {
          writeLog(config, LogLevel.Info, $"已切换至“{switchedPlanName}”计划，亮度未知（当前{label}，电量 {batteryPercent}%，{pwr}）", EventNameRegistry.PowerPlanSwitched, ActionProperties(expected, current, "verified"), null);
        }
        state.LastStatusLabel = label;
      }
    }
    else if (state.LastStatusLabel != label)
    {
      var planName = ResolvePlanName(current, config, planCatalog, activePlanInfo);
      writeLog(config, LogLevel.Info,
        GuardianLogMessages.FormatStatusLabelChange(label, idle, planName, batteryPercent, isOnAc, bright),
        EventNameRegistry.IdleDetected, null, null);
      state.LastStatusLabel = label;
    }

    if (current is Guid observed && (!externalChangeDetected || planSwitched))
      state.LastKnownGuid = observed;

    var (_, heartbeatReason) = ResolveGuardStatusCodes(decision, PolicyMutationAllowed());
    if (!planApplyFailed && config.HeartbeatIntervalMin > 0 &&
        heartbeatSchedule.IsDue(
          TimeSpan.FromMinutes(config.HeartbeatIntervalMin),
          TimeSpan.FromSeconds(Math.Max(0, config.LogHeartMinIntervalSec))))
    {
      var planName = ResolvePlanName(current, config, planCatalog, activePlanInfo);
      var writeResult = writeLog(config, LogLevel.Heart,
        GuardianLogMessages.FormatHeartbeat(label, planName, idle, batteryPercent, isOnAc, config.Paused, bright,
          heartbeatReason, expected, current, foreground.FailureReason),
        EventNameRegistry.HeartbeatTick, null, null);
      if (writeResult.IsAccepted())
        heartbeatSchedule.MarkAccepted();
    }

    var now = MonotonicNow(time);
    var notifyEvent = NotificationEventComposer.Compose(
      externalChangeDetected,
      planSwitched,
      config.NotifyOnPlanChange,
      config.NotifyOnExternalChange,
      createPlanSwitch: () => CreatePlanSwitchNotification(
        switchedPlanName ?? string.Empty, switchBrightnessAfter, switchBrightnessBefore),
      createExternal: () => CreateExternalNotification(externalPlanNameForNotify ?? string.Empty));

    notifyEvent = NotificationEventComposer.ApplyCooldown(
      notifyEvent,
      state.LastEmittedNotification,
      state.LastEmittedNotificationAt,
      now);

    if (notifyEvent is not null)
    {
      state.LastEmittedNotification = notifyEvent;
      state.LastEmittedNotificationAt = now;
    }

    state.NotificationRetention = NotificationEventRetention.Advance(
      notifyEvent,
      state.NotificationRetention,
      now);

    // After the round's own notification: a stall entered this round takes the retention slot.
    ObserveRound(config, state, applicable,
      planApplyFailed ? GuardHealthCodes.FailureKinds.ApplyFailed : null, detail: applyFailureDetail);

    var (guardSource, guardReason) = ResolveGuardStatusCodes(decision, PolicyMutationAllowed());
    var publishUtc = time.GetUtcNow();
    ObserveFinal(configRead, foreground, decision, state, guardSource, guardReason, current,
      planSwitched ? "verified" : planApplyFailed ? "failed" :
      PolicyMutationAllowed() && expected is not null && current == expected ? "already-satisfied" : "not-attempted", publishUtc);

    TryPublishStatus(config, new StatusPayload
    {
      timestamp = publishUtc.ToString("O"),
      currentPlan = ResolvePlanName(current, config, planCatalog, activePlanInfo),
      currentPlanGUID = current?.ToString(),
      expectedPlan = expected is null ? null : ResolvePlanName(expected, config, planCatalog, activePlanInfo),
      idleSeconds = idle,
      isOnAC = isOnAc,
      batteryPercent = batteryPercent,
      brightness = bright,
      paused = config.Paused,
      enginePid = Environment.ProcessId,
      lastExternalChange = null,
      operationId = OperationIdContext.Current,
      notificationEvent = state.NotificationRetention.Event,
      guardSource = guardSource,
      guardReason = guardReason,
      foregroundEventsAvailable = ResolveForegroundEventsAvailability(config),
      guardHealth = _liveness.Current,
    }, time);
  }

  private int SampleIdleSeconds()
  {
    try
    {
      return (int)Math.Min(int.MaxValue, idleTracker.Sample(readIdleSeconds ?? IdleDetector.GetIdleSeconds));
    }
    catch (System.ComponentModel.Win32Exception)
    {
      return (int)Math.Min(int.MaxValue, idleTracker.SampleUnavailable());
    }
  }

  private ForegroundObservation ReadForegroundForDecision(GuardConfig config)
  {
    if (readForeground is null)
      return ForegroundObservation.Unknown;

    // 复用领域准入规则：空/非法名单无法受益于进程查询，周期补偿也应跳过。
    var admission = PolicyEngine.EvaluateAdmission(ForegroundObservation.Unknown, config);
    return admission.Reason is GuardDecisionReason.ForegroundListEmpty
      or GuardDecisionReason.ForegroundProgramPathsInvalid
      ? ForegroundObservation.Unknown
      : readForeground();
  }

  /// <summary>
  /// 决策 → 稳定代码：来源/原因经 <see cref="GuardDecisionCodes"/> 登记映射；
  /// 电源生命周期门禁阻止变更时（自动决策无法执行），原因改发 blocked-by-lifecycle，
  /// 不得把被门禁阻止的轮次显示为普通策略守护。
  /// </summary>
  private static (string Source, string Reason) ResolveGuardStatusCodes(
    GuardDecision decision,
    bool allowPolicyMutation)
  {
    var source = GuardDecisionCodes.ToSourceCode(decision.Source);
    var reason = GuardDecisionCodes.ToReasonCode(decision.Reason);
    if (decision.Source is GuardDecisionSource.Automatic && !allowPolicyMutation)
      reason = GuardStatusCodes.Reasons.BlockedByLifecycle;
    return (source, reason);
  }

  /// <summary>前台事件监听健康：限制关闭 = null（不适用）；开启时读取监听健康（false = 降级周期补偿）。</summary>
  private bool? ResolveForegroundEventsAvailability(GuardConfig config)
    => config.ForegroundRestrictionEnabled ? readForegroundEventsHealth?.Invoke() : null;

  private static void AbsorbPlanAsBaseline(GuardianLoopIterationState state, Guid? current)
  {
    state.LastKnownGuid = current;
    state.ScriptJustSwitched = false;
  }

  /// <summary>
  /// 配置不可用时的降级观测负载：不携带决策目标（expectedPlan 为空），
  /// 不推断暂停态；仅发布尽力而为的当前计划探测结果与健康采集值。
  /// 守护原因发布 config-unavailable，事件监听健康未知（null，不猜测）。
  /// </summary>
  private StatusPayload CreateDegradedObservationPayload(
    GuardianLoopIterationState state,
    DateTimeOffset nowUtc,
    Guid? current,
    IReadOnlyDictionary<Guid, string>? planCatalog,
    int idle,
    bool isOnAc,
    int batteryPercent,
    int brightness)
    => new()
    {
      timestamp = nowUtc.ToString("O"),
      currentPlan = DescribePlanWithoutConfig(current, planCatalog),
      currentPlanGUID = current?.ToString(),
      expectedPlan = null,
      idleSeconds = idle,
      isOnAC = isOnAc,
      batteryPercent = batteryPercent,
      brightness = brightness,
      paused = false,
      enginePid = Environment.ProcessId,
      lastExternalChange = null,
      operationId = OperationIdContext.Current,
      notificationEvent = state.NotificationRetention.Event,
      guardSource = GuardStatusCodes.Sources.None,
      guardReason = GuardStatusCodes.Reasons.ConfigUnavailable,
      foregroundEventsAvailable = null,
      guardHealth = _liveness.Current,
    };

  /// <summary>
  /// 电源计划探测失败时的观测负载：配置可用（沿用其暂停语义与监听健康），
  /// 不携带决策目标，守护原因发布 probe-failed，UI 可区分"探测异常"与普通未命中。
  /// </summary>
  private StatusPayload CreateProbeFailedObservationPayload(
    GuardianLoopIterationState state,
    GuardConfig config,
    DateTimeOffset nowUtc,
    Guid? current,
    IReadOnlyDictionary<Guid, string>? planCatalog,
    int idle,
    bool isOnAc,
    int batteryPercent,
    int bright)
    => new()
    {
      timestamp = nowUtc.ToString("O"),
      currentPlan = DescribePlanWithoutConfig(current, planCatalog),
      currentPlanGUID = current?.ToString(),
      expectedPlan = null,
      idleSeconds = idle,
      isOnAC = isOnAc,
      batteryPercent = batteryPercent,
      brightness = bright,
      paused = config.Paused,
      enginePid = Environment.ProcessId,
      lastExternalChange = null,
      operationId = OperationIdContext.Current,
      notificationEvent = state.NotificationRetention.Event,
      guardSource = GuardStatusCodes.Sources.None,
      guardReason = GuardStatusCodes.Reasons.ProbeFailed,
      foregroundEventsAvailable = ResolveForegroundEventsAvailability(config),
      guardHealth = _liveness.Current,
    };

  private static string DescribePlanWithoutConfig(Guid? planGuid, IReadOnlyDictionary<Guid, string>? planCatalog)
  {
    if (planGuid is null) return string.Empty;
    if (planCatalog is not null
        && planCatalog.TryGetValue(planGuid.Value, out var name)
        && !string.IsNullOrWhiteSpace(name))
      return name;
    return planGuid.Value.ToString();
  }

  private static string ResolvePlanName(
    Guid? planGuid,
    GuardConfig config,
    IReadOnlyDictionary<Guid, string> planCatalog,
    PowerSchemeInfo? activePlanInfo)
  {
    var preferredName = planGuid == activePlanInfo?.Guid ? activePlanInfo?.Name : null;
    return PolicyEngine.GetPlanDisplayName(planGuid, config, planCatalog, preferredName);
  }

  private async Task<(PowerPlanApplyResult? Apply, int Before, int After)> SwitchWithBrightnessLockAsync(
    Guid target,
    int brightnessBefore,
    GuardConfig config,
    Func<bool> canMutate,
    CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (!canMutate()) return (null, brightnessBefore, brightnessBefore);
    if (powerCfgBrightnessSupported() && brightnessBefore >= 0)
    {
      if (syncPlanBrightness is not null) syncPlanBrightness(target, brightnessBefore);
      else await PowerCfgExecutor.SyncPlanBrightnessAsync(target, brightnessBefore, cancellationToken,
        (operation, status) => ReportSchemeStatus(operation, status), canMutate);
    }

    cancellationToken.ThrowIfCancellationRequested();
    if (!canMutate()) return (null, brightnessBefore, brightnessBefore);

    Func<Guid, CancellationToken, Task<PowerPlanApplyResult>> applyOperation =
      applyPlan ?? ((targetGuid, token) => PowerCfgExecutor.ApplyAndVerifyAsync(
        targetGuid,
        (guid, setToken) => SetActiveObservedAsync(guid, canMutate, setToken),
        GetActiveObservedAsync,
        Task.Delay,
        token));
    var apply = await applyOperation(target, cancellationToken);
    // Refused at the executor because the lifecycle revoked mutation after the check above:
    // same outcome as that check, not a switch failure.
    if (apply.FailureKind == PowerPlanFailureKind.NotAdmitted) return (null, brightnessBefore, brightnessBefore);
    if (!apply.Succeeded)
      return (apply, brightnessBefore, -1);

    // Older files can contain arbitrary delays. This optional hardware settling
    // wait must not turn -1 into infinity or hold a policy round for days.
    var settleMs = Math.Clamp(config.BrightnessRestoreMs, 0, 2000);
    if (settleMs != config.BrightnessRestoreMs)
      SafeObserveNativeProbe(new("brightness-restore", "invalid-parameter", 0, 2000, true, null, 0, false));
    await Task.Delay(settleMs, cancellationToken);

    var after = -1;
    if (brightnessBefore >= 0 && canMutate())
      after = await brightness.RestoreWithRetryAsync(
        brightnessBefore,
        config.BrightnessRetryCount,
        config.BrightnessRetryDelayMs,
        cancellationToken, canMutate);

    // 亮度等待/恢复也是外部计划竞争窗口。发布成功前只追加一次有界探测，
    // 不追加 setactive 或盲目重试；该观测仍不承诺与外部变更原子化。
    cancellationToken.ThrowIfCancellationRequested();
    var finalProbe = await ReadCurrentPlanAsync(cancellationToken);
    var verified = finalProbe.Succeeded && finalProbe.ObservedGuid == target;
    return (new PowerPlanApplyResult(
      verified, target, finalProbe.ObservedGuid,
      verified ? PowerPlanFailureKind.None : finalProbe.Succeeded ? PowerPlanFailureKind.VerificationMismatch : finalProbe.FailureKind,
      verified ? string.Empty : finalProbe.Succeeded ? "Active scheme changed before final publication." : finalProbe.Diagnostic,
      verified ? null : finalProbe.Win32Error),
      brightnessBefore, after);
  }

  private static NotificationEvent CreatePlanSwitchNotification(string planName, int brightness, int brightnessBefore)
  {
    var body = brightness < 0
      ? $"已切换至 [{planName}]；切换后的亮度尚未确认"
      : brightnessBefore >= 0 && brightnessBefore != brightness
      ? $"已切换至 [{planName}] 亮度 {brightnessBefore}% -> {brightness}%"
      : $"已切换至 [{planName}] (亮度 {brightness}%)";
    return new NotificationEvent
    {
      kind = NotificationKinds.PlanSwitch,
      title = "电源计划已切换",
      body = body
    };
  }

  private static NotificationEvent CreateExternalNotification(string planName)
    => new()
    {
      kind = NotificationKinds.ExternalChange,
      title = "检测到外部计划变更",
      body = $"观测到计划由外部改为 [{planName}]；执行结果请查看守护状态"
    };
}
