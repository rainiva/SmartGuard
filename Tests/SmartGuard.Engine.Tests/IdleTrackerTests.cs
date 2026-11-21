using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine.Tests;

public class IdleTrackerTests
{
    [Theory]
    [InlineData(0u, 100u, true)]
    [InlineData(1u, 100u, true)]
    [InlineData(2u, 100u, true)]
    [InlineData(50u, 100u, true)]
    [InlineData(94u, 100u, true)]
    [InlineData(95u, 100u, false)]
    [InlineData(120u, 100u, false)]
    [InlineData(uint.MaxValue, uint.MaxValue, false)]
    public void Detects_user_activity_when_api_idle_drops_or_is_near_zero(
        uint apiIdle,
        uint previousApiIdle,
        bool expected)
    {
        IdleTracker.IsUserActivity(apiIdle, previousApiIdle).Should().Be(expected);
    }

    [Fact]
    public void Seeds_awake_epoch_from_api_idle_on_first_sample()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        tracker.Sample(() => 900).Should().Be(900u);
        time.Advance(TimeSpan.FromSeconds(5));
        tracker.Sample(() => 905).Should().Be(905u);
    }

    [Fact]
    public void Uses_monotonic_elapsed_idle_when_api_idle_stalls()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        tracker.Sample(() => 480);
        time.Advance(TimeSpan.FromMinutes(48));
        tracker.Sample(() => 480)
            .Should().Be(3360u);
    }

    [Fact]
    public void Resets_wall_clock_when_user_activity_is_detected()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        tracker.Sample(() => 600);
        time.Advance(TimeSpan.FromMinutes(20));
        tracker.Sample(() => 620).Should().Be(1800u);
        time.Advance(TimeSpan.FromMinutes(1));
        tracker.Sample(() => 0).Should().Be(0u);
        time.Advance(TimeSpan.FromMinutes(2));
        tracker.Sample(() => 120).Should().Be(120u);
    }

    [Fact]
    public void Resume_reset_handles_api_idle_snapback_as_a_new_epoch()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        tracker.Sample(() => 480u);
        time.Advance(TimeSpan.FromMinutes(48));
        tracker.Sample(() => 480u).Should().Be(3360u);

        tracker.ResetAfterResume();
        tracker.Sample(() => 30u).Should().Be(0u);
    }

    [Fact]
    public void Resets_when_api_idle_drops_while_wall_idle_is_consistent()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        tracker.Sample(() => 100u);
        time.Advance(TimeSpan.FromSeconds(20));
        tracker.Sample(() => 120u).Should().Be(120u);
        time.Advance(TimeSpan.FromSeconds(10));
        tracker.Sample(() => 10u).Should().Be(10u);
    }

    [Fact]
    public void Monotonic_api_idle_reaches_balanced_threshold_without_reset()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);
        uint api = 0;
        uint lastIdle = 0;

        for (var i = 0; i < 25; i++)
        {
            api += 30;
            if (i > 0)
                time.Advance(TimeSpan.FromSeconds(30));
            var idle = tracker.Sample(() => api);
            idle.Should().BeGreaterThanOrEqualTo(lastIdle);
            lastIdle = idle;
        }

        lastIdle.Should().BeGreaterThanOrEqualTo(300u);
    }

    [Fact]
    public void Mouse_wake_sampled_eight_seconds_later_starts_a_new_awake_epoch()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);
        tracker.Sample(() => 295).Should().Be(295);
        time.Advance(TimeSpan.FromMinutes(1));
        tracker.ResetAfterResume();
        time.Advance(TimeSpan.FromSeconds(8));
        tracker.Sample(() => 8).Should().Be(0);
        time.Advance(TimeSpan.FromSeconds(15));
        tracker.Sample(() => 23).Should().BeInRange(15u, 23u);
    }

    [Fact]
    public void Awake_idle_uses_monotonic_elapsed_time_and_ignores_utc_clock_changes()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);
        tracker.Sample(() => 10).Should().Be(10);
        time.AdvanceTimestamp(TimeSpan.FromSeconds(30));
        time.SetUtcNow(time.GetUtcNow().AddHours(-8));
        tracker.Sample(() => 40).Should().Be(40);
    }

    [Fact]
    public void Non_input_wake_does_not_leak_sleep_wall_clock_back_into_awake_idle_on_later_samples()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        tracker.Sample(() => 100u).Should().Be(100u);
        time.Advance(TimeSpan.FromHours(8));
        tracker.ResetAfterResume();

        // First sample after lid/power-button wake: OS GetLastInputInfo still includes the 8-hour sleep.
        tracker.Sample(() => 28_800u).Should().Be(0u);

        // Second sample 5s later (resume stabilization finished, user has not touched mouse/keyboard yet).
        time.Advance(TimeSpan.FromSeconds(5));
        tracker.Sample(() => 28_805u).Should().Be(5u,
            "sleep wall clock from GetLastInputInfo must not re-enter awake idle before real user input");

        // Still no input 20s later: awake idle grows strictly by monotonic awake elapsed time.
        time.Advance(TimeSpan.FromSeconds(20));
        tracker.Sample(() => 28_825u).Should().Be(25u);

        // Real user activity resets and restores normal tracking.
        time.Advance(TimeSpan.FromSeconds(2));
        tracker.Sample(() => 0u).Should().Be(0u);
        time.Advance(TimeSpan.FromSeconds(30));
        tracker.Sample(() => 30u).Should().Be(30u);
    }

    [Fact]
    public void Intermittent_active_user_within_poll_interval_is_not_misclassified_as_idle()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        // 用户每 5~10 秒滚动/点击一次，轮询间隔 15 秒：每次采样 apiIdle 在 5~10s 之间波动
        tracker.Sample(() => 5u).Should().Be(5u);

        uint[] activeSamples = [5u, 10u, 5u, 8u, 12u, 6u, 9u, 5u, 10u, 7u, 11u, 5u, 8u, 6u, 10u, 5u, 9u, 7u, 6u, 8u];
        foreach (var sample in activeSamples)
        {
            time.Advance(TimeSpan.FromSeconds(15));
            var idle = tracker.Sample(() => sample);
            idle.Should().BeLessThanOrEqualTo(15u,
                "正常间歇性操作的用户每次输入都在当前轮询窗口内，不得被错误累加至空闲阈值");
        }
    }

    [Fact]
    public void Subsecond_repeated_samples_do_not_lose_monotonic_idle_time()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        tracker.Sample(() => 10u).Should().Be(10u);
        // 连续 20 次间隔 500ms（合计 10 秒）读取不可用，不应因亚秒截断丢失全部 10 秒
        uint last = 10u;
        for (var i = 0; i < 20; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(500));
            last = tracker.SampleUnavailable();
        }

        last.Should().Be(20u);
    }

    [Fact]
    public void SampleUnavailable_clears_stale_previous_api_idle_so_recovery_detects_activity()
    {
        var time = new ManualTimeProvider();
        var tracker = new IdleTracker(time);

        tracker.Sample(() => 100u).Should().Be(100u);
        time.Advance(TimeSpan.FromSeconds(30));
        tracker.SampleUnavailable().Should().Be(130u);

        // 不可用期间用户活动过，恢复采样时 apiIdle 仅 8 秒
        time.Advance(TimeSpan.FromSeconds(15));
        tracker.Sample(() => 8u).Should().Be(8u);
    }
}
