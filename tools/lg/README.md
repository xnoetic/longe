# lg 本机调试命令

从仓库根用 `./lg` 调用。只依赖 Node.js 内置库。每条命令的标准输出只有一份 JSON。`status` 表示调用结果，`code` 是[稳定错误码](../../contracts/errors.json)，`result` 是结构化数据，`next` 指出可直接运行的后续命令。诊断日志写标准错误。

| 需要什么 | 命令 |
| --- | --- |
| 查看命令范围 | `./lg help` |
| 只读检查运行条件 | `./lg doctor` |
| 查看服务存活、启动、就绪及版本、提交 | `./lg status` |
| 核对本机身份 | `./lg login` 或 `./lg whoami` |
| 单次打开 Longe | `./lg login --open --write`，默认进入预装工作台，停用或卸载后转管理页 |
| 直接打开应用管理 | `./lg login --apps --open --write`，不触发预装 |
| 实际的安装状态与最近回执 | `./lg api state` |
| 当前活跃或历史系统窗口登记 | `./lg api views` |
| 只读查看宿主最近启动与退出归因 | `./lg lifecycle`（可选 `--tail <n>` / `--limit <n>` 与 `--json`，宿主运行中优先走只读 API，离线或崩溃后直接只读档案中的 `host.lifecycle`） |
| 当前为什么不允许升级 | `./lg why upgrade` 或 `./lg why upgrade dev.longe.notes` |
| 一款应用调用另一款为什么被拒 | `./lg why call` 或 `./lg why call dev.longe.wired.tasks`。只读，不能确认或撤回接线。 |
| 一款应用的后台程序为什么不答复 | `./lg why worker` 或 `./lg why worker <应用 ID>`。只读，不会拉起它，也不能重试。 |
| 一次应用联网代发请求为何被拒 | `./lg why request`、`./lg why request <应用 ID>` 或 `./lg why request <应用 ID> <目的地编号>`。只读，返回脱敏诊断与清单声明的目的地，不重发请求。 |
| 核对 AG-UI 1.0 入口条件与停用检查项 | `./lg why agui`（可选主题：`entry`、`disable`、`baici`、`subagent`、`external`）。离线只读，说明默认关闭、专用只读会话与停用核对项。 |
| 查看个人远程守护诊断状态 | `./lg why remote-daemon`。只读，检查远程守护开关、监听状态、无头密库与 Linux `systemd --user` Linger，不改配置、不开端口、不发配对码。 |
| 解释包错误 | `./lg code BAD_PACKAGE` 或 `./lg code NETWORK_REDIRECT_REFUSED` 等联网错误码 |
| 预览或一键幂等生成基础与 M15 联调合成数据，不安装 | `./lg data seed` 或 `./lg data seed --write`。一条命令在当前开发档案下造出基础测试包（`notebook.longe`、`tasks.longe`）、假灯下服务说明（三部纯合成书：两部同名《山林考略》、一部仅分组开放《分组秘录》）、最小灯下阅读应用（`ai.dengxia.reader`），并在拾页私有目录写入两本带不同来源书目键的笔记本与一份两卷合成书稿；再次运行严格幂等、不重复建项也不覆盖已有修改。 |
| 创建会议室合成项目 | 先预览 `./lg data seed meeting 0`，确认后加 `--write`。可用 0 至 4294967295 作为种子，0 对应 10:00。每次只在全新临时目录生成正常、零间隔、缺决议和材料干扰四种情形。返回待选材料及目标，不安装、不启动、不发模型请求。 |
| 重建一份 M3 合成样本 | 先预览 `./lg data seed m3 meeting-grid`，确认后加 `--write`。样本名取自 [M3 样本](../../tests/m3/samples.json)：`meeting-grid`、`same-name-workspaces`、`v7-to-v8`、`approval-orders`、`skill-versions`、`broken-tutorial`。每次在全新临时目录写出完整清单 `sample.json` 和初始文件，返回独立预期，不安装、不启动、不发模型请求。 |
| 生成六辔依赖表样本 | 先预览 `./lg data seed liupei`，确认后加 `--write`。在全新临时目录写出别名案、判据已定、关系未知、缺办法、预算为 0 和缺依赖表六份合成材料，返回问题与内核标识，不安装、不启动、不发模型请求。 |
| 生成六辔 Agent 编排样本 | 先预览 `./lg data seed liupei-agent`，确认后加 `--write`。在全新临时目录写出立法闭集通关、对照平局排序、主动探测与一次换框、退路未验、名实越界与仅研究拒绝六份合成编排表及候选目标文件，另写一份合成的会议室规则，供把目录绑定为项目后用白话交代一件事（`plain`）。不安装、不启动、不发模型请求。 |
| 生成 M4 准入与依赖样例 | 先预览 `./lg data seed m4`，确认后加 `--write`。在全新临时目录签出随记 1.0.0、依赖它的待办、同版本另一份随记和随记 2.0.0 四个包，另写带主题、旧写法和契约版本不符的三个文件夹，打包它们会被拒。接线的样例有十二个包：开放接口的随记（另有不多要什么的 1.1.0 和撤掉接口的 2.0.0），要用它的待办和读书笔记，多用一项操作的待办，可以同时接几款的摘要，会接替随记的便签（另有试运行会失败的一份和没写接替的一份），自己带着这一块的书桌和接替它的书架。返回每项预期的动作或拒绝代码，不安装、不启动。 |
| 生成 M5 可替换工作台模块测试夹具 | 先预览 `./lg data seed m5`，确认后加 `--write`。在全新临时目录签出不碰密钥的测试夹具包（模型配置接替甲/乙、未标接替的模型配置、用量接替、未标接替的终端），另写一个带终端接替声明的文件夹供打包硬拒绝（`TERMINAL_TAKEOVER_FORBIDDEN`）。绝不随产品预装。 |
| 生成回答里的白瓷样例 | `./lg data seed ui` 只预览。加 `--write` 在临时目录生成月供、套餐和故意缺少组件的三份 `draw_ui` 参数，另给出同一月供在案头和白板的两份示例值，不写会话、案头或白板，不调用模型。 |
| 生成案头与本机 Agent 样例 | 先预览 `./lg data seed desk`，确认后加 `--write`。在全新临时目录签出比随带的旧一版的待办（货架上给「更新」）、改过一处的一版和试运行会失败的一版，另写 Codex 和 Claude Code 的离线替身，不联网，也不用账号。把返回的 `start.PATH` 放在最前面再启动 Longe，就能演示交给本机 Agent。在替身旁边写 `codex.mode`，内容用 `login`、`old` 或 `slow`，可以看没登录、版本太旧和做到一半的样子。返回的 `say` 是三句同类的话，各开一段会话说一遍，案头会提一次。不安装、不启动。 |
| 生成拾页笔记合成样例 | 先预览 `./lg data seed shiye`，确认后加 `--write`。随附拾页笔记现带后台工作进程与私有目录；本命令在全新临时目录签出用于迁移与兼容验证的旧身份纯页面拾页安装包 `legacy-shiye-1.0.0.longe`，并生成 `shiye-seed-books.json`（含两本同名《山谷书店》与一本《秋日手札》及哨兵编号）、`shiye-source-key-books.json`（含带来源书目键 `sourceKey` 的同名分本与「未归类」样例）与单字符损坏样例 `shiye-corrupted-draft.json`。不安装、不启动。 |
| 生成应用联网与本机假服务样例 | 先预览 `./lg data seed network`，确认后加 `--write`。在全新临时目录签出带 `network` 目的地的 `network-reader-1.0.0.longe`、扩大范围触发重确认的 `network-reader-1.1.0.longe`，并写出带回环目的地的 `mock-loopback-app/` 文件夹与可本地运行的零依赖假服务脚本 `mock-server.mjs`。不安装、不启动、不发外网请求。 |
| 生成远端账户槽位与假 IdP 样例 | 先预览 `./lg data seed accounts`，确认后加 `--write`。在全新临时目录签出共用 `(issuer, clientId)` 的阅读与跨服写作示例包、变更 `clientId` 触发重确认的升级包及省略 `issuer` 的单站示例包，并写出零依赖本地假身份提供方与双业务服务脚本 `mock-idp-suite.mjs`。不安装、不启动、不发外网请求。 |
| 生成灯下最小阅读应用与假服务样例 | 先预览 `./lg data seed dengxia`，确认后加 `--write`。在当前开发档案的 `samples/dengxia/` 下**幂等**写出最小灯下阅读包 `dengxia-reader-1.0.0.longe`（包 ID `ai.dengxia.reader`，不进随附目录，含联网目的地、账户槽位、开放与使用接口）、冒名对照包 `dengxia-imposter-1.0.0.longe`（`dev.fake.dengxia`）及对接 `http://127.0.0.1:17420` 本机假服务的目录 `dengxia-reader-mock/`；重复执行不产生重复副本，并给出本机假服务命令 `node tests/applications/dengxia-mock/server.mjs 17420`。不安装、不启动、不发外网请求。 |
| 生成技能库样例 | 先预览 `./lg data seed skills`，确认后加 `--write`。在全新临时目录写出能导入的「写周报」、改过以后的同一份、另一份同名的和「评审清单」，再加十一份各有一处毛病、应当拒收的文件夹。把 `samples` 里的路径粘贴进技能库的「发现」，页面应出现同一项的 `says`。试更新时先导入 `update.of`，再把它的内容换成 `update.with` 的，然后点「检查更新」。`review.home` 是临时用户目录，`review.sources` 是两个 Agent 下内容相同的会议技能，`review.draft` 里是精简草稿，可对照审查与另存流程。不读写 `~/.claude/skills` 这类用户目录，不安装、不启动、不发模型请求。 |
| 生成思维白板样例 | 先预览 `./lg data seed whiteboard`，确认后加 `--write`。在全新临时目录写出 Word、Excel、PowerPoint、CSV 和网页各一份，三份应当拒收的，再加一份别处来的白板。把 `samples` 里的文件拖进思维白板：带 `shows` 的点「打开看看」能看到那句话，带 `refused` 的不收并写明原因，带 `opens` 的开出一块叫这个名字的新白板。不安装、不启动、不联网。 |
| 生成 M17 AG-UI 1.0 合成样例 | 先预览 `./lg data seed agui`，确认后加 `--write`。在全新临时目录写出合成合同对比夹具（`contract-fixtures.json`）、白瓷 `compare`/`signup` 零回传样例（`baici-samples.json`）与多 Agent 并发归属矩阵（`subagent-matrix.json`），返回本机验证命令与接入手册路径。不安装、不启动、不发网络请求。 |
| 生成个人远程守护合成样例 | 先预览 `./lg data seed remote-daemon`，确认后加 `--write`。在全新临时目录写出脱敏的 `host-identity-sample.json`、`remote-devices-sample.json`（含 `viewer` / `operator` / `revoked` 角色样例）与三路径配对链接格式演示 `pairing-paths-sample.json`，不含任何真实私钥、API Key 或活跃会话令牌，不启动监听也不改动当前档案。 |
| 生成白瓷 GitHub 回环合成样例 | 先预览 `./lg data seed github`，确认后加 `--write`。在当前开发档案的 `samples/github/` 下幂等写出确定性回环假 GitHub 服务 `mock-github-server.mjs`（覆盖 RFC 8628 设备流、ETag 304、只读 GraphQL 与公私仓样例）及合成数据集 `dataset.json`，零真实凭据、零外网请求。 |
| 预览或制作开发包 | `./lg pack <目录> <输出文件>`，确认后加 `--write`。仅在调试档案签名，与同一档案应用管理的打包用同一把本机打包密钥、同一套判定，被拒时 `result.detail` 逐项给出原因。见[本机契约](../../docs/local-package.md)。 |
| 启动和停止 | `./lg up --write`、`./lg down --write`。`down` 等应用的后台程序也都退出了才答复已停止，正常几秒内。 |
| 预览或归档当前开发配置 | `./lg reset` 或 `./lg reset --write` |
| 运行项目验证 | 在 Linux（x86_64、arm64）或 macOS（arm64） 本机运行 `./lg verify --write` 或 `bash build/verify.sh`。用 `./lg verify` 预览。[环境和取证](../../docs/m1-start.md#本机验收) |
| 查看或导出倒后镜足迹（#225） | `./lg rearview show [--limit N] [--file PATH]`、`last`、`stats`、`filter [--waypoint W] [--mark <?\|✓\|!>] [--since YYYY-MM-DDTHH:mmZ]`、`diff FILE_A FILE_B`、`freeze [--file PATH] [--out FILE --write]`。不传 `--file` 时仅读取带 `.longe-dev-v1` 标记的开发档案 `rearview/` 目录；传 `--file` 时离线直读指定本地 JSONL 文件，绝不连接正式版 Host HTTP。`freeze` 严格只输出公开四列纯文本（分钟级时间戳，零本地关联列）；写 `--out` 须显式加 `--write`。只新建文件，不覆盖已有内容，不跟随账本链接。 |

命令成功或预览返回 0，业务拒绝或检查失败返回 1，用法错误返回 2，服务或工具链不可用返回 3。`why` 成功表示读到了 Host 的判断，可查 `install`、`upgrade`、`replace`（重装同一版本）、`disable`、`enable`、`restore`、`reinstall`、`uninstall`。指定一个应用时查看 `result.allowed`，有多个应用时看 `result.applications`。被依赖或依赖未满足时，`result.detail` 和应用管理一样逐项列出是哪一款、差在哪里。升级要求选择具体的签名包。预检前不会把未知的升级报告为可执行。`why call` 按使用方逐条列出接线：能不能用、代码、提供方是谁，`detail` 说明是哪一边、差在哪里，还没接线时 `candidates` 列出开放这个接口的已装应用，`ended` 是上一次受理后没有交付的原因（只记到 Longe 重启）。`why worker` 列出启用中、带后台程序的应用：`state` 是 `idle`（没在运行，用到时自动启动）、`running` 或 `held`（起不来），起不来时 `problem` 和 `reason` 给出原因。

`lg` 不接受口令、任意目标地址、任意 API 路径或绕过 Host 的写入请求。使用 `LONGE_DEV_HOME` 选开发配置，先核对回环实例和随机挑战证明，再发送本地凭据。只有版本和健康状态可以脱离调试身份读取。`./lg status` 把本地提交和实例报告分开，缺少实例信息不会拿本地提交号填补。

默认开发档案固定监听回环 `http://127.0.0.1:17310`（[D-59](../../semantics/decisions.md)），重启后地址不变。设置 `LONGE_DEV_PORT` 可覆盖（取 0 或 1024–65535，非法值启动失败）；使用自定义 `LONGE_DEV_HOME` 且未设置时使用临时端口。实际端口和实例标识写入档案的 `endpoint.json`。

启动、预检和环境恢复步骤见[首次运行](../../docs/m1-start.md)。
