using FluentAssertions;

namespace SmartGuard.Architecture.Tests;

/// <summary>
/// ENGINE-INV-EXIT-ATTRIBUTION：只有请求式停止写退出标记，启动时在首次发布前对照上次 enginePid 归因；
/// 标记文件名只来自 SmartGuardPaths，读写只在 EngineExitRecord。
/// </summary>
public class EngineExitAttributionArchitectureTests
{
  [Fact]
  public void Exit_marker_is_only_written_on_a_requested_stop()
  {
    var loop = SourceScanHelper.ReadSource("src/SmartGuard.Engine/Worker/GuardianLoop.cs");

    loop.Should().Contain("if (cancellationToken.IsCancellationRequested) WriteExitMarker();",
      "a faulted loop must not vouch for a clean exit");
    foreach (var file in SourceScanHelper.EnumerateCsFilesUnder("src/SmartGuard.Engine"))
    {
      if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
      if (Path.GetFileName(file) is "GuardianLoop.ExitAttribution.cs" or "EngineExitRecord.cs") continue;
      File.ReadAllText(file).Should().NotContain("EngineExitRecord.TryWrite(", $"{file} must not write the exit marker");
    }
  }

  [Fact]
  public void Attribution_runs_before_the_main_loop_publishes()
  {
    var loop = SourceScanHelper.ReadSource("src/SmartGuard.Engine/Worker/GuardianLoop.cs");

    loop.IndexOf("LogLifecycleDiagnostics(config);", StringComparison.Ordinal)
      .Should().BeGreaterThan(-1)
      .And.BeLessThan(loop.IndexOf("while (!cancellationToken.IsCancellationRequested)", StringComparison.Ordinal));
  }

  [Fact]
  public void Exit_marker_name_has_one_source()
  {
    foreach (var file in SourceScanHelper.EnumerateCsFilesUnder("src"))
    {
      if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
      if (Path.GetFileName(file) == "SmartGuardPaths.cs") continue;
      File.ReadAllText(file).Should().NotContain(".SmartGuard.engine-exit", $"{file} must use SmartGuardPaths.EngineExitMarkerFile");
    }
  }

  [Fact]
  public void Contract_registers_the_exit_marker_and_invariant()
  {
    var contract = SourceScanHelper.ReadSource("docs/ARCHITECTURE-CONTRACT.md");

    contract.Should().Contain("SmartGuardPaths.EngineExitMarkerFile").And.Contain("ENGINE-INV-EXIT-ATTRIBUTION")
      .And.Contain("PreviousRunExited");
  }
}
