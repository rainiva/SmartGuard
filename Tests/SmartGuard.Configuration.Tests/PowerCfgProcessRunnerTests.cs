using FluentAssertions;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

public class PowerCfgProcessRunnerTests
{
    [Fact]
    public async Task RunProcess_pre_cancel_does_not_start()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var result = await PowerCfgProcessRunner.RunProcessAsync("cmd.exe", "/c echo forbidden", TimeSpan.FromSeconds(2), cancellation.Token);
        result.Started.Should().BeFalse();
        result.FailureKind.Should().Be("cancelled");
    }

    [Fact]
    public async Task RunProcess_deadline_and_elapsed_follow_the_injected_clock()
    {
        // 截止时间只由注入时钟决定：真实时间流逝再久也不会超时；推进虚拟时间到截止点才超时。
        var clock = new ManualTimerTimeProvider();
        var run = PowerCfgProcessRunner.RunProcessAsync("cmd.exe", "/c ping localhost -n 30 > nul",
            TimeSpan.FromSeconds(1), timeProvider: clock);

        // 反向窗口：真实时间已超过 1 秒截止时间；若截止仍按真实时钟计算，此时必已返回 timed-out。
        await Task.Delay(TimeSpan.FromMilliseconds(1500));
        run.IsCompleted.Should().BeFalse("the deadline must not elapse on wall-clock time");

        clock.Advance(TimeSpan.FromSeconds(1));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));
        result.FailureKind.Should().Be("timed-out");
        result.TerminationConfirmed.Should().BeTrue();
        result.CleanupEvidence.Should().Be("confirmed");
        result.ElapsedMilliseconds.Should().Be(1000, "elapsed is measured on the injected clock");
    }

    [Theory]
    [InlineData("Out")]
    [InlineData("Error")]
    public async Task RunProcess_limits_each_output_stream(string stream)
    {
        // 虚拟时间不推进：截止时间永不到达，只有输出超限能结束本次运行。
        var clock = new ManualTimerTimeProvider();
        var result = await PowerCfgProcessRunner.RunProcessAsync("powershell.exe",
            $"-NoProfile -Command \"[Console]::{stream}.Write(('x' * 100000)); Start-Sleep -Seconds 10\"", TimeSpan.FromSeconds(5),
            timeProvider: clock).WaitAsync(ManualProcessDeadline.HangGuard);
        result.Succeeded.Should().BeFalse();
        result.StandardOutput.Length.Should().BeLessThanOrEqualTo(65536);
        result.StandardError.Length.Should().BeLessThanOrEqualTo(65536);
        result.FailureKind.Should().Be("output-limit");
        result.TerminationConfirmed.Should().BeTrue();
        result.ElapsedMilliseconds.Should().Be(0, "the output limit ends the run without waiting for the deadline");
    }

    [Fact]
    public async Task RunProcess_cancellation_is_bounded_and_confirmed()
    {
        // 子进程在调用返回前已启动；随后取消。虚拟时间不推进，结果与 10 秒截止和收尾等待无关。
        var clock = new ManualTimerTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var run = PowerCfgProcessRunner.RunProcessAsync("cmd.exe", "/c ping localhost -n 20 > nul", TimeSpan.FromSeconds(10),
            cancellation.Token, timeProvider: clock);
        try
        {
            cancellation.Cancel();
            var result = await run.WaitAsync(ManualProcessDeadline.HangGuard);
            result.FailureKind.Should().Be("cancelled");
            result.TerminationConfirmed.Should().BeTrue();
            result.ElapsedMilliseconds.Should().Be(0, "cancellation is confirmed without waiting for the deadline");
        }
        finally { await ManualProcessDeadline.DrainAsync(clock, run); }
    }

    [Fact]
    public async Task RunProcess_deadline_covers_descendant_held_pipes_and_reports_uncertain_cleanup()
    {
        // 先确认场景已真实建立（父进程已退出、后代仍持有管道），再推进虚拟时间越过截止点与收尾等待。
        using var fixture = new DescendantFixture();
        var clock = new ManualTimerTimeProvider();
        var run = PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments, TimeSpan.FromSeconds(2),
            timeProvider: clock);
        try
        {
            fixture.WaitParentExitedWithDescendantAlive(ManualProcessDeadline.HangGuard)
                .Should().BeTrue("the scenario needs an exited parent whose descendant still holds the pipes");
            var result = await ManualProcessDeadline.ExpireAsync(clock, run, TimeSpan.FromSeconds(2));
            result.Succeeded.Should().BeFalse();
            result.FailureKind.Should().Be("cleanup-unconfirmed");
            result.TerminationConfirmed.Should().BeFalse();
            result.ElapsedMilliseconds.Should().Be(2250, "the run is bounded by the 2s deadline plus the 250ms settle wait");
        }
        finally { await ManualProcessDeadline.DrainAsync(clock, run); }
    }

    [Fact]
    public async Task RunProcess_rejects_finite_oversize_output()
    {
        var clock = new ManualTimerTimeProvider();
        var result = await PowerCfgProcessRunner.RunProcessAsync("powershell.exe",
            "-NoProfile -Command \"[Console]::Out.Write(('x' * 100000))\"", TimeSpan.FromSeconds(5),
            timeProvider: clock).WaitAsync(ManualProcessDeadline.HangGuard);
        result.Succeeded.Should().BeFalse();
        result.FailureKind.Should().Be("output-limit");
    }

    [Fact]
    public void RunProcess_reports_timeout_and_kills_child_when_wait_exceeds_timeout()
    {
        var result = PowerCfgProcessRunner.RunProcess(
            "cmd.exe",
            "/c ping localhost -n 8 > nul",
            TimeSpan.FromSeconds(1));

        result.Started.Should().BeTrue();
        result.TimedOut.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task RunProcess_returns_output_for_fast_command()
    {
        // 虚拟时间不推进：负载下命令即使启动缓慢也不会被误判超时。
        var result = await PowerCfgProcessRunner.RunProcessAsync(
            "cmd.exe",
            "/c echo hello-powercfg-runner",
            TimeSpan.FromSeconds(5),
            timeProvider: new ManualTimerTimeProvider()).WaitAsync(ManualProcessDeadline.HangGuard);

        result.Succeeded.Should().BeTrue();
        result.StandardOutput.Should().Contain("hello-powercfg-runner");
    }

    [Fact]
    public void RunProcess_reports_start_failure_without_faking_success()
    {
        var result = PowerCfgProcessRunner.RunProcess(
            "missing-powercfg-test-executable.exe",
            "",
            TimeSpan.FromSeconds(1));

        result.Started.Should().BeFalse();
        result.Succeeded.Should().BeFalse();
        result.ExitCode.Should().BeNull();
    }

    [Fact]
    public async Task Pipes_closing_inside_the_settle_wait_prove_cleanup_despite_the_parent_exiting_first()
    {
        // No `using`: TestTaskSettle owns these and releases them only after every task has ended.
        var fixture = new DescendantFixture();
        var stop = new CancellationTokenSource();
        var clock = new ManualTimerTimeProvider();
        Task<PowerCfgCommandResult>? run = null;
        PowerCfgProcessRunner.UseAfterTerminationRequestForTests(fixture.SignalDescendantExit);
        try
        {
            run = PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments, TimeSpan.FromSeconds(15), stop.Token,
                timeProvider: clock);
            fixture.WaitParentExitedWithDescendantAlive(ManualProcessDeadline.HangGuard)
                .Should().BeTrue("the scenario needs an exited parent whose descendant still holds the pipes");
            stop.Cancel();
            // 虚拟时间不推进，收尾等待不会结束：管道 EOF 是唯一能让本次运行返回的事件。
            var result = await run.WaitAsync(ManualProcessDeadline.HangGuard);
            result.FailureKind.Should().Be("cancelled");
            result.TerminationConfirmed.Should().BeTrue("both pipes reached EOF inside the 250ms settle wait");
            result.CleanupEvidence.Should().Be("confirmed");
        }
        finally
        {
            // Unblock everything first, then wait for every task; resources go last.
            PowerCfgProcessRunner.UseAfterTerminationRequestForTests(null);
            stop.Cancel();
            fixture.KillAndWait();
            await ManualProcessDeadline.DrainAsync(clock, run);
            await TestTaskSettle.SettleAsync([run], stop, fixture);
        }
    }

    [Fact]
    public async Task Pipes_closing_after_the_settle_wait_leave_cleanup_unconfirmed()
    {
        // No `using`: TestTaskSettle owns these and releases them only after every task has ended.
        var fixture = new DescendantFixture();
        var stop = new CancellationTokenSource();
        var clock = new ManualTimerTimeProvider();
        Task<PowerCfgCommandResult>? run = null;
        try
        {
            run = PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments, TimeSpan.FromSeconds(15), stop.Token,
                timeProvider: clock);
            fixture.WaitParentExitedWithDescendantAlive(ManualProcessDeadline.HangGuard).Should().BeTrue();
            stop.Cancel();
            // 后代在收尾等待结束之前一直持有管道：虚拟时间走完 250ms 后才会让它退出（见 finally）。
            // 取消路径上截止时间未到达，收尾期间测试时钟上有两个定时器（截止 + 收尾）。
            var result = await ManualProcessDeadline.SettleAsync(clock, run, activeTimersWhileSettling: 2);
            result.FailureKind.Should().Be("cleanup-unconfirmed");
            result.CleanupEvidence.Should().Be("pipes-open");
            result.PendingCleanup.Should().BeNull("a caller that does not retain gets nothing to own");
        }
        finally
        {
            // Unblock everything first, then wait for every task (one timing out never skips the other).
            stop.Cancel();
            fixture.KillAndWait();
            await ManualProcessDeadline.DrainAsync(clock, run);
            await TestTaskSettle.SettleAsync([run], stop, fixture);
        }
    }

    [Fact]
    public async Task Held_pipes_after_parent_exit_are_reported_as_pipes_open()
    {
        using var fixture = new DescendantFixture();
        var clock = new ManualTimerTimeProvider();
        var run = PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments, TimeSpan.FromSeconds(2),
            timeProvider: clock);
        try
        {
            fixture.WaitParentExitedWithDescendantAlive(ManualProcessDeadline.HangGuard)
                .Should().BeTrue("the scenario needs an exited parent whose descendant still holds the pipes");
            var result = await ManualProcessDeadline.ExpireAsync(clock, run, TimeSpan.FromSeconds(2));
            result.FailureKind.Should().Be("cleanup-unconfirmed");
            result.TerminationConfirmed.Should().BeFalse();
            result.CleanupEvidence.Should().Be("pipes-open");
            result.PendingCleanup.Should().BeNull("a caller that does not retain gets nothing to own");
        }
        finally { await ManualProcessDeadline.DrainAsync(clock, run); }
    }

    [Fact]
    public async Task Retained_child_is_handed_over_and_proven_only_after_the_descendant_exits()
    {
        using var fixture = new DescendantFixture();
        var clock = new ManualTimerTimeProvider();
        UnconfirmedChild? pending = null;
        var run = PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments,
            TimeSpan.FromSeconds(2), retainUnconfirmed: true, timeProvider: clock);
        try
        {
            fixture.WaitParentExitedWithDescendantAlive(ManualProcessDeadline.HangGuard)
                .Should().BeTrue("the scenario needs an exited parent whose descendant still holds the pipes");
            var result = await ManualProcessDeadline.ExpireAsync(clock, run, TimeSpan.FromSeconds(2));
            result.FailureKind.Should().Be("cleanup-unconfirmed");
            pending = result.PendingCleanup;
            pending.Should().NotBeNull("the retaining caller owns the unproven child");
            pending!.TryConfirm().Should().BeFalse();
            pending.Evidence.Should().Be("pipes-open");

            fixture.KillAndWait();
            SpinWait.SpinUntil(() => pending.TryConfirm(), ManualProcessDeadline.HangGuard).Should().BeTrue();
            pending.Evidence.Should().Be("confirmed");
        }
        finally
        {
            // Even after a failed assertion: end the descendant so the held readers reach EOF, then let
            // the proof release the process handle and the reader token source.
            fixture.KillAndWait();
            await ManualProcessDeadline.DrainAsync(clock, run);
            if (pending is not null) SpinWait.SpinUntil(() => pending.TryConfirm(), ManualProcessDeadline.HangGuard);
        }
    }

    [Fact]
    public void JudgeCleanup_confirms_exited_process_with_eof_pipes_even_when_kill_raced_with_exit()
    {
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        proc.WaitForExit(5000).Should().BeTrue();
        var eof = Task.FromResult(new PipeReadOutcome("", true));

        PowerCfgProcessRunner.JudgeCleanup(killSucceeded: false, proc, eof, eof)
            .Should().Be("confirmed", "子进程已确认退出且双管道到达 EOF 时，先前的 Kill 竞态异常不得误判为 kill-failed");
    }

    [Fact]
    public void UnconfirmedChild_with_exited_process_and_faulted_reader_stays_unconfirmed_and_releases_handles()
    {
        var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        proc.WaitForExit(5000).Should().BeTrue();
        var readerCts = new CancellationTokenSource();
        var faulted = Task.FromException<PipeReadOutcome>(new IOException("pipe broken"));
        var eof = Task.FromResult(new PipeReadOutcome("", true));
        var child = UnconfirmedChild.FromProcess(proc, faulted, eof, readerCts, "reader-failed");

        child.TryConfirm().Should().BeFalse("PWR-INV-CLEANUP-REOPEN: 故障读取永久不可证实重开");
        child.Evidence.Should().Be("reader-failed");

        // 确认进程与 CTS 已在进入不可逆终态时释放，不再永久泄漏内核句柄
        Action accessDisposedCts = () => _ = readerCts.Token;
        accessDisposedCts.Should().Throw<ObjectDisposedException>("进入不可逆 reader-failed 终态后应释放已退出进程与 CTS 句柄");
    }
}
