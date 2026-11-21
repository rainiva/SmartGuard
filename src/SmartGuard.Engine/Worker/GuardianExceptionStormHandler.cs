using SmartGuard.Configuration;
using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine.Worker;

internal sealed class GuardianExceptionStormHandler
{
  private readonly Dictionary<string, int> _exceptionCounts = new();
  private readonly GuardianLoopIterationState _iterationState;
  private readonly Action<GuardConfig, LogLevel, string> _writeLog;
  private readonly TimeProvider _time;
  private long? _exceptionWindowStart;

  internal GuardianExceptionStormHandler(
    GuardianLoopIterationState iterationState,
    Action<GuardConfig, LogLevel, string> writeLog,
    TimeProvider? timeProvider = null)
  {
    _iterationState = iterationState;
    _writeLog = writeLog;
    _time = timeProvider ?? TimeProvider.System;
  }

  internal void TrackAndLogException(Exception ex, GuardConfig config)
  {
    const int threshold = 5;
    var interval = Math.Clamp(config.CheckIntervalSec, 5, GuardConfigValidator.MaxCheckIntervalSec);
    var windowSeconds = Math.Max(120, interval * threshold + 60);
    var key = ex.GetType().Name;
    var now = _time.GetTimestamp();
    if (_exceptionWindowStart is null || _time.GetElapsedTime(_exceptionWindowStart.Value, now) > TimeSpan.FromSeconds(windowSeconds))
    {
      _exceptionWindowStart = now;
      _exceptionCounts.Clear();
    }

    _exceptionCounts[key] = _exceptionCounts.GetValueOrDefault(key) + 1;
    var count = _exceptionCounts[key];
    var suffix = count >= threshold
      ? $" (同类异常 {count} 次，将重新初始化状态以恢复)"
      : string.Empty;
    _writeLog(config, LogLevel.Error, ExceptionFormatter.Format(ex) + suffix);
    if (count >= threshold)
    {
      _iterationState.LastKnownGuid = null;
      _iterationState.LastBrightness = null;
      _iterationState.ScriptJustSwitched = false;
      _iterationState.LastLoggedExternalPlanGuid = null;
      _iterationState.LastForegroundAdmitted = null;
      _exceptionWindowStart = null;
      _exceptionCounts.Clear();
    }
  }
}
