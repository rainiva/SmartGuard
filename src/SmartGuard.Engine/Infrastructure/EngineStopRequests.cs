using SmartGuard.Configuration;

namespace SmartGuard.Engine.Infrastructure;

/// <summary>
/// ENGINE-INV-STOP-REQUEST (Engine side): one registered wait on the owned stop event. The callback runs
/// once on the thread pool and must only record the reason and cancel; it owns no loop state.
/// Without a channel the registration is a no-op and stops fall back to a forced kill.
/// </summary>
internal static class EngineStopRequests
{
  public static IDisposable Register(EngineStopSignal? signal, Action onStopRequested)
  {
    if (signal is null) return NoRegistration.Instance;
    var registration = ThreadPool.RegisterWaitForSingleObject(signal.Handle,
      (_, _) => onStopRequested(), null, Timeout.Infinite, executeOnlyOnce: true);
    return new Registration(registration);
  }

  private sealed class Registration(RegisteredWaitHandle registration) : IDisposable
  {
    public void Dispose() => registration.Unregister(null);
  }

  private sealed class NoRegistration : IDisposable
  {
    public static readonly NoRegistration Instance = new();
    public void Dispose() { }
  }
}
