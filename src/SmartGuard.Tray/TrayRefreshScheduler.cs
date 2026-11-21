using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Tray.Toast;

namespace SmartGuard.Tray;

internal sealed class TrayRefreshUiUpdate
{
  public required StatusPayload? Status { get; init; }

  public required TrayNotificationDecision? Notification { get; init; }

  public required TrayNotificationDedupeState DedupeState { get; init; }

  public required bool StatusWasMissing { get; init; }
}

internal sealed class TrayRefreshScheduler : IDisposable
{
  private readonly string _root;
  private readonly StatusStore _statusStore;
  private readonly TrayDisplaySettingsCache _displaySettingsCache;
  private readonly TrayNotificationPresenter _notificationPresenter;
  private readonly Control _invokeSink;
  private readonly Action<TrayRefreshUiUpdate> _applyUi;
  private readonly object _gate = new();

  private bool _refreshInFlight;
  private bool _refreshDeferred;
  private bool _contextMenuOpen;
  private bool _disposed;
  private int _refreshScheduleCount;
  private TrayNotificationDedupeState _dedupeState = TrayNotificationDedupeState.Empty;

  internal bool RefreshDeferredForTests
  {
    get { lock (_gate) return _refreshDeferred; }
  }

  internal int RefreshScheduleCountForTests => Volatile.Read(ref _refreshScheduleCount);

  public TrayRefreshScheduler(
    string root,
    StatusStore statusStore,
    TrayDisplaySettingsCache displaySettingsCache,
    TrayNotificationPresenter notificationPresenter,
    Control invokeSink,
    Action<TrayRefreshUiUpdate> applyUi)
  {
    _root = root;
    _statusStore = statusStore;
    _displaySettingsCache = displaySettingsCache;
    _notificationPresenter = notificationPresenter;
    _invokeSink = invokeSink;
    _applyUi = applyUi;
  }

  public bool ContextMenuOpen
  {
    get { lock (_gate) return _contextMenuOpen; }
    set { lock (_gate) _contextMenuOpen = value; }
  }

  public void ScheduleRefresh()
  {
    Interlocked.Increment(ref _refreshScheduleCount);
    lock (_gate)
    {
      if (_disposed)
        return;

      if (TrayMenuRefreshGuard.ShouldDefer(_contextMenuOpen))
      {
        _refreshDeferred = true;
        return;
      }

      if (_refreshInFlight)
      {
        _refreshDeferred = true;
        return;
      }

      _refreshInFlight = true;
    }

    _ = Task.Run(RefreshCore);
  }

  public void OnMenuClosed()
  {
    bool shouldRun;
    lock (_gate)
    {
      _contextMenuOpen = false;
      shouldRun = !_disposed && _refreshDeferred;
      if (shouldRun)
        _refreshDeferred = false;
    }

    if (shouldRun)
      ScheduleRefresh();
  }

  public void Dispose()
  {
    lock (_gate)
    {
      _disposed = true;
      _refreshDeferred = false;
    }
  }

  private void RefreshCore()
  {
    try
    {
      TrayNotificationDedupeState currentDedupe;
      lock (_gate)
      {
        if (_disposed)
          return;
        currentDedupe = _dedupeState;
      }

      var status = _statusStore.Read();
      var prefs = new TrayNotificationPreferences(
        _displaySettingsCache.NotifyOnPlanChange,
        _displaySettingsCache.NotifyOnExternalChange);
      var (decision, nextDedupe) = TrayNotificationEvaluator.Evaluate(status, prefs, currentDedupe);

      // Advance dedupe before releasing _refreshInFlight so a deferred follow-up refresh
      // cannot re-emit the same toast while BeginInvoke is still queued on the UI thread.
      lock (_gate)
      {
        if (_disposed)
          return;
        _dedupeState = nextDedupe;
      }

      TrayNotificationDecision? uiDecision = decision;
      if (decision is { UseBalloonFallback: false } structured)
      {
        var channel = _notificationPresenter.Show(
          structured.Title,
          structured.Body,
          structured.Tag,
          (_, _) => { });
        if (channel != TrayNotificationChannel.Toast)
          uiDecision = structured with { UseBalloonFallback = true };
      }

      var update = new TrayRefreshUiUpdate
      {
        Status = status,
        Notification = uiDecision,
        DedupeState = nextDedupe,
        StatusWasMissing = TrayGuardianRecoveryHandler.IsStatusUnavailable(status, DateTimeOffset.UtcNow),
      };

      DispatchToUi(update);
    }
    catch
    {
      // Refresh runs on a fire-and-forget worker; keep exceptions isolated from UnobservedTaskException.
    }
    finally
    {
      bool runDeferred;
      lock (_gate)
      {
        _refreshInFlight = false;
        runDeferred = !_disposed && _refreshDeferred && !_contextMenuOpen;
        if (runDeferred)
          _refreshDeferred = false;
      }

      if (runDeferred)
        ScheduleRefresh();
    }
  }

  private void DispatchToUi(TrayRefreshUiUpdate update)
  {
    lock (_gate)
    {
      if (_disposed)
        return;
    }

    try
    {
      if (!_invokeSink.IsDisposed && _invokeSink.IsHandleCreated)
        _invokeSink.BeginInvoke(() => ApplyUi(update));
    }
    catch (ObjectDisposedException) { }
    catch (InvalidOperationException) { }
  }

  private void ApplyUi(TrayRefreshUiUpdate update)
  {
    lock (_gate)
    {
      if (_disposed)
        return;
    }

    _applyUi(update);
  }
}
