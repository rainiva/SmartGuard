using SmartGuard.Configuration;

namespace SmartGuard.Tray;

internal sealed class TrayDisplaySettingsCache : IDisposable
{
  internal static TimeSpan CacheDuration { get; set; } = TimeSpan.FromSeconds(5);

  private readonly Func<TrayNotificationPreferences> _preferencesLoader;
  private readonly FileSystemWatcher? _configWatcher;
  private long _loadedAtTick = long.MinValue;
  private TrayNotificationPreferences _preferences;

  public TrayDisplaySettingsCache(GuardConfigRepository repository, string root)
    : this(() =>
    {
      var config = repository.LoadOrDefault(root);
      return new TrayNotificationPreferences(config.NotifyOnPlanChange, config.NotifyOnExternalChange);
    })
  {
    var configPath = SmartGuardPaths.ConfigFile(root);
    _configWatcher = ConfigFileWatcher.Watch(configPath, Invalidate);
  }

  public TrayDisplaySettingsCache(
    TrayNotificationPreferences initialPreferences,
    Func<TrayNotificationPreferences> preferencesLoader)
  {
    _preferences = initialPreferences;
    _preferencesLoader = preferencesLoader;
    _loadedAtTick = Environment.TickCount64;
  }

  internal TrayDisplaySettingsCache(Func<TrayNotificationPreferences> preferencesLoader)
  {
    _preferencesLoader = preferencesLoader;
  }

  public bool NotifyOnPlanChange => LoadIfNeeded().NotifyOnPlanChange;

  public bool NotifyOnExternalChange => LoadIfNeeded().NotifyOnExternalChange;

  internal static void ResetForTests()
  {
    CacheDuration = TimeSpan.FromSeconds(5);
  }

  internal void Invalidate() => Volatile.Write(ref _loadedAtTick, long.MinValue);

  public void Dispose()
  {
    if (_configWatcher is null) return;
    try
    {
      _configWatcher.EnableRaisingEvents = false;
      _configWatcher.Dispose();
    }
    catch
    {
      // ignore watcher disposal races
    }
  }

  private TrayNotificationPreferences LoadIfNeeded()
  {
    var nowTick = Environment.TickCount64;
    var loadedAt = Volatile.Read(ref _loadedAtTick);
    if (loadedAt != long.MinValue && nowTick - loadedAt < (long)CacheDuration.TotalMilliseconds)
      return _preferences;

    _preferences = _preferencesLoader();
    Volatile.Write(ref _loadedAtTick, Environment.TickCount64);
    return _preferences;
  }
}
