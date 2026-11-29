using System.Threading.Tasks;
using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Tray.Toast;

namespace SmartGuard.Tray;

public sealed class TrayApplicationContext : ApplicationContext
{
  private readonly string _root;
  private readonly GuardConfigRepository _configRepository;
  private readonly ConfigMutationService _configMutations;
  private readonly NotifyIcon _notifyIcon;
  private readonly ToolStripMenuItem _statusItem;
  private readonly ToolStripMenuItem _pauseItem;
  private readonly ToolStripMenuItem _restartGuardianItem;
  private readonly System.Windows.Forms.Timer _timer;
  private readonly TrayDisplayState _displayState = new();
  private readonly Control _invokeSink;
  private readonly StatusFileWatcher _statusWatcher;
  private readonly TrayDisplaySettingsCache _displaySettingsCache;
  private readonly TrayRefreshScheduler _refreshScheduler;
  private readonly TrayGuardianRecoveryState _recoveryState = new();
  private bool? _statusPaused;
  private bool _disposed;

  public TrayApplicationContext(string root)
  {
    _root = root;
    var configPath = SmartGuardPaths.ConfigFile(root);
    var statusPath = SmartGuardPaths.StatusFile(root);
    var statusStore = new StatusStore(statusPath);
    _configRepository = new GuardConfigRepository(configPath);
    _configMutations = new ConfigMutationService(_configRepository);
    var notificationPresenter = new TrayNotificationPresenter(new WinRtToastNotifier());
    _displaySettingsCache = new TrayDisplaySettingsCache(_configRepository, _root);

    _notifyIcon = new NotifyIcon
    {
      Icon = TrayIconLoader.Load(),
      Visible = true,
      Text = "智能电源守护",
    };

    var menuParts = TrayContextMenuFactory.Create(
      OnPauseClick,
      OnSwitchHighPerformanceClick,
      (_, _) => OpenLogsPage(),
      OnOpenSettings,
      (_, _) => ExitTray(),
      OnRestartGuardianClick);
    _statusItem = menuParts.StatusItem;
    _pauseItem = menuParts.PauseItem;
    _restartGuardianItem = menuParts.RestartGuardianItem;
    _notifyIcon.ContextMenuStrip = menuParts.Menu;
    _notifyIcon.DoubleClick += OnOpenSettings;

    _invokeSink = new Control();
    _invokeSink.CreateControl();
    _refreshScheduler = new TrayRefreshScheduler(
      root,
      statusStore,
      _displaySettingsCache,
      notificationPresenter,
      _invokeSink,
      ApplyRefreshUi);

    menuParts.Menu.Opening += (_, _) =>
    {
      _refreshScheduler.ContextMenuOpen = true;
      _statusItem.Text = _displayState.StatusLine;
    };
    menuParts.Menu.Closed += (_, _) => _refreshScheduler.OnMenuClosed();

    _statusWatcher = new StatusFileWatcher(statusPath, () =>
    {
      try
      {
        if (!_invokeSink.IsDisposed && _invokeSink.IsHandleCreated)
          _invokeSink.BeginInvoke(ScheduleRefresh);
      }
      catch (ObjectDisposedException) { }
      catch (InvalidOperationException) { }
    });

    _timer = new System.Windows.Forms.Timer { Interval = 5000 };
    _timer.Tick += (_, _) => ScheduleRefresh();
    _timer.Start();
    ScheduleRefresh();
  }

  protected override void Dispose(bool disposing)
  {
    if (disposing && !_disposed)
    {
      _disposed = true;
      _timer.Stop();
      _statusWatcher.Dispose();
      _displaySettingsCache.Dispose();
      _refreshScheduler.Dispose();
      _timer.Dispose();
      _notifyIcon.Visible = false;
      var icon = _notifyIcon.Icon;
      var menu = _notifyIcon.ContextMenuStrip;
      _notifyIcon.ContextMenuStrip = null;
      _notifyIcon.Dispose();
      menu?.Dispose();
      icon?.Dispose();
      _invokeSink.Dispose();
    }

    base.Dispose(disposing);
  }

  private void ScheduleRefresh() => _refreshScheduler.ScheduleRefresh();

  private void ApplyRefreshUi(TrayRefreshUiUpdate update)
  {
    if (update.StatusWasMissing)
    {
      TrayGuardianRecoveryHandler.ObserveUnavailableStatusRead(
        _recoveryState,
        _root,
        onOutcome: HandleGuardianRecoveryOutcome);
    }
    else
    {
      TrayGuardianRecoveryHandler.ResetHealthy(_recoveryState);
    }

    var unavailable = _recoveryState.GuardianUnavailable;
    _restartGuardianItem.Visible = TrayGuardianRecoveryHandler.ShouldOfferRestart(update.Status, unavailable, DateTimeOffset.UtcNow);
    if (_displayState.Apply(update.Status, guardianUnavailable: unavailable))
    {
      _notifyIcon.Text = _displayState.Tooltip;
      if (!_refreshScheduler.ContextMenuOpen)
        _statusItem.Text = _displayState.StatusLine;
    }

    if (update.Status is not null)
    {
      _statusPaused = update.Status.paused;
      _pauseItem.Text = TrayPauseState.MenuText(_statusPaused);
    }

    if (update.Notification is not { UseBalloonFallback: true } notification)
      return;

    var icon = string.IsNullOrEmpty(notification.Tag) ? ToolTipIcon.Warning : ToolTipIcon.Info;
    var timeout = string.IsNullOrEmpty(notification.Tag) ? 5000 : 8000;
    _notifyIcon.ShowBalloonTip(timeout, notification.Title, notification.Body, icon);
  }

  private void HandleGuardianRecoveryOutcome(GuardianRecoveryOutcome outcome)
  {
    try
    {
      if (_disposed || _invokeSink.IsDisposed || !_invokeSink.IsHandleCreated)
        return;

      _invokeSink.BeginInvoke(() =>
      {
        if (_disposed) return;
        var shouldAlert = TrayGuardianRecoveryHandler.ApplyRecoveryOutcome(_recoveryState, outcome);
        _restartGuardianItem.Visible = _recoveryState.GuardianUnavailable;
        if (_displayState.Apply(null, guardianUnavailable: _recoveryState.GuardianUnavailable) && _recoveryState.GuardianUnavailable)
        {
          _notifyIcon.Text = _displayState.Tooltip;
          if (!_refreshScheduler.ContextMenuOpen)
            _statusItem.Text = _displayState.StatusLine;
        }
        if (shouldAlert)
        {
          _notifyIcon.ShowBalloonTip(8000, "智能电源守护核心服务未响应",
            "自动恢复受限或失败，请右键托盘点击“重启守护服务（管理员）”。", ToolTipIcon.Warning);
        }
      });
    }
    catch (ObjectDisposedException) { }
    catch (InvalidOperationException) { }
  }

  private async void OnRestartGuardianClick(object? sender, EventArgs e)
  {
    _restartGuardianItem.Enabled = false;
    try
    {
      var exitCode = await Task.Run(() =>
      {
        using var proc = ElevationHelper.StartElevated(SmartGuardPaths.CliExe(_root), TrayGuardianRecoveryHandler.ManualRestartArguments(_root));
        return proc is not null && proc.WaitForExit(TrayGuardianRecoveryHandler.ManualRestartTimeout) ? proc.ExitCode : (int?)null;
      });
      if (_disposed) return;
      ScheduleRefresh();
      if (TrayGuardianRecoveryHandler.DescribeManualRestartFailure(exitCode) is { } failure)
        MessageBox.Show(failure, "智能电源守护", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
    catch (Exception ex)
    {
      if (!_disposed)
        MessageBox.Show($"重启守护服务失败：\n{ex.Message}", "智能电源守护", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
    finally
    {
      if (!_disposed)
        _restartGuardianItem.Enabled = true;
    }
  }

  private async void OnPauseClick(object? sender, EventArgs e)
  {
    _pauseItem.Enabled = false;
    try
    {
      var next = await Task.Run(() =>
      {
        var value = TrayPauseState.ToggleTarget(_statusPaused);
        _configMutations.SetPaused(value, _root, SmartGuardPaths.StartupLogFile(_root));
        return value;
      });
      if (_disposed) return;

      _statusPaused = next;
      _pauseItem.Text = TrayPauseState.MenuText(_statusPaused);
      ScheduleRefresh();
    }
    catch (Exception ex)
    {
      if (!_disposed)
        MessageBox.Show($"操作失败：\n{ex.Message}", "智能电源守护", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
    finally
    {
      if (!_disposed)
        _pauseItem.Enabled = true;
    }
  }

  private async void OnSwitchHighPerformanceClick(object? sender, EventArgs e)
  {
    var item = sender as ToolStripMenuItem;
    if (item is not null) item.Enabled = false;
    try
    {
      await Task.Run(() => HighPerformanceBoost.Apply(_configRepository, _root, new PowerPlanActivator()));
      if (!_disposed) ScheduleRefresh();
    }
    catch (Exception ex)
    {
      if (!_disposed)
        MessageBox.Show($"切换失败：\n{ex.Message}", "智能电源守护", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
    finally
    {
      if (!_disposed && item is not null) item.Enabled = true;
    }
  }

  private async void OnOpenSettings(object? sender, EventArgs e)
  {
    try
    {
      await Task.Run(() => ExternalToolLauncher.OpenSettings(_root));
    }
    catch (Exception ex)
    {
      MessageBox.Show($"打开设置失败：\n{ex.Message}", "智能电源守护", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
  }

  private async void OpenLogsPage()
  {
    try
    {
      await Task.Run(() => ExternalToolLauncher.OpenLogsPage(_root));
    }
    catch (Exception ex)
    {
      MessageBox.Show($"打开日志失败：\n{ex.Message}", "智能电源守护", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
  }

  private void ExitTray()
  {
    _notifyIcon.Visible = false;
    ExitThread();
  }
}
