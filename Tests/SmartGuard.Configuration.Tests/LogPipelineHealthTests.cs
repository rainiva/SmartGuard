using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

public class LogPipelineHealthTests
{
  [Fact]
  public void Health_message_explains_record_counts_in_plain_chinese_and_preserves_diagnostics()
  {
    var snapshot = new LogHealthSnapshot(10, 0, 0, 8, 0, 2, 0, 1, 1, null, null);
    var item = new LogPipelineHealth().CreateHealthEvent(snapshot);
    item.Message.Should().Contain("日志记录情况").And.Contain("已写入8条").And.Contain("等待写入2条");
    item.Properties["writtenLinesTotal"].GetInt64().Should().Be(8);
  }
  [Fact]
  public void Unmeasured_latency_is_null_and_health_reports_the_write_partition()
  {
    var pipeline = new LogPipeline(batch => new LogBatchWriteResult(0, batch.Count, 0, true));
    pipeline.TryEnqueue(LogPriority.Normal, Event("fallback"));
    pipeline.FlushOnce().Should().BeTrue();
    pipeline.RecordBackpressureDrop();
    var health = new LogPipelineHealth();
    var snapshot = health.TakeSnapshot(pipeline);
    using var json = System.Text.Json.JsonDocument.Parse(health.FormatJson(snapshot));
    json.RootElement.GetProperty("averageLatencyMs").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    json.RootElement.GetProperty("p99LatencyMs").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    json.RootElement.GetProperty("fallbackWrittenLines").GetInt64().Should().Be(1);
    json.RootElement.GetProperty("primaryFailedBatches").GetInt64().Should().Be(1);
    json.RootElement.GetProperty("lostLines").GetInt64().Should().Be(0);
    health.CreateHealthEvent(snapshot).Properties!["droppedByBackpressure"].GetInt64().Should().Be(1);
  }

  [Fact]
  public void Health_sample_identifies_the_process_whose_counters_are_reported()
  {
    var health = new LogPipelineHealth();
    var sample = health.CreateHealthEvent(new LogHealthSnapshot(1,0,0,1,0,0,0,0,0,0,0));
    sample.ProcessId.Should().Be(Environment.ProcessId);
  }
  private static LogEvent Event(string message)
    => LogEventFactory.Create(
      LogSeverity.Info,
      LogComponentRegistry.Engine,
      LogChannelRegistry.Lifecycle,
      EventNameRegistry.AppStarted,
      message);

  [Fact]
  public void TakeSnapshot_captures_current_diagnostics()
  {
    var pipeline = new LogPipeline(batch => LogBatchWriteResult.Primary(batch.Count), HangGuardOptions());
    pipeline.Start();
    pipeline.TryEnqueue(LogPriority.Normal, Event("line1"));
    pipeline.TryEnqueue(LogPriority.High, Event("line2"));
    // Definite signal: the flush confirms both records; the 30 s bound only guards against a hang.
    pipeline.FlushAsync().GetAwaiter().GetResult().Should().BeTrue();

    var health = new LogPipelineHealth();
    var snapshot = health.TakeSnapshot(pipeline);

    snapshot.EnqueuedTotal.Should().BeGreaterThanOrEqualTo(2);
    snapshot.WrittenLinesTotal.Should().BeGreaterThanOrEqualTo(2);
    snapshot.DroppedNormal.Should().Be(0);
    snapshot.DroppedHigh.Should().Be(0);

    pipeline.StopAsync().GetAwaiter().GetResult();
  }

  [Fact]
  public void FormatJson_produces_valid_json_line()
  {
    var health = new LogPipelineHealth();
    var snapshot = new LogHealthSnapshot(
      EnqueuedTotal: 100,
      DroppedNormal: 5,
      DroppedHigh: 0,
      WrittenLinesTotal: 95,
      FailedBatches: 1,
      NormalQueueDepth: 10,
      HighQueueDepth: 0,
      EnqueueRatePerSec: 25.0,
      WriteRatePerSec: 23.5,
      AverageLatencyMs: 50.0,
      P99LatencyMs: 150.0);

    var json = health.FormatJson(snapshot);
    json.Should().NotBeNullOrEmpty();
    json.Should().Contain("\"enqueuedTotal\"");
    json.Should().Contain("\"droppedNormal\"");
    json.Should().Contain("\"p99LatencyMs\"");
    json.Should().NotContain("\n");
  }

  [Fact]
  public void TakeSnapshot_computes_rates_from_two_snapshots()
  {
    var pipeline = new LogPipeline(batch => LogBatchWriteResult.Primary(batch.Count), HangGuardOptions());
    pipeline.Start();

    var health = new LogPipelineHealth();
    var snap1 = health.TakeSnapshot(pipeline);

    for (var i = 0; i < 10; i++)
      pipeline.TryEnqueue(LogPriority.Normal, Event($"line-{i}"));
    pipeline.FlushAsync().GetAwaiter().GetResult();

    var snap2 = health.TakeSnapshot(pipeline);
    snap2.EnqueuedTotal.Should().BeGreaterThan(snap1.EnqueuedTotal);

    pipeline.StopAsync().GetAwaiter().GetResult();
  }

  [Fact]
  public async Task StartHealthReporting_emits_structured_health_event_after_interval()
  {
    // 时间只由注入时钟推进；“写入完成”由 FlushAsync 确认，不依赖真实等待或线程池调度时机。
    var clock = new ManualTimerTimeProvider();
    var writtenEvents = new System.Collections.Concurrent.ConcurrentQueue<LogEvent>();
    var pipeline = new LogPipeline(batch =>
    {
      foreach (var logEvent in batch)
        writtenEvents.Enqueue(logEvent);
      return LogBatchWriteResult.Primary(batch.Count);
    }, HangGuardOptions(), clock);
    pipeline.Start();
    pipeline.StartHealthReporting(new LogPipelineHealth(), TimeSpan.FromMinutes(5));

    clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1));
    (await pipeline.FlushAsync()).Should().BeTrue();
    writtenEvents.Should().NotContain(logEvent => logEvent.EventName == EventNameRegistry.PipelineHealthSampled,
      "the interval has not elapsed on the injected clock");

    clock.Advance(TimeSpan.FromTicks(1));
    (await pipeline.FlushAsync()).Should().BeTrue();
    writtenEvents.Should().ContainSingle(logEvent =>
      logEvent.EventName == EventNameRegistry.PipelineHealthSampled
      && logEvent.Component == LogComponentRegistry.Configuration
      && logEvent.Channel == LogChannelRegistry.Diagnostics);

    pipeline.StopHealthReporting();
    (await pipeline.StopAsync()).Should().BeTrue();
  }

  [Fact]
  public async Task StopHealthReporting_halts_emission()
  {
    var clock = new ManualTimerTimeProvider();
    var pipeline = new LogPipeline(batch => LogBatchWriteResult.Primary(batch.Count), HangGuardOptions(), clock);
    pipeline.Start();
    pipeline.StartHealthReporting(new LogPipelineHealth(), TimeSpan.FromMinutes(5));

    clock.Advance(TimeSpan.FromMinutes(5));
    (await pipeline.FlushAsync()).Should().BeTrue();
    var enqueuedBeforeStop = pipeline.Diagnostics.Enqueued;
    enqueuedBeforeStop.Should().Be(1);

    pipeline.StopHealthReporting();
    clock.ActiveTimerCount.Should().Be(0);
    clock.Advance(TimeSpan.FromMinutes(30));

    pipeline.Diagnostics.Enqueued.Should().Be(enqueuedBeforeStop);
    (await pipeline.StopAsync()).Should().BeTrue();
  }

  // 30 秒只作防挂死兜底；正常路径由 FlushAsync 的完成信号决定，不靠等待时长判断对错。
  private static LogPipelineOptions HangGuardOptions() => new() { ShutdownTimeoutMs = 30_000 };
}
