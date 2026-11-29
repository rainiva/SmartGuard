using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace SmartGuard.Configuration;

/// <summary>
/// ENGINE-INV-STOP-REQUEST：请求 Engine 自行停止的唯一跨进程通道（具名手动重置事件）。
/// Engine 启动时创建并独占：受保护 DACL 只允许管理员与 SYSTEM，名称已存在（可能被抢注）时拒绝使用，
/// Engine 此时只能被强制结束。请求方（<see cref="EngineLifecycle"/>）只触发事件，不等待也不拥有 Engine。
/// </summary>
public sealed class EngineStopSignal : IDisposable
{
  public const string Name = "Global\\SmartGuard.Core.Stop";

  /// <summary>Protected DACL: full access for BUILTIN\Administrators and LocalSystem only.</summary>
  internal const string OwnerSecuritySddl = "D:P(A;;GA;;;BA)(A;;GA;;;SY)";

  private const int ErrorAlreadyExists = 183;
  private const uint EventModifyState = 0x0002;

  private EngineStopSignal(EventWaitHandle handle) => Handle = handle;

  public EventWaitHandle Handle { get; }

  /// <summary>Engine side: creates the owned event, or reports why the channel is unavailable.</summary>
  public static EngineStopSignal? TryCreateOwned(out string? failure) => TryCreate(Name, OwnerSecuritySddl, out failure);

  internal static EngineStopSignal? TryCreate(string name, string sddl, out string? failure)
  {
    var descriptor = new RawSecurityDescriptor(sddl);
    var bytes = new byte[descriptor.BinaryLength];
    descriptor.GetBinaryForm(bytes, 0);
    var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
    try
    {
      var attributes = new SecurityAttributes
      {
        Length = Marshal.SizeOf<SecurityAttributes>(),
        SecurityDescriptor = pinned.AddrOfPinnedObject(),
        InheritHandle = false,
      };
      var raw = CreateEventW(ref attributes, manualReset: true, initialState: false, name);
      var error = Marshal.GetLastWin32Error();
      var handle = new SafeWaitHandle(raw, ownsHandle: true);
      if (handle.IsInvalid)
      {
        failure = new Win32Exception(error).Message;
        return null;
      }

      if (error == ErrorAlreadyExists)
      {
        // Someone else created the name first: its security is not ours, so its signal cannot be trusted.
        handle.Dispose();
        failure = "already-exists";
        return null;
      }

      failure = null;
      var wait = new EventWaitHandle(false, EventResetMode.ManualReset) { SafeWaitHandle = handle };
      return new EngineStopSignal(wait);
    }
    finally
    {
      pinned.Free();
    }
  }

  /// <summary>Requester side: true only when an Engine-owned event was opened and signalled.</summary>
  public static bool TryRequestStop() => TryRequestStop(Name);

  internal static bool TryRequestStop(string name)
  {
    using var handle = new SafeWaitHandle(OpenEventW(EventModifyState, inheritHandle: false, name), ownsHandle: true);
    return !handle.IsInvalid && SetEvent(handle);
  }

  public void Dispose() => Handle.Dispose();

  [StructLayout(LayoutKind.Sequential)]
  private struct SecurityAttributes
  {
    public int Length;
    public IntPtr SecurityDescriptor;
    [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern IntPtr CreateEventW(ref SecurityAttributes attributes,
    [MarshalAs(UnmanagedType.Bool)] bool manualReset, [MarshalAs(UnmanagedType.Bool)] bool initialState, string name);

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern IntPtr OpenEventW(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool SetEvent(SafeWaitHandle handle);
}
