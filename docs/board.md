# Longe · 私有进度看板

[全局规划](global-plan.md) · [GitHub 里程碑](https://github.com/xnoetic/longe/milestone/1) · [宿主验收](../semantics/host/06-acceptance.md) · [裁定记录](../semantics/decisions.md)

[运行开发版](m1-start.md) · [验收证据和限制](m1-verification.md) · [草稿 PR #7](https://github.com/xnoetic/longe/pull/7)

场景进度来自当前分支的 XP 语义包。主线的「已实现」要求代码与测试已合入。尚在评审的实现保留原阶段，实际运行结果见各场景备注。

## 里程碑

| 阶段 | 目标 | 状态 | 场景验收 |
| --- | --- | --- | --- |
| M1 | 宿主和默认工作台 | 进行中 | 1 / 4 |
| M2 | 内置 Longe Agent | 计划中 | 待拆分 |
| M3 | 语义设计和多窗口 | 计划中 | 待拆分 |
| M4 | 开放安装与单本笔记 | 计划中 | 待拆分 |
| M5 | 用户本机 Agent | 计划中 | 待拆分 |
| M6 | 旧模式独立应用 | 计划中 | 待拆分 |

## 主线

### host/F-1　首次启动与恢复

**提出**　开发版已有随附工作台和独立管理入口，尚未合入。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-1 第一次打开 Longe | 进行中 | Linux 已验证首装、篡改拒绝和只读诊断。实体断网设备及 Finder 待验证。 |
| S-2 升级过程中工作台打不开 | 进行中 | 独立启动器已验证候选退出、两份副本损坏时导出及显式修复。系统菜单未交付。 |

### host/F-2　主动移除与再次添加

**提出**　开发版以独立草稿和安装代次验证保留数据、拒绝旧写入。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-3 用户决定暂时不用工作台 | 进行中 | 停用、卸载分别经两次宿主重启。重装后草稿保留，旧写入被拒。整机重启未验证，跨应用授权在 M4。 |

### host/F-3　两个窗口同时管理

**提出**　以请求号核对用户决定。模型、宿主和双窗回放见 PR #7。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-4 操作完成但窗口没收到结果 | 完成 | A-27 至 A-32 在本机开发版回放通过。第 8 代升级到第 9 代只执行一次，丢响应后取回回执，拒绝旧窗停用和迟到回调。 |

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
