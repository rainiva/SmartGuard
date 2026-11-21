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
}
