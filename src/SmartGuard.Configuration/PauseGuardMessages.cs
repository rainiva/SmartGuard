namespace SmartGuard.Configuration;

public static class PauseGuardMessages
{
  public static string? GetLogMessage(bool? previousPaused, bool currentPaused)
  {
    if (previousPaused is null || previousPaused == currentPaused) return null;
    return currentPaused
      ? "已暂停守护"
      : "已恢复守护";
  }
}
