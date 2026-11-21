using System.Security.Cryptography;
using System.Text;

namespace SmartGuard.Configuration;

public static partial class SmartGuardLogWriter
{
  // 统一日志追加入口：命名 Mutex（最佳努力）+ FileShare 追加 + 有限重试；永不抛出。
  public static bool TryAppendLine(string path, string line)
    => TryAppendLines(path, new[] { line }, retention: null);

  public static bool TryAppendLines(
    string path,
    IReadOnlyList<string> lines,
    LogRetentionPolicy? retention,
    DateTime? now = null)
  {
    if (lines.Count == 0)
      return true;

    try
    {
      var dir = Path.GetDirectoryName(path);
      if (!string.IsNullOrEmpty(dir))
        Directory.CreateDirectory(dir);

      if (retention is null)
        return AppendLinesBestEffort(path, lines);

      Mutex? mutex = null;
      var held = false;
      try
      {
        try
        {
          mutex = CrossIntegritySecurity.OpenOrCreateMutex(MutexName(path));
          held = mutex.WaitOne(TimeSpan.FromSeconds(2));
        }
        catch (AbandonedMutexException)
        {
          held = true;
        }
        catch
        {
          return false;
        }

        if (!held)
          return false;

        var timestamp = now ?? DateTime.Now;
        PrepareConfiguredLog(path, retention, timestamp);
        return AppendLinesInternal(path, lines);
      }
      finally
      {
        if (mutex is not null)
        {
          if (held)
          {
            try { mutex.ReleaseMutex(); } catch { /* 忽略释放失败 */ }
          }
          mutex.Dispose();
        }
      }
    }
    catch
    {
      return false;
    }
  }

  private static bool AppendLinesBestEffort(string path, IReadOnlyList<string> lines)
  {
    Mutex? mutex = null;
    var held = false;
    try
    {
      try
      {
        mutex = CrossIntegritySecurity.OpenOrCreateMutex(MutexName(path));
        held = mutex.WaitOne(TimeSpan.FromSeconds(2));
      }
      catch (AbandonedMutexException)
      {
        held = true;
      }
      catch
      {
        held = false;
      }

      return AppendLinesInternal(path, lines);
    }
    finally
    {
      if (mutex is not null)
      {
        if (held)
        {
          try { mutex.ReleaseMutex(); } catch { /* 忽略释放失败 */ }
        }
        mutex.Dispose();
      }
    }
  }

  private static bool AppendLinesInternal(string path, IReadOnlyList<string> lines)
  {
    int[] delaysMs = [20, 40, 80, 120];
    for (var attempt = 0; ; attempt++)
    {
      try
      {
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        using var sw = new StreamWriter(fs, new UTF8Encoding(false));
        foreach (var line in lines)
          sw.WriteLine(line);
        return true;
      }
      catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < delaysMs.Length)
      {
        Thread.Sleep(delaysMs[attempt]);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        return false;
      }
    }
  }

  private static void PrepareConfiguredLog(string logPath, LogRetentionPolicy retention, DateTime now)
  {
    if (File.Exists(logPath))
    {
      var fileDay = DateOnly.FromDateTime(File.GetLastWriteTime(logPath));
      var today = DateOnly.FromDateTime(now);
      if (LogArchivePlanner.ShouldRotateForCalendarDay(fileDay, today))
        ArchiveCurrentLog(logPath, fileDay);

      else if (new FileInfo(logPath).Length > retention.MaxBytes)
        ArchiveCurrentLog(logPath, today);
    }

    PruneExpiredArchives(logPath, retention.RetainDays, now);
    EnforceArchiveLimits(logPath, retention.MaxArchiveFiles, retention.MaxDirectoryBytes);
  }

  private static void ArchiveCurrentLog(string logPath, DateOnly archiveDate)
  {
    if (!File.Exists(logPath))
      return;

    var archivePath = LogArchivePlanner.AllocateArchivePath(logPath, archiveDate);
    var dir = Path.GetDirectoryName(archivePath);
    if (!string.IsNullOrEmpty(dir))
      Directory.CreateDirectory(dir);
    MoveWithTransientRetry(logPath, archivePath);
  }

  internal static void MoveWithTransientRetry(string sourcePath, string destinationPath)
  {
    int[] delaysMs = [20, 40, 80];
    for (var attempt = 0; ; attempt++)
    {
      try
      {
        File.Move(sourcePath, destinationPath);
        return;
      }
      catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < delaysMs.Length)
      {
        Thread.Sleep(delaysMs[attempt]);
      }
    }
  }

  private static void PruneExpiredArchives(string logPath, int retainDays, DateTime now)
  {
    var dir = Path.GetDirectoryName(logPath);
    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
      return;

    var prefix = Path.GetFileName(logPath) + ".";
    var today = DateOnly.FromDateTime(now);
    foreach (var path in Directory.EnumerateFiles(dir, prefix + "*.bak"))
    {
      if (!IsSupplementalArchive(logPath, path, out var archiveDate))
        continue;
      if (!LogArchivePlanner.IsArchiveExpired(archiveDate, today, retainDays))
        continue;
      TryDeleteArchive(path);
    }
  }

  private static void EnforceArchiveLimits(string logPath, int maxArchiveFiles, long maxDirectoryBytes)
  {
    var dir = Path.GetDirectoryName(logPath);
    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
      return;

    var prefix = Path.GetFileName(logPath) + ".";
    var archives = new List<(string Path, DateOnly Date, long SizeBytes)>();
    foreach (var path in Directory.EnumerateFiles(dir, prefix + "*.bak"))
    {
      if (!IsSupplementalArchive(logPath, path, out var archiveDate))
        continue;
      try { archives.Add((path, archiveDate, new FileInfo(path).Length)); }
      catch { /* Skip transient file stat errors so active log append continues. */ }
    }

    foreach (var doomed in LogArchivePlanner.SelectArchivesBeyondCount(
               archives.Select(a => (a.Path, a.Date)).ToList(),
               maxArchiveFiles))
    {
      if (TryDeleteArchive(doomed))
        archives.RemoveAll(a => a.Path == doomed);
    }

    var currentBytes = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;
    foreach (var doomed in LogArchivePlanner.SelectArchivesOverBudget(
               archives,
               currentBytes,
               maxDirectoryBytes))
      TryDeleteArchive(doomed);
  }

  private static bool TryDeleteArchive(string path)
  {
    try
    {
      File.Delete(path);
      return true;
    }
    catch
    {
      // A locked or read-only old archive must not abort appending to the active primary log.
      return false;
    }
  }

  internal static string MutexNameForTests(string path) => MutexName(path);

  private static string MutexName(string path)
  {
    var normalized = Path.GetFullPath(path).ToLowerInvariant();
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    return @"Local\SmartGuardLog_" + hash[..16];
  }
}
