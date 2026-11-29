using FluentAssertions;
using SmartGuard.Contracts;

namespace SmartGuard.Configuration.Tests;

/// <summary>
/// STATUS-FRESH：过期上界 = 3 × 写者声明的实际最长刷新间隔 R（R = I × ⌈60 ÷ I⌉，I 为轮询间隔）。
/// 字段缺失或非法按 R = 60 秒（3 分钟，旧版 Engine）；R 钳制到 [60, 3600]，未来时间保护不变。
/// </summary>
public class GuardStatusFreshnessTests
{
  private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan NoChangeCadence = TimeSpan.FromSeconds(60);

  [Theory]
  [InlineData(15, 60)]
  [InlineData(45, 90)]
  [InlineData(59, 118)]
  [InlineData(60, 60)]
  [InlineData(120, 120)]
  [InlineData(600, 600)]
  [InlineData(3600, 3600)]
  public void Writer_declares_the_longest_real_gap_between_publications(int waitSeconds, int expected)
    => GuardStatusFreshness.RefreshIntervalSec(waitSeconds, NoChangeCadence).Should().Be(expected);

  [Theory]
  [InlineData(null, 179, true)]
  [InlineData(null, 181, false)]
  [InlineData(60, 181, false)]
  [InlineData(120, 359, true)]
  [InlineData(120, 361, false)]
  [InlineData(600, 1799, true)]
  [InlineData(600, 1801, false)]
  public void Bound_is_three_declared_refresh_intervals(int? refreshIntervalSec, int ageSeconds, bool fresh)
    => GuardStatusFreshness.IsFresh(Status(Now.AddSeconds(-ageSeconds), refreshIntervalSec), Now).Should().Be(fresh);

  [Theory]
  [InlineData(0)]
  [InlineData(-5)]
  [InlineData(10)]
  public void Invalid_or_too_short_declarations_fall_back_to_the_three_minute_bound(int refreshIntervalSec)
  {
    GuardStatusFreshness.IsFresh(Status(Now.AddSeconds(-179), refreshIntervalSec), Now).Should().BeTrue();
    GuardStatusFreshness.IsFresh(Status(Now.AddSeconds(-181), refreshIntervalSec), Now).Should().BeFalse();
  }

  [Fact]
  public void Declarations_beyond_the_interval_limit_are_capped_at_three_hours()
  {
    GuardStatusFreshness.IsFresh(Status(Now.AddHours(-3).AddSeconds(1), 999_999), Now).Should().BeTrue();
    GuardStatusFreshness.IsFresh(Status(Now.AddHours(-3).AddSeconds(-1), 999_999), Now).Should().BeFalse();
  }

  [Fact]
  public void Future_timestamps_beyond_the_bound_stay_untrusted()
    => GuardStatusFreshness.IsFresh(Status(Now.AddSeconds(1801), 600), Now).Should().BeFalse();

  [Fact]
  public void Missing_status_is_never_fresh()
    => GuardStatusFreshness.IsFresh((StatusPayload?)null, Now).Should().BeFalse();

  [Fact]
  public void Log_health_from_the_same_status_uses_the_same_bound()
  {
    var health = new LogHealthStatus(LogHealthCodes.Healthy, Now.AddSeconds(-1000), 1, 0, 0, 0, 0, 0);

    LogHealthCodes.TrustedCode(health, Now, refreshIntervalSec: 600).Should().Be(LogHealthCodes.Healthy);
    LogHealthCodes.TrustedCode(health, Now).Should().Be(LogHealthCodes.Unknown, "without a declaration the legacy bound applies");
  }

  [Fact]
  public void A_stall_in_a_long_interval_status_stays_a_stall()
  {
    var status = Status(Now.AddMinutes(-10), 600);
    status.guardHealth = new GuardHealthStatus(GuardHealthCodes.Stalled, Now.AddMinutes(-30), GuardHealthCodes.FailureKinds.CallPending);

    GuardHealthCodes.IsStalled(status, Now).Should().BeTrue();
  }

  private static StatusPayload Status(DateTimeOffset writtenAt, int? refreshIntervalSec)
    => new() { timestamp = writtenAt.ToString("O"), refreshIntervalSec = refreshIntervalSec };
}
