using FluentAssertions;
using SmartGuard.Configuration;
using SmartGuard.Tray;

namespace SmartGuard.Tray.Tests;

public class TrayDisplaySettingsCacheTests
{
    [Fact]
    public void NotifyOnPlanChange_reloads_within_ttl_when_preferences_loader_returns_new_values_after_invalidate()
    {
        TrayDisplaySettingsCache.ResetForTests();
        TrayDisplaySettingsCache.CacheDuration = TimeSpan.FromSeconds(5);

        var notifyPlan = true;
        var loadCount = 0;
        var cache = new TrayDisplaySettingsCache(() =>
        {
            loadCount++;
            return new TrayNotificationPreferences(notifyPlan, true);
        });

        cache.NotifyOnPlanChange.Should().BeTrue();
        loadCount.Should().Be(1);

        notifyPlan = false;
        cache.Invalidate();
        cache.NotifyOnPlanChange.Should().BeFalse();
        loadCount.Should().Be(2);
    }

    [Fact]
    public void Repository_backed_cache_reloads_within_ttl_after_external_config_rewrite()
    {
        TrayDisplaySettingsCache.ResetForTests();
        // A TTL far longer than the wait below: only the file watcher can make the change visible in time.
        TrayDisplaySettingsCache.CacheDuration = TimeSpan.FromMinutes(1);

        var dir = Path.Combine(Path.GetTempPath(), "SmartGuardTrayCache_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "SmartGuard.config.json");

        try
        {
            var repository = new GuardConfigRepository(configPath);
            var config = GuardConfig.CreateDefault(dir);
            config.NotifyOnPlanChange = true;
            repository.Save(config);

            var cache = new TrayDisplaySettingsCache(repository, dir);
            cache.NotifyOnPlanChange.Should().BeTrue();

            config = repository.LoadOrDefault(dir);
            config.NotifyOnPlanChange = false;
            repository.Save(config);

            // Watcher delivery latency varies (CI runners exceeded a fixed 200 ms); poll within a bound.
            SpinWait.SpinUntil(() => !cache.NotifyOnPlanChange, TimeSpan.FromSeconds(30))
                .Should().BeTrue("the external rewrite must invalidate the cache well within its TTL");
        }
        finally
        {
            TrayDisplaySettingsCache.ResetForTests();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void NotifyOnPlanChange_reuses_cached_value_within_ttl()
    {
        TrayDisplaySettingsCache.ResetForTests();
        TrayDisplaySettingsCache.CacheDuration = TimeSpan.FromSeconds(5);

        var loadCount = 0;
        var cache = new TrayDisplaySettingsCache(() =>
        {
            loadCount++;
            return new TrayNotificationPreferences(true, true);
        });

        cache.NotifyOnPlanChange.Should().BeTrue();
        cache.NotifyOnPlanChange.Should().BeTrue();
        cache.NotifyOnPlanChange.Should().BeTrue();

        loadCount.Should().Be(1);
    }

    [Fact]
    public void NotifyOnPlanChange_uses_seeded_value_without_immediate_reload()
    {
        TrayDisplaySettingsCache.ResetForTests();
        TrayDisplaySettingsCache.CacheDuration = TimeSpan.FromSeconds(5);

        var loadCount = 0;
        var cache = new TrayDisplaySettingsCache(
            new TrayNotificationPreferences(true, true),
            () =>
            {
                loadCount++;
                return new TrayNotificationPreferences(false, false);
            });

        cache.NotifyOnPlanChange.Should().BeTrue();
        cache.NotifyOnPlanChange.Should().BeTrue();
        loadCount.Should().Be(0);
    }

    [Fact]
    public void NotifyOnPlanChange_reloads_after_cache_expires()
    {
        TrayDisplaySettingsCache.ResetForTests();
        TrayDisplaySettingsCache.CacheDuration = TimeSpan.FromMilliseconds(20);

        var loadCount = 0;
        var notify = true;
        var cache = new TrayDisplaySettingsCache(() =>
        {
            loadCount++;
            return new TrayNotificationPreferences(notify, notify);
        });

        cache.NotifyOnPlanChange.Should().BeTrue();
        Thread.Sleep(30);
        notify = false;
        cache.NotifyOnPlanChange.Should().BeFalse();

        loadCount.Should().Be(2);
    }

    [Fact]
    public void NotifyOnExternalChange_reloads_after_cache_expires()
    {
        TrayDisplaySettingsCache.ResetForTests();
        TrayDisplaySettingsCache.CacheDuration = TimeSpan.FromMilliseconds(20);

        var loadCount = 0;
        var notifyExternal = true;
        var cache = new TrayDisplaySettingsCache(() =>
        {
            loadCount++;
            return new TrayNotificationPreferences(true, notifyExternal);
        });

        cache.NotifyOnExternalChange.Should().BeTrue();
        Thread.Sleep(30);
        notifyExternal = false;
        cache.NotifyOnExternalChange.Should().BeFalse();

        loadCount.Should().Be(2);
    }

    [Fact]
    public void TrayDisplaySettingsCache_implements_IDisposable_and_can_be_disposed_safely()
    {
        TrayDisplaySettingsCache.ResetForTests();
        var cache = new TrayDisplaySettingsCache(() => new TrayNotificationPreferences(true, true));

        cache.Should().BeAssignableTo<IDisposable>("TrayDisplaySettingsCache 持有 FileSystemWatcher，必须实现 IDisposable 以释放句柄");
        var disposable = (object)cache as IDisposable;
        disposable.Should().NotBeNull();
        var act = () =>
        {
            disposable!.Dispose();
            disposable.Dispose();
        };
        act.Should().NotThrow();
    }

    [Fact]
    public void Invalidate_during_in_flight_load_is_not_overwritten_by_stale_completion()
    {
        TrayDisplaySettingsCache.ResetForTests();
        TrayDisplaySettingsCache.CacheDuration = TimeSpan.FromMinutes(1);

        var loadCount = 0;
        var currentValue = true;
        TrayDisplaySettingsCache? cache = null;
        cache = new TrayDisplaySettingsCache(() =>
        {
            var attempt = Interlocked.Increment(ref loadCount);
            if (attempt == 1)
            {
                // 模拟首次读盘中途配置被修改、IOCP 线程触发 Invalidate()
                currentValue = false;
                cache!.Invalidate();
                return new TrayNotificationPreferences(true, true);
            }
            return new TrayNotificationPreferences(currentValue, currentValue);
        });

        // 首次返回中途读到的旧值，但由于中途已 Invalidate，下一次访问不得命中旧缓存，必须重读新值
        cache.NotifyOnPlanChange.Should().BeTrue();
        cache.NotifyOnPlanChange.Should().BeFalse("加载中途到达的 Invalidate() 不得被加载完成时的时间戳写入覆盖");
        loadCount.Should().Be(2);
    }
}
