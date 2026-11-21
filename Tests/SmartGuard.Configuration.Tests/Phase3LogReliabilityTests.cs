using System.Reflection;
using System.Text;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

[Collection("LoggingFallbackTests")]
public sealed class Phase3LogReliabilityTests
{
  [Fact]
  public void Configured_append_succeeds_when_expired_archive_is_locked_and_preserves_unrelated_bak_files()
  {
    var dir = Path.Combine(Path.GetTempPath(), "SmartGuardTests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, "SmartGuard.log");
    var expiredArchive = path + ".20260101.001.bak";
    var unrelatedBak = path + ".manual.20260101.001.bak";
    var now = new DateTime(2026, 11, 21, 8, 0, 0);
    try
    {
      File.WriteAllText(path, "existing\n", new UTF8Encoding(false));
      File.SetLastWriteTime(path, now);
      File.WriteAllText(expiredArchive, "old-archive");
      File.WriteAllText(unrelatedBak, "manual-backup");
      var retention = new LogRetentionPolicy(1024 * 1024, 7, 30, 104_857_600);

      using (var locked = new FileStream(expiredArchive, FileMode.Open, FileAccess.Read, FileShare.Read))
      {
        SmartGuardLogWriter.TryAppendLines(path, ["new-primary-line"], retention, now)
          .Should().BeTrue("a locked old archive must never block appending to the active primary log");
      }

      File.ReadAllText(path).Should().Contain("new-primary-line");
      File.Exists(unrelatedBak).Should().BeTrue("unrelated .bak files sharing only the prefix must never be pruned");
    }
    finally
    {
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void LogUtf8LineScanner_opens_files_with_FileShare_Delete_so_rotation_is_not_blocked()
  {
    var method = typeof(LogUtf8LineScanner).GetMethod(
      "OpenReadStream",
      BindingFlags.NonPublic | BindingFlags.Static);
    method.Should().NotBeNull();

    var dir = Path.Combine(Path.GetTempPath(), "SmartGuardScannerShare_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, "SmartGuard.log");
    var moved = Path.Combine(dir, "SmartGuard.log.20261121.001.bak");
    try
    {
      File.WriteAllText(path, "line1\nline2\n", new UTF8Encoding(false));
      using var stream = (FileStream)method!.Invoke(null, [path])!;

      Action rotateWhileReading = () => File.Move(path, moved);
      rotateWhileReading.Should().NotThrow("active log readers must share Delete access so rotation cannot deadlock");
      File.Exists(moved).Should().BeTrue();
    }
    finally
    {
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void WriteBatch_isolates_unformattable_event_and_does_not_double_truncate_near_batch_budget()
  {
    var dir = Path.Combine(Path.GetTempPath(), "SmartGuardTests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var fallbackPath = Path.Combine(dir, "startup.log");
    var emergencyPath = Path.Combine(dir, "emergency.log");
    LogFallbackChain.EmergencyLogFileOverrideForTests = emergencyPath;
    try
    {
      var deepEx = new LogExceptionInfo("E", "leaf", null, null);
      for (var i = 0; i < 70; i++)
        deepEx = new LogExceptionInfo("E", "wrap-" + i, null, deepEx);
      var badEvent = LogStructuredSink.CreateComponentEvent(
        LogSeverity.Error, LogComponentRegistry.Engine, LogChannelRegistry.Recovery,
        EventNameRegistry.IterationError, "bad") with { Exception = deepEx };
      var goodEvent = LogStructuredSink.CreateComponentEvent(
        LogSeverity.Info, LogComponentRegistry.Engine, LogChannelRegistry.Lifecycle,
        EventNameRegistry.AppStarted, "good-sibling");

      var isolated = LogFallbackChain.WriteBatch(fallbackPath, [badEvent, goodEvent], primaryAttemptFailed: true);
      isolated.FallbackWritten.Should().Be(1);
      isolated.Lost.Should().Be(1);
      File.ReadAllText(fallbackPath).Should().Contain(goodEvent.EventId);

      File.Delete(fallbackPath);
      var nearCapEvents = Enumerable.Range(0, 65).Select(i => LogStructuredSink.CreateComponentEvent(
        LogSeverity.Info, LogComponentRegistry.Engine, LogChannelRegistry.Policy,
        EventNameRegistry.GuardStateChanged, $"item-{i:D3}-" + new string('x', 1950))).ToArray();

      var result = LogFallbackChain.WriteBatch(fallbackPath, nearCapEvents, primaryAttemptFailed: false);
      var lines = File.ReadAllLines(fallbackPath);
      var persistedOriginals = lines.Count(l => nearCapEvents.Any(e => l.Contains(e.EventId, StringComparison.Ordinal)));
      persistedOriginals.Should().Be(result.FallbackWritten,
        "preselected fallback batches must not be truncated a second time, which would over-report FallbackWritten");
      lines.Count(l => l.Contains("附加日志批次已截断", StringComparison.Ordinal)).Should().BeLessThanOrEqualTo(1,
        "nested duplicate truncation markers indicate double SelectBatch");
    }
    finally
    {
      LogFallbackChain.EmergencyLogFileOverrideForTests = null;
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }
}
