namespace SmartGuard.Contracts;

public sealed class SingleInstanceGuard : IDisposable
{
  private readonly Mutex? _mutex;

  public bool IsOwner { get; }

  private SingleInstanceGuard(Mutex? mutex, bool isOwner)
  {
    _mutex = mutex;
    IsOwner = isOwner;
  }

  public static SingleInstanceGuard TryAcquire(string component)
  {
    var name = $"Global\\SmartGuard.{component}";
    Mutex mutex;
    try
    {
      mutex = new Mutex(false, name);
    }
    catch (UnauthorizedAccessException)
    {
      // Another higher-privilege session owns the global mutex; treat as already running.
      return new SingleInstanceGuard(null, false);
    }

    try
    {
      bool owned;
      try
      {
        owned = mutex.WaitOne(0, false);
      }
      catch (AbandonedMutexException)
      {
        // Previous owner terminated without releasing; OS granted ownership to this thread.
        owned = true;
      }

      return new SingleInstanceGuard(mutex, owned);
    }
    catch
    {
      mutex.Dispose();
      throw;
    }
  }

  public void Dispose()
  {
    if (IsOwner && _mutex is not null)
    {
      try { _mutex.ReleaseMutex(); } catch { /* ignore */ }
    }
    _mutex?.Dispose();
  }
}
