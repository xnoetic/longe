# Longe · 进度看板

[全局规划](global-plan.md) · [GitHub 里程碑](https://github.com/xnoetic/longe/milestone/1) · [宿主验收](../semantics/host/06-acceptance.md) · [裁定记录](../semantics/decisions.md)

[六步规划](build-order.md) · [运行开发版](m1-start.md) · [实测截图](m1-experience.md) · [验收证据和限制](m1-verification.md) · [M1 实现 PR #7](https://github.com/xnoetic/longe/pull/7)

场景进度来自当前分支的 XP 语义包。主线的「已实现」要求代码与测试已合入。主线须先经人裁定语义定稿，才能标为已实现。实际运行结果见各场景备注。

## 里程碑

| 阶段 | 目标 | 状态 | 场景验收 |
| --- | --- | --- | --- |
| M1 | Longe Host 与应用管理 | 进行中 | 8 / 9 |
| M2 | Longe Agent 与 Agent 工作台 | 计划中 | 待拆分 |
| M3 | 语义设计和多窗口 | 计划中 | 待拆分 |
| M4 | 开放安装与单本笔记 | 计划中 | 待拆分 |
| M5 | 用户本机 Agent | 计划中 | 待拆分 |
| M6 | 旧模式独立应用 | 计划中 | 待拆分 |

## 主线

### host/F-1　添加应用与故障恢复

**已实现**　D-19 定稿。安装、签名和失败恢复已实现，S-1 待实体设备断网验收。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-1 用户从本机添加应用 | 挡住 | 无专用实体断网设备或现场记录，按所有者决定保留待验。预构建双入口冷启动、停用恢复与 Linux 目录保护已通过。 |
| S-2 升级过程中应用打不开 | 完成 | 新版脚本在就绪前崩溃，旧版、原稿和另一应用不变。只读导出与恢复通过。 |

### host/F-2　主动移除与再次添加

**验收通过**　已保存的内容可独立导出。卸载后重启不重装，重装不恢复旧权限。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-3 用户决定暂时不用一个应用 | 完成 | 卸载行内导出、详情导出与重装取回原稿通过。停用保留声明，当前权限为无。 |

### host/F-3　两个窗口同时管理

**验收通过**　D-14 已合入。回执丢失时只查原请求，未受理的请求须先作废再确认。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-4 操作完成但窗口没收到结果 | 完成 | 两窗冲突、迟到结果和断线恢复通过。按 D-14 原窗口作废未受理的请求后重新确认，迟到的原请求与新确认无论先后只生效一次，原请求先受理时回到原回执。 |

### host/F-4　运行时和独立应用管理

**验收通过**　在验收分支核对应用任务、服务、旧权限和故障恢复。独立开发控制台不会随普通管理页启动。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-5 宿主复用已有的 Cordis 能力 | 完成 | 签名包任务回收、升级失败保留原窗口、跨端事件、嵌套依赖、受信文件回退、控制台重连和告警核对通过。 |
| S-6 打开 Longe 就能管理应用 | 完成 | 默认进入应用管理，运行状态按需查看。应用栏、辅助栏换边和调节、窄屏上下排列、专注后恢复通过。已验证帮助简介、动效开关、离线选章、搜索、练习与两栏草稿保留。 |

### host/F-5　多应用契约与隔离

**验收通过**　两个独立本地签名包按同一契约接入。同代次的应用无法互用凭据。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-7 同时安装两个独立应用 | 完成 | 在同一窗口切换五个页面，并排时保留两份输入。隐藏页面收到停用通知，另一应用仍可保存。 |
| S-8 应用越界写入被拒 | 完成 | 同代跨应用、缺少能力、重装或重启后使用旧凭据均被拒绝。 |
| S-9 证明后续应用能接入 | 完成 | 两个独立入口无需修改宿主。预检后替换、未知签名和不兼容版本被拒绝。 |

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
