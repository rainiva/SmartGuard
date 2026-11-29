using System.Security.Cryptography;
using System.Text;

namespace SmartGuard.Configuration;

internal static class GuardConfigAtomicFileWriter
{
  private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
  private const int SharingViolationHResult = unchecked((int)0x80070020);
  private const int LockViolationHResult = unchecked((int)0x80070021);
  internal static Action<string, string>? BeforeMoveForTests;

  internal static void WithWriteLock(string path, Action operation)
  {
    using var mutex = CrossIntegritySecurity.OpenOrCreateMutex(MutexName(path));
    var held = false;
    try
    {
      try
      {
        held = mutex.WaitOne(TimeSpan.FromSeconds(5));
      }
      catch (AbandonedMutexException)
      {
        held = true;
      }

      if (!held)
        throw new IOException($"Timed out waiting for configuration write lock: {path}");

      operation();
    }
    finally
    {
      if (held)
      {
        try { mutex.ReleaseMutex(); } catch { /* ignore */ }
      }
    }
  }

  internal static void WriteAllText(string path, string content)
  {
    WithWriteLock(path, () =>
    {
      var temp = path + ".tmp";
      try
      {
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, Utf8NoBom))
        {
          writer.Write(content);
          writer.Flush();
          stream.Flush(flushToDisk: true);
        }

        BeforeMoveForTests?.Invoke(temp, path);
        ReplaceOrMoveWithRetry(temp, path);
      }
      catch
      {
        try { if (File.Exists(temp)) File.Delete(temp); } catch { /* preserve original failure */ }
        throw;
      }
    });
  }

  private static void ReplaceOrMoveWithRetry(string temp, string path)
  {
    for (var attempt = 0; ; attempt++)
    {
      try
      {
        // Keep the last published policy in place until the OS commits its replacement.
        // Delete-then-Move loses it if publication fails or the process is interrupted.
        if (File.Exists(path))
          File.Replace(temp, path, destinationBackupFileName: null);
        else
          File.Move(temp, path);
        return;
      }
      catch (IOException ex) when (attempt < 4 && IsTransientSharingConflict(ex))
      {
        Thread.Sleep(15 * (attempt + 1));
      }
      catch (UnauthorizedAccessException) when (attempt < 4)
      {
        Thread.Sleep(15 * (attempt + 1));
      }
    }
  }

  private static bool IsTransientSharingConflict(IOException ex)
    => ex.HResult is SharingViolationHResult or LockViolationHResult;

  private static string MutexName(string path)
  {
    var normalized = Path.GetFullPath(path).ToLowerInvariant();
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    return @"Local\SmartGuardConfig_" + hash[..16];
  }
}
