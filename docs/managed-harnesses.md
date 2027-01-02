# M21 · 受管 Harness 副本、本机模型兼容网关与四档权限统一

[里程碑 M21](https://github.com/xnoetic/longe/milestone/20) · [任务索引 #481](https://github.com/xnoetic/longe/issues/481) · [全局规划](global-plan.md) · [应用架构 v2](app-architecture.md) · [默认 Agent](agent.md) · [模型提供方](model-providers.md) · [应用商店与开放生态](app-market.md) · [远程守护进程方案](remote-daemon.md) · [工作台规则](../semantics/workbench/03-rules.md) · [宿主规则](../semantics/host/03-rules.md) · [裁定记录](../semantics/decisions.md)

**用户在 Longe 里装 Codex、Claude Code 或 pi 时，装的是独属于 Longe 的受管副本，与系统里原有的 CLI 和家目录配置完全隔离，开箱就能直接用 Longe 里配好的任意模型与智能路由干活；遇到上游刚发新版支持新模型，还能自担风险一键切到任意上游版本，随时零秒退回官方推荐版。**

> **文档性质**　本文基于主干 `f81e4961` 与本机 Cindy 的受管引擎架构编写，作为承接并升级 M7（[D-101](../semantics/decisions.md)、[工作台 R-50 至 R-53](../semantics/workbench/03-rules.md)）的完整技术方案。涉及读写权限统一、双轨版本切换与官方订阅隔离登录的三项核心取舍已于 2027-01-03 由负责人全部拍板（见第 7 节），由 [#482](https://github.com/xnoetic/longe/issues/482) 记入 [`semantics/decisions.md`](../semantics/decisions.md)（`D-xx`）并结案 [`semantics/workbench/open-questions.md`](../semantics/workbench/open-questions.md) 第 34 项。

---

## 1. 现状痛点与参照 Cindy 的架构演进

### 1.1 现行 M7（`LocalAgents.cs`）的三处硬伤

主干当前的本机 Agent 实现（[`runtime/workbench/Longe.Agent/LocalAgents.cs`](../runtime/workbench/Longe.Agent/LocalAgents.cs)，依据 D-101 与工作台 R-50 至 R-52）采用「在系统 `$PATH` 上找可执行文件 + 一次性只读参数调用」的过渡做法，在实际使用中暴露出三个根本障碍：

1. **跟用户本机已有 CLI 混用、环境脆弱**：用户必须先自己在系统终端装好 `codex`、`claude` 或 `pi`；没装就报 `AGENT_MISSING`，装了不同版本改了实验参数就报 `AGENT_VERSION`。尽管 R-52 试图通过命令行开关屏蔽用户配置，系统 CLI 的登录态、缓存目录、升级节奏仍与用户日常终端环境缠在一起。
2. **用不了 Longe 里配好的模型与智能路由**：现行 `LocalAgents.cs` 清空了密钥环境，强依赖用户在各自 CLI 里单独完成的官方账号登录（未登录即报 `AGENT_LOGIN`）。用户在 Longe「设置 → 模型提供方」里精心配好的 DeepSeek、Claude、GPT、Gemini、GLM、OpenRouter、本机 Ollama/vLLM 以及智能路由（R-21），三套 Harness 完全用不上。
3. **锁死在单次「只看不写」，缺乏完整编码闭环**：每次发消息都起一个无会话持久化的新进程，固定 `SupportsTools: false` 只读答复文字，既不能编辑代码、跑单测，也不能把写操作接入 Longe 的四档权限审批卡（待裁定第 34 项悬而未决）。

### 1.2 Cindy 是怎么做对的，以及 Longe 在哪一步超越 Cindy

对 Cindy 桌面端真实运行机制的拆解表明，要让外部顶级编码 Harness 在宿主工作台里像原生引擎一样顺手且零污染，核心是**三层彻底解耦**；在此之上，针对 Cindy「清单死锁单一版本、上游发新模型时用户只能干等客户端更新」的痛点，Longe 进一步引入**双轨版本自助切换机制**：

| 维度 | 现行 M7（D-101） | Cindy 的做法（Longe 全面吸收） | Longe M21 更进一步之处 |
| --- | --- | --- | --- |
| **二进制来源** | 搜索系统 `$PATH` | 独立 `agent-binaries` 供应器，按平台拉取锁死哈希的 `codex-package`、`claude-code`、`pi` 装入私有 `<version>/` 目录，带 `.verified` 与跨进程锁 | **双轨版本管理**：默认一键装 Longe 签名清单验过的推荐版；用户可**自担风险自助切换任意上游官方版本**（追新模型零等待），带 **1 秒无网预检探针**与**本地推荐版 0 秒秒退** |
| **配置与运行目录** | 透传用户环境或临时空目录 | 独立 `codex-home`、`claude-home`、`pi-agent-home`，启动前剥离父环境全部敏感变量 | 彻底禁止符号链接回用户 `~/.codex` 或 `~/.claude`；可选的官方订阅登录也 100% 封存在 Longe 私有目录内并支持一键原子擦除 |
| **模型与密钥供给** | 仅靠用户自己在终端登录官方 CLI | 本机 `127.0.0.1` 回环兼容代理（`anthropic-compat-proxy` + `model-compat`），把三套 CLI 的协议统一转接到宿主模型池 | **单回合临时能力令牌 `LONGE_HARNESS_TURN_TOKEN`**（真 API Key 零落盘、零入子进程；撤权/换钥即刻吊销），无缝接入 R-21 智能路由、D-107 密级出域水位门与 D-112 请求追踪号 |
| **会话与读写审批** | 单轮 `exec/--print` 只看不写 | 常驻 `app-server` / `stream-json` / `pi-manager` 守护，钩子拦截工具调用 | 唤醒并硬化仓内 [`runtime/reuse/extensions/`](../runtime/reuse/extensions/longe-plugin-agent-codex/CodexRuntime.cs) 三套常驻适配器，统一接入工作台四档访问模式、D-45 运行中改档与 M18 远程操作审批 |

```mermaid
flowchart LR
  UI["工作台会话 / 模型与四档权限栏"] --> Desk["AgentDesk 会话调度与 D-107 水位门"]
  Desk --> Prov["HarnessBinaryProvisioner<br/>双轨版本与 1s 预检探针"]
  Desk --> Bridge["常驻协议与四档权限审批桥<br/>(app-server / stream-json / rpc)"]
  Prov --> Bin["&lt;profileHome&gt;/harnesses/<br/>codex-package | claude-code | pi / &lt;version&gt;"]
  Bridge --> Home["&lt;profileHome&gt;/harness-homes/<br/>codex-home | claude-home | pi-agent-home"]
  Bin --> GW["HarnessModelGateway (127.0.0.1:&lt;port&gt;)<br/>单回合临时令牌 + Responses/Messages/Chat 互译"]
  GW --> Pool["Longe 模型提供方与智能路由 (R-21)<br/>系统安全存储持真 Key"]
  Home -. "可选：隔离目录内官方订阅" .-> Official["OpenAI / Anthropic 官方端点"]
```

---

## 2. 受管独立副本与双轨版本引擎（`HarnessBinaryProvisioner`）

### 2.1 物理隔离目录布局与原子安装

所有受管 Harness 二进制均存放在当前 Longe 用户档案私有目录下，**绝不写入 `/usr/local/bin`、Homebrew、全局 npm 或修改用户 Shell 配置，也绝不回退搜索系统 `$PATH`**：

```text
<profileHome>/
├── harness-registry-v1.json                  # 当前轨道、选定版本、推荐版本、预检结论与清单缓存
├── harness-downloads/                        # 内容寻址下载暂存区（7 天自动过期清理）
│   └── <kind>/<sha256>/archive.tmp
├── harnesses/                                # 多版本并存可执行体目录
│   ├── codex-package/
│   │   ├── install.lock
│   │   └── 0.180.0/                          # 含 .verified、codex-package.json、bin/codex、bin/codex-exec-server、codex-resources/
│   ├── claude-code/
│   │   ├── install.lock
│   │   └── 2.1.358/                          # 含 .verified、claude（Windows 为 claude.exe）
│   └── pi/
│       ├── install.lock
│       └── 1.11.0/                           # 含 .verified、pi、photon_rs_bg.wasm、native/、assets/、theme/
└── harness-homes/                            # 0700 独占运行主目录（与 ~/.codex ~/.claude ~/.pi 完全隔离）
    ├── codex-home/
    ├── claude-home/
    ├── pi-agent-home/
    └── pi-package-home/
```

**原子落盘纪律（参照 Cindy `createBinaryProvisioner`）**：

1. 下载流先写入 `harness-downloads/<kind>/<expectedDigest>/`，实时限制最大包体积并校验完整字节数与密码学哈希（SHA-256 或 npm `integrity` SHA-512）；失配立即丢弃并返回 `HARNESS_HASH_MISMATCH`。
2. 持跨进程文件锁 `harnesses/<kind>/install.lock`，解包至同文件系统下的 `.extract-tmp-<pid>`（严格校验归档成员相对路径，拒绝 `..`、绝对路径、硬链接与指向根外符号链接，阻断 Tar/Zip Slip），为入口可执行体设置 `0755`，执行 **1 秒无网兼容性预检探针**（见 2.3 节），再原子 `rename` 至 `<version>/` 并最后写入 `.verified` 空标记文件。启动时只认同时具备 `.verified` 与可执行入口的版本目录，崩溃残留半成品自动清扫。
3. **在途版本租约与热切换**：每个正在运行的会话回合对其启动时解析出的 `<kind>/<version>` 持有内存引用租约。升级推荐版或用户手动切换版本只更新 `harness-registry-v1.json` 的活动指针供新回合使用，绝不杀伤或覆盖在途进程正在使用的 `<version>/` 目录。`StorageCleaner` 默认保留「官方当前推荐版 + 用户当前选定版 + 所有持租活跃版」，其余历史版本列出字节占用供一键清理。

### 2.2 双轨版本通道：官方验过推荐版 + 用户自选上游版（风险自担）

为同时兼顾「开箱稳态可靠」与「上游刚发新模型/新特性时零等待尝鲜」，版本管理设两条明确分界的轨道：

| 轨道 | 适用场景 | 清单与二进制来源 | 校验与风险提示 |
| --- | --- | --- | --- |
| **轨道 A · 官方验过推荐版**（`verified`，默认） | 绝大多数日常开发；要求四档权限审批、续接与模型网关经全套回归对拍 | 独立公开仓 `xnoetic/longe-harnesses` 发布经 Longe Ed25519 签名的按平台清单 `https://harnesses.longe.io/v1/manifest-<platform>.json`（覆盖 `darwin-arm64`、`darwin-x64`、`linux-x64`、`linux-arm64`、`win32-x64`、`win32-arm64`），列出 `recommendedVersion` 与 `verifiedVersions[]`；支持镜像制品直下，对受分发条款限制的上游包在签名清单内锁死 `sha256` 直拉官方源 | 校验清单 Ed25519 签名 + 制品精确 `size` 与 `sha256`；界面标 `官方推荐 vX.Y.Z` |
| **轨道 B · 用户自选上游版**（`user_pinned`，风险自担） | Claude Code / Codex / pi 刚发新版支持最新模型或新协议特性，Longe 官方清单尚未跟进；或内网离线导入指定版本归档 | 在本机受信界面（`LocalUi` / `LocalLg`，硬拒 `RemoteDaemon` 远端操作）直接只读查询上游官方发布元数据：<br/>• **Claude Code**：npm `@anthropic-ai/claude-code` 版本索引与官方二进制分发摘要<br/>• **Codex**：GitHub `openai/codex` Releases 对应平台资产与校验和<br/>• **pi**：npm `@mariozechner/pi-coding-agent` / GitHub Releases 资产与 `dist.integrity`<br/>亦支持输入精确版本号或选择本机离线归档包 | 切换前弹出受信确认卡**「未验证版本 · 风险自担」**（说明未经 Longe 回归核验，仍装在 Longe 隔离目录内不污染系统）；强制校验上游官方发布摘要 + 跑 2.3 节预检探针；界面标 `自选 vX.Y.Z · 风险自担` |

- **不预捆进桌面安装包、不后台静默升级**：三套原生包合计约 `700 MB`，桌面主安装包保持轻量不预捆；用户首次启用某套 Harness 时一键下载推荐版，后续遵循应用架构 v2 红线，仅提供显式「检查更新」与版本切换，绝不后台静默偷换二进制。

### 2.3 1 秒无网兼容性预检探针与「不裸奔」0 秒回退

允许用户自选上游新版并自担风险，**绝不意味着允许上游改了命令行参数后静默绕过 Longe 的审批门禁去裸写用户项目**。每次新版本落盘或用户切换自选版本时，`HarnessPreflightProbe` 在无网络、无密钥的空临时目录内执行 `≤ 1.5s` 干跑探针：

1. **探针检查三件事**：① `--version` 可正常执行且输出受界版本号；② 隔离与禁用外部扩展的核心启动开关未被报 `unknown option`；③ 常驻控制协议握手及审批拦截通道（Codex `app-server` `initialize`、Claude `--input-format stream-json --permission-prompt-tool stdio`、pi `--mode rpc`）可正常建链。
2. **三态确定性处置**：
   - **`compatible`（全部通过）**：激活该版本，开放全部四档访问模式与模型网关。
   - **`read_only_degraded`（写审批钩子异常，但基础隔离只读参数仍有效）**：**严禁放行未受控写模式！** 宿主机械将该版本在工作台中的最高可用权限钳制为 **`计划只读`（`plan`）**（尝试选 `default` / `acceptEdits` / `fullAccess` 一律拒回 `HARNESS_APPROVAL_UNVERIFIED`），用户仍可用只读模式尝鲜新模型问答；同时横幅常驻**「0 秒切回官方推荐版」**按钮（原推荐版目录保留在本地，无需重下即刻恢复完整读写）。
   - **`incompatible`（启动崩溃或基础隔离参数失效）**：拒绝更新活动版本指针，保持原可用版本不变，将探针诊断分类写入 `./lg why harness`（绝不向界面倾倒未清洗原始长堆栈）。

---

## 3. 私有运行目录隔离与双模凭据（`HarnessIsolatedHome`）

### 3.1 父环境剥离与三套隔离主目录

参照 Cindy `pi-manager`（`stripSensitiveEnv`）与 `cc-mgr`（`stripSensitiveAnthropicEnv`），宿主孵化任何受管 Harness 子进程前执行严格白名单净化：

1. **清空并重建干净环境**：仅保留 `USER`、`LOGNAME`、`LANG`、`LC_ALL`、`LC_CTYPE`、受管独立 `TMPDIR`、系统代理（`HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY` / `NO_PROXY`）以及由 Longe 显式构造的受控 `PATH`（把当前受管 `<version>/bin` 置顶）。父进程环境中一切匹配 `LONGE_*`、`ANTHROPIC_*`、`CLAUDE_CODE_*`、`OPENAI_*`、`CODEX_*`、`DEEPSEEK_*`、`GEMINI_*`、`GOOGLE_*`、`OPENROUTER_*`、`GITHUB_*` 或以 `_API_KEY`、`_TOKEN`、`_SECRET`、`_PASSWORD` 结尾的变量**100% 剥除**。
2. **强制重定向配置主目录**：
   - **Codex**：注入 `CODEX_HOME=<profileHome>/harness-homes/codex-home`，写入由 Longe 托管的最小干净 `config.toml`（显式关闭未授权外部 plugins、hooks、browser/computer use 与第三方 MCP）。
   - **Claude Code**：注入 `CLAUDE_CONFIG_DIR=<profileHome>/harness-homes/claude-home` 与 `CLAUDE_SECURESTORAGE_CONFIG_DIR=<profileHome>/harness-homes/claude-home/secure`，配合 `--setting-sources ""` / 受管 flag settings 与 `--strict-mcp-config`，屏蔽用户 `~/.claude/settings.json` 及项目内未经宿主审批的自动执行 hooks。
   - **pi**：注入 `PI_CODING_AGENT_DIR=<profileHome>/harness-homes/pi-agent-home`，禁用外部扩展与未授权上下文自动注入。

### 3.2 双模凭据：默认直走 Longe 模型网关 + 可选隔离目录内官方订阅

按负责人 Q3 裁定，每套受管 Harness 支持两种互不干扰的模型供给方式：

- **方式一：走 Longe 模型提供方与智能路由（默认，免登录即用）**
  只要用户在 Longe「设置 → 模型提供方」里配过任意一家模型（DeepSeek、Anthropic、OpenAI、Gemini、GLM、OpenRouter、企业网关或本机 Ollama），装好受管 Codex / Claude Code / pi 后**无需做任何 CLI 登录**，直接在会话输入框旁选模型或智能路由即可运行。请求一律经第 4 节 `HarnessModelGateway` 在本机完成协议互译与上游鉴权。
- **方式二：在 Longe 隔离目录内登录官方订阅（可选，服务 Plus / Pro / Max 套餐用户）**
  用户在受管 Harness 管理面板点击「在 Longe 内登录官方订阅」，由宿主在隔离的 `codex-home` 或 `claude-home` 作用域内拉起官方 OAuth 登录流。
  - **硬隔离红线**：登录凭据只落盘在 `<profileHome>/harness-homes/`（`0700` 私有权限），**严禁创建指向 `~/.codex/auth.json` 或 `~/.claude` 的符号链接，严禁自动读取、导入或覆盖用户终端原有的登录文件**。
  - 登录成功后，工作台模型选择器在该 Harness 下增列 `ChatGPT 官方订阅（隔离）` 或 `Claude 官方订阅（隔离）`；点击「退出订阅」即原子删除隔离目录内的凭据文件并使对应在途任务立刻停止。

---

## 4. 宿主本机回环模型兼容网关（`HarnessModelGateway`）

### 4.1 为什么必须走本机回环网关，且只发单回合临时令牌

三套受管 Harness 的底层网络客户端各自绑定死一种协议（Codex 强绑定 OpenAI `Responses API`，Claude Code 强绑定 Anthropic `Messages API`，pi 依赖 `models.json` 配置的提供方协议）。如果在磁盘配置文件或子进程环境变量里直接塞入上游真实 API Key：
- 一旦运行项目测试或工具脚本读取环境变量/`config.toml`/`models.json`，真实长效 API Key 就会直接泄露给项目代码或模型上下文；
- 也没法在 Codex 里用 DeepSeek/Claude，没法在 Claude Code 里用 GPT/DeepSeek/纯文模型，更用不上 Longe 的智能路由（R-21）和出域密级水位门（D-107）。

参照 Cindy `anthropic-compat-proxy` 与 `model-compat`，Longe 在宿主进程内启动轻量级 **`HarnessModelGateway`**：

1. **回环单绑与危险端口规避**：仅监听 `127.0.0.1:<49152..65535 随机端口>`（跳过 Fetch 规范封禁端口集，非回环源 IP 在 Socket 层即刻断开，严守宿主 R-73）。
2. **单回合临时能力令牌 `LONGE_HARNESS_TURN_TOKEN`**：
   - 每个回合（或常驻会话当轮派发）由宿主用 CSPRNG 生成 256-bit 一次性/单回合能力令牌，内存登记：
     `TokenLease(tokenHash, sessionId, turnId, harnessKind, routeTarget, sensitivityCeiling, dispatchGeneration, expiresAt)`。
   - 受管子进程只拿到这枚临时令牌和 `http://127.0.0.1:<port>` 地址；网关校验令牌有效且 `dispatchGeneration` 未变、会话密级水位（D-107）允许发往当轮解析出的真实提供方后，才在宿主出站连接上附加系统安全存储中的真实 API Key。
   - 当回合结束、用户点击停止、切换模型、停用/移除提供方或更换密钥（工作台 R-8、R-10）时，宿主立即吊销该租约并递增 `dispatchGeneration`，子进程或残留孙进程的后续请求在发出任何外网字节前即收到 `401/503`。

### 4.2 三套受管 Harness 的接入参数与多协议双向流式互译

| 受管引擎 | 宿主注入的网关配置（参照 Cindy） | 入站协议 | 网关对不同上游提供方的实时双向处理 |
| --- | --- | --- | --- |
| **Codex** | `-c model_provider="longe_gateway"`<br/>`-c model_providers.longe_gateway.base_url="http://127.0.0.1:<port>/v1"`<br/>`-c model_providers.longe_gateway.wire_api="responses"`<br/>`-c model_providers.longe_gateway.env_key="LONGE_HARNESS_TURN_TOKEN"`<br/>`-c model_providers.longe_gateway.supports_websockets=false`<br/>`-c features.enable_request_compression=false`<br/>（同步将 `compact` / `summary` 提供方全部指向同一网关，严防上下文压缩旁路直连 OpenAI） | OpenAI `Responses API`<br/>（`POST /v1/responses`） | • **上游为 `openai-responses`**：剥离不兼容扩展头后流式透传；<br/>• **上游为 `openai-completions`**（DeepSeek、Qwen、GLM、OpenRouter、Ollama 等）：将 `instructions`、`input` 项、`function_call` / `function_call_output`、`reasoning.effort` 映射为 Chat Completions 流式请求，并把上游 SSE `delta.content`、`delta.reasoning_content`、`delta.tool_calls` 实时组装回 `response.output_item.added`、`response.function_call_arguments.delta`、`response.completed` 事件流；<br/>• **上游为 `anthropic-messages`**：双向映射 `Responses` 输入/工具与 Claude `system` / `thinking` / `tool_use` / `tool_result` SSE 流。 |
| **Claude Code** | `ANTHROPIC_BASE_URL="http://127.0.0.1:<port>"`<br/>`ANTHROPIC_AUTH_TOKEN="<LONGE_HARNESS_TURN_TOKEN>"`<br/>`ANTHROPIC_MODEL="<logicalModelId>"`<br/>`ANTHROPIC_SMALL_FAST_MODEL="<fastOrSelectedId>"`<br/>`CLAUDE_CODE_SUBAGENT_MODEL="<logicalModelId>"`<br/>（确保主会话、快速辅助调用与内置子代理全部收归同一网关，零旁路外联） | Anthropic `Messages API`<br/>（`POST /v1/messages`） | • **上游为 Anthropic 或兼容 `anthropic-messages` 网关**：执行 Cindy 同款兼容净化——剥离非原生网关报错的 `output_config` 与 `tool_use.provider_specific_fields`；若目标模型在目录中标为纯文本模型（如部分 GLM / DeepSeek 文本端点），自动把 `tool_result` 中的图像块替换为明确纯文告知（禁止模型瞎猜图片内容并避免整轮 `400` 崩溃）；重写规范化流式 `tool_use.id`；<br/>• **上游为 `openai-completions` 或 `openai-responses`**：将 Anthropic `system`（含缓存断点降级）、`thinking`、`tool_use`、`tool_result` 与 OpenAI 请求/SSE 流实时双向互译。 |
| **pi** | 在 `pi-agent-home/models.json` 原子写入受管 `longe` 提供方（`baseUrl: "http://127.0.0.1:<port>/v1"`, `api: "openai-responses"`, `apiKey: "$LONGE_HARNESS_TURN_TOKEN"`，磁盘零明文），传 `--model longe/<logicalModelId>` | OpenAI `Responses API`（或直配 `anthropic-messages` 网关路径） | 复用上述网关同一套双向流式互译器、请求体大小上限保护（32 MiB 有界缓冲，防超大附件 OOM）与上游连接池。 |

### 4.3 与智能路由、密级水位门和追踪号的统一

因为所有请求均在宿主 `HarnessModelGateway` 汇聚，原本仅对内置 `Longe Agent` 生效的三项核心能力无需在每个 CLI 里重复造轮子即可自动生效：

1. **智能路由（R-21）**：会话绑定智能路由组时，网关在当轮首个请求按选法（自动、按顺序、轮流、用不了再换、按比例）选定具体上游；命中域名不可达（`UNREACHABLE`）或额度用尽（`QUOTA`，429/402/403 有界分类）且尚未向下游 Harness 吐出有效流字节时，零退避在组内无缝切至下一可用模型并记入会话轨迹。
2. **按真实出域目标执行密级水位门（修订 R-51，衔接 D-107 / M19）**：废弃旧 R-51「只要选 Codex 就一律按发往 OpenAI 弹外发确认」的失真规则。走 `HarnessModelGateway` 时，出域目标就是当轮实际命中的模型提供方（例如配了本机回环 Ollama 就不算出域，配了 DeepSeek 就按 DeepSeek 提供方的出域水位核对）；仅当用户显式选用 3.2 节的「隔离目录官方订阅」时，出域目标才固定记为 `OpenAI` 或 `Anthropic`。一旦会话已读入私有 GitHub 仓库或高敏笔记（`Confidential` 水位）而目标提供方仅获准 `Public`，回合在启动及网关入口双重硬拦，零字节外发。
3. **提供方请求追踪号与精确计费（D-112 / R-8）**：网关收到上游 HTTP 响应头后，按封闭头名表清洗提取 `providerRequestId`（如 `x-ds-request-id`、`request-id`、`x-request-id`）与 `providerTraceId`，连同归一化 Token 用量一并写入该回合结束记录（无痕会话强制留空）。

---

## 5. 常驻会话协议、四档权限审批桥与生态联动

### 5.1 启用并硬化三套常驻会话协议

仓库 [`runtime/reuse/extensions/`](../runtime/reuse/extensions/longe-plugin-agent-codex/CodexRuntime.cs) 已存有从旧仓迁入、经本地假进程验证过的三套常驻协议骨架（`longe-plugin-agent-codex`、`longe-plugin-agent-claude`、`longe-plugin-agent-acp`）。M21 将它们正式合入工作台执行者体系，并补齐 Cindy `cc-mgr` / `pi-manager` 的生产级防呆护栏：

1. **Codex（`codex app-server` stdio JSON-RPC）**：
   - `initialize` → `thread/start`（新会话）或 `thread/resume`（按持久化 `providerThreadId` 跨回合续接）→ `turn/start`；
   - 文件补丁与命令执行请求经 server→client JSON-RPC 回调递交宿主审批桥；用户点击停止时发取消指令并在宽限期后整树回收残留进程。
2. **Claude Code（`claude --output-format stream-json --verbose --input-format stream-json --permission-prompt-tool stdio`）**：
   - stdin NDJSON 写入用户消息块，stdout 流式消费 `system/init`（持久化 `sdkSessionId` 供后续 `--resume`）、`assistant` 增量与 `result` 结束帧；
   - 所有需授权工具以 `control_request`（`can_use_tool`）到达宿主审批桥，宿主按四档规则即时回写或挂起等待真人点击后回写 `control_response`（`allow` / `deny`）；用户点击停止时发送 `control_request { subtype: "interrupt" }` 并排空回收。
3. **pi（`pi --mode rpc` / 常驻桥接守护）**：
   - 参考 Cindy `pi-manager` 建立按会话绑定的 NDJSON RPC 通道、输出流凭据正则脱敏与空闲超时自动回收；
   - **失控帧 fail-closed 铁律**：若在窗口重连或通道暂离期间检测到权限控制帧（如 `extension_ui_request`）未能送达受信审批桥，立即以 `SIGKILL` 终止该 pi 子进程并报中断回执，绝不让子进程悬空挂起或失控越权。

### 5.2 四档访问模式统一映射（落实工作台待裁定第 34 项裁定）

受管 Harness 不再特立独行锁死「只看不写」，而是与内置 `Longe Agent` 及 `六辔 Agent` 共用同一套工作台四档访问模式（[工作台 R-22](../semantics/workbench/03-rules.md)、[D-45](../semantics/decisions.md)）及宿主受信审批卡（支持 [M18 远程操作设备审批](remote-daemon.md)）：

| 工作台档位 | 读查项目内文件 | 编辑绑定工作区内文件 | 写工作区外文件 / 执行 Shell 命令 / 副作用 MCP | D-45 运行中途改档行为 |
| --- | --- | --- | --- | --- |
| **计划只读（`plan`）** | 放行 | **硬拒**（底层只读沙箱 + 审批桥双重 `deny`） | **硬拒** | 任意时刻切入 `plan`：立即作废当前所有挂起待审卡，向 Harness 回传拒绝原因，后续写/命令一律硬拒 |
| **默认权限（`default`）** | 放行 | **逐次弹 Longe 受信审批卡**（展示路径与差异摘要，支持「允许编辑并批准」快捷升档） | **逐次弹 Longe 受信审批卡**（展示完整命令与目录，支持「完全访问并批准」） | 审批批准绑定具体 `(turnId, toolCallId, argsDigest)` 单次有效；拒绝则磁盘零改动 |
| **允许编辑（`acceptEdits`）** | 放行 | 自动放行，变更实时计入会话变更回执与右侧差异面板 | **逐次弹 Longe 受信审批卡** | 切回 `default` 后下一次文件编辑立即恢复逐次询问 |
| **完全访问（`fullAccess`）** | 放行 | 自动放行并记回执 | 工作区内常规命令放行；**高危宿主保护路径**（`.git/hooks`、`<profileHome>`、系统钥匙串访问命令等）仍由宿主边界守卫硬拦或强制询问 | 受 M18 远程设备 `maxPermissionCeiling` 上限钳制；自选版本若处于 `read_only_degraded` 则最高档恒锁死为 `plan` |

### 5.3 限定作用域回环 MCP 与拾页素版排印联动

- **工作台应用工具安全转交**：当会话已获用户授权读取拾页单本笔记（M6/M15 `longe.resource.read@1`）、日历或白瓷 GitHub 材料（M19）时，宿主复用 [`NativeMcpConfiguration.cs`](../runtime/reuse/extensions/longe-plugin-agent-codex/NativeMcpConfiguration.cs) 在 `127.0.0.1` 暴露带单次会话令牌的临时 HTTP MCP 端点注入受管 Harness（Codex 启动后强制跑 `mcpServerStatus/list` 核验零外来 MCP；Claude 使用 `0600` 临时文件配合 `--strict-mcp-config`），回合或会话关闭即销毁临时文件与令牌。
- **拾页笔记一键素版排印（升级 D-145）**：拾页笔记右上角一键素版排印在选择 Codex / Claude Code / pi 时，直接调用 Longe 已安装的受管副本（走关闭全部工具的纯文本排印参数 + `HarnessModelGateway` 或已登录隔离订阅），用户无需再为了排版去系统终端装任何命令行工具。

---

## 6. 柔雕白瓷界面与用户交互（严守零系统原生控件）

界面严格遵循 [`DESIGN.md`](../DESIGN.md) 柔雕白瓷视觉规范（宣纸清琉 / 月夜青墨双主题），**所有下拉菜单、版本选择器、风险确认框、分段切换与进度条 100% 采用自研白瓷组件，严禁露出任何浏览器或操作系统原生控件**：

1. **左上角「应用商店 | 已装与接线」中的受管 Harness 卡片**：
   - 未安装时点击「安装受管副本」，在卡片内平滑展示下载与哈希核验进度，秒装 `recommendedVersion` 并亮起 `官方推荐 vX.Y.Z` 青墨徽章；
   - 点开「版本与订阅」抽屉：
     - **版本轨道切换**：默认选中「跟随官方验过推荐版」；切至「自选上游版本（风险自担）」可一键刷新官方上游版本列表（或填入版本号 / 选择离线包），弹出白瓷风险确认卡后并存下载安装；若当前处于自选版本，卡片顶栏常驻一键**「切回推荐版（已就绪）」**按钮；
     - **隔离官方订阅（Codex / Claude Code）**：清晰标注「默认直接使用 Longe 模型提供方，无需登录；如你有官方月付订阅，可在此独立登录（与终端 `~/.codex` / `~/.claude` 完全隔离）」，提供一键登录与一键退登擦除。
2. **工作台会话输入框与轨迹栏**：
   - 切换会话执行者为 `Codex`、`Claude Code` 或 `pi` 时，输入框旁的**模型选择器**与**四档权限选择器**保持完整可用（与 `Longe Agent` 操作体验完全一致）：模型列表顶部展示 Longe 智能路由与各提供方模型，若该 Harness 已完成隔离官方订阅登录则并列提供 `官方订阅（隔离）` 选项；
   - 会话轨迹栏每轮如实记录：`执行者：Claude Code v2.1.358（官方推荐）` 或 `v2.1.370（自选 · 风险自担）`、`模型路由：DeepSeek V4（经本机网关）` 及 `providerRequestId`。

---

## 7. 三项核心取舍（2027-01-03 已全部裁定）

**负责人 2027-01-03 拍板**：Q1 与 Q3 选推荐项 A；Q2 在推荐项基础上明确要求**比 Cindy 更进一步，允许用户自担风险自助切换受管 Harness 副本的版本**（避免上游如 Claude Code 发新模型必须用新版 CLI 时干等 Longe 更新）。[#482](https://github.com/xnoetic/longe/issues/482) 将三项裁定记入 [`semantics/decisions.md`](../semantics/decisions.md)（`D-xx`）并结案工作台待裁定第 34 项。

| 编号 | 问题 | 裁定与代价 | 备选方案与反例 |
| --- | --- | --- | --- |
| **Q1** | **受管 Codex / Claude Code / pi 装入 Longe 后，是否一步到位放开改文件与跑命令**（结案 [`workbench/open-questions.md`](../semantics/workbench/open-questions.md) 第 34 项，修订 D-101 与 R-50） | **A（已裁定）**：一步到位启用三套常驻会话协议（`codex app-server`、`claude stream-json + --permission-prompt-tool stdio`、`pi --mode rpc`），写文件与跑命令统一接入工作台四档访问模式与 Longe 受信审批卡（支持 D-45 运行中随时改档与 M18 远程操作审批）；审批钩子未通过预检的自选版本机械钳制回 `plan` 只读档。<br/>*代价*：需完成三套常驻协议、审批桥与动态改档收紧的 Lean 4 建模及跨进程对拍。 | **B**：只换受管二进制和模型网关，仍维持现行 R-50 单轮「只看不写」。<br/>*反例*：装了完整的编码 Harness 却改不了一行代码、跑不了一次单测，无法形成真实开发闭环，且后续仍须推倒单轮 `exec` 重写常驻协议。 |
| **Q2** | **三套受管 Harness 副本如何维护与分发，以及上游出新模型需新版 CLI 时怎么办** | **双轨制（已裁定，比 Cindy 更进一步）**：桌面主包不预捆 700 MB 二进制；**轨道 A（默认）**由 `xnoetic/longe-harnesses` 签名清单（`harnesses.longe.io` 静态制品 + 受限包锁 `sha256` 直拉官方源）提供经 Longe 实测的推荐版；**轨道 B（用户自选 · 风险自担）**允许用户直接刷新上游官方源（npm / GitHub Releases）或导入离线包并存安装任意版本，切换前跑 **1 秒无网预检探针**（审批钩子异常时禁裸写、自动钳制只读），并常驻**本地推荐版 0 秒一键回退**。<br/>*代价*：需同时维护官方签名清单同步流水线、上游官方源元数据只读解析器、1 秒预检探针与多版本并存租约。 | **单一死锁清单（Cindy 现行做法）**：只允许运行客户端清单写死的唯一版本。<br/>*反例*：Claude Code 或 Codex 发布新模型专用新版当天，用户在 Longe 更新清单前完全用不了新模型。<br/>**随桌面安装包预捆三套二进制**：<br/>*反例*：DMG / 安装包体积暴涨约 `700 MB`，且每次小版本升级都要重发整个桌面客户端。 |
| **Q3** | **除使用 Longe 配置的模型与智能路由外，是否保留在隔离目录内登录官方订阅套餐的能力**（修订 R-51、R-52） | **A（已裁定）**：**默认直走 Longe 本机回环模型兼容网关**（零 CLI 登录即用任意 Longe 模型与智能路由，真 API Key 零入子进程）；**同时保留在 `<profileHome>/harness-homes/` 隔离目录内可选登录 ChatGPT / Claude 官方订阅**（绝不读写或软链用户 `~/.codex`、`~/.claude`，支持一键退登原子擦除）。外发与 D-107 密级水位按当轮真实出域提供方核对。<br/>*代价*：模型选择器与出域水位门需同时覆盖「网关路由提供方」与「隔离官方订阅」两类去向。 | **B**：完全不做官方订阅登录，100% 仅允许走 Longe API Key 提供方。<br/>*反例*：手头只有 ChatGPT Plus/Pro 或 Claude Max 包月订阅、未单独购买按量 API Key 的用户无法在受管 Harness 中利用已有套餐额度。 |

---

## 8. 现有模块复用、代码落点与八步实施拆票

| 模块 / 文件路径 | 现状（`f81e4961`） | M21 复用与扩展方式 |
| --- | --- | --- |
| `host/Longe.Core/Harness/`（新增） & `StorageCleaner` | 已有单写者档案持久化（`DevelopmentProfile`）与跨进程锁；应用商店的 `PackageFetcher` 由 [#476](https://github.com/xnoetic/longe/issues/476) 新建，尚未实现，且响应体硬锁 `720 KiB`，不能用来下载 Harness | 新增 `HarnessBinaryProvisioner`（自带大文件流式下载、双轨清单/上游源拉取、哈希校验、防越界解包、`.verified` 原子激活与在途版本租约）、`HarnessPreflightProbe`（1 秒无网预检探针）与 `HarnessIsolatedHome`（`0700` 私有目录与敏感环境剥离） |
| `runtime/workbench/Longe.Agent/Gateway/`（新增） & `ModelProviders` | 已有 `connection/providers.json`、系统安全存储密钥、R-21 智能路由、D-107 水位门与 D-112 追踪号提取 | 新增仅绑 `127.0.0.1` 的 `HarnessModelGateway`：单回合 `LONGE_HARNESS_TURN_TOKEN` 租约表，`Responses API` ⇄ `Chat Completions` ⇄ `Anthropic Messages` 双向流式互译器，非 Anthropic 网关字段净化与纯文模型图像块降级 |
| [`runtime/reuse/extensions/longe-plugin-agent-codex/`](../runtime/reuse/extensions/longe-plugin-agent-codex/CodexRuntime.cs)、[`longe-plugin-agent-claude/`](../runtime/reuse/extensions/longe-plugin-agent-claude/ClaudeRuntime.cs)、[`longe-plugin-agent-acp/`](../runtime/reuse/extensions/longe-plugin-agent-acp/AcpClientRuntime.cs) | 已有 `codex app-server`、`claude stream-json`、`acp` NDJSON 常驻骨架、审批桥接口与 `NativeMcpConfiguration` | 正式迁入工作台受管执行者运行时：补齐网关参数注入（含 Codex `compact` 与 Claude 子代理防旁路）、pi 常驻守护与失控帧 fail-closed 回收、四档权限动态映射（D-45）及隔离目录内官方订阅登录管理 |
| [`runtime/workbench/Longe.Agent/LocalAgents.cs`](../runtime/workbench/Longe.Agent/LocalAgents.cs) & `AgentDesk.Suban.cs` | 现行系统 `$PATH` 查找与单轮只读 `exec/--print` | 切换为受管副本定位器与常驻会话调度；拾页一键素版排印（D-145）改为调用受管副本无工具纯文本通道并直走 `HarnessModelGateway` |
| `apps/workbench/`、`apps/market/` & `web/` | 已有自研模型选择器、四档权限栏、受信审批卡与左上角 `应用商店 \| 已装与接线` 规划 | 新增柔雕白瓷受管 Harness 安装/双轨版本切换/0 秒回退抽屉与隔离订阅管理区；会话选受管 Harness 时开放模型/路由选择器与四档权限切换（全自研控件，零原生 OS 控件） |
| `tools/lg/` & `formal/Formal/` | 已有 `LocalAgent.lean` 与 `./lg doctor` / `./lg why` | 新增 `ManagedHarness.lean` / `HarnessGateway.lean`、升级 `LocalAgent.lean` 四档审批模型；新增 `./lg why harness` 与 `./lg data seed harness` |

### 八步实施任务表（挂于 [里程碑 M21 `/milestone/20`](https://github.com/xnoetic/longe/milestone/20)，[任务索引 #481](https://github.com/xnoetic/longe/issues/481)）

| 顺序 | 实施任务 | 前置 | 过关证据与硬指标 |
| --- | --- | --- | --- |
| **01** | [记入三项受管 Harness 裁定，修订 M7 语义包并结案工作台待裁定第 34 项 #482](https://github.com/xnoetic/longe/issues/482) | 可立即开始 | 三项裁定记入 `decisions.md`（`D-xx`），结案 `workbench/open-questions.md` 第 34 项；更新 `milestones.md`、`semantics/host/`、`semantics/workbench/`、`semantics/shiye/` 与 `contracts/errors.json`；`board.py check`、`check-docs.py`、`check-typography.py` 全通 |
| **02** | [Lean 4 证明双轨版本门禁、单回合网关令牌吊销、四档审批桥与真实去向水位门 #483](https://github.com/xnoetic/longe/issues/483) | [#482](https://github.com/xnoetic/longe/issues/482) | `formal/Formal/` 新增/升级模型零 `sorry` 过公理审计；导出覆盖未验哈希禁激活、远端禁装二进制、探针降级钳制 `plan`、在途租约防误删、临时令牌即时失效、真实去向水位门与四档动态收紧的回放向量 |
| **03** | [受管二进制供应器、双轨版本切换（官方推荐版 + 自选上游版风险自担）、预检探针与私有运行目录 #484](https://github.com/xnoetic/longe/issues/484) | [#482](https://github.com/xnoetic/longe/issues/482)、[#483](https://github.com/xnoetic/longe/issues/483) | `<profileHome>/harnesses/` 跨进程锁原子解包、防 Tar Slip、双轨拉取、1 秒无网预检探针、本地推荐版 0 秒秒退、`0700` 隔离主目录与 20 类敏感父环境变量 100% 剥离、`./lg why harness` 与向量回放全通 |
| **04** | [宿主本机回环模型兼容网关（Responses / Messages / Chat 双向流式互译、单回合令牌与智能路由接线） #485](https://github.com/xnoetic/longe/issues/485) | [#482](https://github.com/xnoetic/longe/issues/482)、[#483](https://github.com/xnoetic/longe/issues/483)（可与 [#484](https://github.com/xnoetic/longe/issues/484) 并行） | `127.0.0.1` 安全高位端口绑定、单回合 `LONGE_HARNESS_TURN_TOKEN` 即时吊销、`Responses` ⇄ `Chat` ⇄ `Messages` 流式工具调用互译、非 Anthropic 字段剥离与纯文模型图像块降级、R-21 智能路由切源、D-107 水位拦截与 D-112 追踪号单测全通 |
| **05** | [Codex 常驻 app-server 适配、四档权限审批桥、限定作用域 MCP 与隔离订阅登录 #486](https://github.com/xnoetic/longe/issues/486) | [#484](https://github.com/xnoetic/longe/issues/484)、[#485](https://github.com/xnoetic/longe/issues/485) | 受管 Codex 经网关调第三方假模型完成多轮续接与受批改码、`compact` 零旁路外联、四档权限与 D-45 中途切回 `plan` 即撤待审、`mcpServerStatus/list` 外来 MCP 零容忍阻断、隔离 `codex-home` 订阅登录/擦除零触碰 `~/.codex` |
| **06** | [Claude Code 与 pi 常驻协议适配、守护回收、四档权限审批桥与隔离订阅登录 #487](https://github.com/xnoetic/longe/issues/487) | [#484](https://github.com/xnoetic/longe/issues/484)、[#485](https://github.com/xnoetic/longe/issues/485)（可与 [#486](https://github.com/xnoetic/longe/issues/486) 并行） | 受管 Claude 经网关调 OpenAI/DeepSeek 假模型流式工具调用与 `can_use_tool` 审批、子代理零旁路、`--strict-mcp-config` 隔离、隔离 `claude-home` 订阅管理；受管 pi 动态 `models.json` 零明文密钥、四档审批与断连掉控制帧 fail-closed 强杀回收全通 |
| **07** | [工作台与商店受管 Harness 界面（一键安装、双轨版本切换/秒退、模型与订阅选择器）及拾页排印联动 #488](https://github.com/xnoetic/longe/issues/488) | [#486](https://github.com/xnoetic/longe/issues/486)、[#487](https://github.com/xnoetic/longe/issues/487) | 柔雕白瓷双主题三视口零原生 OS 控件、零横向溢出；一键装推荐版、自选上游版本风险确认与 0 秒切回推荐版、会话任意选 Longe 模型/智能路由/隔离订阅及拾页一键素版排印端到端走通 |
| **08** | [本机假发布源与多协议假模型全链路验收、越权与供应链负例注入、流转页与门禁收口 #489](https://github.com/xnoetic/longe/issues/489) | [#486](https://github.com/xnoetic/longe/issues/486)–[#488](https://github.com/xnoetic/longe/issues/488) | `./lg data seed harness`、7 项零容忍安全计数实测清零、`docs-site/` 流转页与图示更新、看板渲染及本机 `bash build/verify.sh` 全部通过 |

### 里程碑总体验收红线（零容忍计数）

终验报告中除正向全链路跑通外，以下七项高危反例实测计数**必须全部严格等于 `0`**：

1. 受管 Codex / Claude Code / pi 在安装、预检、启动、执行或退登全过程中，调用系统 `$PATH` 同名 CLI 或读取、修改、软链用户家目录 `~/.codex`、`~/.claude`、`~/.pi` 的次数 `= 0`；
2. 上游模型提供方的真实长效 API Key 出现在受管子进程环境变量、命令行参数、`codex-home/config.toml`、`claude-home` 或 `pi-agent-home/models.json` 磁盘文件中的次数 `= 0`；
3. 回合结束、用户点击停止、提供方停用/移除或更换密钥后，持旧 `LONGE_HARNESS_TURN_TOKEN` 仍能通过 `HarnessModelGateway` 发出上游请求的次数 `= 0`；
4. 哈希失配或含路径穿越的归档包写入 `.verified` 的次数 `= 0`；经 `RemoteDaemon` 远端连接成功触发受管二进制安装、自选换版或离线包导入的次数 `= 0`；在途会话持租的 `<version>` 目录被换版或清理误删的次数 `= 0`；
5. 用户自选未验证版本在预检探针判定写审批钩子失效（`read_only_degraded`）时，仍可进入非 `plan` 档位绕过审批写文件或跑命令的次数 `= 0`；
6. `plan` 档下发生的文件写入与命令执行次数 `= 0`；`default` 档下未经 Longe 受信审批卡真人单次批准（或 D-45 切回 `plan` 后迟到返回）而落盘的文件修改与命令执行次数 `= 0`；Codex `compact` 压缩与 Claude 子代理绕过 `HarnessModelGateway` 直连外网的次数 `= 0`；
7. 已读入私有仓库或高敏材料（D-107 `Confidential` 水位）的会话，在选用仅获准 `Public` 出域的模型提供方或隔离官方订阅时，向网络发出的模型请求字节数 `= 0`。
