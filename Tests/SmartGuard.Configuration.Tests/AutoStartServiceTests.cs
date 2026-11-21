namespace SmartGuard.Configuration.Tests;

public class AutoStartServiceTests
{
  [Theory]
  [InlineData(true, true, false)]
  [InlineData(false, false, false)]
  [InlineData(true, false, true)]
  [InlineData(true, null, true)]
  public void NeedsUpdate_matches_ps_contract(bool enabled, bool? previous, bool expected)
  {
    AutoStartService.NeedsUpdate(enabled, previous).Should().Be(expected);
  }

  [Fact]
  public void ScheduledTaskNames_delegate_to_registrar()
  {
    AutoStartService.ScheduledTaskNames.Should().BeEquivalentTo(ScheduledTaskRegistrar.TaskNames);
  }

  [Fact]
  public void TryParseTaskEnabledFromXml_reads_locale_independent_enabled_state()
  {
    var enabledXml = ScheduledTaskRegistrar.BuildTaskXml(
      ScheduledTaskRegistrar.GuardianTaskName,
      new ScheduledTaskLaunchSpec(@"C:\SmartGuard\bin\SmartGuard.Engine.exe", "--root \"C:\\SmartGuard\"", @"C:\SmartGuard"),
      ScheduledTaskRunLevel.Highest);
    var disabledXml = enabledXml.Replace("<Enabled>true</Enabled>", "<Enabled>false</Enabled>", StringComparison.Ordinal);

    AutoStartService.TryParseTaskEnabledFromXml(enabledXml, out var isEnabled).Should().BeTrue();
    isEnabled.Should().BeTrue();

    AutoStartService.TryParseTaskEnabledFromXml(disabledXml, out var isDisabled).Should().BeTrue();
    isDisabled.Should().BeFalse();

    AutoStartService.TryParseTaskEnabledFromXml("not xml", out _).Should().BeFalse();
  }

  [Fact]
  public void RunSchTasks_source_validates_exit_code_and_timeout_instead_of_silently_ignoring_failure()
  {
    var root = Path.GetFullPath(AppContext.BaseDirectory);
    var path = Path.Combine(Path.GetFullPath(Path.Combine(root, "..", "..", "..", "..")),
      "src", "SmartGuard.Configuration", "AutoStartService.cs");
    if (!File.Exists(path))
      path = Path.Combine(Path.GetFullPath(Path.Combine(root, "..", "..", "..", "..", "..")),
        "src", "SmartGuard.Configuration", "AutoStartService.cs");

    var source = File.ReadAllText(path);
    var idx = source.IndexOf("private static void RunSchTasks(", StringComparison.Ordinal);
    idx.Should().BeGreaterThan(-1);
    var method = source[idx..];
    method.Should().Contain("ExitCode", "schtasks 非零退出码必须校验并抛出，不得静默假装开机自启同步成功");
    method.Should().Contain("TimeoutException", "schtasks 超时必须显式抛出，不得静默返回成功");
  }
}
