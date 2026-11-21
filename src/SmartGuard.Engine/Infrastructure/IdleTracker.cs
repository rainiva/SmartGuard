namespace SmartGuard.Engine.Infrastructure;

public sealed class IdleTracker
{
  private readonly TimeProvider _timeProvider;
  private long _lastSampleTimestamp;
  private long _epochStartTimestamp;
  private uint _epochBaseSeconds;
  private uint _effectiveIdleSeconds;
  private uint _previousApiIdle;
  private bool _hasPreviousApiIdle;
  private bool _seeded;
  private bool _resumeResetPending;
  private bool _awaitingPostResumeActivity;

  public IdleTracker(TimeProvider? timeProvider = null)
  {
    _timeProvider = timeProvider ?? TimeProvider.System;
  }

  public uint Sample(Func<uint> readApiIdle)
  {
    ArgumentNullException.ThrowIfNull(readApiIdle);
    var apiIdle = readApiIdle();
    var now = _timeProvider.GetTimestamp();

    if (!_seeded)
    {
      if (_resumeResetPending)
      {
        _effectiveIdleSeconds = 0u;
        _epochBaseSeconds = 0u;
        _resumeResetPending = false;
        _awaitingPostResumeActivity = true;
      }
      else
      {
        _effectiveIdleSeconds = apiIdle;
        _epochBaseSeconds = apiIdle;
        _awaitingPostResumeActivity = false;
      }
      _epochStartTimestamp = now;
      _seeded = true;
    }
    else
    {
      var elapsedSinceLast = ToWholeSeconds(_timeProvider.GetElapsedTime(_lastSampleTimestamp, now));
      var monotonic = SaturatingAdd(_epochBaseSeconds, ToWholeSeconds(_timeProvider.GetElapsedTime(_epochStartTimestamp, now)));
      var userActive = _hasPreviousApiIdle
        ? IsUserActivity(apiIdle, _previousApiIdle, elapsedSinceLast)
        : apiIdle <= 2 || (!_awaitingPostResumeActivity && monotonic > apiIdle && monotonic - apiIdle > 5);

      if (userActive)
      {
        _awaitingPostResumeActivity = false;
        _effectiveIdleSeconds = apiIdle;
        _epochBaseSeconds = apiIdle;
        _epochStartTimestamp = now;
      }
      else if (_awaitingPostResumeActivity)
      {
        _effectiveIdleSeconds = monotonic;
      }
      else if (apiIdle > monotonic)
      {
        _effectiveIdleSeconds = apiIdle;
        _epochBaseSeconds = apiIdle;
        _epochStartTimestamp = now;
      }
      else
      {
        _effectiveIdleSeconds = monotonic;
      }
    }

    _previousApiIdle = apiIdle;
    _hasPreviousApiIdle = true;
    _lastSampleTimestamp = now;
    return _effectiveIdleSeconds;
  }

  public uint SampleUnavailable()
  {
    var now = _timeProvider.GetTimestamp();
    if (!_seeded)
    {
      _effectiveIdleSeconds = 0u;
      _epochBaseSeconds = 0u;
      _epochStartTimestamp = now;
      _resumeResetPending = false;
      _seeded = true;
    }
    else
    {
      _effectiveIdleSeconds = SaturatingAdd(
        _epochBaseSeconds,
        ToWholeSeconds(_timeProvider.GetElapsedTime(_epochStartTimestamp, now)));
    }

    _hasPreviousApiIdle = false;
    _lastSampleTimestamp = now;
    return _effectiveIdleSeconds;
  }

  public void ResetAfterResume()
  {
    _seeded = false;
    _resumeResetPending = true;
    _awaitingPostResumeActivity = true;
    _hasPreviousApiIdle = false;
  }

  public static bool IsUserActivity(uint apiIdle, uint previousApiIdle)
  {
    if (apiIdle <= 2) return true;
    return previousApiIdle > apiIdle && previousApiIdle - apiIdle > 5;
  }

  public static bool IsUserActivity(uint apiIdle, uint previousApiIdle, uint elapsedSeconds)
  {
    if (IsUserActivity(apiIdle, previousApiIdle))
      return true;

    var expected = SaturatingAdd(previousApiIdle, elapsedSeconds);
    if (expected <= apiIdle || expected - apiIdle <= 5)
      return false;

    if (apiIdle < previousApiIdle)
      return true;

    return apiIdle < elapsedSeconds && previousApiIdle < 60 && apiIdle < 60;
  }

  private static uint ToWholeSeconds(TimeSpan elapsed)
    => elapsed <= TimeSpan.Zero ? 0u : (uint)Math.Min(uint.MaxValue, elapsed.TotalSeconds);

  private static uint SaturatingAdd(uint left, uint right)
    => uint.MaxValue - left < right ? uint.MaxValue : left + right;
}
