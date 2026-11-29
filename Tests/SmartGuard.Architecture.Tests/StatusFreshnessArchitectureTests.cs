using FluentAssertions;

namespace SmartGuard.Architecture.Tests;

/// <summary>
/// STATUS-FRESH：过期上界只由 GuardStatusFreshness 依据写者声明的 refreshIntervalSec 计算；
/// 读者必须传整个状态（或同一状态的声明），不得只拿 timestamp 套用固定上界。
/// </summary>
public class StatusFreshnessArchitectureTests
{
  [Fact]
  public void Readers_judge_freshness_on_the_whole_status()
  {
    foreach (var file in SourceScanHelper.EnumerateCsFilesUnder("src"))
    {
      if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
      if (Path.GetFileName(file) == "GuardStatusFreshness.cs") continue;
      File.ReadAllText(file).Should().NotContain("IsFresh(status.timestamp", $"{file} must pass the status so its declared refresh interval applies")
        .And.NotContain("IsFresh(status!.timestamp");
    }
  }

  [Fact]
  public void The_writer_declares_its_configured_cadence_from_one_source()
  {
    var loop = SourceScanHelper.ReadSource("src/SmartGuard.Engine/Worker/GuardianLoop.cs");
    var publisher = SourceScanHelper.ReadSource("src/SmartGuard.Engine/Infrastructure/StatusPublisher.cs");

    loop.Should().Contain("_publisher.NoteWaitInterval(ResolveWaitSeconds(null));",
      "shortened lifecycle waits must not shrink the declared bound");
    publisher.Should().Contain("TimeSpan.FromSeconds(GuardStatusFreshness.NoChangeRefreshSec)")
      .And.Contain("snapshot.refreshIntervalSec = _refreshIntervalSec;");
  }

  [Fact]
  public void Contract_states_the_declared_refresh_bound()
  {
    var contract = SourceScanHelper.ReadSource("docs/ARCHITECTURE-CONTRACT.md");
    contract.Should().Contain("refreshIntervalSec").And.Contain("3 × R");
  }
}
