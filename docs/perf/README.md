# Longe 性能基线与查询计划审计（PR-0）

[桌面客户端规划](../desktop-app-plan.md) · [统一记忆系统设计](../memory-system.md) · [本机启动](../m1-start.md) · [项目约定](../../AGENTS.md)

本目录归档经审查的合成大库性能基线与 SQLite `EXPLAIN QUERY PLAN` 审计汇总报告（[D-20](../../semantics/decisions.md) 本机验证，零容器，零真实隐私数据）。原始合成夹具（`.events`、`.head`、`.db`）、运行日志与临时 JSON 结果**绝不入仓**，默认生成在仓库外临时目录并在结束后自动清理。

## 真实存储与执行载体

1. **桌面会话与消息**：每个会话为独立的哈希链 `.events` + `.head` 文件（见 [Journal.cs](../../runtime/workbench/Longe.Agent/Journal.cs)），不在 SQLite 中。热路径为目录枚举、哈希链读取校验、内存投影缓存与检索。
2. **M11 桌面记忆 SQLite** 使用 [DesktopSqliteMemoryStore](../../runtime/workbench/Longe.Agent/Memory/DesktopSqliteMemoryStore.cs) 的实际分区与表结构。夹具通过生产方法写入全局及项目记忆、待选条目，查询走 `LexicalMemoryRetriever`。历史回查走 `AgentDesk` 和 `SessionArchiveSearchService`，验证全局查询不会返回隔离项目的结果。
3. **服务端 `Longe.Worker` SQLite**（[SqliteWorkerStore.cs](../../runtime/worker/Longe.Worker/Storage/SqliteWorkerStore.cs)）：`sessions`、`session_entries` 与 `memories` 表位于服务端。

## 工具与入口

- **自动化 `EXPLAIN QUERY PLAN` 门禁**：`tests/Longe.Worker.Tests/SqliteQueryPlanTests.cs` 和 `tests/Longe.Agent.Tests/DesktopMemoryQueryPlanTests.cs` 随 `bash build/verify.sh` 自动运行，覆盖 Worker 高频 SQL、桌面正式库分区/置顶/回收查询以及刻意注入全表扫描/临时排序 B-Tree 的正反自测。
- **合成大库夹具与基准工具**：`tools/perf/Longe.PerfHarness`（独立控制台工程，不进入 `host/Longe.slnx`，不引用 `runtime/reuse/`）。
- **空 AppKit 首帧物理下限探针**：`tools/perf/empty_appkit_probe.swift`（macOS arm64，仅需 Command Line Tools `swiftc`，无需 Xcode）。
- **一键编排脚本**：`python3 -B tools/perf/run-pr0.py`。脚本只在外部目录或 `artifacts/` 下创建本次专用子目录。可用 `--out-json` 指向尚不存在的新文件。默认清理夹具并保留汇总结果。当前的 `--shell-binary` 仅登记后续对照入口，`--app-bundle` 和 `--dmg-path` 只统计体积。完整原生外壳与 WebKit 三进程须在 #240 另测。

## 隐私与门禁纪律

- 禁止将任何真实用户档案、`.db`、`.events`、`.head`、`owner.key` 或原始验证产物提交进仓库。
- 内存指标统一使用 macOS `footprint` 的 `phys_footprint`（严禁用低估压缩/换出页的 RSS 替代）。
- 没有实测依据的数字不写成门禁目标；首帧目标写成相对空 AppKit 窗口的增量毫秒数。

## 报告索引

- [PR-0 正式 M11 桌面库与 Worker 双轮实测](pr0-m11-macos-arm64.md)（2026-12-26，2,048 个会话，包含启动与列表样本）。
- [PR-0 macOS arm64 首份基线报告（历史契约版）](pr0-baseline-macos-arm64.md)（2026-12-25，`Mac16,11` / Apple M4 Pro / macOS 26.6.2）。
