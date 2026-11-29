namespace SmartGuard.Configuration.Tests;

public class HighPerformanceBoostTests
{
  [Fact]
  public void Apply_sets_manual_boost_until_and_activates_high_performance_plan()
  {
    var dir = Path.Combine(Path.GetTempPath(), "SmartGuard.Tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, "SmartGuard.config.json");
    var config = GuardConfig.CreateDefault(dir);
    File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(config));

    try
    {
      var repo = new GuardConfigRepository(path);
      var activator = new RecordingPowerPlanActivator();
      // 截止时间由注入时钟计算：结果可精确断言，不受写入到断言之间真实耗时的影响。
      var clock = new ManualTimerTimeProvider();

      HighPerformanceBoost.Apply(repo, dir, activator, TimeSpan.FromMinutes(45), clock);

      activator.LastGuid.Should().Be(config.ActivePlanGuid);
      var reloaded = repo.TryLoad();
      reloaded.Should().NotBeNull();
      reloaded!.ManualHighPerformanceUntil.Should().NotBeNull();
      reloaded.ManualHighPerformanceUntil!.Value.Should()
        .Be(clock.GetLocalNow().LocalDateTime.AddMinutes(45));
    }
    finally
    {
      Directory.Delete(dir, recursive: true);
    }
  }

  [Fact]
  public void Failed_activation_keeps_the_manual_boost_and_says_the_guardian_takes_over()
  {
    var dir = Path.Combine(Path.GetTempPath(), "SmartGuard.Tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, "SmartGuard.config.json");
    File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(GuardConfig.CreateDefault(dir)));
    try
    {
      var repo = new GuardConfigRepository(path);
      var activator = new RecordingPowerPlanActivator { Result = new PowerSchemeStatus("api-error", 5, 1) };

      HighPerformanceBoost.Apply(repo, dir, activator, TimeSpan.FromMinutes(45));

      var saved = repo.TryLoad()!;
      saved.ManualHighPerformanceUntil.Should().NotBeNull("the guardian enforces the boost even if the tray switch failed");
      // AppendInfoLog writes the structured main log; the startup log is only its fallback.
      var log = File.ReadAllText(SmartGuardPaths.ResolveLogFile(saved, dir), System.Text.Encoding.UTF8);
      log.Should().Contain("已手动开启高性能模式").And.Contain("立即切换未完成").And.Contain("错误码 5").And.Contain("将在下一轮重试");
    }
    finally { Directory.Delete(dir, recursive: true); }
  }

  private sealed class RecordingPowerPlanActivator : IPowerPlanActivator
  {
    public Guid? LastGuid { get; private set; }

    public PowerSchemeStatus Result { get; init; } = new("none", null, 0);

    public PowerSchemeStatus SetActivePlan(Guid planGuid)
    {
      LastGuid = planGuid;
      return Result;
    }
  }
}
