namespace SmartGuard.Configuration;

public static class ManualHighPerformanceMessages
{
  public static string FormatApplied(DateTime until)
    => $"已手动开启高性能模式，持续至 {until:yyyy-MM-dd HH:mm}";

  public static string FormatActivationDeferred(string failure)
    => $"已手动开启高性能模式，立即切换未完成（{failure}），将在下一轮重试";
}
