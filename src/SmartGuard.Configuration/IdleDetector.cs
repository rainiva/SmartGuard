using System.Runtime.InteropServices;

namespace SmartGuard.Configuration;

public static class IdleDetector
{
  private const uint MicroBackwardsDriftFloor = 0xFFFF_0000u;

  [StructLayout(LayoutKind.Sequential)]
  private struct LastInputInfo
  {
    public uint CbSize;
    public uint DwTime;
  }

  [DllImport("user32.dll", SetLastError = true)]
  private static extern bool GetLastInputInfo(ref LastInputInfo plii);

  public static uint GetIdleSeconds()
  {
    var lii = new LastInputInfo { CbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
    if (!GetLastInputInfo(ref lii))
      throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    return ComputeIdleSeconds(unchecked((uint)Environment.TickCount64), lii.DwTime);
  }

  internal static uint ComputeIdleSeconds(uint nowTick, uint lastInputTick)
  {
    var diff = unchecked(nowTick - lastInputTick);
    // 休眠唤醒/虚拟化时钟偶发微漂移导致 dwTime 略大于 TickCount（<= 65s）时钳位为 0，
    // 防止无符号下溢成 ~49.7 天而误触深层空闲切换。
    if (diff > MicroBackwardsDriftFloor)
      return 0u;
    return diff / 1000u;
  }
}
