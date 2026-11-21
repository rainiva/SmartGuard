namespace SmartGuard.Tray;

internal sealed class StatusFileWatcher : IDisposable
{
  private readonly FileSystemWatcher _watcher;
  private readonly Action _onChanged;
  private long _lastFireTick = long.MinValue;

  public StatusFileWatcher(string statusPath, Action onChanged)
  {
    _onChanged = onChanged;
    var directory = Path.GetDirectoryName(statusPath);
    var fileName = Path.GetFileName(statusPath);
    if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(fileName) || !Directory.Exists(directory))
    {
      _watcher = new FileSystemWatcher { EnableRaisingEvents = false };
      return;
    }

    _watcher = new FileSystemWatcher(directory, fileName)
    {
      NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
      EnableRaisingEvents = false,
    };
    _watcher.Changed += OnChanged;
    _watcher.Created += OnChanged;
    _watcher.Renamed += OnChanged;
    _watcher.Error += (_, _) => OnChanged(_watcher, new FileSystemEventArgs(WatcherChangeTypes.Changed, directory, fileName));
    _watcher.EnableRaisingEvents = true;
  }

  private void OnChanged(object sender, FileSystemEventArgs e)
  {
    var now = Environment.TickCount64;
    var previous = Volatile.Read(ref _lastFireTick);
    if (previous != long.MinValue && now - previous < 250) return;
    if (Interlocked.CompareExchange(ref _lastFireTick, now, previous) != previous) return;
    try { _onChanged(); }
    catch { /* Watcher callbacks run on IOCP threads; isolate shutdown races. */ }
  }

  public void Dispose()
  {
    _watcher.EnableRaisingEvents = false;
    _watcher.Dispose();
  }
}
