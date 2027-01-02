# AGENTS.md

本文件约束在本仓库工作的人和编码助手。

**每个新任务开工先查 fleet。** 在所有者机器上，用 `gh api repos/xnoetic/fleet/git/ref/heads/main --jq .object.sha` 核对 fleet 的远端 `origin/main`，读该 SHA 的[变更记录](https://github.com/xnoetic/fleet/blob/main/CHANGELOG.md)与适用规则，不只读本地缓存。本项目的验证按 [D-20](semantics/decisions.md) 只在本机做，不投递 calltable，做法以第 6 节为准，不按 fleet 的[验证路由](https://github.com/xnoetic/fleet/blob/main/VERIFICATION.md)选机器。fleet 的其余规则照常适用，包括不在本机起容器。没有私有 fleet 权限的外部贡献者按项目说明做；所有者机器临时不能核对 fleet 时说明原因。

## 1. 这个项目是什么

Longe 是从统一签名包分发应用的桌面产品。M1 提供独立的应用管理。M2 默认打开预装的 Agent 工作台，停用、卸载或故障时回到应用管理。参阅[全局规划](docs/global-plan.md)和[项目裁定](semantics/decisions.md)。

本项目基于 xp（XNoetic Platform，`xnoetic/xnoetic-platform`）开发，立项时对应 xp 提交 `ffe1fca4172f0940d347b7b47f0cb6856b7ffd04`。XP 提供源代码和方法，复制进来的资源由本仓库独立维护。

拾页笔记的素版排版引擎通过公开仓库 `git submodule` 挂载在 `vendor/suban`（`xnoetic/suban`，[D-143](semantics/decisions.md)）。克隆或新建 worktree 后若 `vendor/suban` 为空，执行 `git submodule update --init --recursive`；上游 `xnoetic/suban` 更新后须同步推进 `vendor/suban` 指针，如涉及素版样式变动并按 [随附应用说明](apps/README.md) 重新签名拾页包后跑完本机验证。

## 2. 人和 agent 的分工

- **人只做两件事**：语义设计（定词、定规则、裁定意义）和业务逻辑指导。人不读代码。
- **其余都由 agent 完成**：代码、测试、形式化验证、文档网站、调试工具、运行环境、发行。
- **不临场发明意义。** 未定业务含义写入该模块的 `open-questions.md`，请负责人裁定；只暂停受影响的部分，独立项继续。
- **不替人裁定。** 向人提问时列出候选和各自的反例，由人选。人的裁定记入 `semantics/decisions.md`。
- 通用任务验收、遇阻推进和交付证据见 [Fleet 工作法](https://github.com/xnoetic/fleet/blob/main/AGENT-WORKFLOW.md)；没跑的写「未验证」，本仓门禁照旧。

## 3. 命名和范围

产品和命名空间使用 Longe。底座使用 Longe Host，界面写「应用管理」。保留 Cordis 作为内部运行时的技术名称。调试 CLI 使用仓库内的 `lg`，不覆盖系统命令。第一里程碑是 Longe Host 与应用管理。按 D-10 复用旧仓源码和测试，先审架构与实现，记录来源、差异与验证。

## 4. 九项必备

xp 规定每个项目必须有下面九项。每一项的最低要求见 xp 的 `method/project-baseline.md`。

| # | 必须有 | 在哪 | 怎么用 | 现状 |
| --- | --- | --- | --- | --- |
| ① | 语义文档 | `semantics/` | 先改词表、场景、规则与验收 | 已有宿主和工作台场景及裁定记录 |
| ② | 项目文档 | `docs/`、`docs-site/` | [全局规划](docs/global-plan.md)、[本机预览](docs-site/README.md) | 流转、词表与模块，禁止公开部署 |
| ③ | 形式化验证 | `formal/` | 本机运行 `bash formal/gate/model-check.sh`（只核对模型）和 `bash formal/gate/formal-gate.sh`（门禁） | 宿主生命周期、工作台决策与上下文、向量回放及公理审计 |
| ④ | 调试 CLI | [命令表](tools/lg/README.md) | `./lg doctor`、`./lg why upgrade` | 本机调试命令，写操作需显式确认 |
| ⑤ | 本地运行 | [使用说明](docs/m1-start.md) | `bash build/local.sh up --open` | 回环调试版，独立启动器和管理页 |
| ⑥ | 一条命令验证 | [本机环境](docs/m1-start.md#本机验收) · [证据范围](docs/m1-verification.md) | 在会话本机的 Linux（x86_64、arm64）或 macOS（arm64） 环境运行 `bash build/verify.sh` | 读取 `artifacts/verification/result.json`，核对系统、架构、提交、工作区状态与未覆盖项 |
| ⑦ | 本文件 | 仓库根 | 每项变更自查 | 已搭建 |
| ⑧ | [进度看板](docs/board.md) | [使用说明](board/README.md)、[场景进度](semantics/host/progress.md) | `python3 board/board.py check`、`status`、`set`，随后 `python3 board/private.py` | 仓库内可读，vmap 仅本机渲染 |
| ⑨ | 发行 | `deploy/`、`delivery/` | 按 XP 发行、交付规范另行授权 | 暂缓，未发布、未演练 |

按 D-7 和 D-21，源码、文档和进度随公开仓库维护。公开 Pages、演示部署、正式发行及回滚演练仍需单独授权。

## 5. 每次改动的完成标准

行为有变化的改动按这个顺序做，缺一步就不算完成：

1. **先改语义包**（`semantics/<模块>/`）：词、场景、规则、验收样例。遇到没商定的意义，停下来问人。
2. **先模型，后实现。** 规则或状态变了，且语义包里标了「要形式化」：先在 `formal/` 里写或更新 Lean 模型，生成向量，至少证完一条独立的性质。模型照语义包写，不照代码写；建模时冒出来的边界问题记进 `open-questions.md` 问人。没证完的定理不合入 `main`。
3. **实现和单元测试**，以向量和验收样例为准。代码、测试在注释里写它实现的语义包编号（`R-12`、`S-3` 之类）。
4. **回放对拍**：向量在真实实现上回放一致；把语义包里列的性质证完，过公理审计。
5. **流转变了**：更新 `docs-site/` 里的流转页和图示规格。
6. **新增了场景**：补演示数据，`lg data seed` 能造出来。
7. **服务有增减，或者依赖、挂的入口变了**：更新 `delivery/` 里的服务清单。业务代码里不写许可和服务开通的判断。
8. **在本机跑完项目验证**（做法见第 6 节），通过才算完。
9. **更新进度**：在该模块的 `progress.md` 里改场景的状态和主线的阶段，和这次改动一起提交。验收没通过的不标完成。

不改行为的改动（重构、依赖升级、界面文案）只需要第 8 步；纯文字改动连第 8 步也不用，范围见第 6 节。没有标「要形式化」的规则时，第 2、4 步跳过。

排查问题先用 `lg`：环境问题用 `doctor`，被拒或空结果用 `why`，见到错误码用 `code`，然后照输出里的 `next` 走。不要手拼请求或直接连数据库去猜。

**先查复盘，修 bug 必留复盘**：排查问题、修 bug 或改动某模块之前，先在[事故复盘库](docs/postmortems/README.md)搜索相关条目；修 bug 的 PR 须新增或更新一页复盘（纯文档与纯重构除外），按[模板](docs/postmortems/TEMPLATE.md)写清现象、原因、修法与防再犯，且「防再犯」须指向仓库内现存的测试或探针路径（由 `python3 -B build/check-postmortems.py` 校验）。

动到界面（页面、组件、样式、动效、界面文案，文档网站的页面和插图也算）时，按 xp 的技能 `skills/frontend` 做：界面上的词取自词表，没商定的不自己造；在调试版上看过才算做完，看不了的写「未验证」。

平时跑的是调试版，不带许可。出发行版不是每次改动的一步：人说要演示或交付的时候才出，按第 4 节第 ⑨ 行的命令走。`lg` 只对调试版，生产实例的事不用它。

## 6. 工作纪律

全文见 xp 的 `method/development-discipline.md`，这里是要点：

- **验证只在本机做，不投递 calltable。** 按 [D-20](semantics/decisions.md)，构建、单测、门禁和 Lean 都在当前会话本机运行。在仓库根运行 `bash build/verify.sh` 或 `./lg verify --write`。证据写本机、操作系统、架构、提交和工作区状态，不写作业号或主机组。完整检查在 Linux（x86_64、arm64）或 macOS（arm64） 上运行，包含独立控制台和 vmap 渲染。各系统专属的目录保护用例在另一系统上记为跳过，列入 `outsideScope`。其他系统可分项运行，跑不了的写「本机未验证」。地址、令牌、密钥路径不写进仓库。
- **不用 GitHub Actions。** 不建 `.github/workflows/`；确实绕不开时先问负责人。
- **什么直接推，什么开 PR。** 纯文字改动直接推 `origin/main`，不用跑验证；其他文档改动和简单的代码改动，验证通过后直接推；整块功能或一个里程碑的实现才开 PR。拿不准就开 PR。跟着功能走的语义包和流转页改动，和代码放在同一个 PR 里。纯文字改动指只改说明文字（README、AGENTS.md、`docs/` 等），不动代码、脚本、配置、界面文案、语义包和进度看板。
- **能直接合并才转为正式 PR，否则保持 Draft。** 代码全部推完、本机验证通过、PR 作者不打算再推任何代码，才算能直接合并。转为正式 PR 后又要改代码，先退回 Draft，改完再转。
- **worktree 用完就清。** 分支推到远端或合入后立刻删本地 worktree，不等 PR 合并；清之前确认没有未提交、未推送的东西。收尾时 `git worktree list` 自查。不是自己建的不动。
- **进度当场改。** 开工时先在 `main` 上把场景标成「进行中」并推送，再开分支；「完成」跟着功能的提交或 PR 走；被挡住了当场标出并写明原因。

## 7. 红线

- 凭据、密钥、真实业务数据不进仓库。本地账号口令由启动脚本随机生成，存在仓库之外。
- 调试手段只解释、不放行：不为了调通而绕过权限、数据范围或任何门禁。
- 生产版不带调试开关。不为了演示方便去关生产守卫，也不拿调试版给客户演示。[D-56](semantics/decisions.md) 的开发者模式是产品功能，按 [D-101](semantics/decisions.md) 默认打开、用户可以关，不算调试开关，也不放松准入、能力和隔离。
- 本项目不签发许可：仓库里不放签发代码和签发用的密钥。许可由 xp 的交付中心签。
- 会写数据的调试命令默认只演练，确认后才加写开关。
- 只说证明了的话：形式化验证通过不等于「已验证安全」，未覆盖的路径要写明。
- 开发机不安装或启动容器。禁止把原型演示当成产品验证。只提交经过审查的合成样例，原始验证产物留在本机。禁止未经授权部署或发行。

## 8. 从 xp 复制了什么

| 资源 | xp 提交 | 复制到 | 改了什么 |
| --- | --- | --- | --- |
| `foundation/agents-md` | `ffe1fca4172f0940d347b7b47f0cb6856b7ffd04` | `AGENTS.md` | 按 Longe 的项目范围、D-7 和 D-56 调整 |
| `foundation/board`、`method/semantic-package.md` 进度规范 | `ffe1fca4172f0940d347b7b47f0cb6856b7ffd04` | `board/` | 新增 GitHub 可读的进度视图，固定上游规格并验证 vmap 实际输出 |
| `foundation/docs-site` | `ffe1fca4172f0940d347b7b47f0cb6856b7ffd04` | `docs-site/` | 移除示例与公开发布入口，改由宿主词表及场景主线生成 |
| `formal/lean-kit` | `ffe1fca4172f0940d347b7b47f0cb6856b7ffd04` | `formal/` | 保留向量加载器和门禁，移除示例，以 Host 的真实决策回放 |

复制来的代码里成熟的通用改进，可以按 xp 的 `harvest` 技能收回 xp。
