using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

public class GuardianRecoveryEnginePidTests
{
  [Fact]
  public void ShouldSkipRecovery_when_status_reports_live_engine_pid()
  {
    GuardianRecovery.EngineProcessCheckerForTests = _ => true;
    try
    {
      GuardianRecovery.ShouldSkipScheduledTaskRecovery(enginePid: 42_424).Should().BeTrue();
    }
    finally
    {
      GuardianRecovery.ResetEngineProcessCheckerForTests();
    }
  }

  [Fact]
  public void ShouldNotSkipRecovery_when_engine_pid_is_zero()
  {
    GuardianRecovery.ShouldSkipScheduledTaskRecovery(enginePid: 0).Should().BeFalse();
  }

  [Fact]
  public void ShouldNotSkipRecovery_when_engine_pid_process_exited()
  {
    GuardianRecovery.ShouldSkipScheduledTaskRecovery(enginePid: 999_999_999).Should().BeFalse();
  }

  [Theory]
  [InlineData(0, false, "", GuardianTaskRunOutcome.Started)]
  [InlineData(1, false, "ERROR: Access is denied.", GuardianTaskRunOutcome.AccessDenied)]
  [InlineData(1, false, "错误: 拒绝访问。", GuardianTaskRunOutcome.AccessDenied)]
  [InlineData(1, false, "HRESULT 0x80070005", GuardianTaskRunOutcome.AccessDenied)]
  [InlineData(1, true, "", GuardianTaskRunOutcome.TimedOut)]
  [InlineData(1, false, "ERROR: The system cannot find the file specified.", GuardianTaskRunOutcome.Failed)]
  public void GuardianTaskRunner_ClassifyResult_distinguishes_access_denied_timeout_and_failure(
    int exitCode,
    bool timedOut,
    string stderr,
    GuardianTaskRunOutcome expected)
  {
    var result = GuardianTaskRunner.ClassifyResult(exitCode, timedOut, stderr);
    result.Outcome.Should().Be(expected);
    result.Succeeded.Should().Be(expected == GuardianTaskRunOutcome.Started);
  }

  [Fact]
  public void TryStartGuardianDetailed_logs_startup_warning_when_task_run_is_denied()
  {
    var root = Path.Combine(Path.GetTempPath(), "sg-recovery-denied-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var outcome = GuardianRecovery.TryStartGuardianDetailed(
        root,
        () => new GuardianTaskRunResult(GuardianTaskRunOutcome.AccessDenied, 1, "ERROR: Access is denied."));

      outcome.Should().Be(GuardianRecoveryOutcome.AccessDenied);
      var startupLog = SmartGuardPaths.StartupLogFile(root);
      File.Exists(startupLog).Should().BeTrue("自恢复权限被拒必须落盘记录，禁止完全静默吞错");
      File.ReadAllText(startupLog).Should().Contain("AccessDenied");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public void CrossIntegritySecurity_grants_current_user_sid_without_everyone_for_mutex_and_pipe()
  {
    using var identity = WindowsIdentity.GetCurrent();
    var userSid = identity.User!;
    var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

    var mutexSecurity = CrossIntegritySecurity.BuildCurrentUserMutexSecurity();
    mutexSecurity.Should().NotBeNull();
    var mutexRules = mutexSecurity!.GetAccessRules(true, false, typeof(SecurityIdentifier))
      .Cast<MutexAccessRule>()
      .ToArray();
    mutexRules.Should().Contain(r => r.IdentityReference.Equals(userSid) && r.AccessControlType == AccessControlType.Allow);
    mutexRules.Should().NotContain(r => r.IdentityReference.Equals(everyoneSid));

    var pipeSecurity = CrossIntegritySecurity.BuildCurrentUserPipeSecurity();
    pipeSecurity.Should().NotBeNull();
    var pipeRules = pipeSecurity!.GetAccessRules(true, false, typeof(SecurityIdentifier))
      .Cast<PipeAccessRule>()
      .ToArray();
    pipeRules.Should().Contain(r => r.IdentityReference.Equals(userSid) && r.AccessControlType == AccessControlType.Allow);
    pipeRules.Should().NotContain(r => r.IdentityReference.Equals(everyoneSid));

    var mutexName = @"Local\SmartGuardAclTest_" + Guid.NewGuid().ToString("N")[..12];
    using var m1 = CrossIntegritySecurity.OpenOrCreateMutex(mutexName);
    using var m2 = CrossIntegritySecurity.OpenOrCreateMutex(mutexName);
    m1.WaitOne(1000).Should().BeTrue();
    m1.ReleaseMutex();

    var pipeName = "SmartGuard.AclTest." + Guid.NewGuid().ToString("N")[..12];
    using var pipe = CrossIntegritySecurity.CreateActivationPipeServer(pipeName);
    pipe.Should().NotBeNull();
  }
}
