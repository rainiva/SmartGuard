using SmartGuard.Contracts;

namespace SmartGuard.Engine.Worker;

public static class GuardianLogMessages
{
  public static string FormatHeartbeat(
    string label,
    string planName,
    int idleSeconds,
    int batteryPercent,
    bool isOnAc,
    bool paused,
    int brightness,
    string? guardReason = null,
    Guid? targetPlanGuid = null,
    Guid? actualPlanGuid = null,
    string? foregroundFailureReason = null)
  {
    var pwr = isOnAc ? "插电" : "电池";
    var brightPart = brightness >= 0 ? $"亮度 {brightness}%" : "亮度未知";
    var satisfied = !paused
      && guardReason is GuardStatusCodes.Reasons.PolicySelected
        or GuardStatusCodes.Reasons.ForegroundMatched
        or GuardStatusCodes.Reasons.ManualActive
      && targetPlanGuid is not null
      && actualPlanGuid == targetPlanGuid;
    var statusNote = guardReason switch
    {
      GuardStatusCodes.Reasons.ManualActive => satisfied ? "手动高性能中，符合设置" : "手动高性能中",
      GuardStatusCodes.Reasons.Paused => "守护已暂停",
      GuardStatusCodes.Reasons.WaitingForListedProgram => "未使用名单程序，暂不调整",
      GuardStatusCodes.Reasons.ForegroundObservation => "程序退出观察中，暂不调整",
      GuardStatusCodes.Reasons.ForegroundIdentityUnknown => string.IsNullOrWhiteSpace(foregroundFailureReason)
        ? "暂未识别当前程序，暂不调整"
        : $"暂未识别当前程序：{foregroundFailureReason}，暂不调整",
      GuardStatusCodes.Reasons.ForegroundListEmpty => "程序名单为空，暂不调整",
      GuardStatusCodes.Reasons.ForegroundProgramPathsInvalid => "程序名单配置有误，暂不调整",
      GuardStatusCodes.Reasons.ConfigUnavailable => "无法读取配置，暂不调整",
      GuardStatusCodes.Reasons.ProbeFailed => "无法读取当前计划",
      GuardStatusCodes.Reasons.BlockedByLifecycle => "系统休眠或恢复中，暂不调整",
      _ => paused ? "守护已暂停" : satisfied ? "符合设置" : null,
    };
    var planPart = statusNote is null
      ? $"使用“{planName}”计划"
      : $"使用“{planName}”计划（{statusNote}）";
    return $"当前{label}（空闲 {idleSeconds} 秒），{planPart}，电量 {batteryPercent}%（{pwr}），{brightPart}";
  }

  public static string FormatStatusLabelChange(
    string label,
    int idleSeconds,
    string planName,
    int batteryPercent,
    bool isOnAc,
    int brightness)
  {
    var pwr = isOnAc ? "插电" : "电池";
    var brightPart = brightness >= 0 ? $"亮度 {brightness}%" : "亮度未知";
    return $"状态变为“{label}”（空闲 {idleSeconds} 秒），当前使用“{planName}”计划，电量 {batteryPercent}%（{pwr}），{brightPart}";
  }

  public static string FormatBrightnessChange(int before, int after)
    => $"屏幕亮度 {before}% → {after}%";
}
