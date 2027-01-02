# 当前交付边界

按[项目裁定 D-7 至 D-11、D-21](../semantics/decisions.md)在公开仓库维护开发版。M1、M2 暂无可开通的生产服务、公开发布脚本、部署目标或发行记录。

| 开发组件 | 依赖 | 入口和用途 |
| --- | --- | --- |
| Longe Host | 正式档案或调试档案、.NET、Cordis 运行时、归档校验与作用域管理 | 启动器、`/apps`、`/health/*` 和受本机凭据保护的 `/api/*`。根地址进入应用管理。 |
| 问 Agent | 灯下阅读示例、工作台、Host 接线 | 灯下调用工作台的 `ai.longe.workbench.ask@1.offer`。发送时工作台经 `longe.resource.read@1.readItem` 只核对选段，模型另行授权。 |
| 团队协作 | 本机受信 Host、独立成员凭据、设备安全存储、本机工作台按需提供数字回环模型 | 通过应用管理打开 /team。/api/team/ 只允许本机受信页面。成员手动创建才启用单独的回环团队主机 /team/api/，加入时仅允许指定 HTTPS 源或明确的回环 HTTP 源。无反向连接、无公网启用。 |
| 个人远程守护进程（M18） | 本机受信 Host、独立远程 Kestrel 监听（默认 `17311`）、设备安全存储或无桌面 Linux 信封密库（`vault-v1/`）、D-115 原生命令沙箱拒读 | 默认关闭，需主人显式开启。`127.0.0.1:17310` 保持回环隔离；远程端口仅挂载封闭 `/remote/v1/*` 契约与 4 个零内联浏览器静态壳文件，不开放本机终端、模型密钥读写、应用安装/打包、目录新增或设备管理。业务代码与路由不写许可或服务开通判断。 |
| 应用管理 | 与 Host 一起提供的 HTML、脚本、样式和图标 | 显示真实安装记录、用户决定、运行状态和按需诊断。随包提供帮助阅读器（`/help.js`、`/help.css`）、简介（`/help-cover.js`、`/help-cover.css`）、`/help-detail/index.js` 和 `/brand/` 中明确列出的标识和日景。示例、搜索和练习无需额外服务。 |
| 本机打包 | 正式档案或调试档案各自的本机打包密钥、系统文件夹选择器 | `GET /api/pack` 查询本机发布者指纹和档案能否打包。只有本机受信界面能通过 `POST /api/pack/folder` 选择文件夹、`POST /api/pack` 打包签名。通过后进入安装预检，用户确认才安装。只读档案不打包（宿主 R-22、R-24、R-61）。 |
| 本机地址 | 当前档案逐个允许的回环来源 | `GET /api/network/loopback` 查看允许列表。仅本机受信界面可通过 `POST /api/network/loopback` 逐项允许或收回。只适用于本机打包的应用，收回时取消在途请求（宿主 R-77、R-81）。 |
| 调试版打包工具 | `Longe.Migrate` 与调试档案的本机打包密钥 | 仅由本机 `lg pack` 或显式的测试数据命令启动，与同一调试档案的应用管理共用密钥和准入检查。正式档案不接受这些命令。 |
| 案头与随带的应用 | 随 Host 提供的 `web/shelf` 源码、本机打包 | `/api/shelf` 列出随带的应用，用户点「装上」时在本机打包并转入安装预检。`/api/source/{key}` 只给受信界面看已装应用的清单和页面源码。本机打包且只含清单和单个页面的应用可以修改后重新打包（宿主 R-46、R-48、R-49）。 |
| 本机 Agent | 用户自己装好、登录好的 Codex、Claude Code 或 pi | 用户交代一件事时启动，做完即退出，不常驻。只看不写，不带 Longe 的凭据和别的密钥（工作台 R-50 至 R-53）。Longe 不安装、不更新它们，也不保存登录信息。内容交给用户在那边的账号。 |
| 用户选择的本机包 | 每应用独立作用域、浏览器沙箱及窄数据通道 | 用户选择本机包并确认。本机打包的应用不能自称为默认入口。 |
| 应用的后台程序 | Longe Host 正在用的那一份 .NET 运行时，随附目录里和签名清单对得上的程序归档，应用自己的私有目录 | 只有 Longe 自己出的应用能带，现在随附的技能库带了一份。用到才由 Host 拉起，两边只经标准输入输出说话，Host 不为它开端口。闲 5 分钟、停用、卸载和退出 Longe 时停下（宿主 R-37 至 R-42）。受信的应用管理经 `/api/worker/retry` 重试，经 `/api/files/<应用>` 导出它的文件。 |
| 技能库 | 随附签名包和它的后台程序（`apps/skills-program.zip`），本机用户级技能目录 | 随工作台自动装一次（宿主 R-44）。用户可从本机或工作台草稿预览并导入，指定位置添加、删除或恢复。后台程序不联网。工作台通过 `ai.longe.skills.library@1` 选用已启用的技能，经宿主受信调用 `localList` 和 `localRead` 查阅本机技能。草稿经用户确认才写入。工作台使用同一条接线审查本机技能，汇总估算和建议，报告链接仅用于导航。 |
| 日历 | 随附签名包和它的后台程序（`apps/calendar-program.zip`），本机私有目录与桌面记忆库桥接 | 工作台打开以后由 Longe 安静地装上一次，停用、卸载后不自动恢复（宿主 R-44、D-121）。完全离线提供公农历/节气/节假日与昼夜岁时画景、每日日志与闪念、提醒及 `.ics` 导出；通过默认接线提供 `longe.resource.read@1`、`longe.resource.write@1` 与 `longe.calendar.reminder@1`，支持经宿主受信弹窗将日志存入桌面记忆及由用户确认 Agent 提议的提醒。 |
| 思维白板 | 随附签名包和它的后台程序（`apps/whiteboard-program.zip`），本机私有目录 | 工作台打开以后由 Longe 安静地装上一次，停用、卸载后不自动恢复（宿主 R-44、D-128）。白板、每日副本、图片和文件只存在自己的私有目录里，不联网，也不读别处的文件。默认只接 `longe.resource.read@1`，Agent 只能读，密级一律按秘密算（白板 R-10）。 |
| 账本 | 随附签名包和它的后台程序（`apps/ledger-program.zip`），本机私有目录 | 工作台打开以后由 Longe 安静地装上一次，停用、卸载后不自动恢复（宿主 R-44、D-143）。纯桌面离线记账，账户、流水、预算、每日副本与导出 CSV/Markdown 只存在私有目录里，不联网也不连真实发卡行。默认只接 `longe.resource.read@1`，Agent 只能读，密级一律按秘密算（账本 R-8）。 |
| Agent 工作台 | 随附签名包、受限消息通道、按安装身份分隔的会话与材料授权、随包白瓷绘制器 | Longe 入口预装，使用与其他应用相同的核验与运行机制。停用、卸载后不自动恢复。管理页可启用或确认重装。 |
| Longe Agent | 工作台装配的本机任务循环、模型适配器、文档服务与用量账本，桌面回答按需提供 `ui_guide`、`draw_ui`（R-68） | 登录后通过 `/api/service` 请求任务。受信窗口通过 `/api/authority` 作出决定，`/api/picker` 只打开系统选择器（macOS 的 osascript 或 Linux 的 Zenity）。 |
| 项目命令 | 与当前宿主同架构的 `longe-command`、系统 bash，受限命令使用 macOS Seatbelt 或 Linux Landlock | 宿主启动时锁定搜索路径。受信设置页只读查询 `/api/command-environment`，受信窗口经 `agent@1` 查看和停止本轮后台命令。缺少本机管理程序时不提供命令，缺少沙箱时不提供受限命令。 |
| 搜索与取页 | 桌面随附工作台，受信设置经 `models@1` 的 `webSettings` 和 `webSettingsChange` 访问，设备密钥库，AngleSharp 1.8.0（MIT）离线解析 | 用户自配兼容 Brave Search API 的 HTTPS 服务。搜索词和公开网页地址另行授权，不经 Longe 转发。没有配置时不提供工具。 |
| 语义设计 | `agent@1` 的 `skills` 操作与运行时内嵌的三份技能 | 宿主核对随附工作台的包摘要和技能目录签名。查看目录无需创建会话。选择技能只影响下一次受理，不授予读写和外发权限。 |
| 文档编辑 | 随附签名描述和编译时服务摘要 | 单独安装、启用、停用或移除。批准一份确切的文档才允许条件发布。 |
| OpenCode Go | macOS 钥匙串或 Linux Secret Service（系统 secret-tool 与用户会话总线）、账号已用额度与核准的模型 | 仅由用户主动检查和授权。没有本机安全存储时只提供离线练习。Linux 原生工具与真实服务待实机验证。 |
| 桌面外壳（`Longe.app`，macOS） | `desktop/macos/`（Swift/AppKit + WKWebView）、双匿名管道、正式档案（`~/Library/Application Support/Longe/`） | 原生薄外壳，Bundle ID `ai.longe.desktop`，最低声明 `macOS 14.0`（低版本如实标未验证），零 JIT entitlements，托管程序集放 `Resources/runtime/`，`Helpers/longe-host` 保留最小 `allow-jit` 并兼容 D-99 工作进程启动。 |
| 桌面更新源（Sparkle 2） | 新子域名 `longe-updates.xnoetic.com` 上的公开 R2 桶、Sparkle ≥ 2.9.6（`SUVerifyUpdateBeforeExtraction`、`SURequireSignedFeed`、`SUEnableSystemProfiling=false`） | 由 `deploy/macos/generate_appcast.py` 机械检查契约版本/试验接口变化并写入 `sparkle:minimumAutoupdateVersion`。公开上传、公网部署与正式证书签名须按 D-21 另行授权；演练仅在 `127.0.0.1` 完成。 |
| Worker AG-UI 1.0 入口（可选） | `Longe.Worker`、`LongeWorker:AgUi:Enabled=true`、可选 `AllowBaiciActivity`、专用只读会话（`agUiReadOnly=true`）与原有数据面鉴权 | 默认关闭（未开启时返回 `503 AGUI_DISABLED`）。开启后在 `POST /v1/ag-ui`、`GET /v1/ag-ui/runs/{threadId}/{runId}` 与 `POST /v1/ag-ui/runs/{threadId}/{runId}/stop` 复用既有租户/账号/客户端隔离、幂等回执与只读企业工具范围（首批仅限企业只读工具与 `ask_user`，不包含写操作、确认卡批准、个人 MCP、个人记忆或例行任务）。关闭后原有嵌入页与回执仍可用，重启不重放旧动作。详见 [AG-UI 接入手册](../docs/ag-ui-handbook.md)。 |
| 工作台外部 AG-UI 消费与多 Agent 进度投影 | `Longe.Agent`（`ExternalAgUiConsumer`、`LeadAgUiProgressProjection`）、Port 6 受信操作白名单与 `Longe.Agent.Core.AgUi` | 仅受信表面可登记/撤回外部 AG-UI 1.0 端点并逐次确认选中文本外发（零本机副作用、零自动重试）；受信 Longe 来源白瓷卡片（`longe.baici.v1`）过锁定 27 组件校验挂载，其余退回纯文字；多 Agent 进度按 `(threadId, runId, subagentRunId)` 归属并屏蔽迟到事件。本机调试可用 `./lg data seed agui` 与 `./lg why agui`。 |

## 对 XP 第 ⑨ 项的显式偏离记录（D-103 §9 #8）

- **公开下载的桌面版免校验 XP 许可**：Longe 桌面公开版离线可用（F-1），没有按客户开通的在线服务。在线许可断网 7 天宽限与离线可用冲突，离线许可也无法为每位公开下载者逐个签发文件。所有者已在 `D-103` §9 #8 明确裁定桌面公开版不校验 XP 许可；此项作为对 XP 基线第 ⑨ 项的显式登记偏离。

旧工作台、固定候选和两个回归用应用留在测试目录。正常启动不开放运行时开发控制台、远程安装、企业服务、任意脚本或交易。其余发行环境与公开上传按 XP 第 ⑨ 项与 D-21 另行授权。

## 交互界面副本（D-137）

受信本机窗口通过 `POST /api/surfaces` 按原回答核对当前值，独立保存、读取、更新或移除案头副本。案头通过 `/kept-ui.js` 和随包的 `/baici.generated.js` 在无应用桥的隔离页面显示。思维白板复用工作台同一份白瓷绘制器和校验规则。仅宿主受信代理可调用该白板后台的 `surfaceBoards` 和 `receiveSurface`，本人选板后才写入，`validateSurface` 供白板检查恢复的交互卡片。没有新增 Agent 工具、网络服务或对话读取权限。
