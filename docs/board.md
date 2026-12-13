# Longe · 私有进度看板

[全局规划](global-plan.md) · [GitHub 里程碑](https://github.com/xnoetic/longe/milestone/1) · [宿主验收](../semantics/host/06-acceptance.md) · [裁定记录](../semantics/decisions.md)

[运行开发版](m1-start.md) · [验收证据和限制](m1-verification.md) · [草稿 PR #7](https://github.com/xnoetic/longe/pull/7)

场景进度来自当前分支的 XP 语义包。主线的「已实现」要求代码与测试已合入。尚在评审的实现保留原阶段，实际运行结果见各场景备注。

## 里程碑

| 阶段 | 目标 | 状态 | 场景验收 |
| --- | --- | --- | --- |
| M1 | Longe Host 与应用管理 | 进行中 | 0 / 9 |
| M2 | Longe Agent 与 Agent 工作台 | 计划中 | 待拆分 |
| M3 | 语义设计和多窗口 | 计划中 | 待拆分 |
| M4 | 开放安装与单本笔记 | 计划中 | 待拆分 |
| M5 | 用户本机 Agent | 计划中 | 待拆分 |
| M6 | 旧模式独立应用 | 计划中 | 待拆分 |

## 主线

### host/F-1　添加应用与故障恢复

**提出**　改为用户主动选择本地签名包，取消伪工作台首装。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-1 用户从本机添加应用 | 进行中 | 验证确认后安装与拒绝无效包。 |
| S-2 升级过程中应用打不开 | 进行中 | 保留恢复能力，移除随产品分发的测试候选。 |

### host/F-2　主动移除与再次添加

**提出**　保留用户数据，重装分配新代次。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-3 用户决定暂时不用一个应用 | 进行中 | 准备重新验证卸载、重启与重装后内容保留。 |

### host/F-3　两个窗口同时管理

**提出**　依赖宿主唯一写入入口与持久化回执。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-4 操作完成但窗口没收到结果 | 进行中 | 用新入口回放两个窗口、迟到命令与重复请求。 |

### host/F-4　运行时和独立应用管理

**提出**　复用旧仓运行时，管理页独立于任何应用。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-5 宿主复用已有的 Cordis 能力 | 进行中 | 审查并复用 longe-legacy 的 Cordis 实现和测试。 |
| S-6 打开 Longe 就能管理应用 | 进行中 | M1 默认打开应用管理。Agent 工作台移至 M2。 |

### host/F-5　多应用契约与隔离

**提出**　同一份应用契约支持多个独立身份。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-7 同时安装两个独立应用 | 进行中 | 多应用分别安装、停用和恢复。 |
| S-8 应用越界写入被拒 | 进行中 | 隔离调用凭据、数据、宿主与应用。 |
| S-9 证明后续应用能接入 | 进行中 | 验证契约及不改宿主即接入的开发路径。 |

## M1 的 GitHub 任务

| Issue | 验收范围 |
| --- | --- |
| [#1 XP 文档、看板与统一验证](https://github.com/xnoetic/longe/issues/1) | 工程基础 |
| [#2 Lean 生命周期与回放](https://github.com/xnoetic/longe/issues/2) | R-1 至 R-5 |
| [#3 独立管理入口与调试工具](https://github.com/xnoetic/longe/issues/3) | S-1、S-2、S-4 |
| [#4 本地签名包预检与确认](https://github.com/xnoetic/longe/issues/4) | S-1 |
| [#5 恢复、停用、卸载和重装](https://github.com/xnoetic/longe/issues/5) | S-2、S-3 |
| [#6 双窗口回执和整体回放](https://github.com/xnoetic/longe/issues/6) | S-4 |
| [#8 复用 Cordis 运行时和验证资产](https://github.com/xnoetic/longe/issues/8) | S-5 |
| [#9 默认打开应用管理](https://github.com/xnoetic/longe/issues/9) | S-6 |
| [#10 应用契约和作者接入](https://github.com/xnoetic/longe/issues/10) | S-1、S-9 |
| [#11 多应用安装与隔离](https://github.com/xnoetic/longe/issues/11) | S-3、S-4、S-7 |
| [#12 最小能力与撤销](https://github.com/xnoetic/longe/issues/12) | S-8 |
| [#13 对拍 DSH Cordis](https://github.com/xnoetic/longe/issues/13) | S-5 |
| [#14 宿主验收与后续接入评审](https://github.com/xnoetic/longe/issues/14) | S-1 至 S-9 |

更新场景后运行 `python3 board/private.py`。使用 `--check` 检查本页是否与语义包一致。
