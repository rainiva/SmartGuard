namespace SmartGuard.Configuration.Tests;

/// <summary>
/// 测试用时钟：时间只在 <see cref="Advance"/> 时前进，定时器回调在 Advance 调用线程上按到期顺序同步触发。
/// 用于替代真实等待，使依赖定时器的行为与线程池调度、机器负载无关。
/// </summary>
internal sealed class ManualTimerTimeProvider : TimeProvider
{
  private readonly object _gate = new();
  private readonly List<ManualTimer> _timers = [];
  private DateTimeOffset _utcNow = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
  private long _ticks;

  public override DateTimeOffset GetUtcNow() { lock (_gate) return _utcNow; }
  public override long GetTimestamp() { lock (_gate) return _ticks; }
  public override long TimestampFrequency => TimeSpan.TicksPerSecond;

  public int ActiveTimerCount
  {
    get { lock (_gate) return _timers.Count(t => t.DueAt is not null); }
  }

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
  {
    var timer = new ManualTimer(this, callback, state);
    lock (_gate) _timers.Add(timer);
    timer.Change(dueTime, period);
    return timer;
  }

  /// <summary>推进时间；途中每个到期的定时器按到期先后触发（周期定时器可多次触发）。</summary>
  public void Advance(TimeSpan delta)
  {
    if (delta < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delta));
    long target;
    lock (_gate) target = _ticks + delta.Ticks;

    while (true)
    {
      ManualTimer? next;
      lock (_gate)
      {
        next = _timers.Where(t => t.DueAt is long due && due <= target).MinBy(t => t.DueAt);
        if (next is null)
        {
          _utcNow = _utcNow.AddTicks(target - _ticks);
          _ticks = target;
          return;
        }
        var due = next.DueAt!.Value;
        _utcNow = _utcNow.AddTicks(due - _ticks);
        _ticks = due;
        next.DueAt = next.Period is long period ? due + period : null;
      }
      next.Fire();
    }
  }

  private sealed class ManualTimer(ManualTimerTimeProvider owner, TimerCallback callback, object? state) : ITimer
  {
    public long? DueAt { get; set; }
    public long? Period { get; private set; }

    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
      lock (owner._gate)
      {
        if (!owner._timers.Contains(this)) return false;
        DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._ticks + Math.Max(0, dueTime.Ticks);
        Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : Math.Max(1, period.Ticks);
        return true;
      }
    }

    public void Fire() => callback(state);

    public void Dispose()
    {
      lock (owner._gate)
      {
        DueAt = null;
        owner._timers.Remove(this);
      }
    }

    public ValueTask DisposeAsync()
    {
      Dispose();
      return ValueTask.CompletedTask;
    }
  }
}
