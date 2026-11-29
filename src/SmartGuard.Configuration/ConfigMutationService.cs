namespace SmartGuard.Configuration;

public sealed class ConfigMutationService(GuardConfigRepository repository)
{
  public void SetPaused(bool paused, string root, string fallbackLogPath)
  {
    string? pauseMsg = null;
    try
    {
      repository.ExecuteWithWriteLock(() =>
      {
        var loaded = repository.TryLoadDetailed();
        GuardConfig config;
        if (loaded.IsValid && loaded.Config is { } existing)
          config = existing;
        else if (loaded.FailureKind == "missing")
          config = GuardConfig.CreateDefault(root);
        else
          throw new IOException($"无法读取现有配置文件（{loaded.FailureKind ?? "unknown"}），已拒绝覆盖以保护现有配置。");

        if (config.Paused == paused)
          return;

        // Repository reads may be cached. Mutating that object would expose an
        // unpublished policy even when the atomic file commit fails.
        var updated = GuardConfig.LoadFromJson(System.Text.Json.JsonSerializer.Serialize(config));
        var previousPaused = config.Paused;
        updated.Paused = paused;
        pauseMsg = PauseGuardMessages.GetLogMessage(previousPaused, paused);
        repository.Save(updated);
      });
    }
    catch
    {
      repository.AppendMutationFailureLog(root, fallbackLogPath);
      throw;
    }

    if (pauseMsg is not null)
      repository.AppendInfoLog(pauseMsg + "（配置已保存）", root, fallbackLogPath);
  }

  public void SetManualHighPerformanceUntil(DateTime until)
    => repository.SetManualHighPerformanceUntil(until);
}
