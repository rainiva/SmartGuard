namespace SmartGuard.Contracts;

/// <summary>
/// 状态新鲜度判定（STATUS-FRESH，Tray / Settings 展示链共享真源）。status.json 的 <c>timestamp</c> 为 UTC
/// （Engine 以 "O" 写入）。Engine 只在完整轮次里写入，无有意义变化时最多每 60 秒写一次，因此实际最长刷新间隔
/// R = I × ⌈60 ÷ I⌉（I 为轮询间隔），由写者经 <c>refreshIntervalSec</c> 声明。连续 3 个 R 未见刷新视为过期，
/// 来自未来超过同一上界（时钟回拨保护）或解析失败同样不可信——UI 不得据此显示确定的正在守护。
/// </summary>
public static class GuardStatusFreshness
{
  /// <summary>Engine 无有意义变化时的最长写入间隔（StatusPublisher 的 maxStaleness 默认值）。</summary>
  public const int NoChangeRefreshSec = 60;

  /// <summary>写者可能声明的最长刷新间隔：轮询间隔上限（GuardConfigValidator.MaxCheckIntervalSec）。</summary>
  public const int MaxRefreshIntervalSec = 3600;

  /// <summary>连续这么多个刷新间隔未见刷新视为过期。</summary>
  public const int MissedRefreshesBeforeStale = 3;

  /// <summary>未声明（旧版 Engine）时的上界：3 × 60 秒。</summary>
  public static readonly TimeSpan MaxAge = MaxAgeFor(null);

  /// <summary>写者侧：轮询间隔为 <paramref name="waitSeconds"/> 时，状态文件实际的最长刷新间隔。</summary>
  public static int RefreshIntervalSec(int waitSeconds, TimeSpan noChangeCadence)
  {
    var interval = Math.Max(1, waitSeconds);
    var cadence = Math.Max(1, (int)Math.Ceiling(noChangeCadence.TotalSeconds));
    return interval * (int)Math.Ceiling(cadence / (double)interval);
  }

  /// <summary>读者侧：声明缺失或 ≤0 按 60 秒；声明钳制到 [60, 3600]，上界 = 3 × R。</summary>
  public static TimeSpan MaxAgeFor(int? refreshIntervalSec)
  {
    var declared = refreshIntervalSec is > 0 ? refreshIntervalSec.Value : NoChangeRefreshSec;
    var refresh = Math.Clamp(declared, NoChangeRefreshSec, MaxRefreshIntervalSec);
    return TimeSpan.FromSeconds((long)refresh * MissedRefreshesBeforeStale);
  }

  public static bool IsFresh([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] StatusPayload? status, DateTimeOffset nowUtc)
    => status is not null && IsFresh(status.timestamp, nowUtc, status.refreshIntervalSec);

  public static bool IsFresh(string? timestamp, DateTimeOffset nowUtc, int? refreshIntervalSec = null)
  {
    if (string.IsNullOrWhiteSpace(timestamp) || !DateTimeOffset.TryParse(timestamp, out var written))
      return false;

    var maxAge = MaxAgeFor(refreshIntervalSec);
    var age = nowUtc - written;
    return age <= maxAge && age >= -maxAge;
  }
}
