using System.Text.Json;
using System.Windows.Forms;
using FluentAssertions;
using SmartGuard.Configuration;
using SmartGuard.Contracts;
using SmartGuard.Tray;
using SmartGuard.Tray.Toast;

namespace SmartGuard.Tray.Tests;

public class TrayRefreshSchedulerTests
{
    private sealed class FakeToastNotifier : IToastNotifier
    {
        public bool TryShow(string title, string body, string tag) => true;
    }

    [Fact]
    public void ScheduleRefresh_skips_disk_read_while_menu_open()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardTrayRefresh_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.status.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new StatusPayload { currentPlan = "平衡" }));

        try
        {
            StaTestHost.Run(() =>
            {
                var store = new StatusStore(path);
                store.Read();
                store.ResetMetricsForTests();

                var sink = new Control();
                sink.CreateControl();
                var cache = new TrayDisplaySettingsCache(
                    new TrayNotificationPreferences(true, true),
                    () => new TrayNotificationPreferences(true, true));
                var presenter = new TrayNotificationPresenter(new FakeToastNotifier());
                var scheduler = new TrayRefreshScheduler(
                    dir,
                    store,
                    cache,
                    presenter,
                    sink,
                    _ => { });

                scheduler.ContextMenuOpen = true;
                scheduler.ScheduleRefresh();

                store.DiskReadCountForTests.Should().Be(0);
                scheduler.RefreshDeferredForTests.Should().BeTrue();
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ScheduleRefresh_never_runs_ui_callback_on_background_thread_when_sink_is_not_created()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardTrayNoHandle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.status.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new StatusPayload { currentPlan = "平衡" }));

        try
        {
            StaTestHost.Run(() =>
            {
                var uiThreadId = Environment.CurrentManagedThreadId;
                var backgroundUiCalls = 0;
                var totalUiCalls = 0;
                var done = new ManualResetEventSlim(false);
                var store = new StatusStore(path);
                // Control without a created handle simulates a torn-down or disposing tray sink.
                using var sink = new Control();
                var cache = new TrayDisplaySettingsCache(
                    new TrayNotificationPreferences(false, false),
                    () => new TrayNotificationPreferences(false, false));
                var presenter = new TrayNotificationPresenter(new FakeToastNotifier());
                var scheduler = new TrayRefreshScheduler(
                    dir,
                    store,
                    cache,
                    presenter,
                    sink,
                    _ =>
                    {
                        Interlocked.Increment(ref totalUiCalls);
                        if (Environment.CurrentManagedThreadId != uiThreadId)
                            Interlocked.Increment(ref backgroundUiCalls);
                        done.Set();
                    });

                scheduler.ScheduleRefresh();
                // Wait briefly for the background refresh task to complete.
                done.Wait(TimeSpan.FromMilliseconds(400));

                backgroundUiCalls.Should().Be(0, "UI callbacks must never run on a background thread when the WinForms handle is absent");
                totalUiCalls.Should().Be(0, "updates targeting a non-existent or disposed sink must be dropped");
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class BlockingCountingToastNotifier : IToastNotifier
    {
        public readonly ManualResetEventSlim FirstEntered = new(false);
        public readonly ManualResetEventSlim ReleaseFirst = new(false);
        public int ShowCount;

        public bool TryShow(string title, string body, string tag)
        {
            var count = Interlocked.Increment(ref ShowCount);
            if (count == 1)
            {
                FirstEntered.Set();
                ReleaseFirst.Wait(TimeSpan.FromSeconds(5));
            }
            return true;
        }
    }

    [Fact]
    public void Back_to_back_refreshes_do_not_duplicate_toast_before_ui_thread_processes_begin_invoke()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardTrayDupToast_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.status.json");
        var payload = new StatusPayload
        {
            currentPlan = "高性能",
            notificationEvent = new NotificationEvent
            {
                id = "evt-dup-race-1",
                kind = NotificationKinds.PlanSwitch,
                title = "电源计划已切换",
                body = "已切换至 [高性能]",
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload));

        try
        {
            StaTestHost.Run(() =>
            {
                var store = new StatusStore(path);
                using var sink = new Control();
                sink.CreateControl();
                var cache = new TrayDisplaySettingsCache(
                    new TrayNotificationPreferences(true, true),
                    () => new TrayNotificationPreferences(true, true));
                var notifier = new BlockingCountingToastNotifier();
                var presenter = new TrayNotificationPresenter(notifier);
                var scheduler = new TrayRefreshScheduler(
                    dir,
                    store,
                    cache,
                    presenter,
                    sink,
                    _ => { });

                // Start first refresh; block inside TryShow while UI message loop is not pumped yet.
                scheduler.ScheduleRefresh();
                notifier.FirstEntered.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();

                // Queue a deferred second refresh before releasing the first one.
                scheduler.ScheduleRefresh();
                notifier.ReleaseFirst.Set();

                // Wait for the deferred second refresh to finish executing.
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                while (DateTime.UtcNow < deadline && scheduler.RefreshScheduleCountForTests < 3)
                    Thread.Sleep(20);
                Thread.Sleep(150);

                Volatile.Read(ref notifier.ShowCount).Should().Be(1,
                    "dedupe state must advance before the next refresh runs so the same event never triggers duplicate toasts");
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class PermanentlyHangingToastNotifier : IToastNotifier
    {
        public readonly ManualResetEventSlim Entered = new(false);
        public readonly ManualResetEventSlim Release = new(false);

        public bool TryShow(string title, string body, string tag)
        {
            Entered.Set();
            // 在测试 finally 显式释放前一直挂起（上限远长于测试的 30 秒兜底）：若它自行提前结束，
            // 被测的 Toast 超时保护即使失效测试也会通过。
            Release.Wait(TimeSpan.FromSeconds(120));
            return true;
        }
    }

    [Fact]
    public void Hanging_toast_does_not_permanently_lock_refresh_scheduler()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardTrayHangToast_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.status.json");
        var payload = new StatusPayload
        {
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
            currentPlan = "高性能",
            notificationEvent = new NotificationEvent
            {
                id = "evt-hang-1",
                kind = NotificationKinds.PlanSwitch,
                title = "电源计划已切换",
                body = "已切换至 [高性能]",
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload));

        var notifier = new PermanentlyHangingToastNotifier();
        try
        {
            StaTestHost.Run(() =>
            {
                var store = new StatusStore(path);
                using var sink = new Control();
                sink.CreateControl();
                var cache = new TrayDisplaySettingsCache(
                    new TrayNotificationPreferences(true, true),
                    () => new TrayNotificationPreferences(true, true));
                var presenter = new TrayNotificationPresenter(notifier);
                var uiUpdates = 0;
                var scheduler = new TrayRefreshScheduler(
                    dir,
                    store,
                    cache,
                    presenter,
                    sink,
                    _ => Interlocked.Increment(ref uiUpdates),
                    toastTimeout: TimeSpan.FromMilliseconds(200));

                // toastTimeout: 200ms 是被测语义；下面的等待只作防挂死兜底（30 秒），刷新在后台线程执行，
                // 并行测试进程占用 CPU 时 3 秒内可能尚未被调度。若单飞锁被永久锁死，计数永远到不了 3，仍会失败。
                var hangGuard = TimeSpan.FromSeconds(30);
                scheduler.ScheduleRefresh();
                notifier.Entered.Wait(hangGuard).Should().BeTrue();

                // 发起第二次刷新：即使第一次的 WinRT Toast 持续挂起，刷新管线也应在有限超时后释放单飞锁并执行第二次刷新
                scheduler.ScheduleRefresh();
                SpinWait.SpinUntil(() => scheduler.RefreshScheduleCountForTests >= 3, hangGuard);

                scheduler.RefreshScheduleCountForTests.Should().BeGreaterThanOrEqualTo(3,
                    "挂起的 WinRT Toast 调用不得永久锁死 _refreshInFlight，否则托盘状态与守护自恢复会彻底停摆");
            });
        }
        finally
        {
            notifier.Release.Set();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GuardianRecoveryState_stops_blind_retries_on_access_denied_alerts_once_and_resets_on_healthy_status()
    {
        var clock = new ManualClock();
        var state = new TrayGuardianRecoveryState();
        var attempts = 0;
        var alerts = 0;

        void Tick(GuardianRecoveryOutcome outcome)
        {
            TrayGuardianRecoveryHandler.ObserveUnavailableStatusRead(
                state,
                @"C:\SmartGuard",
                clock,
                _ => { attempts++; return outcome; },
                o => { if (TrayGuardianRecoveryHandler.ApplyRecoveryOutcome(state, o)) alerts++; });
        }

        // 前 2 次不触发恢复，第 3 次触发并收到 AccessDenied
        Tick(GuardianRecoveryOutcome.AccessDenied);
        Tick(GuardianRecoveryOutcome.AccessDenied);
        attempts.Should().Be(0);
        state.GuardianUnavailable.Should().BeFalse();

        Tick(GuardianRecoveryOutcome.AccessDenied);
        attempts.Should().Be(1);
        alerts.Should().Be(1, "首次权限受限应弹出一次提醒通知");
        state.GuardianUnavailable.Should().BeTrue();
        state.RecoveryBlockedByPermission.Should().BeTrue();

        // 即使推进多个 2 分钟冷却周期，也不再盲目空跑 schtasks 或重复弹窗
        clock.Advance(TimeSpan.FromMinutes(10));
        Tick(GuardianRecoveryOutcome.AccessDenied);
        Tick(GuardianRecoveryOutcome.AccessDenied);
        Tick(GuardianRecoveryOutcome.AccessDenied);
        attempts.Should().Be(1, "遇到 AccessDenied 后应停止每 2 分钟徒劳重试");
        alerts.Should().Be(1);

        // 状态恢复健康后全部标志复位，未来再次失联可重新探测并提醒
        TrayGuardianRecoveryHandler.ResetHealthy(state);
        state.GuardianUnavailable.Should().BeFalse();
        state.RecoveryBlockedByPermission.Should().BeFalse();
        state.ManualRestartAlertShown.Should().BeFalse();
    }

    [Fact]
    public void TrayDisplayState_shows_guardian_unresponsive_when_unavailable_and_recovers_when_fresh()
    {
        var now = new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero);
        var state = new TrayDisplayState(() => now);
        var stale = new StatusPayload
        {
            timestamp = now.AddMinutes(-10).ToString("O"),
            currentPlan = "平衡",
            batteryPercent = 80,
            isOnAC = true,
            brightness = 50,
        };

        state.Apply(stale, guardianUnavailable: true).Should().BeTrue();
        state.StatusLine.Should().Contain("核心守护未响应");
        state.Tooltip.Should().Contain("核心守护未响应");
        state.Tooltip.Length.Should().BeLessThanOrEqualTo(TrayStatusFormatter.MaxTooltipLength);

        var fresh = new StatusPayload
        {
            timestamp = now.ToString("O"),
            currentPlan = "平衡",
            batteryPercent = 80,
            isOnAC = true,
            brightness = 50,
            guardSource = GuardStatusCodes.Sources.Automatic,
            guardReason = GuardStatusCodes.Reasons.PolicySelected,
        };

        state.Apply(fresh, guardianUnavailable: false).Should().BeTrue();
        state.StatusLine.Should().Contain("守护中").And.NotContain("未响应");
    }

    [Fact]
    public void GuardianRecovery_triggers_for_stale_status_and_retries_after_recovery_or_cooldown()
    {
        var now = new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero);
        var stale = new StatusPayload
        {
            timestamp = now.AddMinutes(-10).ToString("O"),
            currentPlan = "平衡",
            enginePid = 999_999,
        };
        var fresh = new StatusPayload
        {
            timestamp = now.ToString("O"),
            currentPlan = "平衡",
            enginePid = 999_999,
        };

        TrayGuardianRecoveryHandler.IsStatusUnavailable(null, now).Should().BeTrue();
        TrayGuardianRecoveryHandler.IsStatusUnavailable(stale, now).Should().BeTrue(
            "a stale status.json left behind by a crashed Engine must trigger recovery checks");
        TrayGuardianRecoveryHandler.IsStatusUnavailable(fresh, now).Should().BeFalse();

        var clock = new ManualClock();
        var attempts = 0;
        var missed = 0;
        long? lastAttemptAt = null;
        void TickUnavailable()
            => missed = TrayGuardianRecoveryHandler.RegisterUnavailableStatusRead(
                missed, ref lastAttemptAt, @"C:\SmartGuard", clock, _ => attempts++);

        // Three missed/stale reads trigger the first recovery attempt.
        TickUnavailable();
        TickUnavailable();
        attempts.Should().Be(0);
        TickUnavailable();
        attempts.Should().Be(1);

        // Immediately after attempt: cooldown blocks spam retries.
        TickUnavailable();
        TickUnavailable();
        TickUnavailable();
        attempts.Should().Be(1);

        // After cooldown elapses, continued unavailability retries recovery instead of giving up forever.
        clock.Advance(TrayGuardianRecoveryHandler.RecoveryCooldown);
        TickUnavailable();
        attempts.Should().Be(2);

        // Once status recovers and later crashes again, recovery triggers cleanly after threshold.
        missed = TrayGuardianRecoveryHandler.ResetAfterHealthyStatus(ref lastAttemptAt);
        TickUnavailable();
        TickUnavailable();
        attempts.Should().Be(2);
        TickUnavailable();
        attempts.Should().Be(3);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = 1_000_000;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }
}
