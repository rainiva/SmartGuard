using SmartGuard.Engine.Infrastructure;
using SmartGuard.Configuration;
using Xunit;

namespace SmartGuard.Engine.Tests;

public class WmiProbeProcessTests
{
  [Fact]
  public void Wmi_process_boundary_exists()
  {
    Assert.NotNull(typeof(BrightnessService).Assembly.GetType("SmartGuard.Engine.Infrastructure.WmiProbeProcess"));
  }

  [Fact]
  public void Pre_cancelled_probe_never_starts()
  {
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) => { calls++; return Task.FromResult(Reply("SGWMI1|brightness|50")); });
    using var stop = new CancellationTokenSource();
    stop.Cancel();
    Assert.Equal(-1, probe.ReadBrightness(stop.Token));
    Assert.Equal(0, calls);
  }

  [Fact]
  public async Task Busy_probe_has_zero_queue_and_ignores_invalid_reply()
  {
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource<PowerCfgCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) => { Interlocked.Increment(ref calls); entered.SetResult(); return finish.Task; });
    var first = Task.Run(() => probe.ReadBrightness());
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
    Assert.Equal(-1, probe.ReadBrightness());
    Assert.Equal(1, calls);
    finish.SetResult(Reply("SGWMI1|brightness|101"));
    Assert.Equal(-1, await first);
  }

  [Theory]
  [InlineData("SGWMI1|brightness|50")]
  [InlineData("garbage")]
  public void Only_valid_versioned_reply_is_accepted(string reply)
  {
    var probe = new WmiProbeProcess((_, _, _, _) => Task.FromResult(Reply(reply)));
    Assert.Equal(reply.StartsWith("SGWMI1") ? 50 : -1, probe.ReadBrightness());
  }

  private static PowerCfgCommandResult Reply(string text) => new(true, false, 0, text, "");

  [Fact]
  public void Battery_success_does_not_recover_a_brightness_failure()
  {
    var clock = new Clock();
    var events = new List<WmiProbeObservation>();
    var first = true;
    var probe = new WmiProbeProcess((_, args, _, _) =>
    {
      if (first) { first = false; return Task.FromResult(Reply("invalid")); }
      return Task.FromResult(Reply(args.Contains("battery-read") ? "SGWMI1|battery|80|ac" : "SGWMI1|brightness|50"));
    }, clock, events.Add);
    probe.ReadBrightness();
    clock.Advance(TimeSpan.FromSeconds(30));
    Assert.NotNull(probe.ReadBattery());
    Assert.Single(events);
    Assert.Equal(50, probe.ReadBrightness());
    Assert.Equal("brightness-read", events[1].Operation);
    Assert.True(events[1].Recovered);
  }

  [Fact]
  public async Task Observer_does_not_hold_process_ownership_lock()
  {
    using var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var probe = new WmiProbeProcess((_, _, _, _) => Task.FromResult(Reply("invalid")), observe: _ =>
    {
      entered.Set();
      Assert.True(release.Wait(TimeSpan.FromSeconds(60)));
    });
    var first = Task.Run(() => probe.ReadBrightness());
    try
    {
      Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
      Assert.Equal(-1, await Task.Run(() => probe.ReadBrightness()).WaitAsync(TimeSpan.FromSeconds(10)));
    }
    finally { release.Set(); }
    Assert.Equal(-1, await first);
  }

  [Fact]
  public void Cancellation_during_execution_discards_even_a_successful_late_reply()
  {
    using var stop = new CancellationTokenSource();
    var events = new List<WmiProbeObservation>();
    var probe = new WmiProbeProcess((_, _, _, _) =>
    {
      stop.Cancel();
      return Task.FromResult(Reply("SGWMI1|brightness|42"));
    }, observe: events.Add);
    Assert.Equal(-1, probe.ReadBrightness(stop.Token));
    Assert.Equal("cancelled", Assert.Single(events).FailureKind);
    Assert.False(events[0].Recovered);
  }

  [Fact]
  public async Task Cancellation_accepts_cleanup_certificate_without_accepting_late_business_reply()
  {
    using var stop = new CancellationTokenSource();
    var events = new List<WmiProbeObservation>();
    var probe = new WmiProbeProcess(async (_, args, _, token) =>
    {
      if (args.Contains("battery-read")) return Reply("SGWMI1|battery|5|battery");
      stop.Cancel();
      await Task.Delay(100);
      return Reply("SGWMI1|brightness|50");
    }, observe: events.Add);
    Assert.Equal(-1, await Task.Run(() => probe.ReadBrightness(stop.Token)));
    Assert.Equal((5, (bool?)false), probe.ReadBattery());
    Assert.True(Assert.Single(events).TerminationConfirmed);
    Assert.InRange(events[0].ElapsedMilliseconds, 50, 1000);
  }

  [Fact]
  public void Sustained_failure_reports_bounded_summary_and_retains_skipped_count()
  {
    // While an unproven child is held, rejections are their own cleanup-pending fact: the first one is
    // reported at once, later ones merge for 60 seconds, and none of them counts toward the failure summary.
    var clock = new Clock();
    var events = new List<WmiProbeObservation>();
    var probe = new WmiProbeProcess((_, _, _, _) => Task.FromResult(
      new PowerCfgCommandResult(true, true, null, "", "")
      { FailureKind = "cleanup-unconfirmed", TerminationConfirmed = false }), clock, events.Add);
    probe.ReadBrightness();
    Assert.Equal("cleanup-unconfirmed", Assert.Single(events).FailureKind);
    for (var i = 0; i < 100; i++) probe.ReadBrightness();
    Assert.Equal(2, events.Count);
    Assert.Equal("cleanup-pending", events[1].FailureKind);
    Assert.Equal(0, events[1].SuppressedCount);
    clock.Advance(TimeSpan.FromSeconds(60));
    probe.ReadBrightness();
    Assert.Equal(3, events.Count);
    Assert.Equal("cleanup-pending", events[2].FailureKind);
    Assert.Equal(99, events[2].SuppressedCount);
    Assert.Equal("unprovable", events[2].PendingCleanupEvidence);
  }

  [Fact]
  public void Failure_cools_down_then_first_success_reports_recovery_and_cumulative_suppression()
  {
    var clock = new Clock();
    var events = new List<WmiProbeObservation>();
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, budget, _) =>
    {
      Assert.Equal(TimeSpan.FromSeconds(2), budget);
      return Task.FromResult(++calls == 1
        ? new PowerCfgCommandResult(true, true, null, "", "") { FailureKind = "timed-out" }
        : Reply("SGWMI1|brightness|42"));
    }, clock, events.Add);
    Assert.Equal(-1, probe.ReadBrightness());
    Assert.Equal(-1, probe.ReadBrightness());
    Assert.Single(events);
    Assert.Equal(1, calls);
    clock.Advance(TimeSpan.FromSeconds(30));
    Assert.Equal(42, probe.ReadBrightness());
    Assert.Equal(2, events.Count);
    Assert.True(events[1].Recovered);
    Assert.Equal(1, events[1].SuppressedCount);
  }

  private static PowerCfgCommandResult Unconfirmed(UnconfirmedChild? child) =>
    new(true, true, null, "", "") { FailureKind = "cleanup-unconfirmed", TerminationConfirmed = false,
      CleanupEvidence = "pipes-open", PendingCleanup = child };

  [Fact]
  public void Proven_cleanup_reopens_spawning_and_is_recorded_once()
  {
    var clock = new Clock();
    var events = new List<WmiProbeObservation>();
    var released = false;
    var calls = 0;
    var probe = new WmiProbeProcess((_, args, _, _) => Task.FromResult(++calls == 1
      ? Unconfirmed(UnconfirmedChild.ForTests(() => (released, released ? "confirmed" : "pipes-open"), "pipes-open"))
      : Reply("SGWMI1|battery|80|ac")), clock, events.Add);

    Assert.Equal(-1, probe.ReadBrightness());
    Assert.Null(probe.ReadBattery());
    Assert.Equal(1, calls);
    clock.Advance(TimeSpan.FromSeconds(5));
    released = true;
    Assert.NotNull(probe.ReadBattery());
    Assert.Equal(2, calls);
    var reopen = Assert.Single(events, e => e.Operation == "process-cleanup");
    Assert.True(reopen.Recovered);
    Assert.Equal(5000, reopen.ElapsedMilliseconds);
  }

  [Fact]
  public void Unprovable_cleanup_keeps_spawning_closed()
  {
    var clock = new Clock();
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) => { calls++; return Task.FromResult(Unconfirmed(null)); }, clock);
    Assert.Equal(-1, probe.ReadBrightness());
    clock.Advance(TimeSpan.FromDays(1));
    Assert.Null(probe.ReadBattery());
    probe.SetBrightness(50);
    Assert.Equal(1, calls);
  }

  [Fact]
  public void Rejection_is_its_own_observation_and_never_extends_the_failure_cooldown()
  {
    var clock = new Clock();
    var events = new List<WmiProbeObservation>();
    var released = false;
    var calls = 0;
    var probe = new WmiProbeProcess((_, args, _, _) => Task.FromResult(++calls == 1
      ? Unconfirmed(UnconfirmedChild.ForTests(() => (released, released ? "confirmed" : "not-exited"), "pipes-open"))
      : args.Contains("battery-read") ? Reply("SGWMI1|battery|80|ac") : Reply("SGWMI1|brightness|50")), clock, events.Add);

    Assert.Equal(-1, probe.ReadBrightness());                 // closes spawning
    Assert.Null(probe.ReadBattery());                         // first rejection: reported at once
    var first = Assert.Single(events, e => e.FailureKind == "cleanup-pending");
    Assert.Equal("battery-read", first.Operation);
    Assert.Equal("not-started", first.CleanupEvidence);
    Assert.Equal("not-exited", first.PendingCleanupEvidence);
    Assert.True(first.TerminationConfirmed, "this call started nothing");
    for (var i = 0; i < 5; i++) Assert.Null(probe.ReadBattery());
    Assert.Single(events, e => e.FailureKind == "cleanup-pending");   // coalesced inside 60 s
    clock.Advance(TimeSpan.FromSeconds(60));
    Assert.Null(probe.ReadBattery());
    Assert.Equal(5, events.Last(e => e.FailureKind == "cleanup-pending").SuppressedCount);

    released = true;
    Assert.NotNull(probe.ReadBattery());                      // battery has no failure of its own
    Assert.Equal(80, probe.ReadBattery()!.Value.Percent);
    Assert.Equal(50, probe.ReadBrightness());                 // its 30 s cooldown from the original failure has passed
  }

  [Fact]
  public async Task Confirmation_in_progress_rejects_concurrent_requests_without_a_second_proof()
  {
    // No `using`: TestTaskSettle owns the events and releases them only after every task has ended.
    var entered = new ManualResetEventSlim();
    var release = new ManualResetEventSlim();
    var proofs = 0;
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
      ? Unconfirmed(UnconfirmedChild.ForTests(() =>
        {
          Interlocked.Increment(ref proofs);
          entered.Set();
          release.Wait(TimeSpan.FromSeconds(60));
          return (true, "confirmed");
        }, "pipes-open"))
      : Reply("SGWMI1|battery|80|ac")));
    Task<(int, bool?)?>? confirming = null;
    Task<(int, bool?)?>? concurrent = null;
    try
    {
      Assert.Equal(-1, probe.ReadBrightness());
      confirming = Task.Run(() => probe.ReadBattery());
      Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
      concurrent = Task.Run(() => probe.ReadBattery());
      Assert.Null(await concurrent.WaitAsync(TimeSpan.FromSeconds(10)));
      Assert.Equal(1, Volatile.Read(ref proofs));
      release.Set();
      Assert.NotNull(await confirming.WaitAsync(TimeSpan.FromSeconds(30)));
      Assert.Equal(1, proofs);
      Assert.Equal(2, calls);   // the confirming request itself ran right after the proof
    }
    finally
    {
      release.Set();
      await TestTaskSettle.SettleAsync([confirming, concurrent], entered, release);
    }
  }

  [Fact]
  public async Task A_request_arriving_during_a_failing_execution_never_starts_a_second_child()
  {
    // The interleaving from the review: B is executing and will leave an unproven child; A arrives
    // meanwhile. Admission is one decision under one lock, so A is rejected while B holds the slot, and
    // after B no request starts a child while B's child is held.
    var entered = new ManualResetEventSlim();
    var release = new ManualResetEventSlim();
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) =>
    {
      Interlocked.Increment(ref calls);
      entered.Set();
      release.Wait(TimeSpan.FromSeconds(60));
      return Task.FromResult(Unconfirmed(UnconfirmedChild.ForTests(() => (false, "not-exited"), "not-exited")));
    });
    Task<int>? b = null;
    Task<(int, bool?)?>? a = null;
    try
    {
      b = Task.Run(() => probe.ReadBrightness());
      Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
      a = Task.Run(() => probe.ReadBattery());
      Assert.Null(await a.WaitAsync(TimeSpan.FromSeconds(10)));
      release.Set();
      Assert.Equal(-1, await b.WaitAsync(TimeSpan.FromSeconds(30)));
      Assert.Null(probe.ReadBattery());
      Assert.Equal(1, Volatile.Read(ref calls));
    }
    finally
    {
      release.Set();
      await TestTaskSettle.SettleAsync([b, a], entered, release);
    }
  }

  [Fact]
  public async Task No_execution_ever_starts_while_a_child_is_held()
  {
    // Invariant guard under contention: every execution leaves a provable child, so each round is
    // failure -> proof -> re-execution. The executor records a violation whenever it is entered while a
    // child is held. The production 30 s cooldown stays in force: the proof advances a controllable clock
    // past it, so the guard really reaches the re-execution instead of stopping at the cooldown.
    var clock = new ConcurrentClock();
    WmiProbeProcess? probe = null;
    var violations = 0;
    var executions = 0;
    var proofs = 0;
    probe = new WmiProbeProcess((_, _, _, _) =>
    {
      if (probe!.HasPendingCleanupForTests) Interlocked.Increment(ref violations);
      Interlocked.Increment(ref executions);
      return Task.FromResult(Unconfirmed(UnconfirmedChild.ForTests(() =>
      {
        Interlocked.Increment(ref proofs);
        clock.Advance(TimeSpan.FromSeconds(31));
        return (true, "confirmed");
      }, "pipes-open")));
    }, clock);
    var workers = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
    {
      for (var i = 0; i < 500; i++) probe.ReadBattery();
    })).ToArray();
    try { await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30)); }
    finally { await TestTaskSettle.SettleAsync(workers); }
    Assert.Equal(0, violations);
    Assert.True(executions > 10, $"failure -> proof -> re-execution must repeat (executions={executions})");
    Assert.True(proofs >= executions - 1, $"every re-execution follows a proof (proofs={proofs}, executions={executions})");
  }

  // Thread-safe controllable clock for the contention guard.
  private sealed class ConcurrentClock : TimeProvider
  {
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
  }

  [Fact]
  public async Task Nonreturning_executor_is_held_and_its_late_proof_reopens_spawning()
  {
    var late = new TaskCompletionSource<PowerCfgCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) => Interlocked.Increment(ref calls) == 1 ? late.Task : Task.FromResult(Reply("SGWMI1|battery|80|ac")));
    try
    {
      Assert.Equal(-1, await Task.Run(() => probe.ReadBrightness()).WaitAsync(TimeSpan.FromSeconds(30)));
      Assert.Null(probe.ReadBattery());
      late.SetResult(Reply("SGWMI1|brightness|44"));            // the late result certifies its own cleanup
      Assert.NotNull(probe.ReadBattery());
      Assert.Equal(2, calls);
    }
    finally { late.TrySetResult(Reply("SGWMI1|brightness|44")); }
  }

  [Fact]
  public void Oversized_or_non_ascii_reply_is_rejected()
  {
    foreach (var text in new[] { "SGWMI1|brightness|" + new string('0', 200) + "1", "SGWMI1|brightness|５０" })
    {
      var probe = new WmiProbeProcess((_, _, _, _) => Task.FromResult(Reply(text)));
      Assert.Equal(-1, probe.ReadBrightness());
    }
  }

  [Theory]
  [InlineData("SGWMI1|battery|75|ac", true)]
  [InlineData("SGWMI1|battery|75|battery", false)]
  public void Battery_protocol_preserves_ac_hint(string text, bool onAc)
  {
    var probe = new WmiProbeProcess((_, _, _, _) => Task.FromResult(Reply(text)));
    Assert.Equal((75, (bool?)onAc), probe.ReadBattery());
  }

  [Fact]
  public void Operation_failure_does_not_cool_other_operations()
  {
    var probe = new WmiProbeProcess((_, args, _, _) => Task.FromResult(Reply(
      args.Contains("battery-read") ? "SGWMI1|battery|5|battery" : "invalid")));
    Assert.Equal(-1, probe.ReadBrightness());
    Assert.Equal((5, (bool?)false), probe.ReadBattery());
  }

  [Theory]
  [InlineData("unavailable")]
  [InlineData("wmi-failed")]
  [InlineData("provider-failed")]
  [InlineData("write-failed")]
  [InlineData("secret-path", "child-failed")]
  public void Child_error_protocol_preserves_only_safe_codes(string code, string? expected = null)
  {
    var events = new List<WmiProbeObservation>();
    var probe = new WmiProbeProcess((_, _, _, _) => Task.FromResult(
      new PowerCfgCommandResult(false, false, 3, "SGWMI1|error|" + code, "")), observe: events.Add);
    Assert.Equal(-1, probe.ReadBrightness());
    Assert.Equal(expected ?? code, Assert.Single(events).FailureKind);
  }

  [Fact]
  public void Suppression_counts_are_per_operation_interval_and_fault_cycle()
  {
    var clock = new Clock();
    var events = new List<WmiProbeObservation>();
    var fail = true;
    var probe = new WmiProbeProcess((_, args, _, _) => Task.FromResult(Reply(
      args.Contains("battery-read") ? "SGWMI1|battery|5|battery" : fail ? "invalid" : "SGWMI1|brightness|50")), clock, events.Add);
    probe.ReadBrightness();
    probe.ReadBrightness();
    probe.ReadBattery();
    clock.Advance(TimeSpan.FromSeconds(30));
    probe.ReadBrightness(); // a real repeat failure also belongs to the suppressed interval
    clock.Advance(TimeSpan.FromSeconds(30));
    probe.ReadBrightness();
    Assert.Equal(2, events[1].SuppressedCount);
    fail = false;
    clock.Advance(TimeSpan.FromSeconds(30));
    probe.ReadBrightness();
    Assert.Equal(0, events[2].SuppressedCount);
    fail = true;
    probe.ReadBrightness();
    Assert.Equal(0, events[3].SuppressedCount);
  }

  [Fact]
  public void Synchronous_executor_throw_before_spawning_does_not_permanently_lock_probe()
  {
    var clock = new Clock();
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) =>
    {
      if (++calls == 1)
        throw new InvalidOperationException("pre-spawn failure");
      return Task.FromResult(Reply("SGWMI1|battery|80|ac"));
    }, clock);

    Assert.Equal(-1, probe.ReadBrightness());
    Assert.False(probe.HasPendingCleanupForTests, "尚未启动子进程前的异常不应留下永久不可证实的 _pending");
    Assert.NotNull(probe.ReadBattery());
    Assert.Equal(2, calls);
  }

  [Fact]
  public void Business_cancellation_with_confirmed_cleanup_does_not_cooldown_subsequent_probes()
  {
    using var stop = new CancellationTokenSource();
    var calls = 0;
    var probe = new WmiProbeProcess((_, _, _, _) =>
    {
      if (++calls == 1)
      {
        stop.Cancel();
        return Task.FromResult(Reply("SGWMI1|brightness|42"));
      }
      return Task.FromResult(Reply("SGWMI1|brightness|77"));
    });

    Assert.Equal(-1, probe.ReadBrightness(stop.Token));
    Assert.Equal(77, probe.ReadBrightness());
    Assert.Equal(2, calls);
  }

  private sealed class Clock : TimeProvider
  {
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    internal void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
  }
}
