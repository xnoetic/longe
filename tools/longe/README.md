# longe 本机常驻服务与 CLI

`longe` 将 Longe Host 安装为当前电脑的用户级常驻服务（macOS 使用 `launchd` LaunchAgent，Linux 使用 `systemd --user`），固定监听本机回环地址 `http://127.0.0.1:17310`（[D-59](../../semantics/decisions.md)），并提供打开界面、自动更新主干与不兼容数据保护命令。调试诊断仍使用仓库内的 [`./lg`](../lg/README.md)。

## 安装或重装

在仓库根目录执行：

```sh
bash tools/longe/install.sh
```

安装完成后：

- 命令入口安装在 `~/.local/bin/longe`（可用 `--bin-dir` 覆盖）。
- 安装就在当前仓库目录里构建，会留下 `bin/`、`obj/` 等已被 git 忽略的构建目录，不改动源码和分支。构建好的版本放在 `~/.local/share/longe-cli/`。`longe update` 用的是这里面另存的一份源码，不碰你的仓库目录。
- 用户档案继续存放在 `~/.local/share/longe-host/development`（可用 `LONGE_DEV_HOME` 覆盖）。**重装或更新不会删除或覆盖已有会话、模型配置、钥匙串绑定、随附工作进程数据或已装应用。**
- 在 macOS 上写入 `~/Library/LaunchAgents/ai.longe.host.plist`，在 Linux 上写入 `~/.config/systemd/user/longe-host.service`，登录时自动启动，异常退出后自动拉起。Linux 上没有可用的 `systemd --user` 时，Longe 只作为普通后台进程运行，没有这两项。

## 常用命令

| 需要什么 | 命令 |
| --- | --- |
| 打开 Web UI（不重启已运行的服务） | `longe` 或 `longe open` |
| 直接打开「应用管理」页 | `longe --apps` 或 `longe open --apps` |
| 自动拉取主干最新代码、构建、重启并打开 Web UI | `longe update` |
| 查看常驻服务、固定端口、运行版本与兼容状态 | `longe status`（加 `--json` 输出 JSON） |
| 手动启停或重启常驻服务 | `longe start`、`longe stop`、`longe restart` |
| 手动完整备份当前档案 / 查看备份列表 | `longe backup`、`longe backups` |
| 查看常驻服务最近日志 | `longe logs`（可用 `-n 200` 指定行数）。Linux 上由 systemd 托管时，日志在 journald 里，改用 `journalctl --user -u longe-host -n 200` |
| 卸载常驻服务与 CLI（保留所有用户档案数据） | `longe uninstall` |

## 打开 Web UI 不重启服务

运行 `longe` 时：

1. 若常驻服务已经在 `http://127.0.0.1:17310` 运行，CLI 不会重启进程，而是通过 `owner.key` 挑战验证后申请一张 60 秒一次性票据，直接在浏览器打开工作台。
2. 若服务尚未启动（例如此前手动执行了 `longe stop`），CLI 会先经系统服务管理器拉起常驻服务，就绪后再打开浏览器。

## 使用 `longe update` 同步最新主干

运行 `longe update` 时按以下顺序执行：

1. 在独立的 `~/.local/share/longe-cli/source` 中拉取 `origin/main` 最新提交并递归同步子模块（如 `vendor/suban`，不会影响你在开发仓库中正在切换的分支或未提交修改）。
2. 如最新主干更新了 `tools/longe/`，自动切换到新版更新脚本继续执行。
3. 若当前运行实例已是最新提交且档案健康，直接打开 Web UI，后面几步都不做。
4. 在旧服务继续运行期间，将新版本的 `Longe.Host`、`Longe.Migrate` 与 CLI 构建到独立的版本目录；若拉取或编译失败，运行中的服务保持不受影响。
5. 优雅停止旧服务、原子切换 `current` 版本链接（保留 `previous` 用于回滚）、刷新系统常驻配置并拉起新服务。
6. 核对 `/health/ready` 的提交号与新版本一致，随后检查档案兼容性，通过后自动打开 Web UI。

## 不兼容检测与备份/清理提示

无论是在启动前检查档案格式与核心配置，还是在新版启动后检查 Host 诊断状态（`READ_ONLY`、`PARTIAL`、`diagnostics` 视图、应用进入 `repair` 或挂载失败、设置接口异常），只要发现不兼容：

- 原有老数据不会被静默修改或删除。
- `longe update` 会列出具体原因与受影响项，并在终端提示你选择：
  1. **备份老数据并初始化全新档案（推荐）**：优雅停止服务后，将旧档案完整归档到 `~/.local/share/longe-host/backups/`，再初始化全新档案并启动新版。
  2. **清理老数据并初始化全新档案**：二次输入 `yes` 确认后删除不兼容旧档案，初始化全新档案并启动新版。
  3. **保留老数据并回滚到更新前版本**：切回 `previous` 版本并恢复运行，老数据原封不动。
  4. **暂不处理，保留新版与老数据**：什么都不改。新版已经在运行时，可以在 Web UI 中手动导出内容或修复应用。启动前就查出不兼容，或者新版启动失败时，服务会停着，再次运行 `longe update` 可以重新选择。

非交互环境可通过 `--on-incompatible=backup|clean|rollback|keep` 显式指定策略。指定 `clean` 会直接删除老数据，不再要求输入 `yes`。未指定时绝不修改老数据，并以退出码 `10` 返回处理指引；和第 4 项一样，这时服务可能停着。
