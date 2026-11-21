using System.Text.Json;
using System.Windows.Forms;
using FluentAssertions;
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
                notifier.FirstEntered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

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
