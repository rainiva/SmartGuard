using SmartGuard.Contracts;

namespace SmartGuard.Tray.Tests;

/// <summary>
/// 手动重启入口：Engine 失联或停工时都必须提供可用的补救入口，且入口执行真正的重启而非仅启动。
/// </summary>
public class TrayGuardianManualRestartTests
{
  private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

  [Fact]
  public void Offers_restart_when_status_is_unavailable()
    => TrayGuardianRecoveryHandler.ShouldOfferRestart(null, guardianUnavailable: true, Now).Should().BeTrue();

  [Fact]
  public void Offers_restart_when_a_fresh_status_reports_a_stall()
    => TrayGuardianRecoveryHandler.ShouldOfferRestart(
        TrayGuardHealthDisplayTests.Status(TrayGuardHealthDisplayTests.Stalled()), guardianUnavailable: false, Now)
      .Should().BeTrue("a live but stalled Engine keeps publishing fresh status, so staleness never reveals it");

  [Fact]
  public void Hides_restart_while_the_guard_is_healthy()
    => TrayGuardianRecoveryHandler.ShouldOfferRestart(
        TrayGuardHealthDisplayTests.Status(new GuardHealthStatus(GuardHealthCodes.Healthy, null, null)),
        guardianUnavailable: false, Now)
      .Should().BeFalse();

  [Fact]
  public void Hides_restart_when_status_has_no_guard_health()
    => TrayGuardianRecoveryHandler.ShouldOfferRestart(
        TrayGuardHealthDisplayTests.Status(health: null), guardianUnavailable: false, Now)
      .Should().BeFalse();

  [Fact]
  public void A_stale_stall_does_not_by_itself_offer_restart()
  {
    var stale = TrayGuardHealthDisplayTests.Status(TrayGuardHealthDisplayTests.Stalled());
    stale.timestamp = Now.AddHours(-1).ToString("O");
    // Stale status is governed by the unavailable state machine, never by its old content.
    TrayGuardianRecoveryHandler.ShouldOfferRestart(stale, guardianUnavailable: false, Now).Should().BeFalse();
  }

  [Fact]
  public void Successful_manual_restart_reports_no_failure()
    => TrayGuardianRecoveryHandler.DescribeManualRestartFailure(exitCode: 0).Should().BeNull();

  [Fact]
  public void Failed_manual_restart_reports_its_exit_code_and_where_details_are()
    => TrayGuardianRecoveryHandler.DescribeManualRestartFailure(exitCode: 1)
      .Should().Contain("退出码 1").And.Contain("启动日志");

  [Fact]
  public void Unfinished_manual_restart_is_reported_as_unconfirmed()
    => TrayGuardianRecoveryHandler.DescribeManualRestartFailure(exitCode: null)
      .Should().Contain("未确认");

  [Fact]
  public void Manual_restart_runs_a_real_restart_instead_of_start()
  {
    var arguments = TrayGuardianRecoveryHandler.ManualRestartArguments(@"D:\Apps\SmartGuard");
    arguments.Should().Be("restart guardian --root \"D:\\Apps\\SmartGuard\"");
  }
}
