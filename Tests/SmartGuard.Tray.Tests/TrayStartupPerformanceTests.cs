using SmartGuard.Tray;

namespace SmartGuard.Tray.Tests;

public class TrayStartupPerformanceTests
{
    // 以真实耗时判断“启动不等待外壳注册”，属于性能断言（ADR 0002 C2），只在 nightly 层运行。
    // 改为确定性验证需要外壳注册可注入（Tray 生产代码改动），未在本次范围内。
    [Fact]
    [Trait("Category", "Performance")]
    public void TrayApplicationContext_startup_does_not_wait_on_shell_registration()
    {
        var root = Path.Combine(Path.GetTempPath(), "SmartGuardTrayStartup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "lib"));
        File.WriteAllText(Path.Combine(root, "SmartGuard.config.json"), "{\"Paused\":false,\"NotifyOnPlanChange\":true}");

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var context = new TrayApplicationContext(root);
            sw.Stop();

            var maxStartup = string.Equals(
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS"),
                "true",
                StringComparison.OrdinalIgnoreCase)
                ? TimeSpan.FromSeconds(5)
                : TimeSpan.FromSeconds(1);

            sw.Elapsed.Should().BeLessThan(maxStartup,
                "tray should show before toast registration completes");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
