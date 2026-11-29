using FluentAssertions;

namespace SmartGuard.Configuration.Tests;

/// <summary>
/// 以测试时钟驱动 <see cref="PowerCfgProcessRunner"/> 的截止时间与 250ms 收尾等待。
/// 调用方先等待真实就绪信号（子进程已退出、输出已超限等），再由本类推进虚拟时间；
/// 所有真实等待只等确定状态，30 秒仅作防挂死兜底，结果不取决于机器快慢。
/// </summary>
internal static class ManualProcessDeadline
{
    internal static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SettleWait = TimeSpan.FromMilliseconds(250);

    /// <summary>推进到截止时间，再走完收尾等待。截止已触发后，测试时钟上只剩收尾等待一个定时器。</summary>
    internal static async Task<PowerCfgCommandResult> ExpireAsync(
        ManualTimerTimeProvider clock, Task<PowerCfgCommandResult> run, TimeSpan timeout)
    {
        clock.Advance(timeout);
        return await SettleAsync(clock, run, activeTimersWhileSettling: 1);
    }

    /// <summary>
    /// 等运行器进入收尾等待后推进 250ms。截止未触发（取消路径）时收尾期间有两个定时器（截止 + 收尾）。
    /// 若运行器在收尾期内已因管道 EOF 返回，则不推进时间。
    /// </summary>
    internal static async Task<PowerCfgCommandResult> SettleAsync(
        ManualTimerTimeProvider clock, Task<PowerCfgCommandResult> run, int activeTimersWhileSettling)
    {
        SpinWait.SpinUntil(() => run.IsCompleted || clock.ActiveTimerCount == activeTimersWhileSettling, HangGuard)
            .Should().BeTrue("the runner must either return or enter its settle wait");
        if (!run.IsCompleted) clock.Advance(SettleWait);
        return await run.WaitAsync(HangGuard);
    }

    /// <summary>断言失败时的清理：把虚拟时间推进到远超任何截止点，让在途运行结束并释放其资源。</summary>
    internal static async Task DrainAsync(ManualTimerTimeProvider clock, Task<PowerCfgCommandResult>? run)
    {
        if (run is null) return;
        for (var round = 0; round < 3 && !run.IsCompleted; round++)
        {
            clock.Advance(TimeSpan.FromHours(1));
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(1)));
        }
    }
}
