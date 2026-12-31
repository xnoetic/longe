# Longe

**打开 Longe，直接进入预装的 Agent 工作台。** 从项目栏继续一段会话，或输入新任务。用「对话」看结果，在「轨迹」里核对每次请求、工具调用与回执。窗口底部的案头摆着装好的应用和 Agent，点名字就能打开，也可以收成一行。独立的「应用管理」入口始终可用。

[构建顺序与验收](docs/build-order.md) · [全局规划](docs/global-plan.md) · [进度看板](docs/board.md) · [M1 任务](https://github.com/xnoetic/longe/milestone/1) · [M1 实现 PR #7](https://github.com/xnoetic/longe/pull/7)

**在一个窗口里使用多个应用。** 打开随记，展开辅助栏选择待办。切换、并排和收起时，输入仍留在原页面。调整分隔线，或者用「设置」只看主区。刷新或关闭前请先在应用内保存。

[查看 M1 的随记与待办并排实测图](docs/assets/workspace-pair.png)。M2 将左栏留给项目和会话。

[桌面、窄屏与布局实测](docs/m1-experience.md) · [本机添加应用](docs/m1-start.md) · [逐应用迁移依赖](docs/legacy-apps.md)

**M1 进度**　[9 个验收场景](docs/board.md)已有 8 个在开发版通过。[运行时验收](docs/cordis-conformance.md)包含任务回收、升级失败保护与控制台回退。S-1 仍需在[专用设备断网时](docs/m1-start.md#断网验收)走完两个入口。测试记录和平台范围见[验证报告](docs/m1-verification.md)。

**在本机验收**　在 Linux（x86_64、arm64）或 macOS（arm64） 上准备好[本机环境](docs/m1-start.md#本机验收)，从仓库根目录运行 `bash build/verify.sh`。代码、文档和进度随公开仓库维护。验证报告留在本机，发布和部署另行授权。见[项目裁定 D-20、D-21](semantics/decisions.md)。

**试用 M2 工作台**　在仓库根目录运行 `bash tools/longe/install.sh` 即可把 Longe 装成本机常驻服务（之后用 `longe` 直接打开页面而不重启服务，用 `longe update` 同步最新主干，见 [longe CLI 说明](tools/longe/README.md)）；也可直接打开 [Longe.command](desktop/Longe.command) 留草稿、选项目或连接模型。想离线练习时到「设置 → 帮助与教程」点「开始工作台练习」，主页面不显示教程入口。[经典工作台](docs/workbench-classic.md)记录交互、权限范围和与旧版的区别。

[从工作台开始](docs/agent.md) · [验收与限制](docs/m2-verification.md) · [源码对照](docs/workbench-reference.md) · [M2 任务](https://github.com/xnoetic/longe/milestone/2)

## 复制给 Agent：安装、使用与升级 `longe` CLI

把下面这段直接发给你的 Coding Agent，即可在 macOS 或 Linux 上完成 `longe` 常驻服务安装、日常使用，以及用 `longe update` 随时升级到最新主干版本（完整说明见 [longe CLI 说明](tools/longe/README.md)）：

```text
请帮我在当前电脑（macOS 或 Linux）安装并使用 Longe 的本机常驻服务与 `longe` CLI。

1. 检查环境
- 需要 `.NET 10 SDK`（`dotnet`）、`Node.js 24+`（`node`）和 `Git`（`git`）。先核对是否就绪，缺少时告知我或协助安装。
- `longe` 命令默认装在 `~/.local/bin/longe`。如果 `~/.local/bin` 不在 `PATH` 里，请提醒我加入 `PATH`，或先用 `~/.local/bin/longe` 执行。

2. 安装或重装
- 如果本机已经装过 `longe` 且只需要升级，直接跳到第 3 步运行 `longe update`。
- 如果本机还没有仓库，先拉取：`git clone https://github.com/xnoetic/longe.git`
- 进入仓库根目录运行：`bash tools/longe/install.sh`（不想立刻弹浏览器可加 `--no-open`）。
- 安装后会把 Longe Host 注册为当前用户的系统常驻服务（macOS 走 `launchd`，Linux 走 `systemd --user`），固定监听回环地址 `http://127.0.0.1:17310`。
- 独立源码镜像与构建版本存放在 `~/.local/share/longe-cli/`，不占用也不改动你的工作仓库目录；用户档案固定在 `~/.local/share/longe-host/development`，重装或升级不会删除已有会话、模型配置、钥匙串绑定、工作进程数据或已装应用。

3. 升级到最新主干（重点：`longe update`）
- 以后随时在任意目录运行 `longe update`，即可把本机 Longe 升级到远端 `main` 分支的最新主干版本，不需要手动 `git pull`，也不会改动本地开发目录里的分支或未提交修改。
- `longe update` 会自动完成：
  1) 在独立的 `~/.local/share/longe-cli/source` 拉取最新 `origin/main`（若主干更新了 CLI 自身，会自动切到新版更新脚本继续执行）；
  2) 在旧服务继续运行期间把新版构建到独立版本目录，拉取或编译失败不影响当前运行中的旧服务；
  3) 若当前运行实例已是最新主干提交且档案健康，直接打开页面、不重复重启（如需强制重建并重启加 `--force`）；
  4) 优雅停止旧服务、原子切换 `current`（保留 `previous` 用于回滚）、重启常驻服务、核对新提交号与档案兼容性后打开 Web UI（不自动打开浏览器加 `--no-open`）。
- 不兼容与老数据保护：
  - 若检测到老档案或已装应用与新版不兼容，`longe update` 绝不静默修改或删除老数据。
  - 在非交互终端中执行时，它会输出具体原因并以退出码 `10` 退出。此时先把原因报给我，等我决定后再传显式参数重跑：
    - `longe update --on-incompatible=backup`：将老档案完整备份到 `~/.local/share/longe-host/backups/`，再初始化全新档案并启动新版（推荐）
    - `longe update --on-incompatible=rollback`：保留老数据，回滚到更新前版本
    - `longe update --on-incompatible=keep`：保留新版与老数据，便于在 Web UI 手动导出或修复
    - `longe update --on-incompatible=clean`：永久清理老档案并全新初始化（不可恢复，未经我明确确认不要执行）

4. 日常使用命令
- `longe` 或 `longe open`：打开 Web UI；服务已运行时通过一次性票据直接打开，不重启服务，未运行时自动拉起。
- `longe --apps` 或 `longe open --apps`：直接打开「应用管理」页。
- `longe status`（加 `--json` 输出 JSON）：查看常驻服务状态、固定地址、当前运行提交号和档案兼容状态。
- `longe start` / `longe stop` / `longe restart`：手动启动、停止或重启常驻服务。
- `longe backup` / `longe backups`：手动完整备份当前档案 / 列出已有备份。
- `longe logs`（可加 `-n 200`）：查看常驻服务最近日志，排障时优先查看。
- `longe uninstall`：卸载常驻服务与 CLI（不会删除用户档案数据）。
- 常用选项：`--no-open`（不自动打开浏览器）、`--force`（强制重建并重启）、`--port <端口>`（自定义固定回环端口，默认 `17310`）、`--repo <地址>` / `--branch <分支>`（指定更新源，默认 `https://github.com/xnoetic/longe.git` 的 `main`）、`--from <本地仓库目录>`（从指定本地仓库安装或更新）。

5. 完成核对
- 安装或升级后运行 `longe status --json`，确认 `running` 和 `host.ready` 为 `true`、`currentRelease.revision` 与 `host.revision` 一致，然后把运行版本、访问地址和状态结果汇报给我。
```

## 先验证底座

| 要核对什么 | 在哪里看 |
| --- | --- |
| 运行时能否复用，旧代码哪些要适配 | [底座和 DSH 对照](docs/cordis-review.md) · [旧仓源码](https://github.com/xnoetic/longe-legacy) |
| 断网、空档案、双应用、故障和旧授权 | [九个验收场景](semantics/host/02-scenarios.md) · [项目裁定](semantics/decisions.md) |
| 怎么运行，验证到哪里 | [本机启动](docs/m1-start.md) · [验证记录](docs/m1-verification.md) |
| 宿主与应用的关系 | [应用管理](docs/host.md) · [Agent](docs/agent.md) · [应用与开放分发](docs/apps.md) |

使用 XP 维护语义包、看板、文档和验证。早期单应用开发版的草稿与升级候选属于测试材料。评审以新验收为准。底座、模型接入和正式发行分别验收。
