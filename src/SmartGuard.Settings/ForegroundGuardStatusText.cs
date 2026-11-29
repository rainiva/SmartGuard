using SmartGuard.Contracts;

namespace SmartGuard.Settings;

/// <summary>
/// Settings 侧自动守护状态文案：guardSource/guardReason 稳定代码（真源 =
/// <see cref="GuardStatusCodes"/>）→ 展示文案；文案只在 UI 层维护，Engine 不携带。
/// 状态缺失、时间戳过期或代码未登记一律显示"状态未知"，不得显示确定的正在守护；
/// 新鲜度判定与 Tray 共享 <see cref="GuardStatusFreshness"/>，不建立第二套上界；
/// 读取只经 StatusJsonReader 共享链，不建立第二套状态解析。
/// </summary>
internal static class ForegroundGuardStatusText
{
  /// <summary>状态新鲜度保守上界（真源 = <see cref="GuardStatusFreshness.MaxAge"/>，Tray 共享同一判定）。</summary>
  internal static readonly TimeSpan MaxStatusAge = GuardStatusFreshness.MaxAge;

  internal const string UnknownText = "状态未知";

  public static string Describe(StatusPayload? status, DateTimeOffset? nowUtc = null)
  {
    if (status is null || !GuardStatusFreshness.IsFresh(status.timestamp, nowUtc ?? DateTimeOffset.UtcNow))
      return UnknownText;

    if (status.paused)
      return "已暂停";

    if (GuardHealthCodes.IsStalled(status, nowUtc ?? DateTimeOffset.UtcNow))
      return $"守护已停工（自 {status.guardHealth!.StalledSinceUtc!.Value.ToLocalTime():HH:mm}，{DescribeStallReason(status.guardHealth.LastFailureKind)}）";

    if (!GuardStatusCodes.IsKnownSource(status.guardSource)
      || !GuardStatusCodes.IsKnownReason(status.guardReason))
      return UnknownText;

    return (status.guardSource, status.guardReason) switch
    {
      (GuardStatusCodes.Sources.Manual, GuardStatusCodes.Reasons.ManualActive) => "临时高性能",
      (GuardStatusCodes.Sources.Automatic, GuardStatusCodes.Reasons.PolicySelected) => "守护中",
      (GuardStatusCodes.Sources.Automatic, GuardStatusCodes.Reasons.ForegroundMatched) => "守护中",
      (_, GuardStatusCodes.Reasons.ForegroundListEmpty) => "添加程序后生效",
      (_, GuardStatusCodes.Reasons.ForegroundIdentityUnknown) => "暂时无法识别前台程序",
      (_, GuardStatusCodes.Reasons.WaitingForListedProgram) => "等待指定程序",
      (_, GuardStatusCodes.Reasons.ForegroundObservation) => "退出观察中",
      (_, GuardStatusCodes.Reasons.ForegroundProgramPathsInvalid) => "名单配置异常",
      (_, GuardStatusCodes.Reasons.ConfigUnavailable) => "配置不可用",
      (_, GuardStatusCodes.Reasons.ProbeFailed) => "状态探测失败",
      (_, GuardStatusCodes.Reasons.BlockedByLifecycle) => "电源恢复暂缓守护",
      _ => UnknownText,
    };
  }

  // Display text stays in the UI layer, as for guardReason; the stable codes live only in GuardHealthCodes.
  private static string DescribeStallReason(string? kind) => kind switch
  {
    GuardHealthCodes.FailureKinds.CallPending => "电源服务调用一直未返回",
    GuardHealthCodes.FailureKinds.ApiError => "电源服务调用失败",
    GuardHealthCodes.FailureKinds.TimedOut => "电源服务调用超时",
    GuardHealthCodes.FailureKinds.ApplyFailed => "电源计划切换一直失败",
    GuardHealthCodes.FailureKinds.RoundError => "守护轮次持续异常",
    _ => "原因未知",
  };
}
