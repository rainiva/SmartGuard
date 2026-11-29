using System.Text.Json;
using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine.Worker;

/// <summary>
/// ENGINE-INV-EXIT-ATTRIBUTION：请求式停止写退出标记（原因由取消方登记），启动时在首次发布前
/// 对照上次 status 的 enginePid 归因并记录一次 <c>PreviousRunExited</c>。归因只做诊断，失败不影响守护循环。
/// </summary>
public sealed partial class GuardianLoop
{
  private string? _stopReason;
  private string? _stopChannelFailure;

  /// <summary>Records why the loop is about to be cancelled; the stop path writes it into the exit marker.</summary>
  internal void NoteStopReason(string reason) => Volatile.Write(ref _stopReason, reason);

  /// <summary>Set before <see cref="RunAsync"/> when the stop event could not be owned; logged once at startup.</summary>
  internal void NoteStopChannelUnavailable(string? failure) => _stopChannelFailure = failure ?? "原因未知";

  private void LogStopChannelUnavailable(GuardConfig? config)
  {
    if (_stopChannelFailure is { } failure)
      WriteLog(config, LogLevel.Warn, $"停止通道不可用（{failure}），停止时将改为强制结束", EventNameRegistry.AppStarted);
  }

  /// <summary>Upper bound for the session-end handler's log flush; Windows may end the session once it returns.</summary>
  internal static readonly TimeSpan SessionEndFlushBudget = TimeSpan.FromSeconds(2);

  /// <summary>
  /// SystemEvents thread, on a session that is really ending: write the marker first (one small file),
  /// then admit one AppStopping and flush within <see cref="SessionEndFlushBudget"/>. The loop is not
  /// cancelled here, so its own finally never races this flush; the process ends with the session.
  /// </summary>
  internal void HandleSessionEnded()
  {
    NoteStopReason(EngineExitReasons.SessionEnding);
    WriteExitMarker();
    try
    {
      EnqueueLog(LogLevel.Info, EngineLogEvents.Create(LogLevel.Info, EventNameRegistry.AppStopping,
        "系统正在注销或关机，守护服务即将结束", properties: new Dictionary<string, JsonElement>
        {
          ["stopReason"] = JsonSerializer.SerializeToElement(EngineExitReasons.SessionEnding),
        }));
      _logPipeline.FlushAsync().Wait(SessionEndFlushBudget);
    }
    catch
    {
      // The marker is already durable; a lost flush must never block the end of the session.
    }
  }

  /// <summary>Startup diagnostics, then the session-end subscription owned by the loop for its lifetime.</summary>
  private IDisposable StartExitLifecycle(GuardConfig? config)
  {
    LogLifecycleDiagnostics(config);
    var listener = SessionEndListener.Create(HandleSessionEnded);
    if (listener.FailureReason is { } failure)
      WriteLog(config, LogLevel.Warn, $"注销/关机通知不可用（{failure}），关机后将无法确认正常退出", EventNameRegistry.AppStarted);
    return listener;
  }

  private void WriteExitMarker()
    => EngineExitRecord.TryWrite(SmartGuardPaths.EngineExitMarkerFile(_rootPath), Environment.ProcessId,
      Volatile.Read(ref _stopReason) ?? EngineExitReasons.Cancelled, _observationTime.GetUtcNow());

  private void LogLifecycleDiagnostics(GuardConfig? config)
  {
    LogStopChannelUnavailable(config);
    try
    {
      var previousPid = StatusJsonReader.TryRead(_statusPath)?.enginePid;
      var exit = EngineExitRecord.Classify(SmartGuardPaths.EngineExitMarkerFile(_rootPath), previousPid);
      if (exit.Kind == PreviousRunExitKind.None) return;
      var clean = exit.Kind == PreviousRunExitKind.Clean;
      var properties = new Dictionary<string, JsonElement>
      {
        ["previousPid"] = JsonSerializer.SerializeToElement(exit.PreviousPid),
        ["exitKind"] = JsonSerializer.SerializeToElement(clean ? "clean" : "unclean"),
      };
      if (exit.Reason is { } reason) properties["stopReason"] = JsonSerializer.SerializeToElement(reason);
      if (exit.StoppedAtUtc is { } at) properties["stoppedAtUtc"] = JsonSerializer.SerializeToElement(at);
      WriteLog(config, clean ? LogLevel.Info : LogLevel.Warn,
        clean
          ? $"上次守护服务已正常停止（{EngineExitReasons.Describe(exit.Reason)}）"
          : "上次守护服务未正常停止（可能崩溃、被强制结束或断电）",
        EventNameRegistry.PreviousRunExited, properties: properties);
    }
    catch
    {
      // Attribution is diagnostic only; it can never delay or stop the guardian loop.
    }
  }
}
