using SmartGuard.Configuration;
using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine.Tests;

/// <summary>
/// 退出归因：Engine 正常停止时写退出标记，下次启动对照上次 status 中的 enginePid 判定上次怎么退出。
/// 标记缺失、损坏或属于更早的进程都不得被说成"正常停止"。
/// </summary>
public sealed class EngineExitRecordTests : IDisposable
{
  private static readonly DateTimeOffset At = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
  private readonly string _root = Path.Combine(Path.GetTempPath(), "SmartGuardExit_" + Guid.NewGuid().ToString("N"));
  private string Marker => SmartGuardPaths.EngineExitMarkerFile(_root);

  public EngineExitRecordTests() => Directory.CreateDirectory(_root);

  public void Dispose()
  {
    try { Directory.Delete(_root, recursive: true); } catch { }
  }

  [Fact]
  public void Marker_lives_in_the_install_root()
    => Marker.Should().Be(Path.Combine(_root, ".SmartGuard.engine-exit"));

  [Fact]
  public void A_marker_from_the_previous_engine_means_it_stopped_cleanly()
  {
    EngineExitRecord.TryWrite(Marker, 4242, EngineExitReasons.ConsoleCancel, At).Should().BeTrue();

    var exit = EngineExitRecord.Classify(Marker, previousEnginePid: 4242);

    exit.Kind.Should().Be(PreviousRunExitKind.Clean);
    exit.PreviousPid.Should().Be(4242);
    exit.Reason.Should().Be(EngineExitReasons.ConsoleCancel);
    exit.StoppedAtUtc.Should().Be(At);
  }

  [Fact]
  public void A_previous_engine_without_a_marker_did_not_stop_cleanly()
    => EngineExitRecord.Classify(Marker, previousEnginePid: 4242).Kind.Should().Be(PreviousRunExitKind.Unclean);

  [Fact]
  public void A_marker_left_by_an_older_engine_does_not_vouch_for_the_previous_one()
  {
    EngineExitRecord.TryWrite(Marker, 1111, EngineExitReasons.ConsoleCancel, At);

    EngineExitRecord.Classify(Marker, previousEnginePid: 4242).Kind.Should().Be(PreviousRunExitKind.Unclean);
  }

  [Fact]
  public void A_corrupt_marker_is_never_read_as_a_clean_stop()
  {
    File.WriteAllText(Marker, "{ not json");

    EngineExitRecord.Classify(Marker, previousEnginePid: 4242).Kind.Should().Be(PreviousRunExitKind.Unclean);
  }

  [Fact]
  public void Without_a_previous_engine_there_is_nothing_to_attribute()
  {
    EngineExitRecord.TryWrite(Marker, 1111, EngineExitReasons.ConsoleCancel, At);

    EngineExitRecord.Classify(Marker, previousEnginePid: null).Kind.Should().Be(PreviousRunExitKind.None);
  }

  [Fact]
  public void Classification_consumes_the_marker_so_it_cannot_vouch_twice()
  {
    EngineExitRecord.TryWrite(Marker, 4242, EngineExitReasons.ConsoleCancel, At);

    EngineExitRecord.Classify(Marker, previousEnginePid: 4242);

    File.Exists(Marker).Should().BeFalse();
    EngineExitRecord.Classify(Marker, previousEnginePid: 4242).Kind.Should().Be(PreviousRunExitKind.Unclean);
  }

  [Fact]
  public void Writing_replaces_the_marker_atomically_without_leftovers()
  {
    EngineExitRecord.TryWrite(Marker, 1111, EngineExitReasons.ConsoleCancel, At);
    EngineExitRecord.TryWrite(Marker, 2222, EngineExitReasons.Cancelled, At);

    Directory.GetFiles(_root).Should().ContainSingle().Which.Should().Be(Marker);
    EngineExitRecord.Classify(Marker, previousEnginePid: 2222).Reason.Should().Be(EngineExitReasons.Cancelled);
  }

  [Fact]
  public void A_write_failure_is_reported_instead_of_thrown()
    => EngineExitRecord.TryWrite(Path.Combine(_root, "missing-dir", "x", ".SmartGuard.engine-exit"), 1, EngineExitReasons.Cancelled, At)
      .Should().BeFalse();
}
