using System.Text;
using System.Text.Json;

namespace SmartGuard.Engine.Infrastructure;

/// <summary>Stable stop-reason codes written into the exit marker; display text lives with the log message.</summary>
internal static class EngineExitReasons
{
  /// <summary>The loop was cancelled without a more specific reason.</summary>
  public const string Cancelled = "cancelled";
  /// <summary>Ctrl+C / Ctrl+Break on a foreground (dev) Engine.</summary>
  public const string ConsoleCancel = "console-cancel";
  /// <summary>An elevated caller signalled the stop event (uninstall, manual restart).</summary>
  public const string StopRequested = "stop-requested";
  /// <summary>Windows is ending the user session (logoff, shutdown, restart or hybrid shutdown).</summary>
  public const string SessionEnding = "session-ending";

  public static string Describe(string? reason) => reason switch
  {
    ConsoleCancel => "控制台中断",
    StopRequested => "收到停止请求",
    SessionEnding => "注销或关机",
    Cancelled => "已取消",
    _ => "原因未知",
  };
}

internal enum PreviousRunExitKind { None, Clean, Unclean }

internal readonly record struct PreviousRunExit(
  PreviousRunExitKind Kind, int? PreviousPid, string? Reason, DateTimeOffset? StoppedAtUtc);

/// <summary>
/// Engine exit marker (single writer: the Engine). A clean stop writes {pid, reason, at} before draining;
/// the next start consumes it against the previous status <c>enginePid</c>. Absent, corrupt or foreign
/// markers never vouch for a clean stop. All work is one small file: O(1), failures reported, never thrown.
/// </summary>
internal static class EngineExitRecord
{
  private sealed record Payload(int pid, string reason, DateTimeOffset at);

  public static bool TryWrite(string markerPath, int pid, string reason, DateTimeOffset at)
  {
    var temp = markerPath + ".tmp";
    try
    {
      File.WriteAllText(temp, JsonSerializer.Serialize(new Payload(pid, reason, at)), new UTF8Encoding(false));
      File.Move(temp, markerPath, overwrite: true);
      return true;
    }
    catch
    {
      try { File.Delete(temp); } catch { /* best effort */ }
      return false;
    }
  }

  public static PreviousRunExit Classify(string markerPath, int? previousEnginePid)
  {
    var marker = TryConsume(markerPath);
    if (previousEnginePid is not int previous || previous <= 0)
      return new(PreviousRunExitKind.None, null, null, null);
    return marker is { } m && m.pid == previous
      ? new(PreviousRunExitKind.Clean, previous, m.reason, m.at)
      : new(PreviousRunExitKind.Unclean, previous, null, null);
  }

  private static Payload? TryConsume(string markerPath)
  {
    Payload? payload = null;
    try
    {
      if (File.Exists(markerPath))
        payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(markerPath, Encoding.UTF8));
    }
    catch
    {
      payload = null;
    }
    try { File.Delete(markerPath); } catch { /* an undeletable marker still cannot vouch: pid must match */ }
    return payload;
  }
}
