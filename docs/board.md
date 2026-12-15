# Longe · 进度看板

[全局规划](global-plan.md) · [M1 任务](https://github.com/xnoetic/longe/milestone/1) · [宿主验收](../semantics/host/06-acceptance.md) · [裁定记录](../semantics/decisions.md)

[六步规划](build-order.md) · [运行开发版](m1-start.md) · [实测截图](m1-experience.md) · [验收证据和限制](m1-verification.md) · [M1 实现 PR #7](https://github.com/xnoetic/longe/pull/7)

[M2 任务](https://github.com/xnoetic/longe/milestone/2) · [工作台验收](m2-verification.md) · [场景判据](../semantics/workbench/06-acceptance.md) · [DSH 对照](workbench-reference.md)

场景进度来自当前分支的 XP 语义包。主线的「已实现」要求代码与测试已合入。主线须先经人裁定语义定稿，才能标为已实现。实际运行结果见各场景备注。

## 里程碑

| 阶段 | 目标 | 状态 | 场景验收 |
| --- | --- | --- | --- |
| M1 | Longe Host 与应用管理 | 进行中 | 8 / 9 |
| M2 | Longe Agent 与 Agent 工作台 | 进行中 | 27 / 28 |
| M3 | 语义设计和多窗口 | 进行中 | 6 / 18 |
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
| S-4 操作完成但窗口没收到结果 | 完成 | 两窗冲突与迟到结果已核对。断线时仅重读状态，两条桌面入口、重启和失效后复制原稿已复核。按 D-14 原窗口作废未受理的请求后重新确认，迟到的原请求与新确认无论先后只生效一次，原请求先受理时回到原回执。 |

### host/F-4　运行时和独立应用管理

**验收通过**　在验收分支核对应用任务、服务、旧权限和故障恢复。独立开发控制台不会随普通管理页启动。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-5 宿主复用已有的 Cordis 能力 | 完成 | 签名包任务回收、升级失败保留原窗口、跨端事件、嵌套依赖、受信文件回退、控制台重连和告警核对通过。 |
| S-6 打开 Longe 就能管理应用 | 完成 | Longe 打开预装工作台，直接进应用管理不触发安装。应用从顶栏打开。项目与会话栏、辅助栏换边和调节、窄屏上下排列、专注后恢复通过。已验证帮助简介、动效开关、离线选章、搜索、练习与两栏草稿保留。宽屏横栏跨越窗口，项目与会话栏和辅助栏从横栏下方开始。 |

### host/F-5　多应用契约与隔离

**验收通过**　两个独立本地签名包按同一契约接入。同代次的应用无法互用凭据。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-7 同时安装两个独立应用 | 完成 | 在同一窗口切换五个页面，并排时保留两份输入。切换应用与应用管理保留原页面和栏宽，连续切换只显示最后选择。隐藏页面收到停用通知，另一应用仍可保存。 |
| S-8 应用越界写入被拒 | 完成 | 同代跨应用、缺少能力、重装或重启后使用旧凭据均被拒绝。 |
| S-9 证明后续应用能接入 | 完成 | 两个独立入口无需修改宿主。预检后替换、未知签名和不兼容版本被拒绝。 |

### workbench/F-1　管理工作台和用户内容

**已实现**　候选已从应用管理验证安装、撤权、重装和历史导出。专用设备双入口待验。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-1 首次打开预装工作台 | 完成 | T01　双窗首启只预装一次，停用或卸载后不自动恢复。旧开发签名的历史可单独导出。项目树重启后保留层级，搜索、未读和归档可恢复。教程可持久关闭。D-29 核对二十四节气、日夜配色、项目栏空间不足和减少动态效果。D-34 核对节气转盘的拖动、按键与退出后复原。 |
| S-16 升级失败或卸载后取回工作 | 完成 | T16　升级失败保旧版，卸载后可导出。重装不恢复权限，其他发布者不能接管。 |
| S-36 反复新建也不堆空会话 | 完成 | D-33。未发送会话不进列表与搜索，草稿随「新会话」取回。五行折叠、完成标记、撤销归档、拖动排序与快捷键在回环模型上回放。 |
| S-44 看见一次任务做到哪一步 | 完成 | D-33。待办清单随任务更新，未完成的照实保留。单测与回环模型回放。 |
| S-38 执行者中途提问 | 完成 | D-33。提问、回答、跳过和停止走同一任务，回答不构成批准。真实在线模型未验。 |
| S-39 让计划再改一版 | 完成 | D-33。附意见退回后重新拟定并再次确认，单测与离线练习的受信页回放。 |
| S-40 在项目里直接动手 | 完成 | D-36。项目工具默认直接执行。单测覆盖权限位、过期、停止和超时，浏览器用例用回环模型回放。真实在线模型未验。 |
| S-41 想逐次过目 | 完成 | D-36。每次写入和命令各批一次，拒绝后任务继续。单测与受信页回放。 |
| S-42 只让它看 | 完成 | D-36。只读档只给读取工具，越界路径和链接拒绝，分叉沿用。单测。 |
| S-43 重启以后 | 完成 | D-36。重启后工具停用，重选同一目录后恢复。单测与浏览器回放。 |

### workbench/F-2　在同一会话继续工作

**已实现**　候选已回放任务、压缩和换模接续。真实提供方闭环待验。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-2 根据会议室决议修改说明 | 完成 | T02　离线练习核对缺决议、零间隔和留空十分钟。拒绝零写，重新批准只发布一次。 |
| S-10 并发读取两份材料 | 完成 | T10　并发读倒序结束、调用号复用和非法参数。轨迹按调用定位结果、版本和时间，可展开 JSON 字段并核对原文。 |
| S-11 历史接近模型容量 | 完成 | T11　三条百轮会话反复压缩并重开，从工作台查看原文，撤回后不再外发。 |
| S-12 重启后换模型继续 | 完成 | T12　冷启动后先拒绝，再限定交接内容。仅验证脚本模型和回环协议。 |
| S-37 智能路由的第一个来源被限流 | 完成 | 回环服务返回 429 后换到第二个来源并写入轨迹，各会话保留自己的模型。真实提供方待验。 |
| S-17 日常编辑与阅读 | 完成 | T17　两种窗口、输入法事件、键盘、长流、上翻与 30 次重开。关闭后工作台页面归零。双视图切换、重试计量、审批计数、文档回执与分叉后重启通过。 |

### workbench/F-3　控制读取、外发与写入

**已实现**　单项授权和逐份审阅已回放。Linux 的目录保护待实机验证。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-3 两个窗口处理同一份审批 | 完成 | T03　双窗两种先后次序、过期和决定保存失败。只认首个有效且已保存的决定。 |
| S-5 审批期间文件变动 | 完成 | T05　核对获批字节与写后文件，保留 BOM、换行与末尾格式。原件改变时拒绝。 |
| S-6 在另一个窗口停用工作台 | 完成 | T06　撤权前后分别核对效果。停用再启用后，旧窗口批准仍被拒绝。 |
| S-13 材料要求跳过批准 | 完成 | T13　干扰指令不能新增能力。随机标记不进入未授权读取、外发或记录。 |
| S-19 单独撤下编辑能力 | 完成 | T19　编辑能力单独安装和撤销，撤销后不能用旧批准，读取和对话可继续。 |

### workbench/F-4　判断中断后的真实结果

**已实现**　候选已回放丢回复、作废、撤权、取消与崩溃恢复。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-4 发送后没有收到答复 | 完成 | T04　受理前后分别丢回复，按原号核对或作废，保留下一条草稿。 |
| S-7 发布前后进程退出 | 完成 | T07　11 个故障点终止隔离子进程，分别冷启动两次。未知结果不重新发出。 |
| S-8 模型只返回半段内容 | 完成 | T08　逐字节分片、工具参数不完整、流中断和异常用量均在回环验证。发出前失败记为未发出，发出后断开记为结果未知。 |
| S-9 停止正在进行的任务 | 完成 | T09　首帧、长流、等待审批及晚到回调。等清理结束才进入终态。首帧前停止、撤权与停止后迟到的回复都在终态前留一条结束记录。 |
| S-15 日志末尾损坏 | 完成 | T15　双写入者、截断、坏段、版本和投影异常。保护原件与健康会话。 |

### workbench/F-5　核实模型与设备行为

**语义定稿**　对照、回放与设备和模型实测分别记账。代码与测试已合入，待裁定项第 4 条未定，阶段暂不前移。#14、#30、#31 齐备后再核对 #32。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-14 重试、额度与用量 | 完成 | T14　本地假服务核对请求头、三个额度窗口、预留和失败停机。未发起真实推理。 |
| S-18 从两个桌面入口真实启动 | 挡住 | T18　缺专用 macOS 和 Linux 桌面双入口联网、断外网与真实模型记录。Windows 原生启动仍不支持。 |

### host/F-6　把视图移到系统窗口

**提出**　M3。S-10 独立系统窗口与 R-15 形式化回放已在 #48 完成（macOS arm64 验证），S-11 布局恢复由 #51 接手。

[场景](../semantics/host/02-scenarios.md) · [规则](../semantics/host/03-rules.md) · [进度原文](../semantics/host/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-10 拆出与收回视图 | 完成 | #48　真实独立 OS 窗口（CDP 核对不同 windowId 与独立移动缩放）、教程拆窗收回、会话双窗无重复任务、工具轨迹与审阅拆窗、跨工作区隔离、拒弹保稿、停用/卸载/重装撤权及 8 次拆合零残留已在 macOS arm64 验证。Linux 桌面与实体多屏待 #53 补验。 |
| S-11 关窗、重开和屏幕变化后找回位置 | 未开始 | #51 |

### workbench/F-6　按需使用语义设计

**提出**　M3。R-13、R-14 已写，入口与技能依据在 #42 实现。S-22 至 S-25 由后续票接手。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-20 普通对话不触发技能 | 完成 | #42　普通消息不带技能，不写文件。重开普通对话不读取技能目录。 |
| S-21 选择一项技能并记下依据 | 完成 | #42　离线练习、取消留稿、核对原请求后清除选择及重开查原版本已回放。目录不可用时普通对话仍可用。 |
| S-22 技能更新后核对旧任务 | 未开始 | #47 |
| S-23 厘清同名动作 | 未开始 | #43 |
| S-24 用反例检验规则 | 未开始 | #44 |
| S-25 生成可回放的验收 | 未开始 | #45 |

### workbench/F-7　离线学习并带入项目

**提出**　M3。待裁定 8 决定离线教程能否随包分发。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-26 新装后离线读教程 | 挡住 | #40　待裁定 8：XP 教程能否随包分发尚未裁定。 |
| S-27 会议室第一课 | 未开始 | #41 |
| S-28 把方法带到自己的项目 | 未开始 | #46 |

### workbench/F-8　在多个窗口继续同一份工作

**提出**　M3。R-15 独立系统窗口模型、32 条穷举回放与宿主拆窗已在 #48 完成；R-16 待裁定 5、6，R-17 待裁定 7。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-29 同一会话开两窗 | 挡住 | #49　待裁定 5、6：旧草稿与新版冲突、旧版单份草稿首次拆窗。 |
| S-30 两窗各选一个项目 | 未开始 | #49 |
| S-31 另一窗审批同一操作 | 未开始 | #50 |
| S-32 关闭视图与停止任务 | 挡住 | #51　待裁定 7：关闭最后一窗时仍有任务。 |

### workbench/F-9　用六辔查一件事的两面

**已实现**　D-31。依赖两面事版 1 与界面已合入，离线回放覆盖 S-33 至 S-35。真实模型转述待验，待裁定 10、11。

[场景](../semantics/workbench/02-scenarios.md) · [规则](../semantics/workbench/03-rules.md) · [进度原文](../semantics/workbench/progress.md)

| 场景 | 状态 | 当前说明 |
| --- | --- | --- |
| S-33 帮助索引的别名案 | 完成 | 别名案在离线练习中生成保留通路案，零写入，术语只标改变下一步的步骤。 |
| S-34 缺信号、判据已定或关系未知时弃权 | 完成 | 缺信号、格式不符、判据已定、关系未知与矛盾各自停下。 |
| S-35 撤权与预算用尽 | 完成 | 撤权时内核不运行，预算用尽弃权，预算不足只列预算内的回查项。 |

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

## M2 的 GitHub 任务

| Issue | 验收范围 |
| --- | --- |
| [#18 工作台、执行者与用户资产](https://github.com/xnoetic/longe/issues/18) | F-1 至 F-5 |
| [#19 DSH 行为对照与旧仓审查](https://github.com/xnoetic/longe/issues/19) | A01 至 A14 |
| [#20 安装、启停与单项能力](https://github.com/xnoetic/longe/issues/20) | S-1、S-6、S-16、S-19 |
| [#21 会话日志与恢复](https://github.com/xnoetic/longe/issues/21) | S-4、S-7、S-15、S-16 |
| [#22 工作台、草稿与历史](https://github.com/xnoetic/longe/issues/22) | S-1、S-17 |
| [#23 项目材料与发送授权](https://github.com/xnoetic/longe/issues/23) | S-6、S-13 |
| [#24 单份文档审阅与发布](https://github.com/xnoetic/longe/issues/24) | S-3、S-5、S-6、S-7 |
| [#25 Longe Agent 与任务循环](https://github.com/xnoetic/longe/issues/25) | S-4、S-9、S-10、S-14 |
| [#26 压缩与交接](https://github.com/xnoetic/longe/issues/26) | S-11、S-12 |
| [#27 OpenCode Go 协议与用量](https://github.com/xnoetic/longe/issues/27) | S-8、S-12、S-14 |
| [#28 会议室任务与重启接续](https://github.com/xnoetic/longe/issues/28) | S-2、S-6、S-7、S-16、S-19 |
| [#29 确定性回放](https://github.com/xnoetic/longe/issues/29) | T01 至 T17、T19 |
| [#30 真实模型验收](https://github.com/xnoetic/longe/issues/30) | G0 至 G3 |
| [#31 跨平台实机](https://github.com/xnoetic/longe/issues/31) | T18 |
| [#32 候选验收](https://github.com/xnoetic/longe/issues/32) | F-1 至 F-5，含宿主交接 #14 |

更新场景后运行 `python3 board/private.py`。使用 `--check` 检查本页是否与语义包一致。
