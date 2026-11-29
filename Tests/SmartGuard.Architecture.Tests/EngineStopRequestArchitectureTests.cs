using FluentAssertions;

namespace SmartGuard.Architecture.Tests;

/// <summary>
/// ENGINE-INV-STOP-REQUEST：停止事件只由持有单实例锁的 Engine 创建；只有 EngineLifecycle 发出停止请求；
/// 事件名只在 EngineStopSignal 中出现。
/// </summary>
public class EngineStopRequestArchitectureTests
{
  [Fact]
  public void Engine_owns_the_stop_event_only_after_the_single_instance_lock()
  {
    var program = SourceScanHelper.ReadSource("src/SmartGuard.Engine/Program.cs");
    var lockIndex = program.IndexOf("SingleInstanceGuard.TryAcquire(\"Core\")", StringComparison.Ordinal);
    var ownIndex = program.IndexOf("EngineStopSignal.TryCreateOwned(", StringComparison.Ordinal);

    lockIndex.Should().BeGreaterThan(-1);
    ownIndex.Should().BeGreaterThan(lockIndex, "a second Engine must never claim the stop channel");
    program.Should().Contain("loop.NoteStopReason(EngineExitReasons.StopRequested);");
  }

  [Fact]
  public void Only_the_engine_lifecycle_requests_a_stop()
  {
    foreach (var file in SourceScanHelper.EnumerateCsFilesUnder("src"))
    {
      if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
      var name = Path.GetFileName(file);
      var source = File.ReadAllText(file);
      if (name is not ("EngineLifecycle.cs" or "EngineStopSignal.cs"))
        source.Should().NotContain("EngineStopSignal.TryRequestStop", $"{file} must stop the Engine through EngineLifecycle");
      if (name != "EngineStopSignal.cs")
        source.Should().NotContain("SmartGuard.Core.Stop", $"{file} must use EngineStopSignal.Name");
    }
  }

  [Fact]
  public void Contract_registers_the_stop_request_channel()
  {
    var contract = SourceScanHelper.ReadSource("docs/ARCHITECTURE-CONTRACT.md");

    contract.Should().Contain("ENGINE-INV-STOP-REQUEST").And.Contain("EngineStopSignal").And.Contain("stop-requested");
  }
}
