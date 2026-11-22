namespace SmartGuard.Configuration;

public static class SettingsSaveCoordinator
{
  internal static Action<bool, string>? AutoStartOverrideForTests { get; set; }

  public static void Save(GuardConfig newConfig, GuardConfig previous, string root, GuardConfigRepository repository)
  {
    var pauseMsg = PauseGuardMessages.GetLogMessage(previous.Paused, newConfig.Paused);
    try
    {
      repository.SavePreservingUnchangedExternalFields(newConfig, previous);
    }
    catch
    {
      repository.AppendMutationFailureLog(root, SmartGuardPaths.StartupLogFile(root));
      throw;
    }
    if (pauseMsg is not null)
      repository.AppendInfoLog(pauseMsg + "（配置已保存）", root, SmartGuardPaths.StartupLogFile(root));

    var oldPaths = GuardConfigValidator.NormalizeProgramPaths(previous.ForegroundProgramPaths);
    var newPaths = GuardConfigValidator.NormalizeProgramPaths(newConfig.ForegroundProgramPaths);
    if (previous.ForegroundRestrictionEnabled != newConfig.ForegroundRestrictionEnabled
      || previous.ForegroundObservationSec != newConfig.ForegroundObservationSec
      || !oldPaths.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(newPaths))
      repository.AppendInfoLog(
        newConfig.ForegroundRestrictionEnabled
          ? $"规则已保存：仅在名单程序前台时自动调整（{newPaths.Count} 个程序，退出观察 {newConfig.ForegroundObservationSec} 秒）"
          : $"规则已保存：不限程序，按使用情况自动调整（退出观察 {newConfig.ForegroundObservationSec} 秒）",
        root, SmartGuardPaths.StartupLogFile(root));

    if (AutoStartService.NeedsUpdate(newConfig.AutoStartEnabled, previous.AutoStartEnabled))
    {
      // Configuration is already committed. A later system-task failure must
      // not be diagnosed as a rollback or an unpublished configuration.
      try { (AutoStartOverrideForTests ?? AutoStartService.SetEnabled)(newConfig.AutoStartEnabled, root); }
      catch (Exception ex) { throw new InvalidOperationException("配置已保存，但开机自启同步失败", ex); }
    }
  }
}
