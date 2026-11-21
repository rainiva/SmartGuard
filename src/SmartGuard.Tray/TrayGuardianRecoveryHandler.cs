using SmartGuard.Configuration;
using SmartGuard.Contracts;

namespace SmartGuard.Tray;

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

  internal static int ResetAfterHealthyStatus(ref long? lastRecoveryAttemptTick)
  {
    lastRecoveryAttemptTick = null;
    return 0;
  }

  internal static int ResetMissedStatusReads() => 0;
}
