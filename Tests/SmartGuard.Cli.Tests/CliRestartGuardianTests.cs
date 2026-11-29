using FluentAssertions;
using SmartGuard.Cli;
using SmartGuard.Configuration;

namespace SmartGuard.Cli.Tests;

public class CliRestartGuardianTests
{
  [Fact]
  public void Successful_restart_exits_zero()
  {
    var output = new StringWriter();
    var error = new StringWriter();

    var exit = CliGuardianHandlers.Restart(
      () => new GuardianTaskRunResult(GuardianTaskRunOutcome.Started, 0, string.Empty), output, error);

    exit.Should().Be(0);
    error.ToString().Should().BeEmpty();
  }

  [Fact]
  public void Failed_restart_exits_non_zero_and_reports_the_outcome()
  {
    var output = new StringWriter();
    var error = new StringWriter();

    var exit = CliGuardianHandlers.Restart(
      () => new GuardianTaskRunResult(GuardianTaskRunOutcome.Failed, null, "engine-still-running"), output, error);

    exit.Should().NotBe(0);
    error.ToString().Should().Contain("Failed").And.Contain("engine-still-running");
  }

  [Fact]
  public void Restart_without_a_known_target_prints_usage_listing_guardian()
  {
    // Explicit root: discovery would otherwise depend on an untracked SmartGuard.config.json above the test binaries.
    var root = Path.Combine(Path.GetTempPath(), "sg-cli-restart-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var error = new StringWriter();

      var exit = CliRouter.Run(["restart", "--root", root], TextWriter.Null, error);

      exit.Should().Be(1);
      error.ToString().Should().Contain("restart tray|guardian");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }
}
