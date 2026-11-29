using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

/// <summary>
/// ENGINE-INV-STOP-REQUEST：停止事件只允许管理员与 SYSTEM 触发；名称已被占用时 Engine 不使用该通道；
/// 请求方打不开或无权触发时报告失败，由调用方退回强制结束。
/// </summary>
public sealed class EngineStopSignalTests
{
  private static string UniqueName() => $"Local\\SmartGuard.Test.Stop.{Guid.NewGuid():N}";

  [Fact]
  public void Production_name_shares_the_core_single_instance_namespace()
    => EngineStopSignal.Name.Should().Be("Global\\SmartGuard.Core.Stop");

  [Fact]
  public void Owner_security_grants_only_administrators_and_system()
  {
    var descriptor = new RawSecurityDescriptor(EngineStopSignal.OwnerSecuritySddl);

    descriptor.DiscretionaryAcl.Should().NotBeNull();
    var allowed = descriptor.DiscretionaryAcl!.Cast<CommonAce>()
      .Where(ace => ace.AceType == AceType.AccessAllowed)
      .Select(ace => ace.SecurityIdentifier)
      .ToList();
    allowed.Should().BeEquivalentTo(new[]
    {
      new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
      new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
    });
    (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected).Should().NotBe(0, "inherited ACEs must not widen access");
  }

  [Fact]
  public void A_name_that_already_exists_is_refused_so_a_squatter_cannot_stop_the_guard()
  {
    var name = UniqueName();
    using var squatter = new EventWaitHandle(false, EventResetMode.ManualReset, name);

    using var owned = EngineStopSignal.TryCreate(name, EngineStopSignal.OwnerSecuritySddl, out var failure);

    owned.Should().BeNull();
    failure.Should().Be("already-exists");
  }

  [Fact]
  public void A_request_signals_the_owned_event()
  {
    var name = UniqueName();
    // Test-only descriptor that also admits the current (possibly non-elevated) user.
    var sddl = $"D:P(A;;GA;;;{WindowsIdentity.GetCurrent().User!.Value})";
    using var owned = EngineStopSignal.TryCreate(name, sddl, out var failure);
    owned.Should().NotBeNull(failure);

    EngineStopSignal.TryRequestStop(name).Should().BeTrue();

    owned!.Handle.WaitOne(0).Should().BeTrue();
  }

  [Fact]
  public void Requesting_without_an_engine_reports_failure()
    => EngineStopSignal.TryRequestStop(UniqueName()).Should().BeFalse();
}
