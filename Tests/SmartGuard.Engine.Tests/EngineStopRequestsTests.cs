using System.Security.Principal;
using SmartGuard.Configuration;
using SmartGuard.Engine.Infrastructure;

namespace SmartGuard.Engine.Tests;

/// <summary>ENGINE-INV-STOP-REQUEST（Engine 侧）：停止事件被触发时恰好通知一次；没有通道时注册为空操作。</summary>
public sealed class EngineStopRequestsTests
{
  // Anti-hang only (ADR 0002 class B): the callback runs on the thread pool, which may be starved at test startup.
  private static readonly TimeSpan AntiHang = TimeSpan.FromSeconds(30);

  [Fact]
  public void A_signalled_stop_request_notifies_the_owner()
  {
    var name = $"Local\\SmartGuard.Test.Stop.{Guid.NewGuid():N}";
    using var signal = EngineStopSignal.TryCreate(name, $"D:P(A;;GA;;;{WindowsIdentity.GetCurrent().User!.Value})", out var failure);
    signal.Should().NotBeNull(failure);
    using var requested = new ManualResetEventSlim();

    using (EngineStopRequests.Register(signal, requested.Set))
    {
      EngineStopSignal.TryRequestStop(name).Should().BeTrue();
      requested.Wait(AntiHang).Should().BeTrue("the registered wait must observe the request");
    }
  }

  [Fact]
  public void Without_a_channel_registration_is_a_no_op()
  {
    var notified = false;
    using var registration = EngineStopRequests.Register(null, () => notified = true);
    registration.Should().NotBeNull();
    notified.Should().BeFalse();
  }

  [Fact]
  public void Stop_requests_are_recorded_as_their_own_exit_reason()
    => EngineExitReasons.Describe(EngineExitReasons.StopRequested).Should().Be("收到停止请求");
}
