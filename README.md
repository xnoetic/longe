# Longe

**M1 交付 Longe Host 和应用管理中心。** 打开 Longe 先看本机的应用、添加应用或处理故障。管理页由宿主直接提供。M2 的「Agent 工作台」是用来对话、运行任务和审阅改动的独立应用。

[构建顺序与验收](docs/build-order.md) · [全局规划](docs/global-plan.md) · [私有看板](https://github.com/xnoetic/longe/blob/feat/m1-host-bootstrap/docs/board.md) · [M1 任务](https://github.com/xnoetic/longe/milestone/1) · [开发中的 PR #7](https://github.com/xnoetic/longe/pull/7)

> 这里是产品规划。开发版的源代码、运行手册和验证证据在[私有草稿 PR #7](https://github.com/xnoetic/longe/pull/7)。以下截图来自该分支的真实启动器，运行时请检出 `feat/m1-host-bootstrap`。

[![全新档案直接进入应用管理](docs/assets/m1-empty.png)](docs/m1-experience.md)

[真实运行截图](docs/m1-experience.md) · [本机添加应用](https://github.com/xnoetic/longe/blob/feat/m1-host-bootstrap/docs/m1-start.md) · [逐应用迁移依赖](docs/legacy-apps.md)

## 先验证底座

| 要核对什么 | 在哪里看 |
| --- | --- |
| 运行时能否复用，旧代码哪些要适配 | [底座和 DSH 对照](docs/cordis-review.md) · [旧仓源码](https://github.com/xnoetic/longe-legacy) |
| 断网、空档案、双应用、故障和旧授权 | [九个验收场景](semantics/host/02-scenarios.md) · [项目裁定](semantics/decisions.md) |
| 怎么运行，验证到哪里 | [本机启动](https://github.com/xnoetic/longe/blob/feat/m1-host-bootstrap/docs/m1-start.md) · [验证记录](https://github.com/xnoetic/longe/blob/feat/m1-host-bootstrap/docs/m1-verification.md) |
| 宿主与应用的关系 | [应用管理](docs/host.md) · [Agent](docs/agent.md) · [应用与开放分发](docs/apps.md) |

使用 XP 维护私有语义包、看板、文档和验证。早期单应用开发版的草稿与升级候选属于测试材料。评审以新验收为准。底座、模型接入和正式发行分别验收。
