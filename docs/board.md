# Longe · 私有进度看板

[全局规划](global-plan.md) · [GitHub 里程碑](https://github.com/xnoetic/longe/milestone/1) · [宿主验收](../semantics/host/06-acceptance.md) · [裁定记录](../semantics/decisions.md)

本页从当前分支的 XP 语义包生成。场景通过验收后再计入完成，代码提交和 Issue 状态单独跟踪。

## 里程碑

| 阶段 | 目标 | 状态 | 场景验收 |
| --- | --- | --- | --- |
| M1 | 宿主和默认工作台 | 进行中 | 0 / 4 |
| M2 | 内置 Longe Agent | 计划中 | 待拆分 |
| M3 | 语义设计和多窗口 | 计划中 | 待拆分 |
| M4 | 开放安装与单本笔记 | 计划中 | 待拆分 |
| M5 | 用户本机 Agent | 计划中 | 待拆分 |
| M6 | 旧模式独立应用 | 计划中 | 待拆分 |

## 主线

### host/F-1　首次启动与恢复

**提出**　首批先完成状态判定与独立启动，随后验证签名包和失败恢复。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-1 第一次打开 Longe | 进行中 | 从离线首装和拒绝未经核验的包开始。 |
| S-2 升级过程中工作台打不开 | 进行中 | 准备验证候选退出、损坏和离线恢复。 |

### host/F-2　主动移除与再次添加

**提出**　依赖首次安装与本地持久化。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-3 用户决定暂时不用工作台 | 进行中 | 准备验证主动卸载、重启与重装后保留草稿。 |

### host/F-3　两个窗口同时管理

**提出**　依赖宿主唯一写入入口与持久化回执。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-4 操作完成但窗口没收到结果 | 进行中 | 准备回放两个窗口、迟到命令与重复请求。 |

## M1 的 GitHub 任务

| Issue | 验收范围 |
| --- | --- |
| [#1 XP 文档、看板与统一验证](https://github.com/xnoetic/longe/issues/1) | 工程基础 |
| [#2 Lean 生命周期与回放](https://github.com/xnoetic/longe/issues/2) | R-1 至 R-5 |
| [#3 独立管理入口与调试工具](https://github.com/xnoetic/longe/issues/3) | S-1、S-2、S-4 |
| [#4 随附签名包和离线首装](https://github.com/xnoetic/longe/issues/4) | S-1 |
| [#5 恢复、停用、卸载和重装](https://github.com/xnoetic/longe/issues/5) | S-2、S-3 |
| [#6 双窗口回执和整体回放](https://github.com/xnoetic/longe/issues/6) | S-4 |

更新场景后运行 `python3 board/private.py`。使用 `--check` 检查本页是否与语义包一致。
