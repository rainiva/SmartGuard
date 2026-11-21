using System.Diagnostics;
using System.Xml.Linq;

namespace SmartGuard.Configuration;

public static class AutoStartService
{
  private const int SchTasksTimeoutMs = 15_000;

  public static IReadOnlyList<string> ScheduledTaskNames => ScheduledTaskRegistrar.TaskNames;

  internal static bool TryParseTaskEnabledFromXml(string xml, out bool enabled)
  {
    enabled = false;
    if (string.IsNullOrWhiteSpace(xml))
      return false;

    try
    {
      var doc = XDocument.Parse(xml);
      var settings = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Settings");
      if (settings is null)
        return false;

      var enabledElement = settings.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled");
      if (enabledElement is null)
      {
        // Per Windows Task Scheduler XML schema, Settings/Enabled defaults to true when omitted.
        enabled = true;
        return true;
      }

      if (bool.TryParse(enabledElement.Value.Trim(), out var parsed))
      {
        enabled = parsed;
        return true;
      }

      return false;
    }
    catch
    {
      return false;
    }
  }

  public static bool NeedsUpdate(bool enabled, bool? previousEnabled)
  {
    if (previousEnabled is null) return true;
    return enabled != previousEnabled.Value;
  }

  public static bool SyncFromTasks()
  {
    foreach (var name in ScheduledTaskNames)
    {
      if (!TryGetTaskEnabled(name, out var isEnabled) || !isEnabled)
        return false;
    }

    return true;
  }

  public static void SetEnabled(bool enabled, string root)
  {
    foreach (var name in ScheduledTaskNames)
    {
      if (TryGetTaskEnabled(name, out var isEnabled))
      {
        if (enabled && !isEnabled)
          RunSchTasks(name, $"/Change /TN \"{name}\" /ENABLE");
        else if (!enabled && isEnabled)
          RunSchTasks(name, $"/Change /TN \"{name}\" /DISABLE");

        continue;
      }

      if (!enabled) continue;
      var exitCode = ScheduledTaskRegistrar.RegisterIfMissing(name, root);
      if (exitCode != 0)
        throw new InvalidOperationException($"注册计划任务“{name}”失败（退出码 {exitCode}），可能需要管理员权限。");
    }
  }

  private static bool TryGetTaskEnabled(string taskName, out bool enabled)
  {
    enabled = false;
    try
    {
      using var process = Process.Start(new ProcessStartInfo
      {
        FileName = "schtasks.exe",
        Arguments = $"/Query /TN \"{taskName}\" /XML",
        UseShellExecute = false,
        RedirectStandardOutput = true,
        CreateNoWindow = true,
      });
      if (process is null) return false;
      var readTask = process.StandardOutput.ReadToEndAsync();
      _ = readTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
      if (!process.WaitForExit(SchTasksTimeoutMs))
      {
        try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
        return false;
      }
      if (process.ExitCode != 0) return false;
      var xml = readTask.Wait(1000) ? readTask.Result : string.Empty;
      return TryParseTaskEnabledFromXml(xml, out enabled);
    }
    catch
    {
      return false;
    }
  }

  private static void RunSchTasks(string taskName, string arguments)
  {
    using var process = Process.Start(new ProcessStartInfo
    {
      FileName = "schtasks.exe",
      Arguments = arguments,
      UseShellExecute = false,
      CreateNoWindow = true,
    });
    if (process is null)
      throw new InvalidOperationException($"无法启动 schtasks.exe 以更新计划任务“{taskName}”。");

    if (!process.WaitForExit(SchTasksTimeoutMs))
    {
      try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
      throw new TimeoutException($"更新计划任务“{taskName}”超时（超过 {SchTasksTimeoutMs / 1000} 秒）。");
    }

    if (process.ExitCode != 0)
      throw new InvalidOperationException($"更新计划任务“{taskName}”失败（退出码 {process.ExitCode}），可能需要管理员权限。");
  }
}
