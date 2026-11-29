using System.Text;
using FluentAssertions;

namespace SmartGuard.Architecture.Tests;

public class GuardLivenessArchitectureTests
{
  [Fact]
  public void Only_the_iteration_runner_assigns_guard_health()
  {
    foreach (var file in SourceScanHelper.EnumerateCsFilesUnder("src"))
    {
      if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
      var name = Path.GetFileName(file);
      // The two clones copy the field; the runner is the only producer.
      if (name is "GuardianIterationRunner.cs" or "StatusPublisher.cs" or "TrayDisplayState.cs") continue;
      File.ReadAllText(file, Encoding.UTF8).Should().NotContain("guardHealth =", $"{file} is not the guard health owner");
    }
  }

  [Fact]
  public void Liveness_rule_lives_in_one_tracker()
  {
    var runner = SourceScanHelper.ReadSource("src/SmartGuard.Engine/Worker/GuardianIterationRunner.Liveness.cs");
    runner.Should().Contain("_liveness.Observe(").And.NotContain("Threshold");
    SourceScanHelper.ReadSource("src/SmartGuard.Engine/Worker/GuardLivenessTracker.cs")
      .Should().Contain("TimeSpan.FromMinutes(10)");
  }

  [Fact]
  public void Liveness_observes_the_whole_round_once_including_faults()
  {
    var liveness = SourceScanHelper.ReadSource("src/SmartGuard.Engine/Worker/GuardianIterationRunner.Liveness.cs");
    var runner = SourceScanHelper.ReadSource("src/SmartGuard.Engine/Worker/GuardianIterationRunner.cs");

    liveness.Should().Contain("if (_livenessObserved) return;", "each full round is observed exactly once");
    runner.Should().Contain("ObserveRoundFault(state, ex)", "a round that faults before its observation is a failed round");
    runner.Should().Contain("GuardHealthCodes.FailureKinds.ApplyFailed", "a failed switch is a failed round");
  }

  [Fact]
  public void Contract_covers_switch_failures_and_round_faults()
  {
    var contract = SourceScanHelper.ReadSource("docs/ARCHITECTURE-CONTRACT.md");
    contract.Should().Contain("`apply-failed`").And.Contain("`round-error`").And.Contain("整轮结果");
  }

  [Fact]
  public void Contract_registers_the_liveness_invariant()
  {
    var contract = SourceScanHelper.ReadSource("docs/ARCHITECTURE-CONTRACT.md");
    contract.Should().Contain("GUARD-INV-LIVENESS").And.Contain("guardHealth").And.Contain("GuardLivenessTracker");
  }
}
