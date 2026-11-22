namespace SmartGuard.Engine.Infrastructure;

public static class PowerEventFormatter
{
  public static string FormatMessage(bool isOnAc) =>
    isOnAc ? "已接通电源，立即重新评估" : "已切为电池供电，立即重新评估";
}
