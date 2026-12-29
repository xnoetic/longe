# 里程碑

| 键 | 名字 | 目标日期 | 状态 |
| --- | --- | --- | --- |
| M1 | Longe Host 与应用管理 | | 进行中 |
| M2 | Longe Agent 与 Agent 工作台 | | 进行中 |
| M3 | 语义设计和多窗口 | | 进行中 |
| M4 | 应用清单与应用间调用 | | 进行中 |
| M5 | 可替换的工作台模块 | | 计划中 |
| M6 | 开放安装与单本笔记 | | 进行中 |
| M7 | 用户本机 Agent | | 进行中 |
| M8 | 旧模式独立应用 | | 进行中 |
| M9 | Agent 协作与狗粮闭环 | | 进行中 |
| M10 | Longe Worker 服务端运行时 | | 进行中 |
| M11 | 统一记忆系统 | | 进行中 |
| M12 | 原生桌面外壳、二期 NativeAOT 与性能基线 | | 进行中 |
| M13 | 团队主机与端到端远程接入 | | 进行中 |
| M14 | 选择性对齐 DeepSeek Harness v0.4 | | 进行中 |
| M15 | 灯下联动：读书、笔记与书稿发布 | | 进行中 |

依赖和退出条件见[构建顺序](../docs/build-order.md)、[应用架构 v2](../docs/app-architecture.md) 第 7 节、[桌面客户端规划](../docs/desktop-app-plan.md)、[Longe Worker 设计](../docs/longe-worker.md)、[统一记忆系统设计](../docs/memory-system.md)、[M14 任务索引](https://github.com/xnoetic/longe/issues/305)、[灯下联动规划](../docs/dengxia-linkage.md)与 [M15 任务索引](https://github.com/xnoetic/longe/issues/328)。GitHub 里程碑编号现已与本表 `M1` 至 `M15` 一一对应。

M15 的十六项取舍已由 [D-116](decisions.md) 裁定，远端账户槽位的身份解耦、两级受众隔离凭据与 `(本机档案, issuer, clientId)` 主凭据键已由 [D-118](decisions.md)、[D-119](decisions.md) 裁定，#329、#330 与 #331（F-18、F-19）已完成本地实现与离线验证，真实灯下与统一身份提供方在线联调待后续波次衔接。各票的次序和 agent 代定的默认值见[灯下联动规划](../docs/dengxia-linkage.md)第 6.1、7 节，语义包随各票修改。

M4 至 M9 是 [D-73](decisions.md) 改过的编号。D-67 及以前的裁定、已经合并的 PR 和已有的讨论写的是旧号，按下表对照。

| 旧号 | 现在 |
| --- | --- |
| M4 里的清单准入、依赖、开发者模式 | M4 |
| M4 里的拾页笔记、链接安装、换钥、第三方商店 | M6 |
| M5 用户本机 Agent | M7 |
| M6 旧模式独立应用 | M8 |
| M7 Agent 协作与狗粮闭环（提案） | M9 |
