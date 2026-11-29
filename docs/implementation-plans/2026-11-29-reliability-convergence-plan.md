# 核心守护可靠性收敛计划（修订版）

**日期**：2026-11-29
**取代**：外部草案《SmartGuard 架构减法与核心守护链路可靠性收敛实施方案》（6 Slice 版）
**输入**：外部审计《核心守护链路全面审查报告》（2026-11-21，4 P0 / 16 P1 / 15 P2 / 9 P3）
**风险等级**：高影响（跨 Engine / Configuration / Tray / Cli / 计划任务 / 契约）
**规则依据**：[AGENTS.md](../../AGENTS.md)、[PROJECT-RULES.md](../PROJECT-RULES.md)、[ARCHITECTURE-CONTRACT.md](../ARCHITECTURE-CONTRACT.md)

---

## 1. 为什么要重写计划

旧草案的问题不在方向，而在工作方式：它把 44 条静态审查结论原样装进 6 个跨模块 Slice，和造成本轮问题的做法同构。

### 1.1 证据：本轮审计的问题大多来自上一轮修复

对审计引用的代码行执行 `git blame`（HEAD = `17d354d3`）：

| 审计条目 | 被引用代码来源 |
|---|---|
| P0-2 配置替换命中 1176 删除最后一份配置 | 主要来自 `f2775c29`（11-20，"harden config writes"）；该提交新增了失败时 `File.Delete(temp)`，与 `File.Replace(..., null)` 组合后形成丢配置路径 |
| P1-15 跨 IL Mutex | 62/62 行来自 `4c1d380e`（11-21） |
| P0-1 / P1-12 Tray 恢复链路 | 77/77 行来自 `4c1d380e`（11-21） |
| P1-3 `UnconfirmedChild` 泄漏 | 9/14 行来自 `366d984f`（11-21） |
| P1-14 `StatusPublisher` | 29/45 行来自 `90214e1d`（11-21） |

11-20 至 11-21 共 8 个提交，每个改动 13–28 个文件、新增 300–870 行，单个提交包含 5–10 个意图。

### 1.2 根因

1. **静态结论直接当工单**：审计 → 批量修 → 再审计；没有一项先从日志、现场或故障注入复现（违反 AGENTS.md §4）。
2. **修复几乎都是净增机制**：每个新机制带来新边界与新失败路径，下一轮审计必然找到更多。
3. **验证够不到目标环境**：问题集中在 S0ix、跨完整性级别、杀软锁文件、长跑；单元测试全绿无法证伪这些修复。
4. **提交粒度过大**：回归无法二分，只能再审计。

### 1.3 旧草案中必须纠正的具体问题

| 位置 | 问题 |
|---|---|
| A3 电源 | **阻断**：取消 30 秒兜底后只剩"亮屏"一条出口；Resume 丢失且亮屏通知不到达（合盖外接显示器、远程会话、显示回调注册失败）时 Engine 永久停在 `Suspending`；`GUARD-INV-LIVENESS` 在不可守护轮次重开窗口，`GuardStalled` 不会触发 → 核心能力静默停工（违反 AGENTS.md §8）。 |
| A3 电源 | "全面迁至 `PowerSettingRegisterNotification`、移除 SystemEvents"表述错误：挂起/恢复来自 `PowerRegisterSuspendResumeNotification`（`PWR-LIFE-NATIVE`），必须保留；SystemEvents 只负责 StatusChange。 |
| A1 恢复 | 前提未实测："Medium IL `schtasks /Run` 必然 AccessDenied""`RestartOnFailure` 不重启已启动进程"均为静态推理，仓库日志中无任何恢复成败记录。 |
| A1 恢复 | 未说明局限：Engine 活锁时任务保持 Running，`IgnoreNew` 会挡掉 PT5M 重复触发，假死仍不能自动恢复；且与 `GUARD-INV-LIVENESS`"不自动重启 Engine"冲突，需改契约。 |
| A1 恢复 | `Restore-SmartGuardScheduledTasks.ps1` 先杀 Engine 再重注册，PT5M 重复触发可能在测试中途拉起 Engine。 |
| P1-15 SACL | 根因存疑（未显式加标签的对象默认按 Medium 处理，跨 IL 打不开更常见于 DACL）；.NET `MutexSecurity` 写 ML ACE 可能需要 `SeSecurityPrivilege`。列出的单元测试均在同 IL、同会话运行，无法证明跨 IL 行为。 |
| 结构 | 名为"减法"实为净增：新增 Cli 动词、显示监听、状态字段、停工维度、边沿通知、`crash.{pid}.log`、会话隔离管道、SACL；删除仅 Tray 自动恢复、`EvaluateLegacy`、SystemEvents。 |

---

## 2. 新工作方式（本计划的硬约束）

1. **证据门槛**：审计条目只有满足以下全部条件才进入修复队列，否则标记"待证据"：
   - 在当前 HEAD 上代码路径仍存在；
   - 有可观察症状：现场日志、可复现脚本，或故障注入下的 RED 测试；
   - 能说清被破坏的不变量。
2. **一个提交只修一项**：一个审计编号 = 一个分支提交 = 一组 RED/GREEN 证据。禁止"harden A、B、C"式提交。
3. **增删账本**：每个修复在提交说明中写明"删除了什么 / 新增了什么 / 为什么必须新增"。只增不删的修复必须给出理由，否则不合入。
4. **最小改动优先**：先在现有 Owner 内做最窄修复；抽取共享原语、迁移 API 等结构性改动单独立项，不与缺陷修复混合。
5. **熔断**：同一模块在一轮修复后又被审出新问题，停止修补，回到设计阶段并写决策记录。
6. **真实环境验收**：涉及睡眠、跨 IL、计划任务、UAC 的改动必须给出真实路径结果；未执行标记 `NOT RUN` / `BLOCKED`，不得以单测替代。
7. **不稳定测试不靠重跑放行**：测试偶发失败时不得“重跑通过即算”；每次出现都登记，按第 3 节分类修根因并扫描同类写法。

---

## 3. 前置阶段：恢复测试结果的可信度

后续每个阶段都以 `Run-Tests.ps1` 的结果作为验证依据。只要单元测试层会随机失败，下游的 Tray / Installer 集成测试就会被跳过，“修复是否有效”无从判断。因此本阶段先于阶段 0 的故障注入与阶段 1 的缺陷修复。

### 3.1 现状证据（2026-11-29）

- 完整 `Run-Tests.ps1` 连续三次未全绿：.NET 层第二、三次分别有 1、2 项失败（均为 Configuration.Tests 中的 LogPipeline 测试）；Tray Integration 第一次提权 10 分钟超时，后两次被跳过；Installer Integration 三次均未运行。
- 负载摸底：12 个与测试无共享状态的 CPU 空转进程 + 测试串行运行。

| 项目 | 负载下运行次数 | 失败次数 |
|---|---|---|
| Configuration.Tests | 6 | 5（每次 2–7 项） |
| Engine.Tests | 3 | 1 |
| Tray.Tests | 3 | 1 |
| Settings.LogView.Tests / Architecture.Tests | 各 3 | 0 |
| Settings.Tests | 未测 | — |

- 负载下或全量运行中失败过的测试至少 12 项，失败最频繁的是 `PowerCfgProcessRunnerTests.Held_pipes_after_parent_exit_are_reported_as_pipes_open`（5/6）与 `UnconfirmedChildTests.Confirmation_cost_is_constant_on_the_exited_and_the_kill_paths`（4/6）。原始输出与逐项清单位于本地 `.work/loghealth-timer-flake/`（未入库）。
- 历史上不稳定测试均逐条修复（如 PR #5、`8083f244`、`3a3aa576`），未处理共性原因；测试代码中约 88 处真实 `Task.Delay` / `Thread.Sleep`。

### 3.2 分类与根治方式

| 类别 | 识别特征 | 根治方式 | 已知实例 |
|---|---|---|---|
| A 生产代码绕过注入时钟 | 已注入 `TimeProvider` 的类型内直接 `new System.Timers.Timer` / `Threading.Timer` / 裸 `Task.Delay` | 生产代码改走 `TimeProvider`（如 `CreateTimer`）；测试使用可推进的测试时钟 | `LogPipeline.StartHealthReporting` |
| B 测试以短截止时间等待异步结果 | 断言前 `Task.Delay`，或 `WaitAsync(≈1s)` 依赖线程池调度 | 改为等待确定的完成信号；超时只作防挂死兜底，并保留区分正误的能力 | `Flush_confirms_its_frozen_range_without_waiting_for_later_records`、`Cancellation_is_caller_local_and_late_writer_keeps_resource_ownership` |
| C 依赖真实进程/OS 时序或耗时预算 | 启动真实子进程、断言耗时上限、跨进程等待 | 移出正确性门禁，归入单独的时序/性能层（串行、预算按环境标定）；或改为观察确定信号 | `PowerCfgProcessRunnerTests` 多项、`UnconfirmedChildTests` 耗时预算、`TrayStartupPerformanceTests` |

另有测试在同一项目多副本并发时通过同名 Mutex、临时文件互相干扰（隔离性问题，非时序问题），单独登记，不与上述三类混修。

### 3.3 分批实施

每批一个或多个独立提交，均先 RED 后 GREEN；完成后在与 3.1 相同的负载条件下重跑，与基线对比。

| 批次 | 内容 | 完成标准 |
|---|---|---|
| F0 | 负载复现脚本入库（`scripts/` 下，参数：运行次数、负载进程数、测试过滤器），输出失败测试统计 | 脚本可重复运行，结果写入 `.work/` |
| F1 | 修复挡住全量运行的两项：健康定时器（A）、`Flush_confirms`（B） | A 类：虚拟时钟测试在旧实现下确定性 RED、修复后 GREEN；B 类：反向变异（让 flush 冻结范围包含后续记录）后测试必须失败；整项目重复运行中两项 0 失败。注：两项在 CPU 负载下本就复现不出（20 轮全过），触发条件是项目启动时大量测试并发占满线程池，负载重跑不能作为其验收 |
| F2 | 其余 B 类逐项修复 | 负载下 Configuration/Engine/Tray 中 B 类 0 失败 |
| F3 | C 类决策：哪些移入时序/性能层、哪些改为确定信号；写决策记录后实施，并在 `Run-Tests.ps1` 中明确该层的运行方式与报告口径。决策记录见 [ADR 0002](../decisions/0002-timing-sensitive-tests.md) | 正确性门禁中不再含 C 类；时序层结果单独报告 |
| F4 | 门禁：架构测试禁止已注入 `TimeProvider` 的类型直接创建定时器；测试中真实等待以基线清单管理，只许减少 | 门禁测试存在并通过；基线清单入库 |
| F5 | 验收：完整 `Run-Tests.ps1` 连续 3 次全绿（含 Tray / Installer 集成层），并补测 Settings.Tests 负载表现 | 三次 summary JSON 均为 Passed |

### 3.4 前置阶段结果（2026-11-29）

| 批次 | 结果 |
|---|---|
| F0 | 稳定性门禁新增 `-CpuLoadProcesses`（契约 `STABILITY-CPU-LOAD`） |
| F1 | 健康上报定时器改走注入时钟；`Flush_confirms` 改为按顺序判断 |
| F2 | B 类 9 项逐项修复；负载复测中修复项均 0 失败 |
| F3 | 按 [ADR 0002](../decisions/0002-timing-sensitive-tests.md)：进程运行器截止时间改走注入时钟，C1 用例改为“先等真实信号再推进虚拟时间”（负载下进程类失败 26 → 0）；C2 耗时预算迁入 `Category=Performance`，新增 `performance-nightly` 定时作业 |
| 附带 | 亮度恢复预算、手动高性能截止时间改走注入时钟；诊断包发布增加瞬态共享冲突有界重试（生产缺陷） |
| F4 | `RealTimeUsageRatchetArchitectureTests`（契约 `TIME-REAL-RATCHET`）：生产 5 处、测试 47 处真实计时只许减少 |
| F5 | 完整 `Run-Tests.ps1` 连续 3 次全绿：每次 Pester 163/163、.NET 2254/2254、Tray Integration 2/2、Installer Integration 9/9，退出码 0；每次结束后 SmartGuard 均自动恢复 |

未完成 / 未验证：
- `Settings.Tests` 的负载表现：**NOT RUN**。
- `performance-nightly` 在 CI 上的实际运行：**NOT RUN**（定时触发只在默认分支生效）。
- 负载门禁下 Configuration.Tests 6 次中最近一轮仍有 2 次各失败 1 项，均已修复，修复后尚未在负载下复测。
- 已登记待办：`SmartGuardLogWriter.Supplemental.cs` 的 `File.Replace(…, null)` 与审计 P0-2 同类；手动高性能截止时间以本地墙钟持久化（审计 P2-13）；生产 5 处真实计时可继续下调。

F1 完成后即可恢复阶段 0、阶段 1 的推进；F2–F5 可与阶段 1 交替进行，但阶段 1 每项的“完整 `Run-Tests.ps1` 通过”须在 F5 达成后补齐。

---

## 4. 阶段 0：分诊与证据（不改生产代码）

**产出**：`docs/evidence/2026-11-reliability-triage.md`（分诊表）+ 故障注入脚本。

### 4.1 分诊表

对审计 44 项逐条填写：

| 字段 | 取值 |
|---|---|
| HEAD 状态 | 仍存在 / 已修复 / 描述不符 |
| 证据 | 日志片段、复现脚本或故障注入测试路径 |
| 不变量 | 被破坏的契约条目或模块不变量 |
| 结论 | 进入阶段 1 / 进入阶段 2 决策 / 待证据 / 驳回 |

已在本次审查中核实：

| 条目 | HEAD 状态 | 依据 |
|---|---|---|
| P0-2 | 仍存在 | `GuardConfigAtomicFileWriter.cs`：`File.Replace(temp, path, null)`；仅重试 0x20/0x21；`catch` 删除 temp |
| P1-1 | 代码路径存在 | `PowerCfgExecutor.ProbeCurrentPlanAsync` 对 `GetActive` 与 `ReadName` 各调用一次 `observe`；需确认两者是否落入同一限频桶 |
| P1-5 | 仍存在 | `BatteryStatusInterpreter.InterpretWmiBatteryStatus` 未映射 1/2/3，经 `?? true` 兜底为插电 |
| P1-7 | 仍存在 | `StatusStore.Read()` 在 `FileReadStamp.TryCapture` 返回 null 时直接返回，跳过 `StatusJsonReader` 重试 |
| P0-4 前提 | 部分不符 | 挂起/恢复已由 `PowerRegisterSuspendResumeNotification` 提供；30 秒强制恢复在 `PowerLifecycleStateMachine.TakeDirective` 中确实存在，但 S0ix 下是否被实际触发尚无现场证据 |

### 4.2 必做的实测（决定阶段 2 走向）

| 编号 | 实测内容 | 方法 | 决定什么 |
|---|---|---|---|
| E1 | 普通权限进程对 Guardian 任务执行 `schtasks /Run` 的真实结果（中文系统，含 stderr 编码） | 非提权 PowerShell 执行并记录退出码与原始字节 | A1 是否需要删除 Tray 自动恢复 |
| E2 | 强杀 Engine 后 Task Scheduler 是否按 `RestartOnFailure` 重启 | `Stop-Process` 后查 `Microsoft-Windows-TaskScheduler/Operational` 事件 | 是否需要 PT5M 重复触发 |
| E3 | 提权 Engine 创建的命名 Mutex，Medium IL 进程能否打开 | 真实安装态 Engine + 非提权测试进程，分别尝试默认权限与 `Synchronize\|Modify` | P1-15 根因与修法 |
| E4 | 现场是否出现 `PowerLifecycleRecoveryForced` | 检索安装目录全部日志与 `Invoke-PowerLifecycleAcceptance.ps1` 合盖结果 | A3 是否需要改状态机 |
| E5 | `CheckIntervalSec > 180` 是否有真实用户配置 | 检查默认值（15）、Settings 输入范围与现场配置 | D2 采用哪种方案 |

### 4.3 故障注入基建

- **配置/状态替换注入**：利用现有 `GuardConfigAtomicFileWriter.BeforeMoveForTests` 钩子，模拟 `ReplaceFile` 返回 1175/1176/1177 及其文件系统后果（1176 时原文件已被移除、temp 保留）。
- **锁文件注入**：测试进程以 `FileShare.None` 持有 `config.json` / `status.json` / `SmartGuard.log` 200–500ms。
- **跨 IL 夹具**：为 E3 编写可重复执行的脚本，输出 `PASS` / `FAIL` / `BLOCKED`。
- **集成脚本适配**：确认 `Restore-SmartGuardScheduledTasks.ps1` 与 `SmartGuardStop.ps1` 的结束方式；若后续引入重复触发，需先改为"结束并禁用"。

**阶段 0 完成标准**：分诊表 44 项全部有结论；E1–E5 均有结果或明确 `BLOCKED` 原因；故障注入脚本可在本机重复运行。

---

## 5. 阶段 1：已证实缺陷的窄修复（每项一个提交）

只收录分诊结论为"进入阶段 1"的条目。下列为预期候选，以分诊结果为准。

| 顺序 | 条目 | 最小改动 | 不做什么 | RED 证据 | 增删 |
|---|---|---|---|---|---|
| 1 | P0-2 配置丢失 | 在 `GuardConfigAtomicFileWriter` 内：`File.Replace` 指定 `.bak`；1175/1177 纳入退避重试；1176 时若主文件已不存在，把 temp 移入主路径而不是删除；任何情况下主文件缺失时不删除 temp | 不抽取共享 `AtomicFileWriter`；不改 `StatusPublisher` | 注入 1176 后断言主文件或 temp 至少一份有效配置存在 | 删：失败时无条件删 temp；增：`.bak` 路径与 1176 分支 |
| 2 | P1-7 状态读取短路 | `stamp is null` 时只跳过缓存命中，仍调用 `StatusJsonReader.TryRead`，对齐 `GuardConfigRepository.TryLoadDetailed` | 不改重试参数 | 注入 stamp 捕获失败、文件可读时断言返回非 null | 删：提前返回分支 |
| 3 | P1-5 WMI 电池状态码 | 按微软 `Win32_Battery.BatteryStatus` 定义映射 1→放电、2/3→插电；复核 4/5/11 | 不改原生 API 路径 | 状态码表驱动测试 | 无新增机制 |
| 4 | P1-1 计划读取双上报 | 名称读取失败使用独立操作名，或整次探测聚合为一次上报 | 不改限频窗口 | 模拟"GUID 可读、名称持续失败"，断言 60 秒内告警不超过 1 条 | 无新增机制 |
| 5 | P1-18 菜单拦截刷新 | 只在菜单打开时跳过状态项文案重写，不拦截后台刷新 | 不加 30 秒复位兜底 | 模拟 `Opening` 后无 `Closed`，断言 Timer 刷新与通知仍执行 | 删：全局拦截 |
| 6 | P1-3 `UnconfirmedChild` 泄漏 | 进入 `reader-failed` 后取消另一路 reader，释放已退出进程句柄 | 不改重开语义 | 注入单路 reader 异常，断言 CTS 已取消、句柄已释放 | 无新增机制 |

**每项完成标准**：
- RED → GREEN 证据存于 `.work/reliability-convergence/<条目>/`；
- 受影响业务链的目标测试通过；
- 提交说明包含增删账本；
- 涉及契约文字的条目同步 `ARCHITECTURE-CONTRACT.md`（如 P0-2 对应"配置文件"行）。

阶段 1 全部完成后运行一次完整 `Run-Tests.ps1`，并重跑阶段 0 故障注入脚本。

---

## 6. 阶段 2：需要先决策的设计项（先写决策记录，再写代码）

每项在 `docs/decisions/` 写一份决策记录（背景、实测证据、方案对比、选择、对契约的影响、验收方式），用户确认后才进入实现。

### D1 Engine 崩溃 / 假死后的恢复（审计 P0-1、P1-12）

- **依赖**：E1、E2。
- **待比较方案**：
  1. 保留 Tray 自动恢复，只修中文 OEM 解码与世代竞态；
  2. Guardian 任务增加 PT5M 重复触发 + Tray 只观测告警（旧草案 A1）；
  3. 迁移为 Windows Service。
- **必须写明**：活锁 / 假死场景下各方案是否能自动恢复；对 `GUARD-INV-LIVENESS`"不自动重启 Engine"条款的修改；对集成测试与开发脚本（`Start-Core.cmd`、`Debug-Engine.cmd`）的影响。
- **验收**：真实强杀 + 真实活锁两条用户路径。

### D2 `CheckIntervalSec` 与状态新鲜度（审计 P0-3）

- **依赖**：E5。
- **方案 a**：上限收紧至 60 秒，读取旧配置时钳制（减少配置空间，无新机制，用户可见范围变化）。
- **方案 b**：保留上限，主循环等待不超过 60 秒并刷新状态（不改用户可见范围，但长间隔用户的唤醒次数增加）。
- **倾向**：方案 a，更符合"不新增机制"；需同步 Settings 输入范围与契约。

### D3 睡眠与 Modern Standby（审计 P0-4、P2-11）

- **依赖**：E4。若无现场 `RecoveryForced` 证据，本项降级为"待证据"，不动状态机。
- **硬约束**：
  - 保留 `PowerRegisterSuspendResumeNotification`；
  - 任何替代 30 秒兜底的方案必须保留一条不依赖显示状态的出口；
  - 长时间停留在 `Suspending` 必须可观测（扩展 `GUARD-INV-LIVENESS` 或单独健康信号），不得静默停工。
- **验收**：`Invoke-PowerLifecycleAcceptance.ps1` 的 S3/S4/S0ix 路径；未执行标记 `NOT RUN`。

### D4 跨完整性级别与单实例（审计 P1-15、P1-9）

- **依赖**：E3。
- **约束**：只有 E3 证实跨 IL 打不开时才改 `CrossIntegritySecurity`；验收必须使用真实"提权 Engine + Medium Tray"环境。`Global\` → `Local\` 属于单实例语义变化，单独决策，不与 SACL 合并。

---

## 7. 阶段 3：其余条目

- 分诊结论为"进入修复"的剩余 P1/P2/P3 条目，按阶段 1 的规则逐项处理，每项一个提交。
- 结构性改动单独立项，在相关缺陷修复稳定至少一个版本后再评估：
  - 抽取配置与状态共用的原子写入原语；
  - 移除 `EvaluateLegacy`（审计 P1-17，属于删除，优先级较高，但需先有误报证据）；
  - `ForegroundEventListener` 自愈与消息循环模型调整（审计 P1-13）。
- "待证据"条目不排期，出现现场证据后重新分诊。

---

## 8. 长跑验收（阶段 1 结束后启动，贯穿阶段 2、3）

| 场景 | 观测指标 | 通过标准 |
|---|---|---|
| 72 小时稳态 | Engine/Tray 的 Private Bytes、Handle、GDI、线程数；日志总字节；`status.json` 最大更新间隔 | 无单调增长；状态间隔不超过新鲜度上界 |
| 合盖过夜（S0ix 机器） | `PowerLifecycleRecoveryForced`、睡眠期间计划切换与 WMI 子进程 | 0 次误报；睡眠期间无策略动作 |
| 故障注入矩阵 | 阶段 0 脚本全部场景 | 无配置丢失；无静默停工；失败收敛到可解释状态 |

---

## 9. 不在本计划范围

- 新功能与 UI 改版。
- 未经分诊确认的审计条目。
- 发布与版本号调整（按现有发布流程单独进行）。

---

## 10. 完成定义

- 前置阶段：F1 完成即可解除对阶段 0、1 的阻塞；F5 达成后测试结果才可作为完整验证证据。
- 阶段 0：分诊表与实测结果入库。
- 阶段 1：每项独立提交，RED/GREEN 证据齐全，完整 `Run-Tests.ps1` 通过并报告 Pester / .NET / Tray Integration / Installer Integration 结果。
- 阶段 2：每项先有已确认的决策记录，再有实现与真实路径验收。
- 全程：任何"完成""修复"声明都附新鲜验证证据；未执行的真实路径明确标记 `NOT RUN` / `BLOCKED`。
