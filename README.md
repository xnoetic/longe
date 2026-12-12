# Longe

**打开即是 Agent 工作台。用户决定还要装什么，作者决定在哪里分发。**

[全局规划](docs/global-plan.md) · [构建顺序](docs/build-order.md) · [应用管理与多窗口](docs/host.md) · [Longe Agent 与内置教程](docs/agent.md) · [独立应用](docs/apps.md) · [交互原型](https://docs.xnoetic.com/longe-cordis-demo/)

已按 XP 开始 M1。查看[私有进度看板](docs/board.md)、[宿主进度](semantics/host/progress.md)和[首批任务](https://github.com/xnoetic/longe/milestone/1)。下文是产品目标。原型使用合成数据，安装、签名、支付和 Agent 调用均为演示。

## M1 开发入口

[首次运行与四条体验路径](docs/m1-start.md) · [验证证据与限制](docs/m1-verification.md) · [草稿 PR #7](https://github.com/xnoetic/longe/pull/7)

在 macOS 或 Linux 上准备好 .NET 10 SDK、Node.js 24+ 与 Python 3.11+。在仓库根执行 `bash build/local.sh up --open`，也可使用 `bash build/local.sh up --apps --open` 直接打开应用管理。当前是本机浏览器开发版，未接模型、第三方分发或支付。

## 第一件要做的事

把工作台做成 **Longe Host 安装的第一个应用**。第一次启动只看到工作台。即使工作台升级失败，用户也能打开独立的「应用管理」，离线回到上一个可用版本。用户主动卸载工作台后，下一次启动尊重这个选择。

这条路径要在没有模型、账号、网络和第三方商店的机器上成立。[查看第一批验收样例](semantics/host/06-acceptance.md)

[![Longe 工作台开发版实拍](docs/assets/m1-workbench.png)](docs/m1-start.md)

*从 Longe 启动器打开的本机工作台。查看[独立恢复页面实拍](docs/assets/m1-recovery.png)、[窄屏工作台](docs/assets/m1-workbench-mobile.png)和[设计稿](semantics/host/05-ui.md)。*

## 构建次序

| 顺序 | 可体验的结果 |
| --- | --- |
| M1 · 宿主和工作台 | 新装默认进入工作台，独立应用管理能恢复它。 |
| M2 · Longe Agent | 一个真实会话能读选定工作区、提出修改、等候批准、取消和续接。 |
| M3 · 语义设计和多窗口 | 一边看内置教程，一边让 Agent 生成词表、反例和验收样例。两个窗口只能对同一请求作出一次决定。 |
| M4 · 开放安装 | 从作者的签名包 URL 安装笔记，只读一本。卸载再装后笔记仍在，授权已失效。 |
| M5 · 本地 Agent | 先用本机 Codex 验证接入方式，再逐个验证 Claude Code、Pi 和 Kimi Code。 |
| M6 · 独立应用 | 从写作、会议开始，随后是远征、命理。每个应用有自己的包、窗口、数据和版本。 |

**第一个可交付版本以 M1–M4 为界。** 安装来源可以是作者网站、他人分享或第三方商店。Longe 不设官方商店，也不默认安装任何商店。

## 从哪里开始读

- 做宿主的同学先读[第一个场景](semantics/host/02-scenarios.md)，重点看首次启动、启动失败和主动卸载的区别。
- 做工作台的同学从[窗口与会话](docs/host.md)开始。右上角的「应用」保留原型操作习惯，完整管理页由 Host 提供。
- 做创作工具的同学从[会议室的十分钟](docs/agent.md)开始，照着 [xnoetic-platform 教程](https://docs.xnoetic.com/xnoetic-platform/#/)用 Longe 设计 Longe。

[旧仓库](https://github.com/xnoetic/longe-legacy)与[旧版文档](https://docs.xnoetic.com/longe-legacy/)保留历史行为和迁移参考。新应用按场景重新验收，不依赖旧仓库运行。
