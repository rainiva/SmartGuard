using SmartGuard.Configuration;
using SmartGuard.Contracts;

namespace SmartGuard.Tray;

public sealed class StatusStore(string statusPath)
{
  private readonly object _gate = new();
  private StatusPayload? _cached;
  private FileReadStamp? _cachedStamp;
  private bool _cachedSettled;
  private int _diskReadCountForTests;

  internal int DiskReadCountForTests => Volatile.Read(ref _diskReadCountForTests);

  internal void ResetMetricsForTests()
  {
    lock (_gate)
    {
      Volatile.Write(ref _diskReadCountForTests, 0);
      Forget();
    }
  }

  public StatusPayload? Read()
  {
    // Captured before the content is read; only a settled stamp is trusted (FileReadStamp).
    var stamp = FileReadStamp.TryCapture(statusPath);
    if (stamp is null)
    {
      lock (_gate) Forget();
      SyncOperationId(null);
      return null;
    }

    lock (_gate)
    {
      if (_cached is not null && _cachedSettled && _cachedStamp == stamp && stamp.Value.IsSettled(DateTime.UtcNow))
      {
        SyncOperationId(_cached);
        return _cached;
      }
    }

    Interlocked.Increment(ref _diskReadCountForTests);
    var loaded = StatusJsonReader.TryRead(statusPath);
    var settled = loaded is not null && stamp.Value.IsSettled(DateTime.UtcNow);
    lock (_gate)
    {
      _cached = loaded;
      _cachedStamp = loaded is null ? null : stamp;
      _cachedSettled = settled;
    }
    SyncOperationId(loaded);
    return loaded;
  }

  private void Forget()
  {
    _cached = null;
    _cachedStamp = null;
    _cachedSettled = false;
  }

  private static void SyncOperationId(StatusPayload? status)
  {
    if (!string.IsNullOrEmpty(status?.operationId))
      OperationIdContext.Set(status!.operationId!);
    else
      OperationIdContext.Clear();
  }
}
