using SmartGuard.Configuration;
using SmartGuard.Contracts;

namespace SmartGuard.Tray;

internal sealed class TrayGuardianRecoveryState
{
  public int MissedStatusReads { get; set; }
  public long? LastRecoveryAttemptTick { get; set; }
  public bool GuardianUnavailable { get; set; }
  public bool RecoveryBlockedByPermission { get; set; }
  public bool ManualRestartAlertShown { get; set; }
}

internal static class TrayGuardianRecoveryHandler
{
  internal static readonly TimeSpan RecoveryCooldown = TimeSpan.FromMinutes(2);

  internal static bool IsStatusUnavailable(StatusPayload? status, DateTimeOffset nowUtc)
    => status is null || !GuardStatusFreshness.IsFresh(status.timestamp, nowUtc);

  internal static int RegisterUnavailableStatusRead(
    int missedStatusReads,
    ref long? lastRecoveryAttemptTick,
    string root,
    TimeProvider? timeProvider = null,
    Action<string>? tryStart = null)
  {
    var time = timeProvider ?? TimeProvider.System;
    var next = missedStatusReads + 1;
    var cooldownReady = lastRecoveryAttemptTick is not long previous
      || time.GetElapsedTime(previous) >= RecoveryCooldown;
    if (cooldownReady && GuardianRecovery.ShouldAttemptStart(next))
    {
      lastRecoveryAttemptTick = time.GetTimestamp();
      (tryStart ?? (r => _ = Task.Run(() => GuardianRecovery.TryStartGuardian(r))))(root);
      return 0;
    }

    return next;
  }

  /// <summary>
  /// 方案 B+ 守护失联观测状态机：
  /// 连续 3 次状态不可用且冷却到期时尝试自动恢复；若返回 AccessDenied，停止 2 分钟盲目空跑，
  /// 标记 GuardianUnavailable 并触发一次性手动重启提示；状态恢复健康后整体复位。
  /// </summary>
  internal static bool ObserveUnavailableStatusRead(
    TrayGuardianRecoveryState state,
    string root,
    TimeProvider? timeProvider = null,
    Func<string, GuardianRecoveryOutcome>? tryStart = null,
    Action<GuardianRecoveryOutcome>? onOutcome = null)
  {
    var time = timeProvider ?? TimeProvider.System;
    state.MissedStatusReads++;

    if (GuardianRecovery.ShouldAttemptStart(state.MissedStatusReads))
      state.GuardianUnavailable = true;

    if (state.RecoveryBlockedByPermission)
      return false;

    var cooldownReady = state.LastRecoveryAttemptTick is not long previous
      || time.GetElapsedTime(previous) >= RecoveryCooldown;
    if (!cooldownReady || !GuardianRecovery.ShouldAttemptStart(state.MissedStatusReads))
      return false;

    state.LastRecoveryAttemptTick = time.GetTimestamp();
    state.MissedStatusReads = 0;

    if (tryStart is not null)
    {
      var outcome = tryStart(root);
      onOutcome?.Invoke(outcome);
      return true;
    }

    _ = Task.Run(() =>
    {
      var outcome = GuardianRecovery.TryStartGuardianDetailed(root);
      onOutcome?.Invoke(outcome);
    });
    return true;
  }

  /// <summary>处理恢复尝试结果，返回 true 表示本轮失联首次需要弹出手动重启提醒。</summary>
  internal static bool ApplyRecoveryOutcome(TrayGuardianRecoveryState state, GuardianRecoveryOutcome outcome)
  {
    switch (outcome)
    {
      case GuardianRecoveryOutcome.Started:
        return false;

      case GuardianRecoveryOutcome.AccessDenied:
        state.RecoveryBlockedByPermission = true;
        state.GuardianUnavailable = true;
        if (state.ManualRestartAlertShown)
          return false;
        state.ManualRestartAlertShown = true;
        return true;

      case GuardianRecoveryOutcome.TimedOut:
      case GuardianRecoveryOutcome.Failed:
      case GuardianRecoveryOutcome.SkippedLiveEngine:
        state.GuardianUnavailable = true;
        if (state.ManualRestartAlertShown)
          return false;
        state.ManualRestartAlertShown = true;
        return true;

      default:
        return false;
    }
  }

  internal static void ResetHealthy(TrayGuardianRecoveryState state)
  {
    state.MissedStatusReads = 0;
    state.LastRecoveryAttemptTick = null;
    state.GuardianUnavailable = false;
    state.RecoveryBlockedByPermission = false;
    state.ManualRestartAlertShown = false;
  }

  internal static int ResetAfterHealthyStatus(ref long? lastRecoveryAttemptTick)
  {
    lastRecoveryAttemptTick = null;
    return 0;
  }

  internal static int ResetMissedStatusReads() => 0;
}
