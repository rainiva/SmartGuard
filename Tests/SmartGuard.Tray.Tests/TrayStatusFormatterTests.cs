using SmartGuard.Contracts;

namespace SmartGuard.Tray.Tests;

public class TrayStatusFormatterTests
{
  [Fact]
  public void Unknown_brightness_is_not_presented_as_a_negative_percentage()
  {
    TrayStatusFormatter.FormatTooltip(new StatusPayload { brightness = -1 })
      .Should().Contain("亮度未知").And.NotContain("-1%");
    TrayNotificationHelper.FormatPlanChangeBalloon("平衡", -1)
      .Should().Contain("亮度尚未确认").And.NotContain("-1%");
  }

  [Fact]
  public void FormatTooltip_includes_plan_battery_and_brightness()
  {
    var status = new StatusPayload
    {
      currentPlan = "高性能",
      batteryPercent = 90,
      isOnAC = true,
      brightness = 56,
      paused = false,
    };

    TrayStatusFormatter.FormatTooltip(status)
      .Should().Be("计划: 高性能 | 90% 插电 | 亮度56% | 日志状态未知");
  }

  [Fact]
  public void FormatTooltip_shows_waiting_when_status_null()
  {
    TrayStatusFormatter.FormatTooltip(null)
      .Should().Be("智能电源守护（等待核心服务）");
  }

  [Fact]
  public void FormatStatusLine_includes_pause_marker()
  {
    var status = new StatusPayload
    {
      currentPlan = "平衡",
      batteryPercent = 50,
      isOnAC = false,
      paused = true,
    };

    TrayStatusFormatter.FormatStatusLine(status)
      .Should().Be("计划：平衡 | 50% 电池 | 已暂停 | 日志状态未知");
  }

  [Fact]
  public void FormatTooltip_truncates_long_plan_name_within_notify_icon_127_char_limit_while_keeping_stall_alert()
  {
    var now = new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero);
    var status = new StatusPayload
    {
      timestamp = now.ToString("O"),
      currentPlan = new string('超', 90) + "自定义电源计划",
      batteryPercent = 100,
      isOnAC = true,
      brightness = 100,
      guardSource = GuardStatusCodes.Sources.None,
      guardReason = GuardStatusCodes.Reasons.ProbeFailed,
      guardHealth = new GuardHealthStatus(GuardHealthCodes.Stalled, now.AddMinutes(-12), GuardHealthCodes.FailureKinds.CallPending),
      logHealth = new LogHealthStatus(LogHealthCodes.Failed, now, 1, 0, 5, 0, 0, 0),
    };

    var tooltip = TrayStatusFormatter.FormatTooltip(status, now);
    tooltip.Length.Should().BeLessThanOrEqualTo(127,
      "WinForms NotifyIcon.Text throws ArgumentOutOfRangeException when length >= 128");
    tooltip.Should().Contain("守护已停工", "stall alert must survive tooltip truncation");
    tooltip.Should().Contain("日志可能缺失", "log failure alert must survive tooltip truncation");
  }

  [Fact]
  public void WinRtToastNotifier_normalizes_32_char_guid_tag_within_win10_17763_16_char_limit()
  {
    var fullGuid = Guid.NewGuid().ToString("N");
    fullGuid.Length.Should().Be(32);

    var normalized = SmartGuard.Tray.Toast.WinRtToastNotifier.NormalizeTag(fullGuid);
    normalized.Length.Should().BeLessThanOrEqualTo(16,
      "Windows 10 17763 enforces a 16-character maximum on ToastNotification.Tag");
    normalized.Should().NotBeNullOrWhiteSpace();
    SmartGuard.Tray.Toast.WinRtToastNotifier.NormalizeTag("short-tag").Should().Be("short-tag");
  }
}
