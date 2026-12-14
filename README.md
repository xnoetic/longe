# Longe

**M1 交付 Longe Host 和应用管理中心。** 打开 Longe 先看本机的应用、添加应用或处理故障。管理页由宿主直接提供。M2 的「Agent 工作台」是用来对话、运行任务和审阅改动的独立应用。

[构建顺序与验收](docs/build-order.md) · [全局规划](docs/global-plan.md) · [进度看板](docs/board.md) · [M1 任务](https://github.com/xnoetic/longe/milestone/1) · [M1 实现 PR #7](https://github.com/xnoetic/longe/pull/7)

**在一个窗口里使用多个应用。** 打开随记，展开辅助栏选择待办。切换、并排和收起时，输入仍留在原页面。调整分隔线，或者用「布局」只看主区。刷新或关闭前请先在应用内保存。

[![主区写随记，辅助栏记待办，应用栏保留其他入口](docs/assets/workspace-pair.png)](docs/m1-experience.md)

[桌面、窄屏与布局实测](docs/m1-experience.md) · [本机添加应用](docs/m1-start.md) · [逐应用迁移依赖](docs/legacy-apps.md)

**M1 进度**　[9 个验收场景](docs/board.md)已有 8 个在开发版通过。[运行时验收](docs/cordis-conformance.md)包含任务回收、升级失败保护与控制台回退。S-1 仍需在[专用设备断网时](docs/m1-start.md#断网验收)走完两个入口。测试记录和平台范围见[验证报告](docs/m1-verification.md)。

**在本机验收**　在 Linux（x86_64、arm64）或 macOS（arm64） 上准备好[本机环境](docs/m1-start.md#本机验收)，从仓库根目录运行 `bash build/verify.sh`。代码、文档和进度随公开仓库维护。验证报告留在本机，发布和部署另行授权。见[项目裁定 D-20、D-21](semantics/decisions.md)。

**试用 M2 工作台**　在应用管理中选择「随附应用」，确认安装「Agent 工作台」。打开后点「试做会议室任务」，核对材料、拒绝一次，再审批一份文档并查回执。练习为离线脚本，真实模型和专用设备另行验收。

[从工作台开始](docs/agent.md) · [验收与限制](docs/m2-verification.md) · [源码对照](docs/workbench-reference.md) · [M2 任务](https://github.com/xnoetic/longe/milestone/2)

## 先验证底座

| 要核对什么 | 在哪里看 |
| --- | --- |
| 运行时能否复用，旧代码哪些要适配 | [底座和 DSH 对照](docs/cordis-review.md) · [旧仓源码](https://github.com/xnoetic/longe-legacy) |
| 断网、空档案、双应用、故障和旧授权 | [九个验收场景](semantics/host/02-scenarios.md) · [项目裁定](semantics/decisions.md) |
| 怎么运行，验证到哪里 | [本机启动](docs/m1-start.md) · [验证记录](docs/m1-verification.md) |
| 宿主与应用的关系 | [应用管理](docs/host.md) · [Agent](docs/agent.md) · [应用与开放分发](docs/apps.md) |

使用 XP 维护语义包、看板、文档和验证。早期单应用开发版的草稿与升级候选属于测试材料。评审以新验收为准。底座、模型接入和正式发行分别验收。
