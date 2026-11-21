using System.Text.Json;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

public class LogPipelineStatusTests
{
  [Fact]
  public async Task Current_health_recovers_without_erasing_historical_losses_or_drops()
  {
    var mode = 0;
    var pipeline = new LogPipeline(batch => Volatile.Read(ref mode) switch
    {
      1 => new LogBatchWriteResult(0, batch.Count, 0, true),
      2 => LogBatchWriteResult.Failed(batch.Count),
      _ => LogBatchWriteResult.Primary(batch.Count),
    });
    var sample = typeof(LogPipeline).GetMethod("SampleLogHealth");
    sample.Should().NotBeNull();
    JsonElement Read() => JsonSerializer.SerializeToElement(sample!.Invoke(pipeline, [true]));
    Read().GetProperty("code").GetString().Should().Be("unknown");
    pipeline.Start();
    try
    {
      async Task Write()
      {
        pipeline.TryEnqueue(LogPriority.Normal, LogEventFactory.Create(LogSeverity.Info,
          LogComponentRegistry.Engine, LogChannelRegistry.Lifecycle, EventNameRegistry.AppStarted, "sample"));
        await pipeline.FlushAsync();
      }
      await Write();
      Read().GetProperty("code").GetString().Should().Be("healthy");
      pipeline.RecordBackpressureDrop();
      Read().GetProperty("code").GetString().Should().Be("degraded");
      Read().GetProperty("code").GetString().Should().Be("healthy");
      Volatile.Write(ref mode, 1); await Write();
      Read().GetProperty("code").GetString().Should().Be("degraded");
      Volatile.Write(ref mode, 2); await Write();
      Read().GetProperty("code").GetString().Should().Be("failed");
      Volatile.Write(ref mode, 0); await Write();
      var recovered = Read();
      recovered.GetProperty("code").GetString().Should().Be("healthy");
      recovered.GetProperty("lostLines").GetInt64().Should().Be(1);
      recovered.GetProperty("droppedNormal").GetInt64().Should().Be(1);
    }
    finally { await pipeline.StopAsync(); }
  }

  [Fact]
  public async Task SampleLogHealth_degrades_when_consumer_stalls_with_pending_items()
  {
    var clock = new FakeClock();
    using var blockEntered = new ManualResetEventSlim(false);
    using var releaseBlock = new ManualResetEventSlim(false);
    var firstWrite = 0;

    var pipeline = new LogPipeline(
      batch =>
      {
        if (Interlocked.Increment(ref firstWrite) == 2)
        {
          blockEntered.Set();
          releaseBlock.Wait(TimeSpan.FromSeconds(5));
        }
        return LogBatchWriteResult.Primary(batch.Count);
      },
      new LogPipelineOptions { FlushIntervalMs = 20, ShutdownTimeoutMs = 2000 },
      clock);

    pipeline.Start();
    try
    {
      // Establish Healthy baseline first.
      pipeline.TryEnqueue(LogPriority.Normal, LogEventFactory.Create(LogSeverity.Info,
        LogComponentRegistry.Engine, LogChannelRegistry.Lifecycle, EventNameRegistry.AppStarted, "seed"));
      (await pipeline.FlushAsync()).Should().BeTrue();
      pipeline.SampleLogHealth().Code.Should().Be(SmartGuard.Contracts.LogHealthCodes.Healthy);

      // Enqueue a batch that blocks inside WriteBatch, then enqueue another pending record.
      pipeline.TryEnqueue(LogPriority.Normal, LogEventFactory.Create(LogSeverity.Info,
        LogComponentRegistry.Engine, LogChannelRegistry.Lifecycle, EventNameRegistry.HeartbeatTick, "in-flight"));
      blockEntered.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
      pipeline.TryEnqueue(LogPriority.Normal, LogEventFactory.Create(LogSeverity.Info,
        LogComponentRegistry.Engine, LogChannelRegistry.Lifecycle, EventNameRegistry.HeartbeatTick, "stuck-queued"));

      // Advance monotonic time past the stall threshold while consumer makes zero progress.
      clock.Advance(TimeSpan.FromSeconds(65));
      pipeline.SampleLogHealth().Code.Should().Be(SmartGuard.Contracts.LogHealthCodes.Degraded,
        "a consumer wedged in disk IO must surface as degraded instead of reporting fresh healthy");

      releaseBlock.Set();
      (await pipeline.FlushAsync()).Should().BeTrue();
      pipeline.SampleLogHealth().Code.Should().Be(SmartGuard.Contracts.LogHealthCodes.Healthy);
    }
    finally
    {
      releaseBlock.Set();
      await pipeline.StopAsync();
    }
  }

  private sealed class FakeClock : TimeProvider
  {
    private long _ticks = TimeSpan.TicksPerSecond * 100;
    private DateTimeOffset _utc = new(2026, 11, 21, 8, 0, 0, TimeSpan.Zero);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public override DateTimeOffset GetUtcNow() => _utc;
    public void Advance(TimeSpan delta)
    {
      Interlocked.Add(ref _ticks, delta.Ticks);
      _utc = _utc.Add(delta);
    }
  }
}
