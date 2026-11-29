using FluentAssertions;

namespace SmartGuard.Architecture.Tests;

/// <summary>
/// GUARD-INV-MANUAL-RESTART：托盘手动重启必须经 Cli <c>restart guardian</c> → <c>EngineLifecycle.RestartGuardian</c>；
/// "仅启动"（<c>start guardian</c> / <c>schtasks /Run</c>）对存活但停工的 Engine 是空操作，不得作为手动重启入口。
/// </summary>
public class GuardianManualRestartArchitectureTests
{
  [Fact]
  public void Tray_manual_restart_never_uses_start_guardian()
  {
    var context = SourceScanHelper.ReadSource("src/SmartGuard.Tray/TrayApplicationContext.cs");
    var handler = SourceScanHelper.ReadSource("src/SmartGuard.Tray/TrayGuardianRecoveryHandler.cs");

    context.Should().NotContain("start guardian");
    context.Should().Contain("TrayGuardianRecoveryHandler.ManualRestartArguments");
    handler.Should().Contain("restart guardian");
  }

  [Fact]
  public void Cli_restart_guardian_delegates_to_the_engine_lifecycle_owner()
  {
    var router = SourceScanHelper.ReadSource("src/SmartGuard.Cli/CliRouter.cs");

    router.Should().Contain("EngineLifecycle.RestartGuardian(root)");
    router.Should().NotContain("Process.Start").And.NotContain("schtasks");
  }

  [Fact]
  public void Contract_registers_the_manual_restart_entry_and_invariant()
  {
    var contract = SourceScanHelper.ReadSource("docs/ARCHITECTURE-CONTRACT.md");

    contract.Should().Contain("EngineLifecycle.RestartGuardian");
    contract.Should().Contain("GUARD-INV-MANUAL-RESTART");
  }
}
