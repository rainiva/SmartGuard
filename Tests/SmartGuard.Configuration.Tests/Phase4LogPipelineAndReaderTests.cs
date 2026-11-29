using System.Text;
using FluentAssertions;
using SmartGuard.Configuration;
using SmartGuard.Contracts;

namespace SmartGuard.Configuration.Tests;

public class Phase4LogPipelineAndReaderTests : IDisposable
{
  private readonly string _tempDir;

  public Phase4LogPipelineAndReaderTests()
  {
    _tempDir = Path.Combine(Path.GetTempPath(), "SmartGuardPhase4Cfg_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(_tempDir);
  }

  public void Dispose()
  {
    try { Directory.Delete(_tempDir, recursive: true); } catch { }
  }

  [Fact]
  public void ConfigFileWatcher_returns_null_instead_of_throwing_when_directory_is_missing()
  {
    var missingPath = Path.Combine(_tempDir, "non-existent-subdir", "SmartGuard.config.json");

    var act = () => ConfigFileWatcher.Watch(missingPath, () => { });

    act.Should().NotThrow();
    act().Should().BeNull();
  }

  [Fact]
  public void StatusJsonReader_retries_brief_sharing_violation_and_reads_payload()
  {
    var statusPath = Path.Combine(_tempDir, "SmartGuard.status.json");
    File.WriteAllText(
      statusPath,
      """{"currentPlan":"平衡","batteryPercent":88,"isOnAC":true}""",
      new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    // 持锁者用专用线程而非 Task.Run：开始持锁不依赖线程池调度；30 秒只作防挂死兜底。
    using var lockAcquired = new ManualResetEventSlim(false);
    var holder = new Thread(() =>
    {
      using var exclusive = new FileStream(statusPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      lockAcquired.Set();
      Thread.Sleep(20);
    }) { IsBackground = true };
    holder.Start();

    lockAcquired.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
    var payload = StatusJsonReader.TryRead(statusPath);
    holder.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();

    payload.Should().NotBeNull("短暂的 NTFS 替换/扫描共享冲突应经由极短退避重试恢复，不应立刻返回 null");
    payload!.batteryPercent.Should().Be(88);
  }

  [Fact]
  public async Task Idle_pipeline_does_not_spin_wake_when_queue_is_empty_and_still_flushes_enqueued_events()
  {
    var written = new List<LogEvent>();
    var pipeline = new LogPipeline(
      batch =>
      {
        lock (written) written.AddRange(batch);
        return LogBatchWriteResult.Primary(batch.Count);
      },
      new LogPipelineOptions { FlushIntervalMs = 20, MaxBatchSize = 50, ShutdownTimeoutMs = 30_000 });

    pipeline.Start();
    try
    {
      await Task.Delay(180);
      var wakeProp = typeof(LogPipeline).GetProperty("ConsumerWakeCountForTests",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
      wakeProp.Should().NotBeNull("LogPipeline 应暴露确定性空转唤醒计数用于验证零空转");
      ((long)wakeProp!.GetValue(pipeline)!).Should().Be(0, "空队列空闲期间不得每 FlushIntervalMs 空转唤醒");

      pipeline.TryEnqueue(LogPriority.Normal, LogEventFactory.Create(
        LogSeverity.Info, LogComponentRegistry.Engine, LogChannelRegistry.Lifecycle,
        EventNameRegistry.AppStarted, "after idle")).Should().BeTrue();

      SpinWait.SpinUntil(() => { lock (written) return written.Count == 1; }, TimeSpan.FromSeconds(30))
        .Should().BeTrue("空闲静默等待后新入队事件仍须按 FlushIntervalMs 正常落盘");
    }
    finally
    {
      await pipeline.StopAsync();
    }
  }

  [Fact]
  public async Task StopHealthReporting_is_safe_under_concurrent_calls_and_late_callback_does_not_count_dropped_high()
  {
    var pipeline = new LogPipeline(
      batch => LogBatchWriteResult.Primary(batch.Count),
      new LogPipelineOptions { FlushIntervalMs = 20, MaxBatchSize = 50, ShutdownTimeoutMs = 30_000 });
    var health = new LogPipelineHealth();

    pipeline.Start();
    pipeline.StartHealthReporting(health, TimeSpan.FromMilliseconds(15));
    await Task.Delay(60);

    var stopTasks = Enumerable.Range(0, 8)
      .Select(_ => Task.Run(() => pipeline.StopHealthReporting()))
      .ToArray();
    var stopAll = () => Task.WhenAll(stopTasks);
    await stopAll.Should().NotThrowAsync("并发调用 StopHealthReporting 不得抛出 NullReferenceException/ObjectDisposedException");

    var stopped = await pipeline.StopAsync();
    stopped.Should().BeTrue();
    pipeline.Diagnostics.DroppedHigh.Should().Be(0, "健康报告停止期间迟到的定时器回调不得污染 DroppedHigh");
  }

  [Fact]
  public void CrashRingBuffer_Drain_does_not_deadlock_when_lock_is_held_by_another_thread()
  {
    var ring = new CrashRingBuffer(capacity: 10);
    ring.Add("high-priority-entry");
    var lockField = typeof(CrashRingBuffer).GetField("_lock",
      System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    lockField.Should().NotBeNull();
    var syncObj = lockField!.GetValue(ring)!;

    // 专用线程而非 Task.Run：结果不依赖线程池是否能及时调度。
    // 持锁线程直到 finally 才释放（远长于兜底时限），若 Drain 无界等锁，必然在兜底时限内无法返回。
    var hangGuard = TimeSpan.FromSeconds(30);
    using var lockEntered = new ManualResetEventSlim(false);
    using var releaseLock = new ManualResetEventSlim(false);
    var blocker = new Thread(() =>
    {
      lock (syncObj)
      {
        lockEntered.Set();
        releaseLock.Wait(hangGuard * 2);
      }
    }) { IsBackground = true };
    blocker.Start();

    try
    {
      lockEntered.Wait(hangGuard).Should().BeTrue();
      IReadOnlyList<string>? drained = null;
      var drainer = new Thread(() => drained = ring.Drain()) { IsBackground = true };
      drainer.Start();
      drainer.Join(hangGuard).Should().BeTrue(
        "崩溃路径上另一线程持锁挂起时，Drain 必须有界放弃而非永久死锁，以确保后续 CrashLogWriter.Write 能够落盘");
      drained.Should().BeEmpty("锁被占用时 Drain 应放弃快照而不是等到持锁者释放");
    }
    finally
    {
      releaseLock.Set();
      blocker.Join(hangGuard);
    }
  }

  [Fact]
  public void GlobalExceptionHandlers_unobserved_task_exception_does_not_flush_full_crash_ring_on_finalizer()
  {
    var source = ReadRepoFile("src/SmartGuard.Configuration/GlobalExceptionHandlers.cs");
    var idx = source.IndexOf("TaskScheduler.UnobservedTaskException", StringComparison.Ordinal);
    idx.Should().BeGreaterThan(-1);
    var handler = source[idx..];
    handler.Should().NotContain("CrashRingBuffer.Instance.FlushToSync",
      "UnobservedTaskException 运行在 GC Finalizer 线程，不应每次同步刷写全量 CrashRingBuffer");
  }

  [Fact]
  public void SmartGuardLogWriter_isolates_supplemental_prune_errors_and_retries_transient_access_denied()
  {
    var mainSource = ReadRepoFile("src/SmartGuard.Configuration/SmartGuardLogWriter.cs");
    var appendIdx = mainSource.IndexOf("private static bool AppendLinesInternal", StringComparison.Ordinal);
    appendIdx.Should().BeGreaterThan(-1);
    mainSource[appendIdx..].Should().Contain("UnauthorizedAccessException",
      "杀毒软件扫描与 DELETE_PENDING 瞬态锁定常抛出 UnauthorizedAccessException，主日志写入应纳入重试");

    var suppSource = ReadRepoFile("src/SmartGuard.Configuration/SmartGuardLogWriter.Supplemental.cs");
    var pruneIdx = suppSource.IndexOf("private static bool PruneSupplementalArchives", StringComparison.Ordinal);
    pruneIdx.Should().BeGreaterThan(-1);
    suppSource[pruneIdx..].Should().Contain("catch",
      "附加日志清理过程中的 FileInfo.Length/目录异常必须隔离，不得反转已成功的 AppendOnce 返回值");
  }

  [Fact]
  public void LogSourceCatalog_sorts_main_archives_by_numeric_sequence_not_string()
  {
    var logPath = Path.Combine(_tempDir, "SmartGuard.log");
    File.WriteAllText(logPath, "active\n");
    File.WriteAllText(logPath + ".20261121.bak", "seq0\n");
    File.WriteAllText(logPath + ".20261121.001.bak", "seq1\n");
    File.WriteAllText(logPath + ".20261121.999.bak", "seq999\n");
    File.WriteAllText(logPath + ".20261121.1000.bak", "seq1000\n");

    var ordered = LogSourceCatalog.EnumerateMainHistoryPathsNewestFirst(logPath)
      .Select(Path.GetFileName)
      .ToArray();

    ordered.Should().Equal(
      "SmartGuard.log",
      "SmartGuard.log.20261121.1000.bak",
      "SmartGuard.log.20261121.999.bak",
      "SmartGuard.log.20261121.001.bak",
      "SmartGuard.log.20261121.bak");
  }

  [Fact]
  public void LogJsonlFormatter_TryParseLine_returns_false_for_float_or_overflow_integers_without_throwing()
  {
    var floatSchema = """{"schemaVersion":1.5,"eventId":"e1","timestamp":"2026-11-21T00:00:00Z","severity":"Info","component":"Engine","channel":"Lifecycle","message":"hi"}""";
    var overflowPid = """{"schemaVersion":1,"eventId":"e2","timestamp":"2026-11-21T00:00:00Z","severity":"Info","component":"Engine","channel":"Lifecycle","message":"hi","processId":999999999999999}""";

    Action parse1 = () => LogJsonlFormatter.TryParseLine(floatSchema, out _).Should().BeFalse();
    Action parse2 = () =>
    {
      if (LogJsonlFormatter.TryParseLine(overflowPid, out var parsed))
        parsed!.ProcessId.Should().BeNull();
    };

    parse1.Should().NotThrow("损坏 JSON 的浮点 schemaVersion 不得抛出 FormatException");
    parse2.Should().NotThrow("损坏 JSON 的溢出 processId 不得抛出 OverflowException");
  }

  [Fact]
  public void StatusReporter_reads_shared_startup_log_and_bounds_schtasks_wait()
  {
    var startupLog = SmartGuardPaths.StartupLogFile(_tempDir);
    File.WriteAllText(startupLog, "line1\nline2\n");
    using (var writerLock = new FileStream(startupLog, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
    {
      var tail = StatusReporter.ReadStartupLogTail(_tempDir, 2);
      tail.Should().Contain("line2");
    }

    var source = ReadRepoFile("src/SmartGuard.Configuration/StatusReporter.cs");
    source.Should().NotContain("process.WaitForExit();", "StatusReporter 调用 schtasks.exe 必须有界超时，避免永久阻塞");
  }

  private static string ReadRepoFile(string relativePath)
  {
    var root = Path.GetFullPath(AppContext.BaseDirectory);
    for (var i = 0; i < 8; i++)
    {
      var candidate = Path.Combine(root, relativePath);
      if (File.Exists(candidate))
        return File.ReadAllText(candidate, Encoding.UTF8);
      root = Path.GetFullPath(Path.Combine(root, ".."));
    }

    throw new FileNotFoundException(relativePath);
  }
}
