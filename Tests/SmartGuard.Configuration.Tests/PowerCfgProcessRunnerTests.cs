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
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await PowerCfgProcessRunner.RunProcessAsync("powershell.exe",
            $"-NoProfile -Command \"[Console]::{stream}.Write(('x' * 100000)); Start-Sleep -Seconds 10\"", TimeSpan.FromSeconds(5));
        result.Succeeded.Should().BeFalse();
        result.StandardOutput.Length.Should().BeLessThanOrEqualTo(65536);
        result.StandardError.Length.Should().BeLessThanOrEqualTo(65536);
        result.FailureKind.Should().Be("output-limit");
        result.TerminationConfirmed.Should().BeTrue();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task RunProcess_cancellation_is_bounded_and_confirmed()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await PowerCfgProcessRunner.RunProcessAsync("cmd.exe", "/c ping localhost -n 20 > nul", TimeSpan.FromSeconds(10), cancellation.Token);
        result.FailureKind.Should().Be("cancelled");
        result.TerminationConfirmed.Should().BeTrue();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RunProcess_deadline_covers_descendant_held_pipes_and_reports_uncertain_cleanup()
    {
        var pidPath = Path.Combine(Path.GetTempPath(), $"smartguard-process-test-{Guid.NewGuid():N}.pid");
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await PowerCfgProcessRunner.RunProcessAsync("powershell.exe",
                $"-NoProfile -Command \"$p = Start-Process powershell.exe -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 20' -NoNewWindow -PassThru; [IO.File]::WriteAllText('{pidPath}', [string]$p.Id);\"",
                TimeSpan.FromSeconds(2));
            result.Succeeded.Should().BeFalse();
            result.FailureKind.Should().Be("cleanup-unconfirmed");
            result.TerminationConfirmed.Should().BeFalse();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        }
        finally
        {
            // This child deliberately outlives its parent. The fixture, not the runner, owns
            // its explicit PID and must remove it even when an assertion fails.
            if (File.Exists(pidPath))
            {
                var pid = int.Parse(File.ReadAllText(pidPath, System.Text.Encoding.UTF8));
                try
                {
                    using var child = System.Diagnostics.Process.GetProcessById(pid);
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit(1000).Should().BeTrue();
                }
                catch (ArgumentException) { }
                File.Delete(pidPath);
            }
        }
    }

    [Fact]
    public async Task RunProcess_rejects_finite_oversize_output()
    {
        var result = await PowerCfgProcessRunner.RunProcessAsync("powershell.exe",
            "-NoProfile -Command \"[Console]::Out.Write(('x' * 100000))\"", TimeSpan.FromSeconds(5));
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
    public void RunProcess_returns_output_for_fast_command()
    {
        var result = PowerCfgProcessRunner.RunProcess(
            "cmd.exe",
            "/c echo hello-powercfg-runner",
            TimeSpan.FromSeconds(5));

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
        Task<PowerCfgCommandResult>? run = null;
        PowerCfgProcessRunner.UseAfterTerminationRequestForTests(fixture.SignalDescendantExit);
        try
        {
            run = PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments, TimeSpan.FromSeconds(15), stop.Token);
            fixture.WaitParentExitedWithDescendantAlive(TimeSpan.FromSeconds(10))
                .Should().BeTrue("the scenario needs an exited parent whose descendant still holds the pipes");
            stop.Cancel();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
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
            await TestTaskSettle.SettleAsync([run], stop, fixture);
        }
    }

    [Fact]
    public async Task Pipes_closing_after_the_settle_wait_leave_cleanup_unconfirmed()
    {
        // No `using`: TestTaskSettle owns these and releases them only after every task has ended.
        var fixture = new DescendantFixture();
        var stop = new CancellationTokenSource();
        Task<PowerCfgCommandResult>? run = null;
        Task? lateSignal = null;
        // The descendant dies one second after the termination request, well outside the 250ms budget.
        PowerCfgProcessRunner.UseAfterTerminationRequestForTests(() =>
            lateSignal = Task.Delay(1000).ContinueWith(_ => fixture.SignalDescendantExit(), TaskScheduler.Default));
        try
        {
            run = PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments, TimeSpan.FromSeconds(15), stop.Token);
            fixture.WaitParentExitedWithDescendantAlive(TimeSpan.FromSeconds(10)).Should().BeTrue();
            stop.Cancel();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
            result.FailureKind.Should().Be("cleanup-unconfirmed");
            result.CleanupEvidence.Should().Be("pipes-open");
            result.PendingCleanup.Should().BeNull("a caller that does not retain gets nothing to own");
        }
        finally
        {
            // Unblock everything first, then wait for every task (one timing out never skips the other).
            PowerCfgProcessRunner.UseAfterTerminationRequestForTests(null);
            stop.Cancel();
            fixture.KillAndWait();
            await TestTaskSettle.SettleAsync([run, lateSignal], stop, fixture);
        }
    }

    [Fact]
    public async Task Held_pipes_after_parent_exit_are_reported_as_pipes_open()
    {
        using var fixture = new DescendantFixture();
        var result = await PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments, TimeSpan.FromSeconds(2));
        result.FailureKind.Should().Be("cleanup-unconfirmed");
        result.TerminationConfirmed.Should().BeFalse();
        result.CleanupEvidence.Should().Be("pipes-open");
        result.PendingCleanup.Should().BeNull("a caller that does not retain gets nothing to own");
    }

    [Fact]
    public async Task Retained_child_is_handed_over_and_proven_only_after_the_descendant_exits()
    {
        using var fixture = new DescendantFixture();
        UnconfirmedChild? pending = null;
        try
        {
            var result = await PowerCfgProcessRunner.RunProcessAsync("powershell.exe", fixture.ParentArguments,
                TimeSpan.FromSeconds(2), retainUnconfirmed: true);
            result.FailureKind.Should().Be("cleanup-unconfirmed");
            pending = result.PendingCleanup;
            pending.Should().NotBeNull("the retaining caller owns the unproven child");
            pending!.TryConfirm().Should().BeFalse();
            pending.Evidence.Should().Be("pipes-open");

            fixture.KillAndWait();
            SpinWait.SpinUntil(() => pending.TryConfirm(), TimeSpan.FromSeconds(5)).Should().BeTrue();
            pending.Evidence.Should().Be("confirmed");
        }
        finally
        {
            // Even after a failed assertion: end the descendant so the held readers reach EOF, then let
            // the proof release the process handle and the reader token source.
            fixture.KillAndWait();
            if (pending is not null) SpinWait.SpinUntil(() => pending.TryConfirm(), TimeSpan.FromSeconds(5));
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
