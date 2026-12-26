# M12 PR-0 性能基线报告（macOS arm64）

[PR-0 说明](README.md) · [桌面客户端规划](../desktop-app-plan.md) · [统一记忆系统设计](../memory-system.md) · [项目约定](../../AGENTS.md)

> **报告性质**　本文是 [#236](https://github.com/xnoetic/longe/issues/236) 对应的首份 **PR-0** 实测基线汇总。原始合成夹具（`.events`、`.head`、`.db`）、临时日志与原始 JSON **均未入仓**。**所有数字均来自本机真实测量，未预写未经实测的 P1–P4 门禁目标值。**
>
> **测量环境与并发说明**　采样期间同机存在其他兄弟 worktree 的并行构建与测试（`dotnet test` / `formal-gate.sh`），因此高分位延迟（p95 / max）含调度抖动，文中同时给出 `min / p50 / p95 / max` 与内存分配（托管堆分配与并发负载无关，结构性发现不受影响）。建议所有者在整机空闲后复跑一次 `python3 -B tools/perf/run-pr0.py` 再拍板最终绝对/增量毫秒目标。

> **历史记录**　本文保留最初的参考实现、并发负载与未修复查询计划。当前实现及验收请使用[正式 M11 双轮复测](pr0-m11-macos-arm64.md)。

## 1. 硬件、工具链与合成夹具规模

| 维度 | 实测值 |
| --- | --- |
| 机型 / 芯片 / 内存 | `Mac16,11` · `Apple M4 Pro` · `24 GiB`（`25,769,803,776 B`） |
| 操作系统 | `macOS 26.6.2`（`25G83`，Darwin arm64） |
| 工具链 | `Apple Swift 6.3.3`（Command Line Tools，无 Xcode）· `.NET SDK 10.0.100` · 零容器（D-20） |
| 基准分支基线提交 | `f764b4b01cada9aa450d0ac2aa34d1da30ff1358`（采样时工作区含本 PR 新增基准工具，`dirty: true`） |
| 确定性随机种子 | `42`（基准生成时刻 `2026-10-01T09:00:00Z`，零真实用户隐私数据） |
| 桌面 `Journal` 夹具 | **2,048** 组 `.events` + `.head`（**24,576** 事件，磁盘 `16,668,336 B` ≈ `15.90 MiB`） |
| 桌面档案配置 | **6** 个签名合成应用 + **12** 条合法接线同意记录（`Host` 测量时另预装随附工作台，共 **7** 个已装应用） |
| M11 记忆契约 SQLite | **2,048** 条 `memories`（约 10% `archived_superseded`，`global` + 8 个项目）+ **32** 条 `memory_candidates`（`3,047,424 B` ≈ `2.91 MiB`，无 FTS5 虚拟表） |
| `Longe.Worker` SQLite | **2,048** `sessions` + **24,576** `session_entries`（完整哈希链）+ **2,048** `memories` + 64 条专用清理账号行（`11,685,888 B` ≈ `11.14 MiB`） |

`Longe.PerfHarness` 以 `Release` 构型（工作站 GC，`IsServerGC = false`）测量热路径；`Longe.Host` 按当前日常开发默认构型 `Debug`（服务器 GC + JIT）测量 `T0→T2` 与 `phys_footprint`。

## 2. 桌面文件型 `Journal` 热路径基准（主干真实实现）

> 实现来源：`main` 的 [Journal.cs](../../runtime/workbench/Longe.Agent/Journal.cs) 与 [AgentDesk.cs](../../runtime/workbench/Longe.Agent/AgentDesk.cs)。注：M11 `search_past_sessions` 尚未合入 `main`（切片 `#213`），本节实测的是主干已有的 `AgentDesk.Search`。

| 指标 | 来源 | 轮次 (预热) | Min (ms) | p50 (ms) | p95 (ms) | Max (ms) | 托管堆分配 p50 | 说明 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| `desktop.journal.list_cold` | `main:Journal.List` | 15 (3) | 2.344 | 10.246 | 64.544 | 64.544 | 0.96 MiB | 目录校验 + `*.events` 枚举 + 排序（**不是瓶颈**） |
| `desktop.desk.list_sessions_cold` | `main:AgentDesk.ListSessions` | 5 (1) | 1,404.902 | **3,839.620** | 4,367.093 | 4,367.093 | **178.62 MiB** | 冷缓存：逐文件读取并 SHA-256 校验全部 2,048 个 `.events` |
| `desktop.desk.list_sessions_warm` | `main:AgentDesk.ListSessions` | 15 (3) | 336.093 | **1,597.000** | 3,089.310 | 3,089.310 | **87.76 MiB** | 热缓存：仍逐文件校验句柄/版本并读取全部 2,048 个 `.head` |
| `desktop.desk.snapshot_cold_full` | `main:AgentDesk.Snapshot` | 15 (3) | 0.266 | **0.294** | 0.510 | 0.510 | 152 KiB | 单会话冷读 `after=0` |
| `desktop.desk.snapshot_warm_tail` | `main:AgentDesk.Snapshot` | 15 (3) | 0.170 | **0.196** | 0.440 | 0.440 | 59 KiB | 单会话热读尾部 `after=seq-4` |
| `desktop.desk.search_cold_hit` | `main:AgentDesk.Search` | 5 (1) | 415.245 | **538.944** | 3,101.636 | 3,101.636 | **175.99 MiB** | 冷缓存全量哈希校验并扫描文本 |
| `desktop.desk.search_warm_hit` | `main:AgentDesk.Search` | 15 (3) | 671.145 | **1,493.397** | 4,239.607 | 4,239.607 | **85.13 MiB** | 热缓存命中查询 |
| `desktop.desk.search_warm_miss` | `main:AgentDesk.Search` | 15 (3) | 933.895 | **1,769.670** | 6,262.806 | 6,262.806 | **85.07 MiB** | 热缓存零命中查询 |

**核心结论（锁定真热点，证伪假瓶颈）**：
- `Journal.List()` 仅 **10.25 ms / 0.96 MiB**，文件系统目录枚举**不是**真瓶颈。
- **真正的第一号热点**在 `AgentDesk.ListSessions` 与 `AgentDesk.Search`：2,048 会话规模下，哪怕缓存已热，仍因 `Journal.Read` 每次对全部 2,048 个文件执行路径校验、文件句柄打开与 `.head` 读取，带来 **~85–88 MiB** 托管堆分配和秒级耗时；冷启首次列表更是高达 **178.6 MiB** 分配与 **1.4–4.4 s**（`Host` Debug 构型下实测 **15.72 s**，见第 5 节）。
- 单会话尾部快照（`0.196 ms`）已是亚毫秒级，不应先优化。

## 3. M11 桌面记忆 SQLite 与 C# BM25 基准（按主干契约对拍）

> **来源诚实标注**：M11 桌面记忆库代码当前位于在办 PR `#222`，尚未合入 `main`。本节表结构、索引与 C# 词法 BM25（`snake_case` / `camelCase` + 汉字单字/二元组 + 衰减 + 项目加权 `× 1.25`）**严格按主干 [docs/memory-system.md](../memory-system.md) §6.1 / §8.1 契约编写的参考基准测量**，待 PR `#222` 及前置切片合入后切换为 `Longe.Agent.Core` 实库复测。

| 指标 | 来源 | 轮次 (预热) | Min (ms) | p50 (ms) | p95 (ms) | Max (ms) | 托管堆分配 p50 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `m11.sqlite.fetch_global_and_project` | 契约：`memory-system.md#8.1` | 15 (3) | 3.398 | 6.694 | 310.982 | 310.982 | 2.20 MiB |
| `m11.bm25.chinese_phrase_2k_all_active` | 契约：`memory-system.md#6.1` | 15 (3) | 9.696 | 52.575 | 300.357 | 300.357 | 8.22 MiB |
| `m11.bm25.code_identifier_2k_all_active` | 契约：`memory-system.md#6.1` | 15 (3) | 3.470 | 8.360 | 156.236 | 156.236 | 8.19 MiB |
| `m11.bm25.project_scoped_zh_en` | 契约：`memory-system.md#6.1` | 15 (3) | 0.992 | 2.438 | 101.215 | 101.215 | 3.34 MiB |
| `m11.bm25.zero_match_short_followup` | 契约：`memory-system.md#6.1` | 15 (3) | 2.751 | 6.187 | 94.530 | 94.530 | 8.16 MiB |

**观察**：2,048 条记忆（约 1,843 条 `active`）全量 C# BM25 处于 **毫秒级**（项目隔离后中位数 `2.44 ms`），远小于桌面 `Journal` 的秒级冷列表耗时。若后续接入实库后仍希望压低单次分配（当前参考实现每轮建 `Dictionary<string, int>` 约 `8.2 MiB`），可优先评估预计算词频或复用缓冲区。

## 4. `Longe.Worker` `SqliteWorkerStore` 基准与 `EXPLAIN QUERY PLAN` 审计

> 实现来源：`main` 的 [SqliteWorkerStore.cs](../../runtime/worker/Longe.Worker/Storage/SqliteWorkerStore.cs)。自动化门禁已落盘至 [SqliteQueryPlanTests.cs](../../tests/Longe.Worker.Tests/SqliteQueryPlanTests.cs)（含正反自测，拦截全表扫描、`VIRTUAL TABLE` 扫描与意外临时 B-Tree 排序）。

| 指标 | 轮次 (预热) | Min (ms) | p50 (ms) | p95 (ms) | Max (ms) | 托管堆分配 p50 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `worker.sqlite.list_sessions_account` | 15 (3) | 1.645 | 4.125 | 10.376 | 10.376 | 366 KiB |
| `worker.sqlite.list_sessions_client` | 15 (3) | 0.471 | 0.974 | 4.686 | 4.686 | 127 KiB |
| `worker.sqlite.get_entries_tail` | 15 (3) | 0.022 | **0.025** | 0.033 | 0.033 | 6.3 KiB |
| `worker.sqlite.search_sessions` | 15 (3) | 2.102 | 6.800 | 12.629 | 12.629 | 230 KiB |
| `worker.sqlite.list_memories` | 15 (3) | 0.305 | 0.317 | 0.964 | 0.964 | 109 KiB |
| `worker.sqlite.memory_create_and_delete` | 15 (3) | 0.182 | 0.611 | 562.822 | 562.822 | 9.5 KiB |
| `worker.sqlite.purge_account_64_sessions_64_memories` | 1 (0) | 469.776 | 469.776 | 469.776 | 469.776 | 10.7 KiB |

### 实测 `EXPLAIN QUERY PLAN` 汇总与发现（`SQLitePCLRaw.lib.e_sqlite3 2.1.14`）

| 查询 | 来源 | 实测计划 | PR-0 判定 |
| --- | --- | --- | --- |
| `worker.list_sessions_account` | `main:SqliteWorkerStore` | `SEARCH sessions USING INDEX ix_sessions_tenant_account (tenant_id=? AND account_id=?)` / `USE TEMP B-TREE FOR LAST TERM OF ORDER BY` | **已知发现**：索引缺尾列 `session_id ASC` |
| `worker.list_sessions_client` | `main:SqliteWorkerStore` | `SEARCH sessions USING INDEX ix_sessions_tenant_account (tenant_id=? AND account_id=?)` / `USE TEMP B-TREE FOR LAST TERM OF ORDER BY` | **已知发现**：`origin_client_app_id` 为回表过滤且缺尾列 `session_id ASC` |
| `worker.session_entries_tail` | `main:SqliteWorkerStore` | `SEARCH session_entries USING INDEX sqlite_autoindex_session_entries_1 (session_id=? AND seq>?)` | 干净（零扫描、零临时排序） |
| `worker.search_sessions` | `main:SqliteWorkerStore` | `SEARCH s USING INDEX ix_sessions_tenant_account (...)` / `CORRELATED SCALAR SUBQUERY 1` / `SEARCH e USING INDEX sqlite_autoindex_session_entries_1 (session_id=?)` / `USE TEMP B-TREE FOR LAST TERM OF ORDER BY` | **已知发现**：索引内 `LIKE '%...%'` 子串匹配 + 尾列临时 B-Tree |
| `worker.list_memories` | `main:SqliteWorkerStore` | `SEARCH memories USING INDEX ix_memories_partition (tenant_id=? AND client_app_id=? AND account_id=?)` / `USE TEMP B-TREE FOR LAST TERM OF ORDER BY` | **已知发现**：索引缺尾列 `memory_id ASC` |
| `worker.purge_memories` | `main:SqliteWorkerStore` | `SEARCH memories USING INDEX ix_memories_partition (tenant_id=?)` | **已知发现**：`e_sqlite3` 未触发跨列 skip-scan，只定位 `tenant_id`（建议后续补 `(tenant_id, account_id)` 索引） |
| `worker.prune_embed_tickets` | `main:SqliteWorkerStore` | `SCAN embed_used_tickets`（在 `SqliteQueryPlanTests.cs` 显式锁红） | **已知发现**：缺 `expires_at_utc` 索引，单测锁定待后续补索引后升格为严格门禁 |
| `m11.lexical_candidates_global_scope` | 契约：`memory-system.md#8.1` | `SEARCH memories USING INDEX ix_memories_scope_status_updated (tenant_id=? AND client_app_id=? AND account_id=? AND status=? AND scope_kind=? AND scope_id=?)` | 干净（零扫描、零临时排序） |
| `m11.lexical_candidates_project_scope` | 契约：`memory-system.md#8.1` | `SEARCH memories USING INDEX ix_memories_scope_status_updated (tenant_id=? AND client_app_id=? AND account_id=? AND status=? AND scope_kind=? AND scope_id=?)` | 干净（零扫描、零临时排序） |

M11 桌面记忆契约的其余 6 条查询（`pinned_core_active`、`consolidation_unpinned_active`、`archive_expiry_cleanup`、`pending_candidates_list`、`vector_cache_lookup`、`vector_delete_by_memory`）同样在 `SqliteQueryPlanTests.cs` 中以零扫描、零临时排序严格通过。

## 5. `01` 阶段 `T0→T2`、空 AppKit 下限与 `phys_footprint`（macOS arm64）

> 内存指标统一取 `/usr/bin/footprint -p <pid>` 的 **`phys_footprint`**；表中仅将 `ps rss` 列在括号中作对照，以实证 macOS 下 RSS 与真实物理足迹的偏差。

### 5.1 空 AppKit 窗口首帧物理下限（`tools/perf/empty_appkit_probe.swift`，`-O`，`activationPolicy=.prohibited`）

| 阶段 | 轮次 | Min (ms) | p50 (ms) | p95 (ms) | Max (ms) | 说明 |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| `T0 → main` | 16 | 7.227 | 9.970 | 1,331.244 | 1,331.244 | 内核进程创建至进入 `main()` |
| `T0 → NSApplication ready` | 16 | 114.026 | 250.133 | 1,932.121 | 1,932.121 | 无可见窗口 |
| `T0 → T1` 首帧绘制 | 16 | 468.112 | 998.474 | 3,108.846 | 3,108.846 | 并发负载下尾部明显拉高；后续空闲机复跑核对（对比 §3.1 M1 Pro 热启 `128–202 ms`） |
| 首帧后创建空 `WKWebView` | 6 | 197.609 | 286.148 | 535.921 | 535.921 | 不阻塞首帧时的独立增量 |
| 空窗口 `phys_footprint` | 1 | — | **16 MB** | — | 16 MB | 峰值 `16 MB`（对照：`ps rss` = `43.5 MB`，包含共享页） |

### 5.2 2,048 会话合成大库下真实 `Longe.Host`（Debug，7 个已装应用，12 条接线）

| 指标 | 轮次 | Min | p50 | p95 | Max | 说明 |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| `T0 → T2`（进程创建 → `/health/ready` 200） | 5 | 2,572.127 ms | **4,550.212 ms** | 9,361.828 ms | 9,361.828 ms | Debug + JIT + 7 应用 + 12 接线 |
| `T2 → HTTP 探针 list`（2,048 会话） | 5 | 11,635.439 ms | **15,717.212 ms** | 24,376.661 ms | 24,376.661 ms | `ticket → session → GET /apps → open → /api/service list`（校验返回 2,048 条） |
| `phys_footprint`（`T2` 就绪时） | 5 | 90 MB | **92 MB** | 99 MB | 99 MB | |
| `phys_footprint`（加载 2,048 会话列表后） | 5 | 213 MB | **216 MB** | 220 MB | 220 MB | 单次列表使足迹净增 **+124 MB**（对照：`ps rss` p50 仅 **152 MB**，低估约 `64 MB`） |

### 5.3 原生外壳 + WebKit 三进程（预留给 `#240`）

- 当前状态：**待 `#240`（P1 `desktop/macos/` 原生外壳）合入**。
- 复用入口：`python3 -B tools/perf/run-pr0.py --shell-binary <path/to/Longe.app/Contents/MacOS/Longe> --app-bundle <Longe.app> --dmg-path <Longe.dmg>`，届时在同一套 2,048 会话合成夹具上补齐外壳、`WebContent`、`GPU`、`Networking`、`Host` 五进程 `phys_footprint` 与 `.app`/`.dmg`/增量包体积对照表。

## 6. 交所有者审定的后续目标值与优先序建议

> 以下仅列待定项与事实依据，**不把未审定数值写成门禁目标**。

1. **优先序建议（基于实测）**：
   - 第一优先：桌面 `Journal` 会话列表与检索（`AgentDesk.ListSessions` 冷启 3.84 s / 178.6 MiB、热启 1.60 s / 87.8 MiB，`Host` Debug 列表 15.72 s 且 `+124 MB` `phys_footprint`）——建议后续引入持久化会话摘要索引/增量 `.head` 校验，避免每次列表或搜索重读 2,048 个 `.events`。
   - 第二优先：`Longe.Host` 发布构型（对比 `Debug + JIT` 与 `Release / R2R / 工作站 GC`，以及 `#240` 窗口先出与 `WKWebView` 延后创建）。
   - 第三优先（低成本顺手修）：`SqliteWorkerStore` 的 3 条 `LAST TERM OF ORDER BY` 尾列索引、`memories` 按 `(tenant_id, account_id)` 清理索引与 `embed_used_tickets(expires_at_utc)` 索引。
   - **暂非瓶颈**：`Journal.List()`（10 ms）、`AgentDesk.Snapshot` 尾部读取（0.20 ms）、`SqliteWorkerStore` 尾部消息拉取（0.025 ms）、2k 记忆 scoped C# BM25（2.4 ms）。
2. **待所有者定目标（建议在空闲机复跑 `run-pr0.py` 后确定）**：
   - 首帧目标：**比空 AppKit 程序多出不超过 X 毫秒**（不写绝对值）。
   - P1/P2 `Host` `T0→T2`、2,048 会话列表耗时、`phys_footprint` 预算（按外壳 + WebKit 三进程 + Host 实测后再定）。
   - 是否在 PR `#222` 合入后接实库重跑第 3 节与 `SqliteQueryPlanTests` 的 M11 部分。
