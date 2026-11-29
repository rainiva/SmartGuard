using FluentAssertions;
using SmartGuard.Configuration;

namespace SmartGuard.Configuration.Tests;

[Collection("ConfigAtomicWriteTests")]
public class ConfigMutationServiceTests
{
  [Fact]
  public void Failed_pause_save_preserves_file_and_cached_policy_without_success_event()
  {
    var dir = Path.Combine(Path.GetTempPath(), "sg-mutation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var repository = new GuardConfigRepository(SmartGuardPaths.ConfigFile(dir));
    repository.Save(GuardConfig.CreateDefault(dir));
    var loaded = repository.TryLoad()!;
    var failure = new IOException("publication failed");
    try
    {
      GuardConfigAtomicFileWriter.BeforeMoveForTests = (_, _) => throw failure;
      Action mutate = () => new ConfigMutationService(repository).SetPaused(true, dir, SmartGuardPaths.StartupLogFile(dir));
      mutate.Should().Throw<IOException>().Which.Should().BeSameAs(failure);
      new GuardConfigRepository(SmartGuardPaths.ConfigFile(dir)).TryLoad()!.Paused.Should().BeFalse();
      repository.TryLoad()!.Paused.Should().BeFalse("failed persistence must not authorize the cached new policy");
      loaded.Paused.Should().BeFalse("mutation must use a copy of the loaded policy");
      var log = File.ReadAllText(SmartGuardPaths.DefaultLogFile(dir));
      log.Should().NotContain("ConfigMutationLogged");
      log.Should().Contain("ConfigMutationFailed");
      log.Should().Contain("保存配置失败，变更未生效");
    }
    finally
    {
      GuardConfigAtomicFileWriter.BeforeMoveForTests = null;
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void Repeated_pause_without_change_writes_one_persisted_success()
  {
    var dir = Path.Combine(Path.GetTempPath(), "sg-mutation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var repository = new GuardConfigRepository(SmartGuardPaths.ConfigFile(dir));
    repository.Save(GuardConfig.CreateDefault(dir));
    try
    {
      var service = new ConfigMutationService(repository);
      service.SetPaused(true, dir, SmartGuardPaths.StartupLogFile(dir));
      service.SetPaused(true, dir, SmartGuardPaths.StartupLogFile(dir));
      File.ReadAllLines(SmartGuardPaths.DefaultLogFile(dir)).Should().ContainSingle();
      File.ReadAllText(SmartGuardPaths.DefaultLogFile(dir)).Should().Contain("已保存");
    }
    finally { Directory.Delete(dir, true); }
  }

  [Fact]
  public void SetPaused_persists_through_repository_save()
  {
    var dir = Path.Combine(Path.GetTempPath(), "sg-mutation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, SmartGuardPaths.ConfigFileName);
    var repository = new GuardConfigRepository(path);
    repository.Save(GuardConfig.CreateDefault(dir));
    var mutations = new ConfigMutationService(repository);

    try
    {
      mutations.SetPaused(true, dir, SmartGuardPaths.StartupLogFile(dir));
      repository.TryLoad()!.Paused.Should().BeTrue();
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void SetPaused_writes_explicit_pause_and_resume_lines_to_default_log_file()
  {
    var dir = Path.Combine(Path.GetTempPath(), "sg-mutation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, SmartGuardPaths.ConfigFileName);
    var logPath = SmartGuardPaths.DefaultLogFile(dir);
    var repository = new GuardConfigRepository(path);
    repository.Save(GuardConfig.CreateDefault(dir));
    var mutations = new ConfigMutationService(repository);

    try
    {
      mutations.SetPaused(true, dir, SmartGuardPaths.StartupLogFile(dir));
      mutations.SetPaused(false, dir, SmartGuardPaths.StartupLogFile(dir));

      var log = File.ReadAllText(logPath);
      log.Should().Contain("已暂停守护（配置已保存）");
      log.Should().Contain("已恢复守护（配置已保存）");
      File.Exists(SmartGuardPaths.StartupLogFile(dir)).Should().BeFalse(
        "pause/resume must land in the settings log page file, not startup.log");
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void SetPaused_refuses_to_overwrite_existing_corrupt_or_locked_config()
  {
    var dir = Path.Combine(Path.GetTempPath(), "sg-mutation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var path = SmartGuardPaths.ConfigFile(dir);
    var repository = new GuardConfigRepository(path);
    var mutations = new ConfigMutationService(repository);

    try
    {
      const string corruptContent = "{ \"CheckIntervalSec\": 42, broken json";
      File.WriteAllText(path, corruptContent);
      var corruptBytes = File.ReadAllBytes(path);

      Action mutateCorrupt = () => mutations.SetPaused(true, dir, SmartGuardPaths.StartupLogFile(dir));
      mutateCorrupt.Should().Throw<Exception>();
      File.ReadAllBytes(path).Should().Equal(corruptBytes,
        "a corrupt existing config must never be overwritten with defaults on SetPaused");

      var custom = GuardConfig.CreateDefault(dir);
      custom.CheckIntervalSec = 42;
      custom.LowBatteryPercent = 17;
      repository.Save(custom);
      var customBytes = File.ReadAllBytes(path);

      using (var exclusiveLock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      {
        Action mutateLocked = () => mutations.SetPaused(true, dir, SmartGuardPaths.StartupLogFile(dir));
        mutateLocked.Should().Throw<IOException>();
      }

      File.ReadAllBytes(path).Should().Equal(customBytes,
        "a temporarily locked existing config must never be overwritten with defaults on SetPaused");
      new GuardConfigRepository(path).TryLoad()!.LowBatteryPercent.Should().Be(17);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void SetManualHighPerformanceUntil_refuses_to_overwrite_existing_corrupt_or_locked_config()
  {
    var dir = Path.Combine(Path.GetTempPath(), "sg-mutation-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var path = SmartGuardPaths.ConfigFile(dir);
    var repository = new GuardConfigRepository(path);
    var mutations = new ConfigMutationService(repository);

    try
    {
      const string corruptContent = "{ \"CheckIntervalSec\": 37, broken";
      File.WriteAllText(path, corruptContent);
      var corruptBytes = File.ReadAllBytes(path);

      Action mutateCorrupt = () => mutations.SetManualHighPerformanceUntil(DateTime.Now.AddHours(1));
      mutateCorrupt.Should().Throw<Exception>();
      File.ReadAllBytes(path).Should().Equal(corruptBytes,
        "a corrupt existing config must never be overwritten with a partial single-key JSON");

      var custom = GuardConfig.CreateDefault(dir);
      custom.CheckIntervalSec = 37;
      custom.BalancedThresholdSec = 480;
      repository.Save(custom);
      var customBytes = File.ReadAllBytes(path);

      using (var exclusiveLock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      {
        Action mutateLocked = () => mutations.SetManualHighPerformanceUntil(DateTime.Now.AddHours(1));
        mutateLocked.Should().Throw<IOException>();
      }

      File.ReadAllBytes(path).Should().Equal(customBytes,
        "a temporarily locked existing config must never be overwritten with a partial JSON");
      var reloaded = new GuardConfigRepository(path).TryLoad()!;
      reloaded.CheckIntervalSec.Should().Be(37);
      reloaded.BalancedThresholdSec.Should().Be(480);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }
}
