using FluentAssertions;
using SmartGuard.Contracts;
using SmartGuard.Engine.Worker;

namespace SmartGuard.Engine.Tests;

public class GuardianLogMessagesTests
{
  [Fact]
  public void Heartbeat_for_unknown_foreground_names_the_failure_reason_only_when_known()
  {
    GuardianLogMessages.FormatHeartbeat("活跃", "平衡", 1, 90, true, false, -1,
        GuardStatusCodes.Reasons.ForegroundIdentityUnknown, foregroundFailureReason: "前台窗口为空")
      .Should().Contain("（暂未识别当前程序：前台窗口为空，暂不调整）");
    GuardianLogMessages.FormatHeartbeat("活跃", "平衡", 1, 90, true, false, -1,
        GuardStatusCodes.Reasons.ForegroundIdentityUnknown)
      .Should().Contain("（暂未识别当前程序，暂不调整）");
    GuardianLogMessages.FormatHeartbeat("活跃", "平衡", 1, 90, true, false, -1,
        GuardStatusCodes.Reasons.WaitingForListedProgram, foregroundFailureReason: "前台窗口为空")
      .Should().NotContain("前台窗口为空");
  }

  [Fact]
  public void Heartbeat_without_final_target_facts_never_claims_normal_plan()
  {
    GuardianLogMessages.FormatHeartbeat("活跃", "平衡", 1, 90, true, true, -1)
      .Should().NotContain("计划正常").And.Contain("暂停");
    GuardianLogMessages.FormatStatusLabelChange("活跃", 1, "平衡", 90, true, -1)
      .Should().NotContain("计划正常");
  }

  [Fact]
  public void FormatHeartbeat_includes_brightness_when_supported()
  {
    GuardianLogMessages.FormatHeartbeat("活跃", "高性能", idleSeconds: 12, batteryPercent: 90, isOnAc: true, paused: false, brightness: 56)
      .Should().Be("当前活跃（空闲 12 秒），使用“高性能”计划，电量 90%（插电），亮度 56%");
  }

  [Fact]
  public void FormatHeartbeat_shows_satisfied_note_when_target_matches_actual()
  {
    var plan = Guid.NewGuid();
    GuardianLogMessages.FormatHeartbeat(
        "活跃", "高性能", idleSeconds: 12, batteryPercent: 90, isOnAc: true, paused: false, brightness: 56,
        guardReason: GuardStatusCodes.Reasons.PolicySelected, targetPlanGuid: plan, actualPlanGuid: plan)
      .Should().Be("当前活跃（空闲 12 秒），使用“高性能”计划（符合设置），电量 90%（插电），亮度 56%");
  }

  [Fact]
  public void FormatHeartbeat_shows_na_when_brightness_unsupported()
  {
    GuardianLogMessages.FormatHeartbeat("活跃", "平衡", idleSeconds: 900, batteryPercent: 50, isOnAc: false, paused: true, brightness: -1)
      .Should().Be("当前活跃（空闲 900 秒），使用“平衡”计划（守护已暂停），电量 50%（电池），亮度未知");
  }

  [Fact]
  public void FormatStatusLabelChange_includes_brightness()
  {
    GuardianLogMessages.FormatStatusLabelChange("空闲", idleSeconds: 420, "平衡", 80, isOnAc: true, brightness: 40)
      .Should().Be("状态变为“空闲”（空闲 420 秒），当前使用“平衡”计划，电量 80%（插电），亮度 40%");
  }

  [Fact]
  public void FormatBrightnessChange_shows_before_and_after()
  {
    GuardianLogMessages.FormatBrightnessChange(56, 40)
      .Should().Be("屏幕亮度 56% → 40%");
  }
}
