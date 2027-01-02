# 里程碑

| 键 | 名字 | 目标日期 | 状态 |
| --- | --- | --- | --- |
| M1 | Longe Host 与应用管理 | | 进行中 |
| M2 | Longe Agent 与 Agent 工作台 | | 进行中 |
| M3 | 语义设计和多窗口 | | 进行中 |
| M4 | 应用清单与应用间调用 | | 进行中 |
| M5 | 可替换的工作台模块 | | 进行中 |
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
| M17 | AG-UI 接入与工作台互通 | | 进行中 |
| M18 | 个人远程守护进程与直连工作台 | | 进行中 |
| M19 | 白瓷 GitHub 应用、设备流账户与生态接线 | | 进行中 |

依赖和退出条件见[构建顺序](../docs/build-order.md)、[应用架构 v2](../docs/app-architecture.md) 第 7 节、[桌面客户端规划](../docs/desktop-app-plan.md)、[Longe Worker 设计](../docs/longe-worker.md)、[统一记忆系统设计](../docs/memory-system.md)、[M14 任务索引](https://github.com/xnoetic/longe/issues/305)、[灯下联动规划](../docs/dengxia-linkage.md)、[M15 任务索引](https://github.com/xnoetic/longe/issues/328)、[AG-UI 接入方案](../docs/ag-ui.md)、[M17 任务索引](https://github.com/xnoetic/longe/issues/397)、[远程守护进程方案](../docs/remote-daemon.md)、[M18 任务索引](https://github.com/xnoetic/longe/issues/422)、[白瓷 GitHub 应用方案](../docs/github-app.md)与 [M19 任务索引](https://github.com/xnoetic/longe/issues/433)。GitHub 里程碑编号现与本表 `M1` 至 `M15` 一一对应，`M17` 显式映射至 GitHub 里程碑 [`/milestone/16`](https://github.com/xnoetic/longe/milestone/16)，`M18` 显式映射至 GitHub 里程碑 [`/milestone/17`](https://github.com/xnoetic/longe/milestone/17)，`M19` 显式映射至 GitHub 里程碑 [`/milestone/18`](https://github.com/xnoetic/longe/milestone/18)（不按网址序号推算）。M18 八项取舍已由 [D-141](decisions.md) 裁定，M19 八项取舍已由 [D-144](decisions.md) 裁定。截至 #443，M19 全部八张实施票（#435–#441、#443：裁定与语义包、Lean 4 48 定理与 103 向量回放、宿主内置 GitHub 提供方与 RFC 8628 设备流、只读 GraphQL 与受控 `ETag 304`、随附白瓷应用与零网络分区缓存、封闭七动作通道与 `unknownOutcome` 恢复、日历双源去重共存与工作台密级水位门、12 类恶意载荷与回环假 GitHub 端到端验收及流转页）已在 `darwin-arm64` 完成实现与专项验证，并已写入 `xnoetic` 官方 GitHub App `clientId`（`Iv23liZtvDgGwAjyKjFC`）；因线上真实 `github.com` 真账号联调归 `outsideScope` 且完整 `build/verify.sh` 留待终验，M19 里程碑状态保持「进行中」。

M15 的十六项取舍已由 [D-116](decisions.md) 裁定，远端账户槽位的身份解耦、两级受众隔离凭据与 `(本机档案, issuer, clientId)` 主凭据键已由 [D-118](decisions.md)、[D-119](decisions.md) 裁定。截至 #341，#329 至 #341 全部十三批（应用联网、远端账户槽位、拾页工作进程与书稿容器、收进笔记、灯下阅读应用接入、交材料、搜索与分段读、划线自动收、差异确认写入、按文件代发试排与随附「灯下排版」技能、通用对外发布受信确认、统一幂等 `./lg data seed`、四条流转页文档及甲乙丙丁全链路端到端验收）均已在 `darwin-arm64` 通过单测、Lean 4 形式化回放与真实 Chromium 验收，并对本地构建的真实 `Dengxia.Web` + 真实 `xnoetic/dengxia/apps/longe` 包完成了不登录阅读/搜索/清洗/断网联调；因线上真实 `https://dengxia.ai` 与 `https://id.xnoetic.com` 真账户/真分组端到端联调尚未执行（待所有者使用测试账户实测），M15 里程碑状态仍保持「进行中」。各票次序、第 6.1 节落地取值与第 9 节逐条验收结论见[灯下联动规划](../docs/dengxia-linkage.md)。

M4 至 M9 是 [D-73](decisions.md) 改过的编号。D-67 及以前的裁定、已经合并的 PR 和已有的讨论写的是旧号，按下表对照。

| 旧号 | 现在 |
| --- | --- |
| M4 里的清单准入、依赖、本机打包（D-131） | M4 |
| M4 里的拾页笔记、链接安装、换钥、第三方商店 | M6 |
| M5 用户本机 Agent | M7 |
| M6 旧模式独立应用 | M8 |
| M7 Agent 协作与狗粮闭环（提案） | M9 |
