using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace SmartGuard.Architecture.Tests;

/// <summary>
/// 真实计时棘轮（收敛计划 F4，ADR 0002）。计数只许下降：
/// A. 已注入 <see cref="TimeProvider"/> 的生产类型（源文件出现 TimeProvider）不得新增真实计时；
/// B. 测试代码不得新增真实等待（Thread.Sleep、不带时钟参数的 Task.Delay）。
/// 计数上升 → 改用注入时钟或确定的完成信号；计数下降 → 同步下调基线，防止日后回涨。
/// 扫描前去除行注释与块注释；按文件统计，partial 类型的其他文件不在 A 的范围内。
/// </summary>
public class RealTimeUsageRatchetArchitectureTests
{
  // 生产代码：真实时间来源。Task.Delay 与 CancellationTokenSource(timeout) 只在同一语句未传入时钟时计数。
  private static readonly Regex[] ProductionRealTimePatterns =
  [
    new(@"\bStopwatch\.", RegexOptions.Compiled),
    new(@"\bnew\s+(System\.Timers\.|System\.Threading\.)?Timer\s*\(", RegexOptions.Compiled),
    new(@"\bDateTime(Offset)?\.(Now|UtcNow)\b", RegexOptions.Compiled),
    new(@"\bEnvironment\.TickCount(64)?\b", RegexOptions.Compiled),
    new(@"\bThread\.Sleep\s*\(", RegexOptions.Compiled),
    new(@"\.CancelAfter\s*\(", RegexOptions.Compiled),
  ];

  private static readonly Regex TaskDelay = new(@"\bTask\.Delay\s*\(", RegexOptions.Compiled);
  private static readonly Regex TimedTokenSource = new(@"\bnew\s+CancellationTokenSource\s*\((?!\s*\))", RegexOptions.Compiled);
  private static readonly Regex ThreadSleep = new(@"\bThread\.Sleep\s*\(", RegexOptions.Compiled);
  private static readonly Regex ClockArgument = new(@"\b(_time|time|timeProvider|TimeProvider|clock|_clock|_timeProvider)\b", RegexOptions.Compiled);

  // 基线：2026-11-29 盘点。只许下调。
  private static readonly IReadOnlyDictionary<string, int> ProductionBaseline = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
  {
    ["src/SmartGuard.Engine/Infrastructure/StatusPublisher.cs"] = 1,
    ["src/SmartGuard.Engine/Infrastructure/WmiProbeProcess.cs"] = 2,
    ["src/SmartGuard.Engine/Worker/GuardianIterationRunner.cs"] = 1,
    ["src/SmartGuard.Engine/Worker/GuardianIterationRunner.Liveness.cs"] = 1,
  };

  private static readonly IReadOnlyDictionary<string, int> TestWaitBaseline = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
  {
    ["Tests/SmartGuard.Configuration.Tests/DescendantFixture.cs"] = 1,
    ["Tests/SmartGuard.Configuration.Tests/GuardConfigRepositoryTests.cs"] = 1,
    ["Tests/SmartGuard.Configuration.Tests/LogPipelineLifecycleTests.cs"] = 3,
    ["Tests/SmartGuard.Configuration.Tests/ManualProcessDeadline.cs"] = 1,
    ["Tests/SmartGuard.Configuration.Tests/Phase4LogPipelineAndReaderTests.cs"] = 3,
    ["Tests/SmartGuard.Configuration.Tests/PowerCfgProcessRunnerTests.cs"] = 1,
    ["Tests/SmartGuard.Configuration.Tests/PowerPlanCatalogProviderTests.cs"] = 4,
    ["Tests/SmartGuard.Configuration.Tests/PowerSchemeTestScope.cs"] = 1,
    ["Tests/SmartGuard.Configuration.Tests/TestTaskSettleTests.cs"] = 2,
    ["Tests/SmartGuard.Engine.PerformanceTests/EnginePerformanceTests.cs"] = 3,
    ["Tests/SmartGuard.Engine.PerformanceTests/PerformanceTestEngineLifecycle.cs"] = 1,
    ["Tests/SmartGuard.Engine.Tests/ForegroundGuardIntegrationTests.cs"] = 4,
    ["Tests/SmartGuard.Engine.Tests/GuardianLoopStartupInitializationTests.cs"] = 2,
    ["Tests/SmartGuard.Engine.Tests/GuardRulesAcceptanceRegressionTests.cs"] = 1,
    ["Tests/SmartGuard.Engine.Tests/PowerSchemeTestScope.cs"] = 1,
    ["Tests/SmartGuard.Engine.Tests/TestTaskSettle.cs"] = 1,
    ["Tests/SmartGuard.Engine.Tests/TestTaskSettleTests.cs"] = 2,
    ["Tests/SmartGuard.Engine.Tests/WmiProbeCommandTests.cs"] = 1,
    ["Tests/SmartGuard.Engine.Tests/WmiProbeProcessTests.cs"] = 1,
    ["Tests/SmartGuard.Settings.StabilityProbe/Program.cs"] = 2,
    ["Tests/SmartGuard.Settings.Tests/SettingsDiagnosticExportCoordinatorTests.cs"] = 1,
    ["Tests/SmartGuard.Settings.Tests/SettingsWindowControllerTests.cs"] = 2,
    ["Tests/SmartGuard.Tray.Tests/StatusStoreCacheTests.cs"] = 2,
    ["Tests/SmartGuard.Tray.Tests/TrayDisplaySettingsCacheTests.cs"] = 2,
    ["Tests/SmartGuard.Tray.Tests/TrayPauseStartupTests.cs"] = 1,
    ["Tests/SmartGuard.Tray.Tests/TrayRefreshSchedulerTests.cs"] = 2,
  };

  [Fact]
  public void Production_types_with_an_injected_clock_do_not_add_real_time_usage()
  {
    var actual = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (var path in SourceScanHelper.EnumerateCsFilesUnder("src").Where(IsSourceFile))
    {
      var code = StripComments(File.ReadAllText(path));
      if (!code.Contains("TimeProvider", StringComparison.Ordinal)) continue;
      var count = ProductionRealTimePatterns.Sum(pattern => pattern.Matches(code).Count)
        + CountWithoutClock(code, TaskDelay) + CountWithoutClock(code, TimedTokenSource);
      if (count > 0) actual[Relative(path)] = count;
    }

    AssertRatchet(actual, ProductionBaseline, "生产代码真实计时",
      "已注入 TimeProvider 的类型请改用注入时钟（GetTimestamp/CreateTimer/Task.Delay(…, time)/new CancellationTokenSource(…, time)）");
  }

  [Fact]
  public void Tests_do_not_add_real_waits()
  {
    var actual = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (var path in SourceScanHelper.EnumerateCsFilesUnder("Tests").Where(IsSourceFile))
    {
      var relative = Relative(path);
      if (relative.StartsWith("Tests/SmartGuard.Architecture.Tests/", StringComparison.OrdinalIgnoreCase)) continue;
      var code = StripComments(File.ReadAllText(path));
      var count = ThreadSleep.Matches(code).Count + CountWithoutClock(code, TaskDelay);
      if (count > 0) actual[relative] = count;
    }

    AssertRatchet(actual, TestWaitBaseline, "测试真实等待",
      "请改为等待确定的完成信号（任务、事件、真实就绪信号）或推进测试时钟；超时只作防挂死兜底");
  }

  private static void AssertRatchet(IReadOnlyDictionary<string, int> actual, IReadOnlyDictionary<string, int> baseline,
    string subject, string remedy)
  {
    var increased = actual
      .Where(item => item.Value > (baseline.TryGetValue(item.Key, out var allowed) ? allowed : 0))
      .Select(item => $"{item.Key}: {(baseline.TryGetValue(item.Key, out var allowed) ? allowed : 0)} → {item.Value}")
      .ToArray();
    var decreased = baseline
      .Where(item => (actual.TryGetValue(item.Key, out var now) ? now : 0) < item.Value)
      .Select(item => $"{item.Key}: {item.Value} → {(actual.TryGetValue(item.Key, out var now) ? now : 0)}")
      .ToArray();

    var inventory = string.Join(Environment.NewLine, actual.Select(item => $"    [\"{item.Key}\"] = {item.Value},"));
    increased.Should().BeEmpty($"{subject}只许减少。{remedy}。{Environment.NewLine}当前盘点：{Environment.NewLine}{inventory}");
    decreased.Should().BeEmpty($"{subject}已下降，请同步下调基线，防止日后回涨。{Environment.NewLine}当前盘点：{Environment.NewLine}{inventory}");
  }

  // 同一语句（到下一个分号）未出现时钟参数时才计数。
  private static int CountWithoutClock(string code, Regex pattern)
  {
    var count = 0;
    foreach (Match match in pattern.Matches(code))
    {
      var end = code.IndexOf(';', match.Index);
      var statement = end < 0 ? code[match.Index..] : code[match.Index..end];
      if (!ClockArgument.IsMatch(statement)) count++;
    }
    return count;
  }

  private static bool IsSourceFile(string path)
  {
    var normalized = path.Replace('\\', '/');
    return !normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
      && !normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
      && !normalized.Contains("/TestResults/", StringComparison.OrdinalIgnoreCase);
  }

  private static string Relative(string path)
    => Path.GetRelativePath(SourceScanHelper.RepoRoot, path).Replace('\\', '/');

  // 去除 // 与 /* */ 注释，保留字符串与字符字面量内容（含逐字与插值字符串的常见写法）。
  private static string StripComments(string source)
  {
    var result = new StringBuilder(source.Length);
    for (var i = 0; i < source.Length; i++)
    {
      var c = source[i];
      var next = i + 1 < source.Length ? source[i + 1] : '\0';
      if (c == '/' && next == '/')
      {
        while (i < source.Length && source[i] != '\n') i++;
        if (i < source.Length) result.Append('\n');
        continue;
      }
      if (c == '/' && next == '*')
      {
        i += 2;
        while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
        {
          if (source[i] == '\n') result.Append('\n');
          i++;
        }
        i++;
        continue;
      }
      if (c == '"' || c == '\'')
      {
        var verbatim = i > 0 && source[i - 1] == '@';
        result.Append(c);
        for (i++; i < source.Length; i++)
        {
          result.Append(source[i]);
          if (!verbatim && source[i] == '\\' && i + 1 < source.Length) { result.Append(source[++i]); continue; }
          if (source[i] == c)
          {
            if (verbatim && c == '"' && i + 1 < source.Length && source[i + 1] == '"') { result.Append(source[++i]); continue; }
            break;
          }
          if (source[i] == '\n' && !verbatim) break;
        }
        continue;
      }
      result.Append(c);
    }
    return result.ToString();
  }
}
