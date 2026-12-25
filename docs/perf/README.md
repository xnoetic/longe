# Longe 性能基线与查询计划审计（PR-0）

[桌面客户端规划](../desktop-app-plan.md) · [统一记忆系统设计](../memory-system.md) · [本机启动](../m1-start.md) · [项目约定](../../AGENTS.md)

本目录归档经审查的合成大库性能基线与 SQLite `EXPLAIN QUERY PLAN` 审计汇总报告（[D-20](../../semantics/decisions.md) 本机验证，零容器，零真实隐私数据）。原始合成夹具（`.events`、`.head`、`.db`）、运行日志与临时 JSON 结果**绝不入仓**，默认生成在仓库外临时目录并在结束后自动清理。

## 真实存储与执行载体

1. **桌面会话与消息**：每个会话为独立的哈希链 `.events` + `.head` 文件（见 [Journal.cs](../../runtime/workbench/Longe.Agent/Journal.cs)），不在 SQLite 中。热路径为目录枚举、哈希链读取校验、内存投影缓存与检索。
2. **M11 桌面记忆 SQLite**（[设计 §6.1 / §8.1](../memory-system.md)）：仅存记忆相关表（`memories`、`memory_candidates`、`memory_vectors`）；默认零依赖词法检索在 C# 层基于预计算 `tokens_text` 列做中英文/CJK 二元组分词与 BM25 打分，**未建 SQLite FTS5 `VIRTUAL TABLE`**。在 M11 PR `#222` 及其前置切片合入主干前，相关 SQLite 门禁与 C# BM25 基准按主干文档契约对拍并显式标注，合入后切换到实库实现。
3. **服务端 `Longe.Worker` SQLite**（[SqliteWorkerStore.cs](../../runtime/worker/Longe.Worker/Storage/SqliteWorkerStore.cs)）：`sessions`、`session_entries` 与 `memories` 表位于服务端。

## 工具与入口

- **自动化 `EXPLAIN QUERY PLAN` 门禁**：`tests/Longe.Worker.Tests/SqliteQueryPlanTests.cs`（随 `dotnet test tests/Longe.Worker.Tests` 与 `bash build/verify.sh` 的 `worker` 车道自动运行），覆盖 `SqliteWorkerStore` 真实高频 SQL、M11 桌面记忆契约 SQLite 查询以及刻意注入全表扫描/临时排序 B-Tree 的正反自测。
- **合成大库夹具与基准工具**：`tools/perf/Longe.PerfHarness`（独立控制台工程，不进入 `host/Longe.slnx`，不引用 `runtime/reuse/`）。
- **空 AppKit 首帧物理下限探针**：`tools/perf/empty_appkit_probe.swift`（macOS arm64，仅需 Command Line Tools `swiftc`，无需 Xcode）。
- **一键编排脚本**：`python3 -B tools/perf/run-pr0.py`（预留 `--shell-binary` 等参数供 `#240` P1 原生外壳完成后直接复用同一脚本与同一合成夹具补齐原生外壳 + WebKit 三进程 `phys_footprint` 与包体积对照表）。

## 隐私与门禁纪律

- 禁止将任何真实用户档案、`.db`、`.events`、`.head`、`owner.key` 或原始验证产物提交进仓库。
- 内存指标统一使用 macOS `footprint` 的 `phys_footprint`（严禁用低估压缩/换出页的 RSS 替代）。
- 没有实测依据的数字不写成门禁目标；首帧目标写成相对空 AppKit 窗口的增量毫秒数。

## 报告索引

- [PR-0 macOS arm64 首份基线报告](pr0-baseline-macos-arm64.md)（2026-12-25，`Mac16,11` / Apple M4 Pro / macOS 26.6.2）。
