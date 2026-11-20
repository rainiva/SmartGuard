using SmartGuard.Contracts;

namespace SmartGuard.Tray.Tests;

public class SingleInstanceActivationTests
{
  [Fact]
  public void TryNotifyExisting_returns_false_when_no_listener()
  {
    var component = "Test-" + Guid.NewGuid().ToString("N");

    SingleInstanceActivation.TryNotifyExisting(component, timeoutMs: 200)
      .Should().BeFalse();
  }

  [Fact]
  public void RunActivationServer_invokes_callback_when_notified()
  {
    var component = "Test-" + Guid.NewGuid().ToString("N");
    using var cts = new CancellationTokenSource();
    var signaled = new ManualResetEventSlim(false);

    // A dedicated thread, as the server blocks for its whole life; on a loaded runner a thread-pool
    // task may not create the pipe in time. The connect timeout is the readiness wait, so no fixed sleep.
    var serverTask = Task.Factory.StartNew(
      () => SingleInstanceActivation.RunActivationServer(component, () => signaled.Set(), cts.Token),
      CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    SingleInstanceActivation.TryNotifyExisting(component, timeoutMs: 10000).Should().BeTrue();
    signaled.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

    cts.Cancel();
    serverTask.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
  }

  [Fact]
  public void TryAcquire_recovers_ownership_when_previous_owner_abandoned_mutex()
  {
    var component = "Abandoned-" + Guid.NewGuid().ToString("N");
    SingleInstanceGuard? abandonedHolder = null;
    var worker = new Thread(() =>
    {
      // Acquire without releasing before thread exit to put the OS mutex into the abandoned state.
      abandonedHolder = SingleInstanceGuard.TryAcquire(component);
      abandonedHolder.IsOwner.Should().BeTrue();
    });
    worker.Start();
    worker.Join(TimeSpan.FromSeconds(5)).Should().BeTrue();

    try
    {
      using var recovered = SingleInstanceGuard.TryAcquire(component);
      recovered.IsOwner.Should().BeTrue("a restarted instance must take over an abandoned mutex instead of crashing");

      bool? contenderOwned = null;
      var contenderThread = new Thread(() =>
      {
        using var contender = SingleInstanceGuard.TryAcquire(component);
        contenderOwned = contender.IsOwner;
      });
      contenderThread.Start();
      contenderThread.Join(TimeSpan.FromSeconds(5)).Should().BeTrue();
      contenderOwned.Should().BeFalse("recovered ownership must still exclude concurrent instances");
    }
    finally
    {
      // Dispose the handle without releasing (thread already exited); ReleaseMutex catch ignores non-owner thread.
      abandonedHolder?.Dispose();
    }
  }
}
