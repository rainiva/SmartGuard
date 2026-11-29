namespace SmartGuard.Configuration;

public static class ConfigFileWatcher
{
  public static FileSystemWatcher? Watch(string path, Action onChanged)
  {
    var dir = Path.GetDirectoryName(path);
    var fileName = Path.GetFileName(path);
    if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName) || !Directory.Exists(dir))
      return null;

    var watcher = new FileSystemWatcher(dir, fileName)
    {
      NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
    };
    void SafeNotify()
    {
      try { onChanged(); }
      catch { /* Watcher callbacks run on IOCP threads; isolate failures. */ }
    }
    FileSystemEventHandler handler = (_, _) => SafeNotify();
    watcher.Changed += handler;
    watcher.Created += handler;
    watcher.Deleted += handler;
    watcher.Renamed += (_, _) => SafeNotify();
    watcher.Error += (_, _) => SafeNotify();
    watcher.EnableRaisingEvents = true;
    return watcher;
  }
}
