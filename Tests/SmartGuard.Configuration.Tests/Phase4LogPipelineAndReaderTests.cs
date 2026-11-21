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
  public async Task StatusJsonReader_retries_brief_sharing_violation_and_reads_payload()
  {
    var statusPath = Path.Combine(_tempDir, "SmartGuard.status.json");
    File.WriteAllText(
      statusPath,
      """{"currentPlan":"平衡","batteryPercent":88,"isOnAC":true}""",
      new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    using var lockAcquired = new ManualResetEventSlim(false);
    var holder = Task.Run(() =>
    {
      using var exclusive = new FileStream(statusPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      lockAcquired.Set();
      Thread.Sleep(20);
    });

    lockAcquired.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
    var payload = StatusJsonReader.TryRead(statusPath);
    await holder;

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
      new LogPipelineOptions { FlushIntervalMs = 20, MaxBatchSize = 50, ShutdownTimeoutMs = 2000 });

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

      SpinWait.SpinUntil(() => { lock (written) return written.Count == 1; }, TimeSpan.FromSeconds(2))
        .Should().BeTrue("空闲静默等待后新入队事件仍须按 FlushIntervalMs 正常落盘");
    }
    finally
    {
      await pipeline.StopAsync();
    }
  }
}
