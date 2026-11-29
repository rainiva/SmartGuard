namespace SmartGuard.Configuration;

public sealed class LogSourceCatalog
{
  private readonly string? _startupActivePath;
  public LogSourceCatalog(
    string configuredLogPath,
    IReadOnlyList<LogSourceDescriptor> mainHistoryOldestFirst,
    LogSourceDescriptor? startupFallback,
    IReadOnlyList<LogSourceDescriptor>? startupHistoryOldestFirst = null)
  {
    ConfiguredLogPath = configuredLogPath;
    MainHistoryOldestFirst = mainHistoryOldestFirst;
    MainHistoryNewestFirst = mainHistoryOldestFirst.Reverse().ToArray();
    _startupActivePath = startupFallback?.FilePath;
    StartupHistoryOldestFirst = startupHistoryOldestFirst ?? (startupFallback is null ? [] : [startupFallback]);
  }

  public string ConfiguredLogPath { get; }

  public IReadOnlyList<LogSourceDescriptor> MainHistoryOldestFirst { get; }

  public IReadOnlyList<LogSourceDescriptor> MainHistoryNewestFirst { get; }

  public LogSourceDescriptor? StartupFallback
    => StartupHistoryOldestFirst.FirstOrDefault(source => string.Equals(source.FilePath, _startupActivePath, StringComparison.OrdinalIgnoreCase));

  public IReadOnlyList<LogSourceDescriptor> StartupHistoryOldestFirst { get; }

  internal static IReadOnlyList<string> EnumerateSupplementalHistoryPathsNewestFirst(string path)
  {
    var paths = new List<string>();
    if (File.Exists(path)) paths.Add(path);
    try
    {
      var directory = Path.GetDirectoryName(path);
      if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
        paths.AddRange(Directory.EnumerateFiles(directory, Path.GetFileName(path) + ".*.bak")
          .Take(SupplementalLogPolicy.MaintenanceCandidateLimit)
          .Select(candidate => (Path: candidate, Valid: SmartGuardLogWriter.IsSupplementalArchive(path, candidate, out var date, out var seq), Date: date, Seq: seq))
          .Where(item => item.Valid)
          .OrderByDescending(item => item.Date)
          .ThenByDescending(item => item.Seq)
          .ThenByDescending(item => Path.GetFileName(item.Path), StringComparer.OrdinalIgnoreCase)
          .Take(SupplementalLogPolicy.Retention.MaxArchiveFiles)
          .Select(item => item.Path));
    }
    catch { /* Active source remains readable when archives cannot be listed. */ }
    return paths;
  }

  public static LogSourceCatalog Build(string configuredLogPath, string? startupFallbackPath)
  {
    var newestFirstPaths = EnumerateMainHistoryPathsNewestFirst(configuredLogPath);
    var oldestFirst = new List<LogSourceDescriptor>(newestFirstPaths.Count);
    for (var i = newestFirstPaths.Count - 1; i >= 0; i--)
    {
      var path = newestFirstPaths[i];
      var kind = string.Equals(path, configuredLogPath, StringComparison.OrdinalIgnoreCase)
        ? LogSourceKind.Current
        : LogSourceKind.Archive;
      oldestFirst.Add(new LogSourceDescriptor(path, LogSourceIdentity.FromFilePath(path), kind));
    }

    LogSourceDescriptor? startup = null;
    if (!string.IsNullOrWhiteSpace(startupFallbackPath) && File.Exists(startupFallbackPath))
    {
      startup = new LogSourceDescriptor(
        startupFallbackPath,
        LogSourceIdentity.FromFilePath(startupFallbackPath),
        LogSourceKind.StartupFallback);
    }

    var startupHistory = string.IsNullOrWhiteSpace(startupFallbackPath) ? []
      : EnumerateSupplementalHistoryPathsNewestFirst(startupFallbackPath).Reverse()
        .Select(path => new LogSourceDescriptor(path, LogSourceIdentity.FromFilePath(path), LogSourceKind.StartupFallback)).ToArray();
    return new LogSourceCatalog(configuredLogPath, oldestFirst, startup, startupHistory);
  }

  internal static IReadOnlyList<string> EnumerateMainHistoryPathsNewestFirst(string logPath)
  {
    var sources = new List<string>();
    if (File.Exists(logPath))
      sources.Add(logPath);

    try
    {
      var directory = Path.GetDirectoryName(logPath);
      var fileName = Path.GetFileName(logPath);
      if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
      {
        sources.AddRange(Directory
          .EnumerateFiles(directory, fileName + ".*.bak", SearchOption.TopDirectoryOnly)
          .Select(path => (
            Path: path,
            Parsed: LogArchivePlanner.TryParseArchiveIdentity(path, out var date, out var sequence),
            Date: date,
            Sequence: sequence))
          .OrderByDescending(item => item.Parsed)
          .ThenByDescending(item => item.Date)
          .ThenByDescending(item => item.Sequence)
          .ThenByDescending(item => Path.GetFileName(item.Path), StringComparer.OrdinalIgnoreCase)
          .Select(item => item.Path));
      }
    }
    catch
    {
      // 归档枚举失败不应阻断当前日志读取。
    }

    return sources;
  }
}
