using System.Diagnostics;
using System.Text.Json;
using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine.Worker;

internal sealed partial class GuardianIterationRunner
{
  // Owned by the main round; shares the runner's TimeProvider so the window and the round use one clock.
  private readonly GuardLivenessTracker _liveness = new(timeProvider ?? TimeProvider.System);
  private bool _livenessObserved;
  private bool _roundApplicable;
  private bool _roundResumed;

  private bool LivenessObservedThisRound => _livenessObserved;

  private void BeginLivenessRound(GuardianIterationContext context)
  {
    _livenessObserved = false;
    _roundApplicable = false;
    _roundResumed = context.ResetIdleEpoch;
  }

  private void NoteRoundApplicable(bool applicable) => _roundApplicable = applicable;

  private static string? ReadFailureKind(PowerPlanProbeResult planProbe)
    => planProbe.Succeeded ? null : GuardLivenessTracker.FailureKindCode(planProbe.FailureKind);

  /// <summary>
  /// GUARD-INV-LIVENESS: exactly one observation per full round, on the round's whole outcome
  /// (read, switch or fault). A null <paramref name="failureKind"/> is a successful round.
  /// </summary>
  private void ObserveRound(GuardConfig? config, GuardianLoopIterationState state, bool applicable,
    string? failureKind, string? detail = null, Exception? fault = null)
  {
    if (_livenessObserved) return;
    _livenessObserved = true;
    var observed = _liveness.Observe(applicable, failureKind is null, failureKind, _roundResumed);
    var minutes = (long)observed.Duration.TotalMinutes;
    var stalledMs = JsonSerializer.SerializeToElement((long)observed.Duration.TotalMilliseconds);
    if (observed.Transition == GuardLivenessTransition.Entered)
    {
      var kind = observed.LastFailureKind ?? GuardHealthCodes.FailureKinds.Other;
      var properties = new Dictionary<string, JsonElement>
      {
        ["stalledMs"] = stalledMs,
        ["lastFailureKind"] = JsonSerializer.SerializeToElement(kind),
      };
      if (PowerSchemeService.InFlightSince is long since)
        properties["schemeCallInFlightMs"] = JsonSerializer.SerializeToElement((long)Stopwatch.GetElapsedTime(since).TotalMilliseconds);
      if (PowerSchemeService.InFlightOperation is { } inFlightOp)
        properties["schemeCallInFlightOp"] = JsonSerializer.SerializeToElement(inFlightOp);
      if (fault is not null)
        properties["exceptionType"] = JsonSerializer.SerializeToElement(fault.GetType().Name);
      var symptom = DescribeStallSymptom(kind, minutes, detail, fault);
      writeLog(config, LogLevel.Warn, $"守护异常中断：{symptom}，暂时无法自动切换",
        EventNameRegistry.GuardStalled, properties, null);
      // One notification per stall: the tray dedupes by event id; this path bypasses the plan-change preference.
      var stall = new NotificationEvent
      {
        kind = NotificationKinds.GuardStalled,
        title = "智能电源守护已停工",
        body = $"{symptom}，自动守护暂时无法工作。可右键托盘图标选择“重启守护服务（管理员）”。",
      };
      var now = MonotonicNow(timeProvider ?? TimeProvider.System);
      state.LastEmittedNotification = stall;
      state.LastEmittedNotificationAt = now;
      state.NotificationRetention = NotificationEventRetention.Advance(stall, state.NotificationRetention, now);
    }
    else if (observed.Transition == GuardLivenessTransition.Recovered)
    {
      writeLog(config, LogLevel.Info, $"守护已恢复正常，此前中断 {minutes} 分钟",
        EventNameRegistry.GuardStallRecovered,
        new Dictionary<string, JsonElement> { ["stalledMs"] = stalledMs }, null);
    }
  }

  /// <summary>Records a round that faulted before its observation; never replaces the original exception.</summary>
  private void ObserveRoundFault(GuardianLoopIterationState state, Exception fault)
  {
    try
    {
      ObserveRound(null, state, _roundApplicable, GuardHealthCodes.FailureKinds.RoundError, fault: fault);
    }
    catch
    {
      // The loop's exception convergence owns the original fault.
    }
  }

  private static string DescribeStallSymptom(string kind, long minutes, string? detail, Exception? fault) => kind switch
  {
    GuardHealthCodes.FailureKinds.ApplyFailed => $"已连续 {minutes} 分钟无法切换电源计划（{detail ?? "原因未知"}）",
    GuardHealthCodes.FailureKinds.RoundError => $"守护轮次已连续 {minutes} 分钟异常（{fault?.GetType().Name ?? "原因未知"}）",
    _ => $"已连续 {minutes} 分钟无法读取电源计划（{DescribeReadStallReason(kind)}）",
  };

  private static string DescribeReadStallReason(string? failureKind) => failureKind switch
  {
    GuardHealthCodes.FailureKinds.CallPending => "电源服务调用一直未返回",
    GuardHealthCodes.FailureKinds.ApiError => "电源服务调用失败",
    GuardHealthCodes.FailureKinds.TimedOut => "电源服务调用超时",
    _ => "原因未知",
  };
}
