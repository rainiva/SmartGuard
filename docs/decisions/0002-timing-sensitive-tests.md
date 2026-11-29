# ADR 0002：依赖真实进程时序与耗时预算的测试（C 类）如何根治

**状态：** 已接受（2026-11-29 用户确认；F3-1 至 F3-4 已实施，CI 定时作业待合并后验证）
**日期：** 2026-11-29
**关联：** [核心守护可靠性收敛计划](../implementation-plans/2026-11-29-reliability-convergence-plan.md) §3（F3）；[ARCHITECTURE-CONTRACT.md](../ARCHITECTURE-CONTRACT.md) `PWR-NATIVE-PROBE-ISOLATION`、`PWR-INV-CLEANUP-REOPEN`、`NO-RETRY-GREEN`、`STABILITY-CPU-LOAD`

---

## 背景

收敛计划把不稳定测试分为三类：A 生产代码绕过注入时钟、B 测试以短时限等待异步结果、C 依赖真实进程/OS 时序或耗时预算。A、B 两类已按 F1、F2 逐项修复。本 ADR 处理 C 类。

### 证据（2026-11-29，本机 12 核）

1. **负载下 C 类稳定复现。** 稳定性门禁 `-CpuLoadProcesses 12` 下运行 Configuration.Tests 全项目 6 次，三轮（基线与两次复测）中进程类与 `UnconfirmedChild` 用例合计失败 13 / 23 / 26 次；门禁首轮即失败。
2. **失败形态一致。** 进程类测试期望 `cleanup-unconfirmed` / `output-limit` / `cancelled`，实际得到 `timed-out`（单轮复测 26 次）。原因：测试启动真实 `powershell.exe`，场景要求它在 2–5 秒预算内完成“启动 → 派生子进程或写出大量输出 → 退出”；负载下仅 PowerShell 启动就可能耗尽预算，场景尚未建立即超时。
3. **耗时上限断言在负载下失败。** 例如 `UnconfirmedChildTests.Confirmation_cost_is_constant…` 期望 < 50ms、实测 470–812ms；`TrayStartupPerformanceTests` 期望 < 1s、实测 1.8s；`LogRegexSpecTests.IsMatch_catastrophic_backtracking…` 期望 < 500ms、实测 715ms。
4. **完整 `Run-Tests.ps1` 本身就是负载环境。** `Invoke-SmartGuardDotNetTestSuite` 并行启动 Engine、Configuration、Cli、Architecture、Packaging 五个测试进程；Configuration.Tests 在全量运行中总是与另外四个进程争用 CPU 与线程池。
5. **现有 `nightly` 层从未被自动运行。** `Category=Performance` / `Live` 已被 `fast` 与 `full` 排除，仅 `SMARTGUARD_TEST_TIER=nightly` 包含；但 `.github/workflows/test.yml` 没有任何作业使用 `nightly`（定时触发只运行 Settings WPF 稳定性门禁）。把测试打上这些标签，今天等于不再运行。
6. **CI 上未暴露。** GitHub 托管运行器上 `full-gate` 近期均为成功；问题集中在本机负载与全量并行运行时。

### C 类范围

| 子类 | 含义 | 已知实例 |
|---|---|---|
| C1 真实子进程语义 | 预算/截止时间是场景的一部分；失败来自子进程启动或调度慢于预算 | `PowerCfgProcessRunnerTests`（14 项，含 Theory）、`PowerCfgProcessRunnerHandleTests`（2 项）、`UnconfirmedChildTests` 中的语义用例 |
| C2 耗时/开销上限 | 断言本身就是性能预算 | `UnconfirmedChildTests` 两处 `< 50ms`、`TrayStartupPerformanceTests`（< 1s）、`LogRegexSpecTests`（< 500ms）、`BrightnessServiceTests.Restore_budget_also_bounds…`（3.7s）、`PowerPlanCatalogProviderTests`（< 2s）及 Settings 中若干响应性断言 |

注：C1 中部分 `Elapsed.Should().BeLessThan(...)` 断言表达的是“有界”这一契约（例如取消在有界时间内确认），属于语义而非性能；按 C1 处理。

---

## 决定（提议）

### 1. C1：进程运行器的截止时间改走注入的 `TimeProvider`

`PowerCfgProcessRunner.RunProcessAsync` 增加可选 `TimeProvider`（默认 `TimeProvider.System`，生产调用点 `WmiProbeProcess` 不变）。仅有的三个真实时间点全部改走注入时钟：

- 总耗时统计（`Stopwatch`）→ `_time.GetTimestamp()` / `GetElapsedTime`；
- 截止时间（`new CancellationTokenSource(timeout)`）→ `new CancellationTokenSource(timeout, time)`；
- 终止后的 250ms 收尾等待（`Task.Delay(250)`）→ `Task.Delay(250ms, time)`。

真实子进程、管道 EOF、进程退出、整树终止仍是真实发生的 OS 行为；测试只控制“截止时间何时到达”。测试流程改为：

1. 以测试时钟启动 `RunProcessAsync`（不推进时间，截止时间不会到达）；
2. 等待**真实就绪信号**（如 `DescendantFixture.WaitParentExitedWithDescendantAlive`、输出上限触发、退出完成），等待只作防挂死兜底（30 秒）；
3. 信号出现后再推进虚拟时间越过截止时间或收尾等待，断言结果分类与清理证据。

由此结果分类只取决于事件顺序，不再取决于 PowerShell 启动快慢。“有界”类断言改为在虚拟时间上精确断言（例如“推进到截止时间后才返回、返回前未超过 N 个虚拟毫秒”）。

### 2. C2：性能预算与正确性断言分离，并让性能层真正运行

- 同一测试中“结果正确”的断言留在 `full` 层；“耗时 < X”的断言迁入 `Category=Performance` 的独立测试。
- 不放宽预算、不删除断言。
- 让 `nightly` 层真正执行：在现有 `schedule` 触发中增加一个以 `SMARTGUARD_TEST_TIER=nightly` 运行 Performance 用例的作业，结果上传与现有稳定性证据同处；本地以安静机器运行 `nightly` 作为性能验收入口。
- `LogRegexSpecTests` 的正则超时由 .NET `Regex` 内部真实计时，无法注入时钟：保留“灾难性回溯被截断且返回未匹配”的正确性断言，耗时上限迁入 Performance。

### 3. 不调整 `Run-Tests.ps1` 的项目并行

并行是全量运行负载的来源之一，但改为串行只会降低失败概率并延长全量耗时，不是根治；测试应在负载下保持正确。

---

## 备选方案

### 方案 A：把 C 类整体标记为 `Performance` / `Live`

零成本，但 `nightly` 层当前不被任何 CI 作业运行，等于删除这些覆盖，包括进程清理（`PWR-INV-CLEANUP-REOPEN`）的关键语义。**否决**（除非同时接通 nightly，且 C1 的语义覆盖仍会离开日常门禁）。

### 方案 B：用轻量自制子进程替换 `powershell.exe`，并放宽预算

启动开销可降低一个数量级，失败概率随之下降，但仍是真实时间赛跑，负载足够高时依旧失败；放宽预算还会拉长每个用例的耗时。**否决**为根治方案；可作为 C1 实施中的辅助优化（缩短真实就绪信号的等待）。

### 方案 C：为 C 类单独设串行“时序层”并按环境标定预算

需要新增分层、预算标定与报告口径，复杂度高；结果仍依赖真实时间。**否决**。

### 方案 D：放宽 C2 预算（如 ×10）

掩盖真实性能回退，违反“性能预算回退属于 Regression”。**否决**。

---

## 后果

### 正面

- C1 用例的结果只取决于事件顺序，负载下不再翻转；仍覆盖真实 OS 进程语义。
- 进程运行器与已完成的日志管线、亮度服务统一为“预算走注入时钟”，与 `PWR-LIFE-TIME` 一致。
- 性能预算获得真正运行的位置，不再在正确性门禁里随机失败，也不会被静默删除。

### 负面 / 成本

- 修改关键模块 `PowerCfgProcessRunner`（进程清理、单飞重开链路的底层），需要按高影响改动执行：契约同步、架构门禁、反向变异验证。
- C1 用例需要逐个改写为“等待真实信号 → 推进虚拟时间”，测试编排更复杂。
- CI 新增一个定时作业，GitHub 运行器上的性能数值波动需要观察一段时间再定预算。

---

## 实施顺序（确认后）

| 步骤 | 内容 | 完成标准 |
|---|---|---|
| F3-1 | `PowerCfgProcessRunner` 截止时间、收尾等待、耗时统计改走注入时钟（先写确定性测试拿到行为 RED） | 新测试 RED→GREEN；反向变异（截止时间改回真实时钟）后失败；`WmiProbeProcess` 行为不变 |
| F3-2 | C1 用例逐组改写（描述符/管道、输出上限、取消、句柄释放、`UnconfirmedChild` 语义） | 每组一个提交；负载门禁（`-CpuLoadProcesses 12`）下全项目连续 6 次，C1 用例 0 失败 |
| F3-3 | C2 拆分：耗时断言迁入 `Category=Performance`；CI 定时作业接通 `nightly` | 正确性断言留在 full 且通过；nightly 作业在 CI 上至少运行一次并上传结果 |
| F3-4 | 契约更新：进程运行器时间源；`nightly` 层的运行位置与口径 | 契约与架构测试同步 |

## 实施结果（2026-11-29）

| 步骤 | 结果 |
|---|---|
| F3-1 | 进程运行器截止时间、250ms 收尾等待与耗时统计改走注入时钟；行为 RED（真实 1 秒后即超时返回）→ GREEN；反向变异（截止改回真实时钟）失败 |
| F3-2 | C1 用例改为“先等真实信号、再推进虚拟时间”；反向变异（管道未 EOF 判为 confirmed）使 5 个用例失败。负载门禁（12 负载进程、Configuration 全项目 6 次）下进程运行器用例失败次数由 26 降为 0，6 次中 2 次全项目通过（此前 0 次） |
| F3-3 | `UnconfirmedChild`、正则、托盘启动的耗时预算迁入 `Category=Performance`，正确性断言另立用例留在 full；亮度“预算约束不理会取消的执行者”改为推进虚拟预算 |
| F3-4 | 契约新增 `PERF-TIER-SCHEDULED`，进程运行器时间源写入 `PWR-NATIVE-PROBE-ISOLATION`；`performance-nightly` 定时作业已加入工作流，**CI 实际运行：NOT RUN**（定时触发只在默认分支生效） |

仍待处理（不属于 C 类）：负载复测中出现的 `TestTaskSettleTests.A_timed_out_task_keeps_its_resources_until_it_ends`、`StructuredLogPipelineTests.StopAsync_drains_typed_event_queue_and_rejects_new_events`、`LogPipelineLifecycleTests.Flush_once_cannot_compete_with_running_single_reader`，疑似 B 类，按 F2 规则逐项处理。

## 兼容性

生产默认时钟不变；`RunProcessAsync` 新参数可选，现有调用点无需修改。测试层面只移动断言位置，不删除。

## 回滚

每一步独立提交，可单独回退。若 F3-1 在真实安装态出现行为差异（进程清理证据、单飞重开），回退该提交即可恢复真实时钟实现。

## 参考

- 不稳定测试摸底与复测原始数据：本地 `.work/loghealth-timer-flake/`（未入库）。
- 测试分层：`scripts/Invoke-SmartGuardDotNetTests.ps1` 中 `Get-SmartGuardDotNetTestFilter`。
