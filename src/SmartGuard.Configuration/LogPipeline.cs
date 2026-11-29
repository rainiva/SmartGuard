using System.Threading.Channels;
using SmartGuard.Contracts;

namespace SmartGuard.Configuration;

public sealed class LogPipeline
{
  private readonly Channel<LogEvent> _normalQueue;
  private readonly Channel<LogEvent> _highQueue;
  private readonly Func<IReadOnlyList<LogEvent>, LogBatchWriteResult> _writeBatch;
  private readonly LogPipelineOptions _options;
  private readonly SemaphoreSlim _wakeSignal = new(0, 1);
  // Short memory-only critical section: admission, watermarks and ownership.
  // No writer callback or asynchronous wait is ever executed under this lock.
  private readonly object _gate = new();
  private FlushGeneration? _activeFlush;
  private FlushGeneration? _nextFlush;
  private Task<bool>? _consumerTask;
  private TaskCompletionSource? _coldReleased;
  private long _acceptedNormal, _acceptedHigh, _processedNormal, _processedHigh;
  private long _stopNormal, _stopHigh, _stopLostBaseline;
  private bool _stopRequested, _stopTimedOut, _coldDraining, _signalsDisposed;
  private int _state = (int)LogPipelineState.Starting;
  private int _pendingSinceFlush;
  private long _enqueued;
  private long _droppedNormal;
  private long _droppedHigh;
  private ConsumptionSnapshot _consumption = new(0, 0, 0, 0, 0, false, false);
  private long _droppedByBackpressure;
  private int _consumerFailed;
  private int _stopFailed;
  private readonly TimeProvider _time;
  private static readonly TimeSpan StallThreshold = TimeSpan.FromSeconds(60);
  private long? _pendingSince;
  private bool _congested;
  private long _rejectionSerial, _sampledRejections;
  private long _consumerWakeCount;
  private ITimer? _healthTimer;

  internal long ConsumerWakeCountForTests => Interlocked.Read(ref _consumerWakeCount);

  public LogPipeline(Func<IReadOnlyList<LogEvent>, LogBatchWriteResult> writeBatch, LogPipelineOptions? options = null, TimeProvider? timeProvider = null)
  {
    _writeBatch = writeBatch ?? throw new ArgumentNullException(nameof(writeBatch));
    _options = options ?? new LogPipelineOptions();
    _time = timeProvider ?? TimeProvider.System;
    _normalQueue = Channel.CreateBounded<LogEvent>(CreateBoundedOptions(_options.NormalQueueCapacity));
    _highQueue = Channel.CreateBounded<LogEvent>(CreateBoundedOptions(_options.HighQueueCapacity));
  }

  public LogPipelineState State => (LogPipelineState)Volatile.Read(ref _state);

  public int NormalQueueDepth => _normalQueue.Reader.Count;
  public int HighQueueDepth => _highQueue.Reader.Count;
  internal int PendingFlushGenerations
  {
    get { lock (_gate) return (_activeFlush is null ? 0 : 1) + (_nextFlush is null ? 0 : 1); }
  }

  public LogPipelineDiagnostics Diagnostics
  {
    get
    {
      // One immutable consumer partition; producer counters are independent
      // monotonic observations, not a global cross-thread transaction.
      var sample = Volatile.Read(ref _consumption);
      return new(Interlocked.Read(ref _enqueued), Interlocked.Read(ref _droppedNormal),
        Interlocked.Read(ref _droppedHigh), sample.Primary + sample.Fallback, sample.FailedBatches,
        sample.Primary, sample.Fallback, sample.Lost, sample.PrimaryFailures,
        Interlocked.Read(ref _droppedByBackpressure),
        Volatile.Read(ref _consumerFailed) != 0, Volatile.Read(ref _stopFailed) != 0);
    }
  }

  public void RecordBackpressureDrop()
  {
    lock (_gate)
    {
      Interlocked.Increment(ref _droppedByBackpressure);
      CountDrop(LogPriority.Normal);
    }
  }

  /// <summary>内存采样；只有完整采样在无新拒绝且两队列排空时解除当前拥塞。</summary>
  public LogHealthStatus SampleLogHealth(bool completeSample = true)
  {
    lock (_gate)
    {
      var sample = Volatile.Read(ref _consumption);
      if (completeSample)
      {
        if (_sampledRejections == _rejectionSerial && State == LogPipelineState.Running
          && NormalQueueDepth == 0 && HighQueueDepth == 0)
          _congested = false;
        _sampledRejections = _rejectionSerial;
      }
      var stalled = _pendingSince is long since
        && (_processedNormal < _acceptedNormal || _processedHigh < _acceptedHigh)
        && _time.GetElapsedTime(since) >= StallThreshold;
      var code = Volatile.Read(ref _consumerFailed) != 0 || Volatile.Read(ref _stopFailed) != 0 || sample.LastLost
        ? LogHealthCodes.Failed
        : stalled
          ? LogHealthCodes.Degraded
          : State != LogPipelineState.Running || sample.Primary + sample.Fallback == 0
            ? LogHealthCodes.Unknown
            : _congested || sample.LastFallback ? LogHealthCodes.Degraded : LogHealthCodes.Healthy;
      return new(code, _time.GetUtcNow(), sample.Primary, sample.Fallback, sample.Lost,
        Interlocked.Read(ref _droppedNormal), Interlocked.Read(ref _droppedHigh),
        Interlocked.Read(ref _droppedByBackpressure));
    }
  }

  public void Start()
  {
    lock (_gate)
    {
      if (State != LogPipelineState.Starting) return;
      if (_coldDraining) throw new InvalidOperationException("A cold flush owns the reader.");
      Volatile.Write(ref _state, (int)LogPipelineState.Running);
      _consumerTask = Task.Run(ConsumeLoopAsync);
    }
  }

  public bool TryEnqueue(LogPriority priority, LogEvent logEvent)
  {
    lock (_gate)
    {
      if (State is LogPipelineState.Flushing or LogPipelineState.Stopped)
      {
        CountDrop(priority);
        return false;
      }
      var queue = priority == LogPriority.High ? _highQueue : _normalQueue;
      if (queue.Writer.TryWrite(logEvent))
      {
        if (priority == LogPriority.High) _acceptedHigh++;
        else _acceptedNormal++;
        _pendingSince ??= _time.GetTimestamp();
        Interlocked.Increment(ref _enqueued);
        var pending = ++_pendingSinceFlush;
        if (pending == 1 || pending >= _options.MaxBatchSize) SignalConsumer();
        return true;
      }
      CountDrop(priority);
      return false;
    }
  }

  public async Task<bool> FlushAsync(CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    Task<bool>? confirmation = null;
    lock (_gate)
    {
      // Async flush never executes a cold writer on its caller. Starting the
      // existing single consumer also coalesces concurrent cold requests.
      if (_consumerTask is null && !_coldDraining && !_stopRequested)
      {
        Volatile.Write(ref _state, (int)LogPipelineState.Running);
        _consumerTask = Task.Run(ConsumeLoopAsync);
      }
      if (_consumerTask is not null)
      {
        if (_stopRequested) confirmation = _consumerTask;
        else if (_consumerTask.IsCompleted) return false;
        else if (_processedNormal >= _acceptedNormal && _processedHigh >= _acceptedHigh)
          return Volatile.Read(ref _consumerFailed) == 0;
        else
        {
          if (_activeFlush is null)
            _activeFlush = NewGeneration();
          else if (_activeFlush.Normal < _acceptedNormal || _activeFlush.High < _acceptedHigh)
          {
            _nextFlush ??= NewGeneration();
            // Next is coalesced while pending, then frozen when promoted.
            _nextFlush.Normal = _acceptedNormal;
            _nextFlush.High = _acceptedHigh;
          }
          confirmation = (_nextFlush ?? _activeFlush).Completion.Task;
          SignalConsumer();
        }
      }
    }
    if (confirmation is null) return false; // A synchronous cold reader owns it.
    try
    {
      return await confirmation.WaitAsync(TimeSpan.FromMilliseconds(_options.ShutdownTimeoutMs), cancellationToken)
        .ConfigureAwait(false);
    }
    catch (TimeoutException) { return false; }
  }

  public void StartHealthReporting(LogPipelineHealth health, TimeSpan interval)
  {
    StopHealthReporting();
    // 与管线其余计时共用注入的 TimeProvider：先以停用状态创建，登记后再启用。
    var timer = _time.CreateTimer(_ =>
    {
      if (State != LogPipelineState.Running)
        return;
      try
      {
        var snapshot = health.TakeSnapshot(this);
        var logEvent = health.CreateHealthEvent(snapshot);
        if (State == LogPipelineState.Running)
          TryEnqueue(LogPriority.High, logEvent);
      }
      catch
      {
        // 健康报告异常绝不影响管线主路径
      }
    }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    var previous = Interlocked.Exchange(ref _healthTimer, timer);
    DisposeHealthTimer(previous);
    timer.Change(interval, interval);
  }

  public void StopHealthReporting()
  {
    var timer = Interlocked.Exchange(ref _healthTimer, null);
    DisposeHealthTimer(timer);
  }

  private static void DisposeHealthTimer(ITimer? timer)
  {
    if (timer is null) return;
    try { timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); } catch { /* 忽略停用竞争 */ }
    try { timer.Dispose(); } catch { /* 忽略重复释放竞争 */ }
  }

  public async Task<bool> StopAsync()
  {
    StopHealthReporting();
    Task<bool> consumer;
    lock (_gate)
    {
      if (!_stopRequested)
      {
        _stopRequested = true;
        _stopNormal = _acceptedNormal;
        _stopHigh = _acceptedHigh;
        _stopLostBaseline = Volatile.Read(ref _consumption).Lost;
        Volatile.Write(ref _state, (int)LogPipelineState.Flushing);
        _normalQueue.Writer.TryComplete();
        _highQueue.Writer.TryComplete();
      }
      // A synchronous test reader can finish late, just like a blocked writer.
      // Transfer ownership through one shared completion, without polling or
      // creating a second reader while its callback is still executing.
      var coldRelease = _coldReleased?.Task ?? Task.CompletedTask;
      consumer = _consumerTask ??= Task.Run(async () =>
      {
        await coldRelease.ConfigureAwait(false);
        return await ConsumeLoopAsync().ConfigureAwait(false);
      });
      SignalConsumer();
    }
    try
    {
      var confirmed = await consumer.WaitAsync(TimeSpan.FromMilliseconds(_options.ShutdownTimeoutMs)).ConfigureAwait(false);
      lock (_gate)
      {
        var success = confirmed && !_stopTimedOut;
        if (!success) Volatile.Write(ref _stopFailed, 1);
        return success;
      }
    }
    catch (TimeoutException)
    {
      lock (_gate)
      {
        _stopTimedOut = true;
        Volatile.Write(ref _stopFailed, 1);
        Volatile.Write(ref _state, (int)LogPipelineState.Stopped);
      }
      // A late callback retains ownership of the signal until its task exits.
      return false;
    }
    catch
    {
      Volatile.Write(ref _consumerFailed, 1);
      Volatile.Write(ref _stopFailed, 1);
      return false;
    }
  }

  public bool FlushOnce()
  {
    long normal, high;
    lock (_gate)
    {
      if (_coldDraining || _consumerTask is { IsCompleted: false }) return false;
      _coldDraining = true;
      _coldReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
      normal = _acceptedNormal;
      high = _acceptedHigh;
    }
    try
    {
      var allOk = true;
      var batch = new List<LogEvent>(_options.MaxBatchSize);
      while (_processedNormal < normal || _processedHigh < high)
      {
        batch.Clear();
        TryFillBatch(normal, high, batch, out var normals, out var highs);
        if (batch.Count == 0) return false;
        allOk &= WriteBatch(batch, normals, highs);
      }
      return allOk;
    }
    finally
    {
      lock (_gate)
      {
        _coldDraining = false;
        _coldReleased!.TrySetResult();
        _coldReleased = null;
      }
    }
  }

  private bool WriteBatch(IReadOnlyList<LogEvent> batch, int normals, int highs)
  {
    LogBatchWriteResult result;
    try
    {
      result = _writeBatch(batch);
      if (!result.IsValidFor(batch.Count))
        throw new InvalidOperationException("Invalid log batch partition.");
    }
    catch
    {
      Volatile.Write(ref _consumerFailed, 1);
      result = LogBatchWriteResult.Failed(batch.Count);
    }
    lock (_gate)
    {
      // Partition and processed watermarks commit together. Otherwise Flush
      // can mistake a still-pending batch's loss for pre-request history.
      var old = Volatile.Read(ref _consumption);
      Volatile.Write(ref _consumption, new(old.Primary + result.PrimaryWritten,
        old.Fallback + result.FallbackWritten, old.Lost + result.Lost,
        old.FailedBatches + (result.Lost > 0 ? 1 : 0),
        old.PrimaryFailures + (result.PrimaryAttemptFailed ? 1 : 0),
        result.FallbackWritten > 0, result.Lost > 0));
      _processedNormal += normals;
      _processedHigh += highs;
      _pendingSince = _processedNormal < _acceptedNormal || _processedHigh < _acceptedHigh
        ? _time.GetTimestamp()
        : null;
    }
    return result.FullyPersisted;
  }

  private async Task<bool> ConsumeLoopAsync()
  {
    try
    {
      var batch = new List<LogEvent>(_options.MaxBatchSize);
      while (true)
      {
        bool hasPending;
        bool immediate;
        lock (_gate)
        {
          CompleteReadyGeneration();
          if (_stopRequested && _processedNormal >= _stopNormal && _processedHigh >= _stopHigh)
            return Volatile.Read(ref _consumerFailed) == 0
              && Volatile.Read(ref _consumption).Lost == _stopLostBaseline && !_stopTimedOut;
          hasPending = _processedNormal < _acceptedNormal || _processedHigh < _acceptedHigh;
          immediate = _stopRequested || _activeFlush is not null || _pendingSinceFlush >= _options.MaxBatchSize;
        }

        if (!immediate)
        {
          if (!hasPending)
          {
            // Idle wait: zero periodic wakeups and zero allocations while queues are empty.
            await _wakeSignal.WaitAsync().ConfigureAwait(false);
            Interlocked.Increment(ref _consumerWakeCount);
            lock (_gate)
            {
              hasPending = _processedNormal < _acceptedNormal || _processedHigh < _acceptedHigh;
              immediate = _stopRequested || _activeFlush is not null || _pendingSinceFlush >= _options.MaxBatchSize;
            }
            if (!immediate && hasPending)
            {
              await _wakeSignal.WaitAsync(TimeSpan.FromMilliseconds(_options.FlushIntervalMs)).ConfigureAwait(false);
              Interlocked.Increment(ref _consumerWakeCount);
            }
          }
          else
          {
            await _wakeSignal.WaitAsync(TimeSpan.FromMilliseconds(_options.FlushIntervalMs)).ConfigureAwait(false);
            Interlocked.Increment(ref _consumerWakeCount);
          }
        }

        while (true)
        {
          long normal, high;
          lock (_gate)
          {
            CompleteReadyGeneration();
            if (_stopRequested && _processedNormal >= _stopNormal && _processedHigh >= _stopHigh)
              return Volatile.Read(ref _consumerFailed) == 0
                && Volatile.Read(ref _consumption).Lost == _stopLostBaseline && !_stopTimedOut;
            normal = _activeFlush?.Normal ?? (_stopRequested ? _stopNormal : _acceptedNormal);
            high = _activeFlush?.High ?? (_stopRequested ? _stopHigh : _acceptedHigh);
            _pendingSinceFlush = 0;
          }
          batch.Clear();
          TryFillBatch(normal, high, batch, out var normals, out var highs);
          if (batch.Count == 0) break;
          WriteBatch(batch, normals, highs);
        }
      }
    }
    catch
    {
      Volatile.Write(ref _consumerFailed, 1);
      return false;
    }
    finally
    {
      StopHealthReporting();
      lock (_gate)
      {
        Volatile.Write(ref _state, (int)LogPipelineState.Stopped);
        _activeFlush?.Completion.TrySetResult(false);
        _nextFlush?.Completion.TrySetResult(false);
        _activeFlush = _nextFlush = null;
        _signalsDisposed = true;
        _wakeSignal.Dispose();
      }
    }
  }

  private FlushGeneration NewGeneration() => new(_acceptedNormal, _acceptedHigh, Volatile.Read(ref _consumption).Lost);

  private void CompleteReadyGeneration()
  {
    while (_activeFlush is { } generation
      && _processedNormal >= generation.Normal && _processedHigh >= generation.High)
    {
      generation.Completion.TrySetResult(Volatile.Read(ref _consumerFailed) == 0
        && Volatile.Read(ref _consumption).Lost == generation.LostBaseline);
      _activeFlush = _nextFlush;
      _nextFlush = null;
    }
  }

  private void SignalConsumer()
  {
    if (_signalsDisposed) return;
    try { _wakeSignal.Release(); }
    catch (SemaphoreFullException) { /* Wake already pending; signal is coalesced. */ }
  }

  private void CountDrop(LogPriority priority)
  {
    _congested = true;
    _rejectionSerial++;
    if (priority == LogPriority.High) Interlocked.Increment(ref _droppedHigh);
    else Interlocked.Increment(ref _droppedNormal);
  }

  private void TryFillBatch(long normalWatermark, long highWatermark, List<LogEvent> batch, out int normals, out int highs)
  {
    normals = highs = 0;
    while (batch.Count < _options.MaxBatchSize && _processedHigh + highs < highWatermark && _highQueue.Reader.TryRead(out var high))
    {
      batch.Add(high);
      highs++;
    }
    while (batch.Count < _options.MaxBatchSize && _processedNormal + normals < normalWatermark && _normalQueue.Reader.TryRead(out var normal))
    {
      batch.Add(normal);
      normals++;
    }
  }

  private static BoundedChannelOptions CreateBoundedOptions(int capacity) => new(capacity)
  {
    FullMode = BoundedChannelFullMode.Wait,
    SingleReader = true,
    SingleWriter = false,
  };

  private sealed record ConsumptionSnapshot(long Primary, long Fallback, long Lost,
    long FailedBatches, long PrimaryFailures, bool LastFallback, bool LastLost);

  private sealed class FlushGeneration(long normal, long high, long lostBaseline)
  {
    public long Normal = normal;
    public long High = high;
    public readonly long LostBaseline = lostBaseline;
    public readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }
}
