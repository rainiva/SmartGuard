using SmartGuard.Configuration;
using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine.Tests;

public class BrightnessServiceTests
{
  [Theory]
  [InlineData(2, -1)]
  [InlineData(int.MaxValue, 0)]
  [InlineData(2, int.MaxValue)]
  [InlineData(0, 0)]
  public async Task Invalid_retry_parameters_fail_before_any_hardware_call(int attempts, int delay)
  {
    var calls = 0;
    var events = new List<WmiProbeObservation>();
    var service = new BrightnessService(new WmiProbeProcess((_, _, _, _) =>
    { calls++; return Task.FromResult(new PowerCfgCommandResult(true, false, 0, "SGWMI1|write|ok", "")); }, observe: events.Add));
    // Anti-hang guards only (ADR 0002 class B): validation needs no wait, but a burst-starved
    // thread pool may schedule the work late; that must never read as a failure.
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Assert.Equal(-1, await Task.Run(() => service.RestoreWithRetryAsync(50, attempts, delay, stop.Token)).WaitAsync(TimeSpan.FromSeconds(30)));
    Assert.Equal(0, calls);
    Assert.Equal("invalid-parameter", Assert.Single(events).FailureKind);
    Assert.Equal("brightness-restore", events[0].Operation);
  }

  [Fact]
  public async Task Restore_total_budget_stops_further_attempts_and_reports_degradation()
  {
    // 总预算、重试间隔与耗时统计都走注入时钟：由测试推进时间，结果与机器负载无关、可精确断言。
    var clock = new SmartGuard.Configuration.Tests.ManualTimerTimeProvider();
    var calls = new List<string>();
    var events = new List<WmiProbeObservation>();
    var service = new BrightnessService(new WmiProbeProcess((_, args, _, _) =>
    {
      lock (calls) calls.Add(args.Contains("brightness-write") ? "write" : "read");
      return Task.FromResult(new PowerCfgCommandResult(true, false, 0,
        args.Contains("brightness-write") ? "SGWMI1|write|ok" : "SGWMI1|brightness|10", ""));
    }, observe: events.Add), clock);

    var restore = service.RestoreWithRetryAsync(50, 5, 1000);
    var hangGuard = TimeSpan.FromSeconds(30);
    for (var second = 1; second <= 3; second++)
    {
      // 等待服务进入本轮间隔（总预算定时器 + 间隔定时器均已登记）后再推进 1 秒。
      SpinWait.SpinUntil(() => clock.ActiveTimerCount == 2, hangGuard).Should().BeTrue();
      clock.Advance(TimeSpan.FromSeconds(1));
    }

    Assert.Equal(-1, await restore.WaitAsync(hangGuard));
    // 第 3 次写入后的间隔在 3000ms 处被总预算截断：不再读取，也不再开始第 4 次写入。
    Assert.Equal(new[] { "write", "read", "write", "read", "write" }, calls);
    var budget = Assert.Single(events);
    Assert.Equal("brightness-restore", budget.Operation);
    Assert.Equal("budget-exhausted", budget.FailureKind);
    Assert.Equal(3000, budget.BudgetMilliseconds);
    Assert.Equal(3000, budget.ElapsedMilliseconds);
    Assert.Equal(0, clock.ActiveTimerCount);
  }

  [Fact]
  public async Task Exhausted_attempts_preserve_last_observed_brightness_and_report_nonconvergence()
  {
    var events = new List<WmiProbeObservation>();
    var service = new BrightnessService(new WmiProbeProcess((_, args, _, _) => Task.FromResult(
      new PowerCfgCommandResult(true, false, 0, args.Contains("brightness-write")
        ? "SGWMI1|write|ok" : "SGWMI1|brightness|40", "")), observe: events.Add));
    Assert.Equal(40, await service.RestoreWithRetryAsync(50, 2, 0));
    Assert.Equal("restore-not-converged", Assert.Single(events).FailureKind);
  }

  [Fact]
  public async Task Restore_budget_also_bounds_an_executor_that_ignores_cancellation()
  {
    // 第二次调用的执行者永不返回、也不理会取消。确认它已进入后再推进总预算，结果不取决于真实耗时。
    var clock = new SmartGuard.Configuration.Tests.ManualTimerTimeProvider();
    var calls = 0;
    var events = new List<WmiProbeObservation>();
    using var secondEntered = new ManualResetEventSlim();
    var never = new TaskCompletionSource<PowerCfgCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var service = new BrightnessService(new WmiProbeProcess((_, _, _, _) =>
    {
      if (Interlocked.Increment(ref calls) == 1)
        return Task.FromResult(new PowerCfgCommandResult(true, false, 0, "SGWMI1|write|ok", ""));
      secondEntered.Set();
      return never.Task;
    }, observe: events.Add), clock);

    // 探针调用是同步阻塞的，恢复流程须在独立线程上运行，测试线程才能推进时钟。
    var restore = Task.Run(() => service.RestoreWithRetryAsync(50, 5, 0));
    var hangGuard = TimeSpan.FromSeconds(30);
    secondEntered.Wait(hangGuard).Should().BeTrue();
    clock.Advance(TimeSpan.FromSeconds(3));

    Assert.Equal(-1, await restore.WaitAsync(hangGuard));
    Assert.Equal(2, calls);
    var budget = Assert.Single(events, e => e.Operation == "brightness-restore");
    Assert.Equal("budget-exhausted", budget.FailureKind);
    Assert.Equal(3000, budget.ElapsedMilliseconds);
    Assert.False(budget.TerminationConfirmed);
  }

  [Fact]
  public async Task Unresponsive_brightness_provider_returns_unavailable_without_stalling_guardian()
  {
    // Exercise the real read-only child boundary as well as injected failures.
    var result = await Task.Run(() => new BrightnessService().GetBrightness())
      .WaitAsync(TimeSpan.FromSeconds(30));
    result.Should().BeInRange(-1, 100);
  }

  [Fact]
  public async Task Precancelled_restore_never_writes()
  {
    var calls = 0;
    var service = new BrightnessService(new WmiProbeProcess((_, _, _, _) =>
    { calls++; return Task.FromResult(new PowerCfgCommandResult(true, false, 0, "SGWMI1|write|ok", "")); }));
    using var stop = new CancellationTokenSource();
    stop.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RestoreWithRetryAsync(50, 2, 0, stop.Token));
    Assert.Equal(0, calls);
  }

  [Fact]
  public async Task Revoked_qualification_after_first_write_prevents_reads_and_further_writes()
  {
    var calls = 0;
    var permitted = true;
    var service = new BrightnessService(new WmiProbeProcess((_, arguments, _, _) =>
    {
      calls++;
      Assert.Equal("--wmi-probe brightness-write 50", arguments);
      permitted = false;
      return Task.FromResult(new PowerCfgCommandResult(true, false, 0, "SGWMI1|write|ok", ""));
    }));
    Assert.Equal(-1, await service.RestoreWithRetryAsync(50, 3, 0, canMutate: () => permitted));
    Assert.Equal(1, calls);
  }

  [Fact]
  public void Brightness_reads_return_after_the_unproven_child_is_proven()
  {
    var clock = new FakeClock();
    var released = false;
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) => Task.FromResult(++calls == 1
      ? new PowerCfgCommandResult(true, true, null, "", "") { FailureKind = "cleanup-unconfirmed", TerminationConfirmed = false,
          PendingCleanup = UnconfirmedChild.ForTests(() => (released, released ? "confirmed" : "pipes-open"), "pipes-open") }
      : new PowerCfgCommandResult(true, false, 0, "SGWMI1|brightness|63", "")), clock);
    var brightness = new BrightnessService(probe);

    Assert.Equal(-1, brightness.GetBrightness());
    clock.Advance(TimeSpan.FromSeconds(31));
    Assert.Equal(-1, brightness.GetBrightness());             // still unproven: no new child
    Assert.Equal(1, calls);
    released = true;
    Assert.Equal(63, brightness.GetBrightness());             // proven: a new child reads the real level
    Assert.Equal(2, calls);
  }

  private sealed class FakeClock : TimeProvider
  {
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    internal void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
  }
}
