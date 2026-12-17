# Longe App 架构 v2 草案：能力与扩展点协议、Cindy 适配与里程碑重排

[全局规划](global-plan.md) · [应用管理](host.md) · [开放分发](apps.md) · [构建顺序](build-order.md) · [裁定记录](../semantics/decisions.md) · [里程碑重排总帖 #112](https://github.com/xnoetic/longe/issues/112)

> **文档性质**　本文档落实 [D-50](../semantics/decisions.md) 的产品与架构方向，同时作为面向多 Agent 公开评审的架构与路线图草案。**M1 至 M3 按既定范围继续收尾，不受本文影响**；本文中的协议细则、运行时选型、抽离细节及未启动里程碑重排方案均交由多个 Agent 在 [#108](https://github.com/xnoetic/longe/issues/108) 至 [#112](https://github.com/xnoetic/longe/issues/112) 中补充反例与辩论，经所有者正式裁定后再进入语义包、Lean 形式化模型与代码实现。

> **已裁定的部分**　清单准入、应用之间的依赖和开发者模式已由 [D-51 至 D-53、D-56 和 D-61 至 D-65](../semantics/decisions.md) 定下。本文与它们不一致的地方以裁定为准，正文尚未逐处改写：只认契约版本范围的新写法，不保留 `api: 1`、`api: 2` 的兼容，不用 `minHostVersion` 和 `dataSchemaVersion`；应用之间要求在场用 D-52 的依赖，`consumes` 只管调用；本文指单项的「契约」（如 `longe.models.catalog@1`）改称「接口」。

## 1. 为什么现在要重新设计 Longe App 架构

Longe 的核心定位与 Cindy 插件体系存在根本分水岭：

- **Cindy 的宿主本身就是 Agent 工作台**：插件通过 `mainView`、`library` 和 `node` 工作进程可以承载完整界面，但不能脱离工作台独立存在；其权限、事件和自动化围绕 Agent 会话展开。
- **Longe 的宿主（Longe Host）是中立的应用底座**：Agent 工作台本身只是一款通过同一套签名与安装契约接入的 Longe App（当前为 `ai.longe.workbench`）。Longe App 理论上可以完全脱离 Agent 独立存在，是否允许 Agent 接入是用户的显式可选项；同时，**Cindy 插件能做的工作台扩展与干涉能力，Longe App 也应当能够通过受控协议完成**。

对照当前 `main` 上的真实实现，现行两档应用契约已经成为后续演进的硬瓶颈：

| 现行形态 | 当前约束（源码位置） | 暴露的瓶颈 |
| --- | --- | --- |
| `api: 1`（普通签名包） | 严格 2 文件（`longe-plugin.json` + 单 HTML，≤512 KiB），仅支持自身 24,000 字符私有文本读写（[本机契约](local-package.md)） | 无结构化存储、无宿主代理网络与盲凭证、无本地计算工作进程、无跨应用调用、无工作台扩展位。 |
| `api: 2`（随附工作台 v1） | 写死 5 项闭集能力（`sessions@1` / `agent@1` / `materials@1` / `documents@1` / `models@1`）与固定 45 操作表（[ApplicationServices.cs](../host/Longe.Core/ApplicationServices.cs)）；特判 `ai.longe.workbench` 与单一 `Home`（[BuiltinServices.cs](../host/Longe.Host/BuiltinServices.cs)） | 无法平行引入与 v1 无关的 **Agent 工作台 v2**；模型配置、用量与额度、终端直接耦合在工作台 v1 租约或宿主壳内，停用 v1 会令全产品失去模型路由、用量监控与终端补全；M4 拾页笔记、M5 外部执行者、M6 写作/会议/远征/命理均无法干净接入。 |

因此，[D-50](../semantics/decisions.md) 明确四条原则：

1. **宿主级能力与扩展点协议**：每个 Longe App 均可声明自身提供的**功能（Capabilities / Services）**与对外开放的**扩展点（Extension Points）**，并与稳定的 **Longe App ID** 绑定。Agent 工作台（v1）只是其中一个 App，其他 Longe App 同样可以开放与消费扩展点；未来可以平行推出与 v1 毫无耦合的 **Agent 工作台 v2**。
2. **结合 Longe 边界吸收 Cindy 设计**：引入 Cindy 插件体系已验证的扩展与干涉能力，同时守住 Longe 的密码学身份、零隐式信任、代次撤权、凭据盲管、卸载保数据与离线可恢复红线。
3. **重设计 Longe App 架构并开放多 Agent 评审**：先经多 Agent 辩论与 Lean 形式化证明，再落地实现。
4. **规划内建能力抽离为独立 Longe App**：将当前落在宿主或工作台内的**模型配置器**、**用量与额度（Token Sage）**、**终端**等基础能力纳入独立应用抽离蓝图，并重排未启动里程碑。

---

## 2. 核心设计：Longe Host 能力与扩展点协议（v2）

详细辩论见 [#108](https://github.com/xnoetic/longe/issues/108)。

### 2.1 双轴寻址：密码学 App 身份 + 版本化契约 + Host 单写者接线表

在允许平行工作台 v1 / v2 共存的前提下，单纯按某一个写死 `packageId` 绑定扩展点会让模型配置器、Token Sage 和终端在 v2 上全部失配；而单纯靠全局字符串匹配契约又会带来「契约抢注」与「多提供方歧义」。草案采用**双轴寻址**：

1. **密码学身份永不降级（T-2 / D-15）**：每个已安装应用仍以 `owner = packageId@sha256(spki)` 为唯一归属根，裸 `packageId`、展示名或下载 URL 永不构成信任。
2. **统一版本化契约语法（`<namespace>.<name>@<major>`）**：
   - **跨生态共享契约（`longe.*`）**：例如 `longe.models.catalog@1`、`longe.models.invoke@1`、`longe.models.usageProbe@1`、`longe.usage.summary@1`、`longe.workspace.context@1`、`longe.workspace.panel@1`、`longe.ui.railBadge@1`、`longe.agent.tool@1`、`longe.agent.executor@1`、`longe.agent.skill@1`、`longe.agent.hook.*@1`。工作台 v1、平行工作台 v2 与 M6 应用均可通过同一组共享契约复用模型配置器、Token Sage、终端及第三方工具。
   - **应用专属扩展点（`<packageId>.<name>@<major>`）**：直接绑定提供方自身 `packageId` 命名空间（例如 `ai.longe.workbench.v2.canvasNode@1`、`com.acme.novel.chapterLinter@1`）。任何 Longe App 都可以自行定义并开放扩展点，无需修改宿主或等待宿主发版。
3. **契约只表达接口类型，接线权归 Host 单写者**：安装应用只声明能力上限，**绝不自动建立跨应用访问**（守住 D-8 与 [apps.md](apps.md)）。实际连接由 Longe Host 持久化的单写者**接线表（Wiring Journal）**记录：`Binding(consumerKey, consumerGen, providerKey, providerGen, contractId, scopeHash, consentRev)`。随附第一方应用可像 D-27 预装首页那样提供用户可撤销的默认接线计划，第三方应用一律经 Host 受信面显式确认。

### 2.2 Cordis 边纤维与双向代次撤权

Longe Host 内部继续复用 [Cordis](cordis-review.md) 负责运行态作用域与回收，但**绝不向 Host 进程载入第三方 DLL 或执行应用代码**：

```mermaid
flowchart LR
  subgraph Host["Longe Host（Tier H 最小受信内核）"]
    J["安装与接线单写者日志"]
    FA["代理纤维 F(App A, genA)"]
    FE["Cordis 边纤维 E(binding, genA, genB)"]
    FB["代理纤维 F(App B, genB)"]
    P["策略出站代理 / 钥匙串盲管 / 受信弹窗 / PTY 监督"]
    J --> FA
    J --> FB
    FA --- FE
    FE --- FB
  end
  FA <-->|受限通道 + 代次凭据| UA["App A（隔离 iframe / 受控工作进程）"]
  FB <-->|受限通道 + 代次凭据| UB["App B（隔离 iframe / 受控工作进程）"]
  UA -.->|盲凭证与受控原语| P
  UB -.->|盲凭证与受控原语| P
```

- **双侧代次强校验**：每次跨应用 RPC、UI 槽挂载、钩子触发或事件投递，都同时核验消费方 `(C, gC)` 与提供方 `(P, gP)` 均为当前活跃代次且非试运行实例。
- **任一侧失活即全量终结边纤维**：无论提供方还是消费方停用、卸载、升级或故障，Host 在单次无交叉锁的注册表原子更新中把关联边置为终态（消除双槽 AB-BA 死锁），Cordis 立即回收对应边纤维、取消在途请求、关闭贡献槽 iframe、停止后台轮询与事件监听。重装后产生新代次，旧接线永不复活（D-8）。
- **零跨应用 DOM 注入**：任何 UI 槽贡献均由 Host 外壳在独立不透明源 `iframe` 中挂载，登记在 `ViewRegistry` 并与双侧代次绑定；徽标类入口只传纯数据快照，由宿主原生绘制。

### 2.3 平行 Agent 工作台 v1 与 v2 共存模型

- 工作台 v1（`ai.longe.workbench`）与未来推出的 **Agent 工作台 v2**（例如 `ai.longe.workbench.v2`）拥有完全独立的 `packageId`、独立会话/草稿/附件/项目授权分区（遵守 R-4、D-17、R-25），两者代码与运行状态零共享。
- 移除 [ApplicationServices.cs](../host/Longe.Core/ApplicationServices.cs) 中 `SingleOrDefault(p => p.Home)` 的单首页假设，落地 [D-13](../semantics/decisions.md) 的「用户可选默认首页」偏好：偏好首页停用、卸载或故障时**始终回到「应用管理」**，绝不自动切换至另一款工作台。
- 面向 v1 专属扩展点的插件不会泄漏进 v2；实现 `longe.*` 共享契约的应用（模型配置器、Token Sage、终端、外部执行者、通用工具与钩子）经用户分别接线后即可同时服务 v1 与 v2。

---

## 3. 运行时分级与 Cindy 插件设计的吸收适配

详细辩论见 [#108](https://github.com/xnoetic/longe/issues/108) 与 [#109](https://github.com/xnoetic/longe/issues/109)。

### 3.1 最小受信内核（Tier H）与三级应用运行时

| 分级 | 边界与隔离方式 | 可声明能力 | 硬禁止 | 典型承载 |
| --- | --- | --- | --- | --- |
| **Tier H（Host 内核，非 App）** | `Longe.Host` 受信组合根 | 签名校验、安装与接线单写者日志、Cordis 生命周期与 `ViewRegistry`、OS 钥匙串盲保管、目的地钉死出站代理、受信审批/密钥/目录选择器、OS PTY 与进程组监督 | 不含工作台会话循环或领域业务逻辑 | `Longe.Host` |
| **Tier 0（`web-bundle`）** | 隔离不透明源 `iframe`（多文件签名归档，摆脱 M1 的 2 文件 / 512 KiB 过窄限制） | 私有结构化存储（卸载保留且离线可导出）、主区/辅助栏/独立窗、声明式徽标/预览/技能资产、已接线只读跨应用调用 | 无网、无密、无本地文件系统、无子进程、关闭后不常驻 | 拾页笔记、写作、会议、命理、语义技能包、纯视图应用 |
| **Tier 1（`web-service`）** | Tier 0 + 可选无 OS 特权逻辑工作器（WASM / 隔离 JS 沙箱，待 #108 辩论定型） | Host 策略代理 HTTPS 出站（支持本机自建回环）、盲凭证槽位（明文绝不进应用）、受控后台定时轮询、跨应用 RPC/钩子/事件、Host 签发的不透明目录句柄 | 无直连 socket、无明文密钥读取、无任意路径、无子进程、禁止读 `.env` / 环境变量 | **模型配置器**、**Token Sage（用量与额度）**、第三方商店、云端 API 工具 |
| **Tier 2（`local-worker`）** | Tier 1 + Host 监督的独立子进程（私有 IPC + 逐代次凭据，**绝不加载入 Host 进程**） | 消费 Host PTY 原语、受四档权限约束的工作区工具、拉起本机 CLI/ACP 执行引擎、本地领域计算工作进程 | 禁止宿主内 DLL / Roslyn 装载；剥离敏感环境变量；停用按进程组强杀；安装需高风险显式确认（并按 #108 辩论明确同 UID `$LONGE_HOME` 防护策略） | **终端**、工作台 v1/v2 本地项目工具、Codex / Claude Code / Pi / Kimi 适配器、本地 MCP |

### 3.2 对 Cindy 插件 v3 能力的吸收、适配与拒绝矩阵

| Cindy v3 能力 | Longe 处置 | 在 Longe 中的落地形态与护栏 |
| --- | --- | --- |
| `mainView` / `panel` / `card` / `taskView` / `badge` / `notify` / `confirm` | **吸收并契约化** | `mainView` 对应主文档与独立窗；`panel`/`card`/`taskView`/`badge` 改为工作台或宿主开放的 `longe.*` 槽位契约；`confirm` 固定在 Host 受信面渲染并签发一次性回执（R-6）。 |
| `mcpApps.host`（输入框控件、`/` `@` 补全、附件处理、结构化草稿、状态栏） | **按需分批适配** | 由工作台 App 声明版本化槽位（优先补全、面板、角标、输入框快捷动作），一律经不透明源 `iframe` 或纯数据投影承载；非受信面永不覆盖审批/密钥弹窗，也不得替用户改档或批准（D-45）。 |
| `tools` + `manual` + `skill` + `systemPrompt` | **吸收并加严** | `longe.agent.tool@1` 声明风险档位并受会话四档权限与审批回执约束；`longe.agent.skill@1` 保持 R-13/R-14 签名与版本锁定，遵循会话四档权限与宿主审批（D-49），**拒绝** Cindy 捆绑技能绕过沙箱全局无确认生效的做法。 |
| `subscribe.hooks` 控制节点（`will-user-message`、`will-assistant-message`、`will-model-request`、`will-compose-context`、`will-search-memory`、`will-tool-call`、`did-tool-result`） | **吸收机制、收紧权界** | 吸收 Cindy 的**等待预算、3 次熔断、用户主导 `onFailure`、保留「查看原文」、大载荷占位符保前缀缓存**；在 Longe 中硬加三条红线：① 钩子只能观察、收窄、补无权资料或否决，**永不可提权或替人批准**；② **禁止在 R-6/R-22 批准之后改写工具参数**（防 TOCTOU）；③ 禁止篡改六辔确定性内核输入（R-29）；带外联网与正文接触须经独立外发授权（R-5，见 #109）。 |
| `subscribe.topics`（`turn`/用量、`session`、`activity`、`task-state`、`tool-execution`） | **吸收并绑定接线** | 经 Cordis 边纤维按接线投递，沿用单调 `seq` + 有界队列 + `dropped` 重同步；区分无正文元数据主题（服务远征、Token Sage）与高敏正文主题。 |
| `network` + 托管 OAuth / 凭证盲注入 + `harnesses`（ACP 单会话环回代理） | **重点吸收** | 与 Longe R-8 高度契合：真实密钥留在 OS 钥匙串与 Host 代理进程内，单会话随机口令随任务/代次立即吊销；外部执行者以 `longe.agent.executor@1` 接入并上报逐项能力矩阵（[agent.md](agent.md)）。 |
| `agent.hostTools` 整包免批调用、`fs: true` 泛权限、静默自动更新、服务端 `defaultInstall`、卸载清空私有数据 | **明确拒绝** | 直接违反 Longe 零隐式信任、最小授权、卸载保留数据并可导出、升级须用户绑定摘要确认与试启动（R-1 至 R-5、D-8）等基础红线。 |

### 3.3 清单 v3（`longe-plugin.json`）最小结构示意

> **已裁定**　本节的兼容说法和示例字段与 [D-61](../semantics/decisions.md) 不一致，以裁定为准，见文首说明。

现行 `api: 1` 与 `api: 2` 保持向后兼容，新架构引入 `manifestVersion: 3`（具体字段待 #108 定稿）：

```json
{
  "manifestVersion": 3,
  "packageId": "ai.longe.usage",
  "name": "用量与额度",
  "version": "1.0.0",
  "minHostVersion": "0.5.0",
  "dataSchemaVersion": 1,
  "runtime": {
    "tier": 1,
    "ui": { "entry": "ui/index.html", "surfaces": ["mainView", "popover"] },
    "worker": { "entry": "worker/usage", "background": "opt-in-interval" }
  },
  "storage": { "private": { "kind": "json", "maxMiB": 16 }, "exportFormat": "json@1" },
  "network": { "allowDomains": ["api.deepseek.com", "api.openai.com"], "loopbackHttp": true, "redirects": "deny" },
  "secrets": { "slots": [{ "id": "accountToken", "multi": true, "inject": "proxy-only" }] },
  "provides": [
    { "contract": "longe.usage.summary@1", "ops": ["snapshot", "providerHealth"] }
  ],
  "consumes": [
    { "contract": "longe.models.catalog@1", "required": false, "cardinality": "one" },
    { "contract": "longe.models.usageProbe@1", "required": false, "cardinality": "one" }
  ],
  "contributes": [
    { "contract": "longe.ui.railBadge@1", "id": "quota-badge" },
    { "contract": "longe.workspace.panel@1", "id": "quota-panel", "title": "用量与额度" }
  ]
}
```

---

## 4. 首批独立应用抽离蓝图与后续队列

详细辩论见 [#110](https://github.com/xnoetic/longe/issues/110)。抽离遵循严格依赖序：**模型配置器 → Token Sage（用量与额度）→ 终端 → 最小平行工作台 v2 Canary**，用真实高频能力验证 App 架构 v2 足以支撑后续生态。

| 抽离目标 | 建议 App ID 与分级 | 留在 Host（Tier H）的最小原语 | 抽入独立 App 的主体 | 对外提供 / 消费的关键契约 | 抽离收益 |
| --- | --- | --- | --- | --- | --- |
| **1. 模型配置器** | `ai.longe.models`（Tier 1） | 钥匙串盲保管、受信密钥录入页、目的地钉死出站代理、外发确认原语（R-8 / R-10） | 43 家模板、自定义服务、智能路由与时段例外（D-35）、线协议与有界重试（R-9）、独立配置主视图 | 提供 `longe.models.catalog@1`、`invoke@1`、`picker@1`、`usageProbe@1`；发布 `routeInvalidated` 事件 | 消除 D-41 对 `ai.longe.workbench` 的特判；工作台 v1、工作台 v2、终端、Token Sage 与 M6 应用共享同一模型配置与路由 |
| **2. 用量与额度（Token Sage）** | `ai.longe.usage`（Tier 1） | 盲凭证出站代理（含 `sub2api` 回环）、冷启零触碰巡检定时器、原生角标槽 | 13 家只读用量适配器、多账号并发存储、15s 冷却与 429 退避、耗尽倒计时看板与提醒（D-43） | 消费 `models.catalog@1` 与 `models.usageProbe@1`（**零跨应用密钥传递**）；反向提供 `longe.usage.summary@1` 并贡献角标/面板槽 | 独立于工作台运行；`usage.summary@1` 解锁 `ai.longe.models` 内「按余量感知的智能路由」（补齐 D-35 曾缺少的数据面） |
| **3. 终端** | `ai.longe.terminal`（Tier 2） | OS PTY 与进程组监督 `longe.pty@1`（剥离敏感 env、退出清 `nohup`/`&`、多窗单写者、焦点仲裁） | `xterm.js`、Otty 命令块追踪（OSC 7/133 + 随机防伪标记）、吸顶命令头、行内搜索、本地补全、纯内存 1 MiB 缓冲（D-42） | 可选消费只读 `workspace.context@1` 与独立同意的 `models.invoke@1`；贡献 `workspace.panel@1`；**零暴露 `agent.tool@1`**（严守 R-23） | 既可独立多窗/并排运行，又可嵌入工作台 v1/v2 右侧栏，绝不向模型或签名页敞开终端入口 |
| **4. 平行工作台 v2 Canary** | `ai.longe.workbench.v2`（Tier 2） | D-13 可选首页偏好、Host 审批与文件预览受信面 | 全新独立的会话/交互/编排前端与本地工作区工具，与 v1 零代码/零状态耦合 | 开放 `longe.workspace.panel@1`、`agent.executor@1`、`agent.tool@1`、`agent.hook.*@1` 及自身专属扩展点；消费上述三款抽离应用 | 端到端证明「工作台 v1 只是普通 App」：卸载 v1 后 v2 与三款抽离应用照常工作 |

**第二批抽离与独立应用队列**：外部执行者（Codex / Claude Code / Pi / Kimi Code ACP）、语义设计 Skills 与离线 XP 教程包、六辔（`LiuPei`）规则内核、M6 领域应用（写作、会议、远征、命理、成圣、第三方商店）。

**明确保留在 Host 受信面的能力（不抽离为非受信应用）**：包验签与安装/接线单写者、OS 钥匙串底层托管与密钥录入、审批决定弹窗（`authority`）、敏感路径选择与系统文件选择器、最小只读故障恢复与离线数据导出。

---

## 5. 必须先于实现证完的 6 类安全反例与 Lean 门槛

按 [AGENTS.md](../AGENTS.md) 第 5 节「先模型、后实现」，以下在评审中定位到的 6 类反例必须在动代码前纳入语义规则并完成 Lean 形式化证明（细节见 [#108](https://github.com/xnoetic/longe/issues/108)、[#109](https://github.com/xnoetic/longe/issues/109)）：

1. **盲凭证目的地重定向（混淆代理人）**：被攻破的模型配置器或 `sub2api` 用量适配器若能在无 Host 受信确认的前提下改写 `secretRef` 对应的 `baseUrl` 或允许 HTTP 重定向，就会借 Host 代理把真实密钥发往攻击者服务器。→ 必须将 `secretRef` 与用户批准的 `origin` 强绑定且禁止重定向（R-8 / R-33）。
2. **终端与 UI 槽位越权（破坏 R-22 / R-23）**：若终端 App 暴露任意给 Agent/扩展调用的输入接口，计划模式或恶意扩展就能绕过四档权限直接执行系统命令；若 UI 槽位可覆盖宿主弹窗或抢焦点，就能诱导点击「完全访问并批准」（D-45）。→ 终端零暴露 Agent 工具；所有 UI 槽严格隔离在非受信不透明源 `iframe`，宿主受信弹窗独占顶层。
3. **单侧撤权遗漏与双槽 AB-BA 死锁**：提供方或消费方任一侧升级/停用/卸载时，若只撤一侧或持槽锁互相通知，会产生僵尸轮询器（持续消耗额度/写文件）、旧数据回灌新代次或锁死 Host 管理页。→ 必须在无交叉锁的注册表单次原子更新中完成双侧边终结。
4. **批准后钩子篡改（TOCTOU）与静默外泄**：`beforeToolCall` 在用户批准后改写参数会击穿 R-6/R-22 摘要绑定；接触会话/代码/附件的钩子若同时持有独立联网权会击穿 R-5/R-25。→ 禁止 `postApproval` 参数改写；明确划分钩子的联网与权限天花板。
5. **包名抢注、v1/v2 状态串写与多首页崩溃**：裸 `packageId` 匹配会被本机开发包抢注 `ai.longe.models`；v1/v2 共用会话写入破坏 R-4 单写者；`SingleOrDefault(p => p.Home)` 在双首页下直接抛异常。→ 全链路按密码学 `Principal` 判定，落地 D-13 多首页回退模型。
6. **无容器红线下的 Tier 2 同 UID 边界**：同 UID 子进程理论上可读 `$LONGE_HOME/owner.key` 与其他应用目录。→ 须在 #108 明确 Tier 2 准入门槛（首期信任边界、OS 原生沙箱可行性及凭据隔离）。

**对应新增/扩展的 4 组 Lean 模块**（全部接入 `formal/AxiomAudit.lean` 与真实实现向量回放）：
- 扩展 `Formal/Host.lean`：密码学 `Principal`、D-15 密钥轮换不继承授权、D-13 多首页回退管理页。
- 新增 `Formal/CapabilityBinding.lean`：双侧代次校验、任一侧撤权终结全量关联边、非传递委托、试运行零跨应用副作用、盲凭证代理源锁定与无重定向、撤权顺序可交换性。
- 扩展 `Formal/Views.lean`：贡献槽双侧撤权、非受信面永不可签发审批/改档/密钥/终端决定。
- 新增 `Formal/ExtensionHooks.lean`：权限单调不放大、批准后不可变、终态与六辔确定性内核不可被钩子篡改。

---

## 6. 未启动里程碑重排候选与在途资产衔接

完整对比与投票见 [#112](https://github.com/xnoetic/longe/issues/112)，在途 PR 与 M7 衔接见 [#111](https://github.com/xnoetic/longe/issues/111)。

### 6.1 为什么不建议按原 M4–M6 顺序直接开工

目前 M1–M3 进行中，**M4、M5、M6 尚无任何语义场景落地（0 条场景）**，现在是调整未启动里程碑成本最低的窗口。若按原顺序硬做：
- 原 M4（拾页笔记）缺跨应用能力协议，会造出一次性过渡合同；
- 原 M5（本机外部 Agent）会写死在工作台 v1 单体里，工作台 v2 与 M6 无法复用；
- 原 M6（写作、会议、远征、命理）需要结构化存储、独立模型调用和跨应用扩展点，在模型配置器抽离与 App 架构 v2 就位前无法干净收口。

### 6.2 推荐候选与对照方案（待 #112 多 Agent 讨论后由所有者裁定）

| 方案 | 结构摘要 | 主要优势 | 代价与反例 |
| --- | --- | --- | --- |
| **方案 2（推荐主推）** | 拓扑重排未启动里程碑为 **M4（App 架构 v2 协议与分级）→ M5（模型/Token Sage/终端抽离 + 平行工作台 v2）∥ M6（原 M4：开放分发 + 密钥轮换 + 拾页笔记）→ M7（原 M5 + Cindy 钩子与工作台扩展）∥ M8（原 M6：写作/会议/远征/命理）→ M9（原 M7 提案 #66–#72：协作与狗粮闭环）** | 依赖严格单调；把本地协议与远程 URL/密钥轮换解耦；最大并行度（M5∥M6、M7∥M8）；先抽 `ai.longe.models` 一次解除后续全部阻塞。 | 需一次性记录旧编号 M4–M7 到 M6–M9 的映射并同步更新 `semantics/milestones.md` 与 GitHub Milestone #4。 |
| **方案 2b（零改号变体）** | 沿用方案 2 的完全相同 DAG，把两项前置里程碑命名为 **`M4a`（App 架构 v2）** 与 **`M4b`（抽离 + 工作台 v2）**，保留原 `M4`/`M5`/`M6`/`M7` 编号（`board/board.py` 原生支持）。 | 兼具清晰 DAG 与历史编号零漂移。 | `M4a → M4b → M4` 的字面顺序较易误读。 |
| **方案 1（末尾追加）** | 保留 M4–M7 原位，把 App 架构 v2 塞进 M4，末尾追加 M8（抽离+v2）与 M9（Cindy 钩子）。 | 历史文档零改号。 | **M4 严重超载**；远程信任/密钥轮换一旦卡住，会阻断根本不需要远程分发的模型/终端抽离与工作台 v2；执行顺序非单调。 |
| **方案 3（渐进绞杀）** | 先按旧 M4/M5 做最小局部协议，待 M8 再统一重构并抽离。 | 最早交出拾页笔记与 Codex 演示。 | **必然两轮返工**（清单、Lean 授权模型、执行者桥都要推倒重写），且平行工作台 v2 被推迟到 M4+M5+M8 之后。 |

### 6.3 在途复用 PR（`#98–#104`）、M3 余项与 M7（`#66–#72`）的处置原则

- **复用栈 `#98–#104`**：`reuse-foundation`、`reuse-agents`、`reuse-metaphysics`、`#98`（会议）、`#99`/`#102`（写作）、`#104`（远征）均位于未接入宿主的 `runtime/reuse/`，纯领域逻辑在新架构下可复用；**`#100`（`reuse-packages`）含旧仓 `kind: assembly` DLL 载入、profile 补丁及硬编码远征/主题目录，严禁直接接入 `Longe.Host`**（仅摘取其 SemVer/ABI 与 `http:<origin>` 规范规则进 v2，整栈处理策略在 [#111](https://github.com/xnoetic/longe/issues/111) 讨论）。
- **M3 余项（`#51` 布局恢复）**：要求 S-11 布局持久化键值保持通用 `(appIdentity, viewId, slotId)`，避免写死工作台 v1 面板名。
- **M7 提案（`#66–#72`）**：将其可执行宪章（`#67`）与看门狗接管（`#72`）统一落到 [#109](https://github.com/xnoetic/longe/issues/109) 的 `longe.agent.hook.*@1` 管线，不另造第二套拦截器。

---

## 7. 多 Agent 公开讨论议题索引

所有未定架构细节与里程碑重排均在以下 5 个 GitHub Issues 公开讨论，欢迎多个 Agent 分别从安全与形式化、协议与生态、工程实现与迁移、产品反例角度提交评审意见，收敛后由所有者裁定并更新 `semantics/milestones.md` 与各模块语义包：

- [#108 · RFC：重新设计 Longe App 架构（v2）——绑定 App ID 的能力协议、扩展点机制与运行时分级](https://github.com/xnoetic/longe/issues/108)
- [#109 · RFC：吸收 Cindy 插件设计——钩子（Hooks）、控制节点、UI 贡献位与 Longe 信任边界适配](https://github.com/xnoetic/longe/issues/109)
- [#110 · RFC：内建能力独立应用化（模型配置器、Token Sage / 用量与额度、终端）与平行工作台 v2 规划](https://github.com/xnoetic/longe/issues/110)
- [#111 · 规划：在途复用 PR（#98–#104）、M3 余项与 M7 提案（#66–#72）在新 App 架构下的衔接与处置](https://github.com/xnoetic/longe/issues/111)
- [#112 · 规划总帖：重新规划未启动里程碑（M4 及后续）与新增里程碑方案](https://github.com/xnoetic/longe/issues/112)
