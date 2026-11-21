using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SmartGuard.Configuration;

/// <summary>
/// 跨完整性级别（High IL Engine 与 Medium IL Tray/Settings）同用户内核同步对象创建单源：
/// 仅授予当前登录用户 SID 与 BuiltinAdministrators 访问权限，绝不授予 Everyone，
/// 防止提权进程创建的默认 DACL Mutex / 命名管道拒绝同用户非提权进程访问。
/// </summary>
public static class CrossIntegritySecurity
{
  public static Mutex OpenOrCreateMutex(string name)
  {
    try
    {
      var security = BuildCurrentUserMutexSecurity();
      if (security is not null)
        return MutexAcl.Create(initiallyOwned: false, name: name, createdNew: out _, mutexSecurity: security);
    }
    catch
    {
      // 回退到默认构造函数，避免非常规安全上下文阻断主路径。
    }

    return new Mutex(false, name);
  }

  public static NamedPipeServerStream CreateActivationPipeServer(string pipeName)
  {
    try
    {
      var security = BuildCurrentUserPipeSecurity();
      if (security is not null)
      {
        return NamedPipeServerStreamAcl.Create(
          pipeName,
          PipeDirection.In,
          1,
          PipeTransmissionMode.Byte,
          PipeOptions.Asynchronous,
          inBufferSize: 0,
          outBufferSize: 0,
          pipeSecurity: security);
      }
    }
    catch
    {
      // 回退到默认命名管道构造。
    }

    return new NamedPipeServerStream(
      pipeName,
      PipeDirection.In,
      1,
      PipeTransmissionMode.Byte,
      PipeOptions.Asynchronous);
  }

  internal static MutexSecurity? BuildCurrentUserMutexSecurity()
  {
    using var identity = WindowsIdentity.GetCurrent();
    var userSid = identity.User;
    if (userSid is null)
      return null;

    var security = new MutexSecurity();
    security.AddAccessRule(new MutexAccessRule(userSid, MutexRights.FullControl, AccessControlType.Allow));
    security.AddAccessRule(new MutexAccessRule(
      new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
      MutexRights.FullControl,
      AccessControlType.Allow));
    return security;
  }

  internal static PipeSecurity? BuildCurrentUserPipeSecurity()
  {
    using var identity = WindowsIdentity.GetCurrent();
    var userSid = identity.User;
    if (userSid is null)
      return null;

    var security = new PipeSecurity();
    security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
    security.AddAccessRule(new PipeAccessRule(
      new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
      PipeAccessRights.FullControl,
      AccessControlType.Allow));
    return security;
  }
}
