using System.Text.Json;
using SmartGuard.Configuration;
using SmartGuard.Engine.Domain;
using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine.Worker;

public sealed partial class GuardianLoop
{
  private void ObserveNativeProbe(WmiProbeObservation observation)
  {
    var level = observation.Recovered || observation.FailureKind == "unavailable" ? LogLevel.Info : LogLevel.Warn;
    // A probe failure must not perform another configuration read or disk write.
    // The existing consumer owns persistence, fallback and the crash-ring boundary.
    if (LogLevelFilter.ShouldWrite(level, CaptureLogSettings(null).MinimumLevel))
      EnqueueLog(level, CreateNativeProbeEvent(observation));
  }

  internal static LogEvent CreateNativeProbeEvent(WmiProbeObservation observation)
  {
    var label = observation.Operation switch
    {
      "brightness-read" => "亮度读取", "brightness-write" => "亮度写入", "brightness-restore" => "亮度恢复流程",
      "battery-read" => "电池补充探测", "plan-catalog" => "电源计划名称加载",
      "plan-read" => "当前电源计划读取", "plan-apply" => "电源计划切换命令执行",
      "plan-brightness-ac" => "插电亮度同步", "plan-brightness-dc" => "电池亮度同步",
      "process-cleanup" => "子进程清理确认",
      _ => "系统探测",
    };
    var degradation = observation.Operation switch
    {
      "brightness-read" => "亮度暂不可用，继续守护",
      "brightness-write" => "亮度写入结果无法确认，不自动重发超时操作",
      "brightness-restore" => "停止本次亮度恢复，继续确认当前计划",
      "battery-read" => "保留系统原生供电状态，不依赖失败的 WMI 补充",
      "plan-catalog" => "使用已有计划名称，继续守护",
      "plan-brightness-ac" or "plan-brightness-dc" => "跳过本次可选亮度同步",
      "process-cleanup" => "已恢复启动新的探测进程",
      _ => "本次计划操作结果无法确认，等待下一轮重试",
    };
    var failureLabel = observation.FailureKind switch
    {
      "timed-out" => "超时",
      "cancelled" => "已取消",
      "call-pending" => "上次调用尚未结束",
      "api-error" => "接口错误",
      "unavailable" => "不可用",
      "cleanup-pending" => "上次探测进程尚未退出",
      "cleanup-unconfirmed" => "进程清理未确认",
      "invalid-parameter" => "参数已修正",
      _ => observation.FailureKind,
    };
    var schemeApi = observation.Operation is "plan-read" or "plan-apply" or "plan-brightness-ac" or "plan-brightness-dc" or "plan-catalog";
    var cleanup = schemeApi
      ? observation.FailureKind is "timed-out" or "call-pending"
        ? "电源服务调用仍在进行，期间不发起新调用，返回后自动恢复"
        : observation.Win32Error is int code ? $"电源服务返回错误码 {code}" : "电源服务调用失败"
      : observation.FailureKind == "cleanup-pending"
        ? $"上次 WMI 探测进程清理未确认（{observation.PendingCleanupEvidence ?? "unknown"}），本次未启动"
        : observation.TerminationConfirmed ? "探测进程已退出"
        : $"探测进程清理未确认（{observation.CleanupEvidence ?? "unknown"}），暂停启动新探测，确认其退出后自动恢复";
    var suppressedSuffix = observation.SuppressedCount > 0
      ? observation.Recovered
        ? $"（此前省略 {observation.SuppressedCount} 次同类异常）"
        : $"（期间省略 {observation.SuppressedCount} 次同类提示）"
      : string.Empty;
    var message = observation.Recovered
      ? observation.Operation == "process-cleanup"
        ? $"探测进程清理已确认，上次未确认的 WMI 进程已退出，已恢复启动新的探测进程（暂停 {observation.ElapsedMilliseconds}ms）"
        : observation.Operation == "plan-apply"
          ? $"电源计划切换命令执行已恢复{suppressedSuffix}"
          : $"{label}已恢复正常{suppressedSuffix}"
      : $"{label}{(observation.FailureKind == "cancelled" ? "已取消" : "异常")}（{failureLabel}，耗时 {observation.ElapsedMilliseconds}ms / 上限 {observation.BudgetMilliseconds}ms）：{degradation}；{cleanup}{suppressedSuffix}";
    var properties = new Dictionary<string, JsonElement>
    {
      ["operation"] = JsonSerializer.SerializeToElement(observation.Operation),
      ["failureKind"] = JsonSerializer.SerializeToElement(observation.FailureKind),
      ["elapsedMs"] = JsonSerializer.SerializeToElement(observation.ElapsedMilliseconds),
      ["budgetMs"] = JsonSerializer.SerializeToElement(observation.BudgetMilliseconds),
      ["terminationConfirmed"] = JsonSerializer.SerializeToElement(observation.TerminationConfirmed),
      ["exitCode"] = JsonSerializer.SerializeToElement(observation.ExitCode),
      ["suppressedCount"] = JsonSerializer.SerializeToElement(observation.SuppressedCount),
      ["recovered"] = JsonSerializer.SerializeToElement(observation.Recovered),
      ["recoveryScope"] = JsonSerializer.SerializeToElement(observation.Operation switch
      {
        "plan-apply" => "command-execution",
        "process-cleanup" => "process-cleanup",
        _ => "probe",
      }),
      ["actionResult"] = JsonSerializer.SerializeToElement(observation.Recovered ? "probe-recovered" : "unconfirmed"),
      ["degradation"] = JsonSerializer.SerializeToElement(degradation),
    };
    if (observation.Win32Error is int win32Error)
      properties["win32Error"] = JsonSerializer.SerializeToElement(win32Error);
    if (observation.CleanupEvidence is { } cleanupEvidence)
      properties["cleanupEvidence"] = JsonSerializer.SerializeToElement(cleanupEvidence);
    if (observation.PendingCleanupEvidence is { } pendingEvidence)
      properties["pendingCleanupEvidence"] = JsonSerializer.SerializeToElement(pendingEvidence);
    return EngineLogEvents.Create(
      observation.Recovered || observation.FailureKind == "unavailable" ? LogLevel.Info : LogLevel.Warn,
      observation.Recovered ? EventNameRegistry.NativeProbeRecovered : EventNameRegistry.NativeProbeFailed,
      message, OperationIdContext.Current, TraceIdContext.Current, properties: properties);
  }
}
