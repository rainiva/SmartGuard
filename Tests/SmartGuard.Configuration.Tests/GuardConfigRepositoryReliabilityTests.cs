namespace SmartGuard.Configuration.Tests;

public class GuardConfigRepositoryReliabilityTests
{
    [Fact]
    public void TryLoad_reflects_external_file_changes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardRepoReliability_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.config.json");

        try
        {
            var repo = new GuardConfigRepository(path);
            var config = GuardConfig.CreateDefault(dir);
            repo.Save(config);
            repo.TryLoad()!.Paused.Should().BeFalse();

            var json = File.ReadAllText(path).Replace("\"Paused\": false", "\"Paused\": true", StringComparison.Ordinal);
            File.WriteAllText(path, json);

            repo.TryLoad()!.Paused.Should().BeTrue("external config edits must not be masked by the read cache");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void TryLoad_rereads_a_rewrite_that_keeps_the_same_stamp_inside_the_settle_window()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardRepoReliability_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.config.json");

        try
        {
            var repo = new GuardConfigRepository(path);
            repo.Save(GuardConfig.CreateDefault(dir));
            repo.TryLoad()!.LowBatteryPercent.Should().Be(30);
            var stamp = File.GetLastWriteTimeUtc(path);

            // A coarse file clock gives a same-length rewrite inside one tick the very same stamp.
            var json = File.ReadAllText(path).Replace("\"LowBatteryPercent\": 30", "\"LowBatteryPercent\": 31", StringComparison.Ordinal);
            File.WriteAllText(path, json);
            File.SetLastWriteTimeUtc(path, stamp);

            repo.TryLoad()!.LowBatteryPercent.Should().Be(31, "a write inside the settle window cannot be trusted by its stamp");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void TryLoad_reads_nothing_for_a_settled_unchanged_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardRepoReliability_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.config.json");

        try
        {
            var repo = new GuardConfigRepository(path);
            repo.Save(GuardConfig.CreateDefault(dir));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromMinutes(1));
            repo.TryLoad().Should().NotBeNull();

            repo.ResetMetricsForTests();
            repo.TryLoad();
            repo.TryLoad();
            repo.DiskReadCountForTests.Should().Be(0, "a settled unchanged file is served from memory");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task TryLoadDetailed_and_Save_are_thread_safe_under_concurrent_access()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardRepoConcurrent_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.config.json");

        try
        {
            var repo = new GuardConfigRepository(path);
            repo.Save(GuardConfig.CreateDefault(dir));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            var exceptions = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

            var readers = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        var detailed = repo.TryLoadDetailed();
                        if (detailed is null)
                            throw new InvalidOperationException("TryLoadDetailed returned null under concurrent access.");
                        var _loaded = repo.TryLoad();
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                        cts.Cancel();
                        return;
                    }
                }
            })).ToArray();

            var writers = Enumerable.Range(0, 2).Select(writerIndex => Task.Run(() =>
            {
                var i = 0;
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        if (writerIndex == 0)
                        {
                            var cfg = GuardConfig.CreateDefault(dir);
                            cfg.CheckIntervalSec = 10 + (i++ % 20);
                            repo.Save(cfg);
                        }
                        else
                        {
                            repo.SetManualHighPerformanceUntil(DateTime.UtcNow.AddMinutes(5 + (i++ % 10)));
                        }
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                        cts.Cancel();
                        return;
                    }
                }
            })).ToArray();

            await Task.WhenAll(readers.Concat(writers));
            exceptions.Should().BeEmpty("shared repository reads and concurrent writes must not race or fail");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SettingsSaveCoordinator_Save_preserves_external_pause_manual_boost_and_log_retention_when_unchanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardLostUpdate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "SmartGuard.config.json");

        try
        {
            var repo = new GuardConfigRepository(path);
            var initial = GuardConfig.CreateDefault(dir);
            initial.Paused = false;
            initial.LogRetentionDays = 7;
            initial.BalancedThresholdSec = 300;
            repo.Save(initial);

            // Settings 启动时读取了快照 previous，并在界面上只改了 BalancedThresholdSec
            var previous = repo.TryLoad()!;
            var edited = repo.TryLoad()!;
            edited.BalancedThresholdSec = 420;

            // 期间外部（Tray）执行了暂停守护与手动高性能 30 分钟，且磁盘日志保留天数已改为 30 天
            var externalUntil = new DateTime(2026, 11, 21, 10, 30, 0, DateTimeKind.Utc);
            var mutations = new ConfigMutationService(repo);
            mutations.SetPaused(true, dir, SmartGuardPaths.StartupLogFile(dir));
            repo.SetManualHighPerformanceUntil(externalUntil);

            // 模拟磁盘上 LogRetentionDays 也被独立更新为 30
            var onDisk = repo.TryLoad()!;
            onDisk.LogRetentionDays = 30;
            repo.Save(onDisk);

            // Settings 保存仅修改了 BalancedThresholdSec 的变更：不得覆盖外部更新的 Paused/ManualHighPerformanceUntil/LogRetentionDays
            SettingsSaveCoordinator.Save(edited, previous, dir, repo);

            var finalConfig = repo.TryLoad()!;
            finalConfig.BalancedThresholdSec.Should().Be(420);
            finalConfig.Paused.Should().BeTrue("未改动 Paused 时不得覆写 Tray 刚提交的暂停状态");
            finalConfig.ManualHighPerformanceUntil.Should().NotBeNull("未改动手动高性能期限时不得覆写 Tray 刚提交的期限");
            finalConfig.LogRetentionDays.Should().Be(30, "未改动日志保存天数时不得覆写其他页面已提交的保留天数");

            // 关于页调用 SetLogRetentionDays 局部更新时，也不得回滚已提交的 BalancedThresholdSec 与 Paused
            repo.SetLogRetentionDays(14);
            var afterRetention = repo.TryLoad()!;
            afterRetention.LogRetentionDays.Should().Be(14);
            afterRetention.BalancedThresholdSec.Should().Be(420);
            afterRetention.Paused.Should().BeTrue();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
