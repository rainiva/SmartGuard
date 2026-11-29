using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SmartGuard.Engine.Infrastructure;

/// <summary>
/// ENGINE-INV-EXIT-ATTRIBUTION (session end): the Engine loads user32, so console control handlers never see
/// logoff/shutdown; the only notification is WM_ENDSESSION, surfaced as <see cref="SystemEvents.SessionEnded"/>
/// on the SystemEvents thread already used by <see cref="PowerEventWakeListener"/>. The handler must stay short.
/// A failed subscription is reported, never thrown: the next start then attributes the exit as unclean.
/// </summary>
internal sealed class SessionEndListener : IDisposable
{
  private readonly Action _onSessionEnded;
  private bool _subscribed;

  private SessionEndListener(Action onSessionEnded)
  {
    _onSessionEnded = onSessionEnded;
    try
    {
      SystemEvents.SessionEnded += OnSessionEnded;
      _subscribed = true;
    }
    catch (Exception ex) when (ex is InvalidOperationException or ExternalException)
    {
      FailureReason = ex.Message;
    }
  }

  public string? FailureReason { get; }

  public static SessionEndListener Create(Action onSessionEnded) => new(onSessionEnded);

  private void OnSessionEnded(object? sender, SessionEndedEventArgs e)
  {
    try { _onSessionEnded(); }
    catch { /* Exceptions must not escape onto the SystemEvents thread during session end. */ }
  }

  public void Dispose()
  {
    if (!_subscribed) return;
    _subscribed = false;
    try { SystemEvents.SessionEnded -= OnSessionEnded; } catch { /* static event: best effort */ }
  }
}
