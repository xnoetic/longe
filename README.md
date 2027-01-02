# Longe

<p align="center">
  <a href="https://longe.io"><img src="home-site/public/og.jpg" width="820" alt="用出花来。Longe，装在你电脑上的 Agent 工作台"></a>
</p>

<p align="center">
  <a href="https://longe.io">官网</a> ·
  <a href="#安装">安装</a> ·
  <a href="#快速上手">快速上手</a> ·
  <a href="#开发应用">开发应用</a> ·
  <a href="#文档">文档</a> ·
  <a href="#路线图">路线图</a> ·
  <a href="https://github.com/xnoetic/longe/discussions">讨论</a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/%E5%B9%B3%E5%8F%B0-macOS%20%7C%20Linux-c73d27?labelColor=2b1a14" alt="平台：macOS、Linux">
  <img src="https://img.shields.io/badge/.NET-10-c73d27?labelColor=2b1a14" alt=".NET 10">
  <img src="https://img.shields.io/badge/Node.js-24%2B-c73d27?labelColor=2b1a14" alt="Node.js 24 或更新">
  <a href="LICENSE"><img src="https://img.shields.io/badge/%E8%AE%B8%E5%8F%AF%E8%AF%81-MIT-c73d27?labelColor=2b1a14" alt="许可证：MIT"></a>
  <a href="https://github.com/xnoetic/longe/commits/main"><img src="https://img.shields.io/github/last-commit/xnoetic/longe/main?label=%E6%9C%80%E8%BF%91%E6%8F%90%E4%BA%A4&color=c73d27&labelColor=2b1a14" alt="最近提交"></a>
</p>

Longe 是装在你电脑上的 Agent 工作台。选一个文件夹，说清楚要做什么，Agent 在里面读文件、改文件、跑命令，要动手时先问你。

模型用你自己的密钥。会话、笔记、记忆、技能和应用都存在本机，换了模型也还在。

> [!NOTE]
> Longe 还在早期开发，没有正式版，也没有安装包，眼下从源码装。平时在 Apple 芯片的 Mac 上开发和验证。Linux 只验过一部分，Intel 芯片的 Mac 没验过，Windows 还不能用。

## 功能

- **项目**　给会话选一个文件夹，Agent 就能查找、读写里面的文件，也能跑命令。权限分四档，从只出计划到完全放行。默认写文件和跑命令都要你批准，批准前能看到要改哪几行。
- **模型**　DeepSeek、OpenAI、Anthropic 填上密钥就能用，OpenRouter、Kimi、智谱、Gemini 等四十多种接入已经预置好，本机的 LM Studio、llama.cpp、vLLM 也能接。几个来源可以合成一条智能路由，一个出错就换下一个。
- **轨迹**　对话旁边打开右侧栏的「轨迹」，看每次请求、工具调用和用量，点一条就能定位到对应的消息。
- **笔记、记忆、技能**　好的回答连出处收进笔记，会话删了，笔记还在。偏好记成记忆。现成的技能是带 `SKILL.md` 的文件夹，收进技能库，输 `/` 就能用。
- **日历**　公历、农历、节气和放假安排都在一张月历上，还能写每天的日志、设提醒。Agent 也能提议提醒，你确认了才生效。
- **思维白板**　想法、流程、表格、待办和排期摆在同一块画布上，图片和 Word、Excel、PowerPoint 文件也能放进来看。标了待确认的事会单独列出来，定下来就把结论写在卡片上。Agent 默认只读查阅（不改白板），敏感白板可单块切「仅本机」锁，也可在设置的「Agent 权限」里随时调整。
- **应用**　一份清单加一个网页就能打成应用，也可以让 Agent 替你做。标题一样的会话满了三段，案头会问你要不要做成应用。
- **终端和文件**　项目的终端和文件预览在右侧栏，不用切窗口。
- **应用管理**　单独一个入口。工作台停用、卸载或者打不开时，从那里恢复它，也能把会话导出来。

## 安装

先准备好：

- macOS 或 Linux（x86_64、arm64）
- [.NET 10 SDK](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)
- [Node.js 24](https://nodejs.org/zh-cn/download) 或更新的版本
- Git 和 C 编译器。macOS 上跑一次 `xcode-select --install` 就都有了，Linux 装 `git` 和 `gcc`

Linux 上还要：

- 内核 6.2 或更新，并且开着 Landlock。没有它，「默认权限」和「允许编辑」下跑不了命令
- `secret-tool`，用来保存模型密钥，Debian 和 Ubuntu 的包名是 `libsecret-tools`
- `zenity`，用来弹出选文件夹的窗口

然后：

```sh
git clone https://github.com/xnoetic/longe.git
cd longe
bash tools/longe/install.sh
```

装好以后浏览器会自己打开工作台。Longe 留在后台，登录电脑时自动启动，只监听本机的 `http://127.0.0.1:17310`。`longe` 命令装在 `~/.local/bin`，终端说找不到它时，把这个目录加进 `PATH`。

| 命令 | 做什么 |
| --- | --- |
| `longe` | 打开工作台 |
| `longe update` | 更新到最新主干。拉取或构建失败时，旧版照常运行 |
| `longe status` | 看服务、版本和数据是否正常 |
| `longe logs -n 200` | 看最近的日志。Linux 上日志归 systemd 管，用 `journalctl --user -u longe-host` 看 |
| `longe backup` | 把你的数据完整备份一份 |
| `longe uninstall` | 卸载服务和命令，数据留着 |

更新时会做哪些事、新旧数据不兼容怎么办，见 [longe 命令说明](tools/longe/README.md)。其余选项用 `longe --help` 看。

<details>
<summary><b>让 Agent 替你装</b>：把这段话复制给你的 Coding Agent</summary>

```text
请帮我在当前电脑（macOS 或 Linux）安装并使用 Longe 的本机常驻服务与 `longe` CLI。

1. 检查环境
- 需要 `.NET 10 SDK`（`dotnet`）、`Node.js 24+`（`node`）、`Git`（`git`）和 C 编译器（`cc`，macOS 随 Xcode 命令行工具提供）。先核对是否就绪，缺少时告知我或协助安装。
- Linux 上还需要：内核 6.2+ 并启用 Landlock（没有它，「默认权限」和「允许编辑」下不能运行命令）、`/usr/bin/secret-tool`（保存模型密钥，Debian / Ubuntu 的 `libsecret-tools`）、`/usr/bin/zenity`（弹出选文件夹的窗口）。
- `longe` 命令默认装在 `~/.local/bin/longe`。如果 `~/.local/bin` 不在 `PATH` 里，请提醒我加入 `PATH`，或先用 `~/.local/bin/longe` 执行。

2. 安装或重装
- 如果本机已经装过 `longe` 且只需要升级，直接跳到第 3 步运行 `longe update`。
- 如果本机还没有仓库，先拉取：`git clone https://github.com/xnoetic/longe.git`
- 进入仓库根目录运行：`bash tools/longe/install.sh`（不想立刻弹浏览器可加 `--no-open`）。
- 安装后会把 Longe Host 注册为当前用户的系统常驻服务（macOS 走 `launchd`，Linux 走 `systemd --user`），固定监听回环地址 `http://127.0.0.1:17310`。
- 安装会在当前仓库里构建，留下 `bin/`、`obj/` 等已被 git 忽略的目录；构建好的版本和以后 `longe update` 用的独立源码镜像放在 `~/.local/share/longe-cli/`；用户档案固定在 `~/.local/share/longe-host/development`，重装或升级不会删除已有会话、模型配置、钥匙串绑定、工作进程数据或已装应用。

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
    - `longe update --on-incompatible=keep`：保留新版与老数据，什么都不改。新版能启动时可在 Web UI 里导出或修复；启动前就查出不兼容时，服务会停着，之后再选别的办法
    - `longe update --on-incompatible=clean`：永久清理老档案并全新初始化（不可恢复，未经我明确确认不要执行）

4. 日常使用命令
- `longe` 或 `longe open`：打开 Web UI；服务已运行时通过一次性票据直接打开，不重启服务，未运行时自动拉起。
- `longe --apps` 或 `longe open --apps`：直接打开「应用管理」页。
- `longe status`（加 `--json` 输出 JSON）：查看常驻服务状态、固定地址、当前运行提交号和档案兼容状态。
- `longe start` / `longe stop` / `longe restart`：手动启动、停止或重启常驻服务。
- `longe backup` / `longe backups`：手动完整备份当前档案 / 列出已有备份。
- `longe logs`（可加 `-n 200`）：查看常驻服务最近日志，排障时优先查看。Linux 上日志在 journald 里，改用 `journalctl --user -u longe-host`。
- `longe uninstall`：卸载常驻服务与 CLI（不会删除用户档案数据）。
- 常用选项：`--no-open`（不自动打开浏览器）、`--force`（强制重建并重启）、`--port <端口>`（自定义固定回环端口，默认 `17310`，只在安装时生效）、`--repo <地址>` / `--branch <分支>`（指定更新源，默认 `https://github.com/xnoetic/longe.git` 的 `main`）、`--from <本地仓库目录>`（从指定本地仓库安装或更新）。

5. 完成核对
- 安装或升级后运行 `longe status --json`，确认 `running` 和 `host.ready` 为 `true`、`currentRelease.revision` 与 `host.revision` 一致，然后把运行版本、访问地址和状态结果汇报给我。
```

</details>

## 快速上手

1. 点左下角的齿轮打开「设置」，进「模型提供方」，点「添加提供方」，选一家，填密钥。
2. 在左栏「项目」旁点「添加项目」，选一个文件夹，在它下面新建会话。
3. 写下要做的事，发送。要写文件或跑命令时会停下来，等你批准。

还没有模型，可以先做离线练习：打开「设置 → 帮助与教程 → 会议室练习」，点「开始工作台练习」。

想拿一项任务从头走到尾，照着[工作台说明](docs/workbench-classic.md)里的「试一次」做。

## 开发应用

建一个文件夹，放两个文件。`longe-plugin.json`：

```json
{
  "packageId": "dev.example.journal",
  "name": "日记",
  "version": "1.0.0",
  "kind": "bundle",
  "entry": "journal.html",
  "contract": ">=1.0.0 <2.0.0",
  "capabilities": ["data.read", "data.write"]
}
```

`journal.html`：

```html
<!doctype html>
<html lang="zh-CN">
<meta charset="utf-8">
<title>日记</title>
<textarea aria-label="正文" rows="12" cols="40"></textarea>
<p><button>保存</button> <span role="status"></span></p>
<script type="module">
  const text = document.querySelector('textarea')
  const status = document.querySelector('[role=status]')
  let { text: saved, revision } = await window.Longe.read()
  text.value = saved
  document.querySelector('button').onclick = async () => {
    try {
      ({ revision } = await window.Longe.save(text.value, revision))
      status.textContent = '已保存'
    } catch {
      status.textContent = '没存上，先别关页面'
    }
  }
  window.Longe.ready()
</script>
</html>
```

在窗口底部的案头点「添加应用」，选「从文件夹打包」，指到这个文件夹，看过预检就能装。不想自己写，点「让 Agent 做一款」。

应用跑在沙箱里，碰不到你的文件和终端。要用别的应用的内容，得你确认接线。要联网，得在清单里写明去哪个地址，由 Longe 代发。能声明什么、能调用什么，都在[应用手册](docs/local-package.md)里。

## 架构

```mermaid
flowchart LR
  UI["浏览器里的界面"] <--> Host["Longe Host<br>本机服务"]
  Host --> Agent["Longe Agent"]
  Host --> Apps["应用<br>工作台、技能库<br>拾页笔记、日历<br>思维白板和你做的"]
  Agent --> Files["你选的文件夹"]
  Agent --> Model["你接的模型"]
```

| 目录 | 里面是什么 |
| --- | --- |
| [`host/`](host) | Longe Host：安装记录、权限确认、终端和本机接口 |
| [`web/`](web) | 浏览器里的外壳界面，原生 ES 模块，不用构建 |
| [`apps/`](apps) | 随附的五款应用：Agent 工作台、技能库、拾页笔记、日历、思维白板 |
| [`runtime/workbench/`](runtime/workbench) | Longe Agent：会话、工具、批准、记忆和模型接入 |
| [`runtime/cordis/`](runtime/cordis) | 应用运行时，管装载、依赖和回收 |
| [`runtime/worker/`](runtime/worker) | Longe Worker，部署在服务器上的多账户版本 |
| [`desktop/`](desktop) | 桌面入口和 macOS 原生外壳 |
| [`semantics/`](semantics) | 词表、场景、规则，和每一次裁定 |
| [`formal/`](formal) | Lean 4 模型和证明 |
| [`tools/`](tools) | `longe` 和调试用的 `lg` 两个命令 |

## 数据与安全

- 用 Longe 不需要注册账号，代码里没有遥测。发给模型的内容从你的电脑直接发往你配的服务商。
- 数据存在 `~/.local/share/longe-host/development`，没有加密，请自己保管好这个目录和导出的文件。
- 模型密钥存进 macOS 钥匙串，Linux 上存进 Secret Service，不写进配置文件。
- 「默认权限」和「允许编辑」下，命令只能写项目文件夹和系统临时目录。要写到别处，得你单独批准这一次。系统拦不住写入时，命令不让跑。读文件和联网不受这层限制，「完全访问」连写入也不限。
- 权限、批准和数据隔离的规则用 Lean 4 建模并证明，再拿模型生成的向量去跑真实代码。证明只管模型里写到的性质，不等于软件没有漏洞。

## 路线图

还没做完的：

- **macOS 客户端**　原生外壳能在本机构建了，签名、公证和自动更新还没做完。
- **本机的 Codex、Claude Code、pi**　能接手一段会话，只看不写。还没用真实账号验过，pi 连真程序都没试过。
- **从链接装应用**　还没开始，现在只能从文件或文件夹装。
- **服务器版**　Longe Worker 的后端写完了，没在生产环境验过。
- **团队协作和远程接入**　默认关闭，只在本机验过。

每个场景做到哪一步、验过什么、没验什么，写在[进度看板](docs/board.md)里。

## 文档

| 想做什么 | 看哪里 |
| --- | --- |
| 装、更新、备份、卸载 | [longe 命令说明](tools/longe/README.md) |
| 把工作台用熟 | [工作台说明](docs/workbench-classic.md) · [默认 Agent](docs/agent.md) |
| 接模型，配智能路由 | [模型提供方](docs/model-providers.md) |
| 管理装好的应用 | [应用管理](docs/host.md) |
| 写自己的应用 | [应用手册](docs/local-package.md) · [应用架构](docs/app-architecture.md) |
| 了解记忆和服务器版的设计 | [记忆系统](docs/memory-system.md) · [Longe Worker](docs/longe-worker.md) |
| 排查问题 | [lg 命令](tools/lg/README.md) · [事故复盘](docs/postmortems/README.md) |
| 看接下来做什么 | [全局规划](docs/global-plan.md) · [进度看板](docs/board.md) |
| 查一条规则为什么这么定 | [裁定记录](semantics/decisions.md) |

## 参与贡献

碰到问题，先搜[已有的 issue](https://github.com/xnoetic/longe/issues)，没有再开新的。用法上的问题发在 [Discussions](https://github.com/xnoetic/longe/discussions)。

改代码前读一遍 [AGENTS.md](AGENTS.md)。行为有变化时，先改 `semantics/` 里的规则，再改代码和测试。

```sh
./lg doctor                                 # 查环境
export LONGE_DEV_HOME="$HOME/.longe-dev"    # 单独一份数据，不碰平时用的
bash build/local.sh up --open               # 构建并打开调试版
bash build/local.sh down                    # 停掉调试版
bash build/verify.sh                        # 完整验证，提交前跑
```

完整验证还要用到 Python 3.11+、Lean 4、zsh 和 Chrome，在 Apple 芯片的 Mac 上一轮要半小时以上，怎么准备见[本机验收](docs/m1-start.md#本机验收)。仓库没有接云端 CI，验证都在提交者自己的电脑上跑。

## 许可证

Longe 按 [MIT 许可证](LICENSE)开源，可以自由使用、修改和再分发，保留版权和许可声明就行。

从别处搬来的代码和字体仍按各自的许可，原文放在各自的目录里。比如从 Cindy 移植的部分是 Apache-2.0，字体是 OFL。[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) 列出了其中一部分。

## 致谢

Longe 用到或参考了 [Cordis](https://github.com/cordiverse/cordis)、[DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness)、[Cindy](https://github.com/makecindy/cindy)、[Alma](https://github.com/yetone/alma)、[CodexBar](https://github.com/steipete/CodexBar)、[xterm.js](https://github.com/xtermjs/xterm.js) 和 [zsh-autosuggestions](https://github.com/zsh-users/zsh-autosuggestions)。

<p align="center">longe 是驯马的长绳，一头在人手里。<br>由 <a href="https://xnoetic.com">XNoetic 奕拾智能</a>开发</p>
