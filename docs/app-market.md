# M20 · 应用商店、GitHub 一键安装与独立应用生态

[里程碑 M20](https://github.com/xnoetic/longe/milestone/19) · [任务索引 #471](https://github.com/xnoetic/longe/issues/471) · [全局规划](global-plan.md) · [应用从哪里来](apps.md) · [应用架构 v2](app-architecture.md) · [本机应用包](local-package.md) · [白瓷 GitHub 应用方案](github-app.md) · [宿主规则](../semantics/host/03-rules.md) · [宿主界面](../semantics/host/05-ui.md) · [裁定记录](../semantics/decisions.md)

**点击左上角 `Longe` 直接打开柔雕白瓷应用商店（可同屏切回宿主受信「已装与接线」，停用或故障时无感回退）；任何开源开发者可在独立 GitHub 仓库构建并签名发布 Longe App，用户贴入一个 GitHub Repo URL 即可走「秒级直装 + AI 辅助隔离构建」一键装上案头。** 安装渠道不能代替信任判断，一切来源最终汇聚到同一个宿主受信预检确认框。

> **文档性质**　本文基于主干 `6679f0b2` 编写，承接并扩展 [M6](https://github.com/xnoetic/longe/milestone/6) 尚未拆票的开放分发后半段（外部作者签名、D-15 换钥轮换证明、链接安装与应用商店）。涉及外部作者签名与拆开修改归属、应用商店接替左上角 `Longe` 入口与离线恢复兜底、契约 `1.1.0` 纯页面受配额多条目存储（`storage.kv`）以及拆仓与静态签名目录的四项核心取舍列于第 7 节，负责人已于 2027-01-02 全部拍板，由实施首票 [#472](https://github.com/xnoetic/longe/issues/472) 写入 [`semantics/decisions.md`](../semantics/decisions.md)（`D-xx`）并结案 [`semantics/host/open-questions.md`](../semantics/host/open-questions.md) 第 4–6 项后，再按 `AGENTS.md` 第 5 节先证 Lean 4 模型（[#473](https://github.com/xnoetic/longe/issues/473)）再写实现代码。公开上线 `market.longe.io` 与 R2 制品同步仍按 [D-21](../semantics/decisions.md) 另行授权。

---

## 1. 为什么要做与左上角统一入口设计

### 1.1 对照主干源码的四处生态断点

1. **跨机器信任断层**：[`Admission.cs`](../host/Longe.Core/Admission.cs) 与 [`ApplicationServices.cs`](../host/Longe.Core/ApplicationServices.cs) 目前仅接受 `Signer.Bundled`（主仓编译内嵌公钥）和 `Signer.Local`（当前电脑当前档案的私有打包密钥）。所有第三方与外围应用若不塞进 `xnoetic/longe` 主仓，A 电脑打出的 `.longe` 包发给 B 电脑即报 `BAD_SIGNATURE`；别人克隆源码在本机打包则会换成接收者的 `LocalKey`，丢失原作者身份、无法连续升级，也无法满足指向作者指纹的 `dependencies`。
2. **GitHub 链接不能直装，AI 构建差最后一步递交**：案头「添加应用」（[`deskband.js`](../web/deskband.js)）和应用管理（[`shell.js`](../web/shell.js)）仅支持选本地 `.longe` 文件或本地双文件目录；即便让 Agent 在工作台克隆并编好应用，受宿主 R-24 约束也缺少「只递交预检提议卡、由人点一次确认即装」的闭环通道。
3. **纯页面本地存储仅 24,000 字**：按 [D-99](../semantics/decisions.md) 与宿主 R-37，无沙箱本机进程 `worker` 仅限主仓随附信任根携带（仓外包报 `WORKER_NOT_ALLOWED`），而纯页面单段草稿上限仅 24,000 UTF-16 代码单元，拆出主仓的独立应用稍存几百条记录即撞限。
4. **入口分散与重复**：主界面左上角 `Longe` 打开工程化的「应用管理」（D-124），全屏设置里又嵌了一份完整「应用管理」（D-67，见[待裁定](../semantics/host/open-questions.md)第 6 项），案头末尾还有「添加应用」。若再往案头放一张「应用商店」磁贴，找应用与管应用将散在四处。

### 1.2 应用商店接替左上角 `Longe` 入口（双态中枢与零退化兜底）

参照 M5「自带兜底 + 单提供方接口接替 + 停用/故障自动回退」（[D-71](../semantics/decisions.md)）的成熟架构，将顶栏左上角 `Longe` 升级为统一的**应用商店与已装管理中枢**：

```mermaid
flowchart TD
  CLICK["用户点击顶栏左上角 Longe<br/>（或案头 + 添加应用 / 菜单入口）"] --> CHECK{"是否处于恢复/诊断态？<br/>（--apps / Option 冷启 / diagnostics / 未建档）"}
  CHECK -- "是（守 A-34 / R-9 零应用执行）" --> MGMT["直落宿主内置受信视图：已装与接线<br/>（停用、恢复、卸载、导出、本机打包）"]
  CHECK -- "否" --> HAS_STORE{"longe.host.market@1 当前提供方<br/>（默认 ai.longe.market 或第三方替换店）是否已启用且就绪？"}
  HAS_STORE -- "否（已停用 / 已卸载 / repair）" --> MGMT
  HAS_STORE -- "是" --> HUB["渲染宿主极简受信顶栏：<br/>【应用商店（当前激活）】 | 【已装与接线】 + 贴 GitHub/链接安装"]
  HUB -- "默认展示沙箱页" --> STORE["活跃商店页面（ai.longe.market）<br/>浏览分类 · 能力透视徽章 · 源码直看 · 检查更新 · 多源订阅"]
  HUB -- "同屏一键切换" --> MGMT
  STORE -- "window.Longe.proposeInstall<br/>（仅交 URL + 期望摘要/公钥指纹）" --> PREVIEW["宿主受信安装预检弹窗<br/>PackageFetcher 拉取验签 → 展示权限与源码 → 真人确认 → 试运行落盘"]
```

- **默认逛店、同屏管应用**：随附纯页面应用 `Longe 应用商店`（`ai.longe.market`）声明提供并接替 `longe.host.market@1`。日常点击左上角 `Longe` 默认展示「应用商店」；中枢顶部由宿主固定绘制极简受信切换条 **`应用商店 | 已装与接线`** 与右侧常驻快捷入口（「贴 GitHub / 链接安装」「让 Agent 做一款」「本机打包」）。
- **权限硬隔离**：商店页面始终运行在标准隔离 `srcdoc` 沙箱内，**不持有宿主管理会话**，读不到用户已装应用私有内容、不能代点安装/停用/卸载/接线确认。切到「已装与接线」页签时由宿主受信层（`X-Longe-Client: ui`）直接绘制，零信息越界。
- **商店可替换、案头不占卡位（守 D-3）**：当前承担 `longe.host.market@1` 的商店应用不在案头重复占一张磁贴；案头末尾的 `+ 添加应用` 直接打开同一中枢。用户安装声明 `supersedes: ["longe.host.market@1"]` 的第三方商店并在预检确认「它将接替左上角的应用商店入口」后，左上角即切换为该第三方商店。
- **无损恢复兜底（守 F-1、F-4、R-9、A-34）**：当负责商店被停用、卸载或进入 `repair`，或档案处于未建档（S-59）、只读诊断（`diagnostics`），或通过 `longe --apps`、`./lg login --apps`、macOS 外壳 `--apps` / 按住 `Option` 键冷启动时，**100% 确定性直落宿主内置受信「已装与接线」视图，不预装、不执行任何商店或工作台代码**。
- **收敛设置页重复列表**：全屏 `设置 → 应用管理` 移除第三份重复的完整应用列表，仅保留底层系统级配置（个人远端接入、逐个允许的本机回环调试地址、随附应用恢复及「前往已装与接线」跳转按钮），结案[宿主待裁定](../semantics/host/open-questions.md)第 6 项。

---

## 2. 应用拆仓边界与独立作者打包签名工具链

### 2.1 主仓与独立仓分层

| 分层 | 放哪些应用 | 签名与运行形态 |
| --- | --- | --- |
| **主仓核心底座**（留在 `xnoetic/longe`） | `Agent 工作台`、`技能库`、`Longe 应用商店`（纯页面），以及现有已接入 `.NET worker` 的第一方随附应用（拾页笔记、日历、思维白板、账本、白瓷 GitHub） | `Signer.Bundled`；其中 `Longe 应用商店` 自身采用零 `worker` 纯页面 + 契约 `1.1.0` `storage.kv` 狗粮实现 |
| **独立仓应用**（拆出主仓，各自独立 GitHub 仓库或业务仓 `apps/longe/`） | 灯下阅读（`xnoetic/dengxia`）、成圣、Xenda 企业端、后续写作/会议/远征/命理独立版，以及所有社区第三方应用 | `Signer.External`（作者自有 ECDSA P-256 发布者密钥签名，走 GitHub Release 与应用商店分发；开发联调期仍可用本机文件夹打包 `Signer.Local`） |

### 2.2 独立打包签名 CLI 与 GitHub Release 规范

在 [`tools/longe/`](../tools/longe/README.md) 扩展脱离本机宿主档案的作者工具子命令（并提供可复用的 GitHub Action 工作流模板）：

1. **`longe app keygen`**：生成 ECDSA P-256 发布者密钥对，输出 64 位小写 SHA-256 公钥指纹与 SPKI 公钥，私钥写入系统安全存储或导出供 CI Secret（`LONGE_PUBLISHER_KEY`）保管。
2. **`longe app pack <dir> [--sign] [--out <dir>]`**：
   - 支持将工程化多文件源码（`src/*.js`、`src/*.css`）确定性内联编译为合规双文件归档（仅含 `longe-plugin.json` 与 `<entry>.html`，归档 `≤ 512 KiB`、展开 `≤ 1 MiB`）；
   - 离线执行与宿主 [`Admission.cs`](../host/Longe.Core/Admission.cs) 完全同源的清单校验、外部 `http(s)://` 资源零引用扫描，以及 **D-101 开源可读性自检**（必填封闭白名单内的 OSI 开源 `license` 字段，拒绝 `eval` / `Function` 动态代码注入或单行超长混淆黑盒载荷）；
   - 使用作者私钥签出标准 `<packageId>-<version>.longe` 与伴随元数据 `longe-release.json`（含版本、包 SHA-256 `digest`、`publisherFingerprint`、`contract` 与权限摘要）。
3. **`longe app rotate-key`**：当作者按 [D-15](../semantics/decisions.md) 主动轮换未泄露密钥时，用旧私钥与新私钥共同生成单调递增序号 `rotationSerial` 的双签轮换证明 `rotationProof` 嵌入新版 `.longe` 包。

---

## 3. 外部发布者信任模型、换钥轮换与拆开另存分支版

### 3.1 `Signer.External` 准入与防冒名顶替（TOFU + 指纹锁死）

安装包外层 `SignedBundle` 新增可选字段 `PublicKey`（作者 SPKI Base64，仅对 `Signer.External` 生效）与 `RotationProof`：

- **首次安装（TOFU 明示）**：宿主先用外层 `PublicKey` 校验归档 ECDSA P-256 签名，再核对清单 `license` 属于 OSI 认可开源许可证枚举（如 `MIT`、`Apache-2.0`、`BSD-3-Clause`、`GPL-3.0-only`、`MPL-2.0` 等，缺失或未知返 `UNSUPPORTED_LICENSE`），且未声明 `worker`、未引用内置独占账户提供方、未包含回环来源。应用槽位身份严格定为 `<packageId>@<sha256(PublicKey)>`（T-2 不变）。若本机此前未装过该 `publisherFingerprint` 的任何应用，预检显著标出 **「首次安装该发布者的应用，请核对来源仓库与公钥指纹」**。
- **同 `packageId` 异钥防抢注硬隔离**：若本机已存在相同 `packageId` 但不同 `publisherFingerprint` 的记录（含 `active`、`disabled`、`repair`，以及**留有未删数据的 `removed`**）且无有效 `RotationProof`：
  - **绝不覆盖原槽位、绝不接管原数据、绝不继承原接线**；
  - 若由同一更新源触发升级检查而发现公钥突变，直接硬拒 `PUBLISHER_MISMATCH`；若用户主动从新链接添加另一作者碰巧同 `packageId` 的包，预检红字警示「本机已有同名包 ID 由另一位发布者签发，继续安装将作为完全独立的新应用隔离运行」。
- **D-15 双签换钥轮换**：当新版携带 `RotationProof`（旧公钥签署 `(packageId, oldFp, newFp, rotationSerial)` + 新私钥对同一载荷签名，`rotationSerial` 严格大于该槽位历史轮换号）且验签通过时，宿主原子迁移槽位公钥指纹绑定、保留全部用户数据，满足按旧指纹声明的 `dependencies`（D-63 第六点），并将涉及该应用的接线置为「等重新确认」（支持在受信管理页一键全部确认，闭合宿主 S-34 / A-70）。旧私钥已丢失或泄露时不走轮换，用户在旧槽位导出数据后另装新应用。

### 3.2 「拆开看看 → 自己改」安全另存分支版（零凭据继承）

落实 [D-101](../semantics/decisions.md)「装上的应用都能拆开看、自己改」且不破坏 `T-2` 身份规则：

- 对 `Signer.External`（及只含单页面的非本机签名应用）点「拆开看看」，均可浏览完整清单与可读 HTML/JS 源码；编辑后点 **「另存为本机修改版」**，宿主用当前档案 `LocalKey` 打包生成独立候选（`<packageId>@<localFingerprint>`，默认展示名预填 `<原名>（本机修改）` 并记录基线来源信息），弹出标准安装预检框。
- 提交前提供两个独立勾选项：
  1. **「同时停用原版」**（默认勾选，避免案头与同一接口出现两份同名应用，原版随时可重新启用并继续收原作者更新）；
  2. **「复制当前已保存的数据副本到修改版」**（只读快照原子拷贝 `draft.json` 与 `kv/` 分区）。
- **零凭据继承红线**：新生成的本机修改版在初始态**严禁继承**原应用的远端账户 `accounts` 授权同意、Agent 单本读写授权与跨应用接线同意。即便攻击者用恶意教程诱导用户把一段窃密代码粘进「自己改」，修改版也拿不到原应用已授权的 OAuth 访问令牌注入权。

---

## 4. 契约 `1.1.0`：纯页面受配额多条目本地存储（`window.Longe.kv`）

在不放宽第三方无沙箱本机进程 `worker`（宿主 R-37）的前提下，为所有纯页面应用解开 24,000 字单段草稿限制：

| 项目 | 规格与约束 | 理由与边界 |
| --- | --- | --- |
| **契约与能力声明** | `"contract": ">=1.1.0 <2.0.0"`（或从 `>=1.0.0 <2.0.0` 升级），`"capabilities"` 增加 `"storage.kv"` | `Admission.Registry` 中 `1.1.0` 仍映射数据版本 **`Data = 1`**，使现有 `1.0.0` 应用升级启用 `storage.kv` 时平滑通过 R-15，原 `window.Longe.read/save` 草稿原样保留兼容 |
| **页面接口** | `window.Longe.kv.get(key)`、`list({ prefix?, cursor?, limit? })`、`put(key, value, { expectedRevision? })`、`delete(key, { expectedRevision? })` | 每次调用按 R-7 校验当前进程签发租约、应用身份、活动代次与 `"storage.kv"` 能力，停用/卸载/换代即刻失效 |
| **确定性配额** | `key`：`1..128` 字符 `[A-Za-z0-9._:/-]`；单条 `value`：UTF-8 字符串 `≤ 256 KiB`；单应用总键数 **`≤ 4,096`**、总 UTF-8 正文配额 **`≤ 16 MiB`**（`16,777,216` B） | 超出任一上限确定性返回 `STORAGE_QUOTA_EXCEEDED`，已有键值逐字节不变；处于 `STORAGE_PAUSED`（R-27）时拒绝写删 |
| **并发与原子性** | 每键维护单调递增 `revision`；传入 `expectedRevision`（`0` 表示仅新建）不符时拒绝写入并返回 `STALE` | 多窗口或并排同时编辑不同条目互不阻塞，编辑同一条目不会静默互盖；底层单键写临时文件后原子替换 |
| **试运行隔离** | `/api/trial` 期间挂载纯内存 **Copy-on-Write 遮罩**（读穿透底层只读快照，写删仅落在上限 `512 KiB` 的试运行内存层） | 候选版本在试运行期间无论写满还是崩溃，对磁盘真实 `kv/` 分区的改动字节数恒为 `0` |
| **保留、导出与清理** | 卸载保留 `kv/`；「导出数据」统一打包为 `<packageId>.zip`（含 `kv/` 与已保存的 `content.txt`）；计入 `StorageCleaner`（D-86）占用总览 | 对齐 R-43 用户资产可带走承诺，彻底删除数据仍是独立显式确认动作 |

---

## 5. GitHub Repo URL「秒级直装 + AI 辅助构建」双轨合一

在左上角应用商店顶栏与案头 `+` 提供统一的 **「贴 GitHub / 链接安装」** 输入框（并支持 `longe://install?url=...` 系统深链唤醒预检），用户输入 `owner/repo`、`https://github.com/owner/repo`（可选 `@tag`、`#path=apps/longe`）或 `.longe` HTTPS 直链后自动走双轨探测：

### 5.1 轨道 A：宿主受控 `PackageFetcher` 与标准仓零 AI 秒级直装

现有应用联网层 [`AppNetworkEgress.cs`](../host/Longe.Core/AppNetworkEgress.cs)（宿主 R-80）为防止沙箱页面跳板探测而**禁止一切 HTTP 重定向**；但真实 GitHub Release 资产下载（`github.com/.../releases/download/...`）必然返回 `302` 跳转至 `objects.githubusercontent.com`（或 `release-assets.githubusercontent.com`）。因此宿主在受信侧单设 **`PackageFetcher`**：

1. **网络与重定向防线**：仅允许 `https://`（调试版加已逐个允许的回环假服务），直连校验公网解析 IP（兼容 R-80 活跃虚拟网卡 TUN Fake-IP），无 Cookie，单次超时 `30s`，最大响应体硬锁 **`720 KiB`**。**仅当重定向目标命中 GitHub 官方资产 CDN 封闭白名单（`objects.githubusercontent.com`、`release-assets.githubusercontent.com`、`codeload.github.com`）时允许最多 2 跳 HTTPS 重定向，且跨源跳转时强制剥离一切 `Authorization` 头**；其余跨域或降级重定向一律硬拒 `PACKAGE_REDIRECT_FORBIDDEN`。
2. **两级自动探测**：
   - **一级（GitHub Release 签名包，首选）**：查询 `repos/<owner>/<repo>/releases/latest`（或指定 `@tag`；若本机已在 M19 登录官方 GitHub 设备流账户且用户允许用于公开包拉取，可借只读配额避免匿名 `60 次/小时` 限流，否则走无凭据公开请求），拉取 `.longe` 资产并按 `Signer.External` 验签，1 秒直弹宿主安装预检框。
   - **二级（仓库预构建双文件目录）**：若无 Release `.longe` 资产，探测目标路径（或 `dist/longe/`、`apps/longe/dist/`）是否直接存在静态 `longe-plugin.json` + `<entry>.html` 双文件；存在则内存组装准入并以本机密钥进入预检（明示「仓库未发布作者签名包，将以本机打包密钥签名」）。
   - **摘要与发布者双锚定**：当从商店目录或带校验参数进入时，`PackageFetcher` 在弹预检前强制核对下载字节的摘要 `== expectedDigest` 且公钥指纹 `== expectedPublisher`，失配直接拒绝（`PACKAGE_DIGEST_MISMATCH` / `PUBLISHER_MISMATCH`），零弹窗防诱导。

### 5.2 轨道 B：未打包源码仓 AI 辅助隔离构建与 `propose_app_install` 送审闭环

当轨道 A 发现目标 GitHub 仓库存在源码（如 `src/`、`build.mjs`、`package.json`）但没有现成 `.longe` 包或单文件产物时，弹窗不报死胡同错误，而是给出清晰引导：**「该仓库包含源码但未附带现成安装包，是否交给 Agent 在隔离目录构建并递交安装预检？」**

1. **构建期防投毒会话隔离**：点击确认转交后，宿主在独立暂存区（`~/.local/share/longe-host/staging/<taskId>/`）新建工作台构建会话，**强制将初始权限锁定为「默认权限」（`default`：查读放行，任何 `run_command` 与写范围外文件必须逐条经用户审批，绝不继承上次会话的「完全访问」）**，从根源阻断陌生仓库 `package.json` `postinstall` 脚本静默执行。
2. **内置 `longe-app-builder` 技能（静态零执行优先）**：指导 Agent 优先直接读取仓库内 HTML/JS/CSS 源码、在沙箱工作区内自行内联拼装出合规双文件目录，**全程零外部脚本执行**；确需运行仓库构建命令时，先静态审计 `package.json` scripts 无读密/外联行为，再带 `--ignore-scripts` 发起命令审批。
3. **只提议不安装的工具 `propose_app_install(folder)`（严守 R-24）**：
   - Agent 产出双文件目录后调用 `propose_app_install`；宿主在内存跑同源 `Admission` 准入，不过则把精确错误码与字段明细回传给 Agent 在回合内自修，通过则冻结该目录快照字节与 `digest`，在对话流渲染**宿主受信「查看预检并安装」卡片**（不写应用注册表、不调 `ApplyAsync`）。
   - 本机真人在受信界面点击卡片（远程守护 `RemoteDaemon` 点击硬拒 `REMOTE_INSTALL_FORBIDDEN`）→ 宿主核对冻结 `digest` 一致后弹出标准安装预检框 → 点一次「确认安装」即试运行上案头。这同时将「让 Agent 从零做一款新应用 → 点卡即装」的体验彻底闭环。

---

## 6. Longe App Market：中立商店桥、静态签名目录与白瓷客户端

### 6.1 宿主中立商店桥 `window.Longe.proposeInstall`

宿主不给官方商店开任何私有管理后门，而是向所有商店应用对等提供最小受控桥：

```js
await window.Longe.proposeInstall({
  url: 'https://market.longe.io/packages/9f86d081...longe',
  expectedDigest: '9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08',
  expectedPublisher: '3c4e5f6a...',
  repo: 'https://github.com/xnoetic/dengxia'
})
```

- **门禁**：必须在真实用户点击手势（transient activation）下触发，每分钟限流（防恶意弹窗轰炸），且严禁在远程连接会话生效；商店仅递交线索与校验锚点，下载、验签、预检与确认 100% 回到宿主受信界面完成。

### 6.2 `xnoetic/longe-market` Git PR 静态签名索引与 CI 机械审核

不建动态中心化数据库，采用公开 Git 仓库 `xnoetic/longe-market` + Cloudflare Pages/R2 静态站点（`https://market.longe.io`）：

- **开发者 PR 自助上架**：作者在自己仓库发好签名 `.longe` Release 后，向 `xnoetic/longe-market` 提 PR 新增或更新 `registry/<packageId>.json`（含名称、简介、开源仓库地址与 tag、`license`、`publisherFingerprint`、分类标签、Release `.longe` URL 与 `digest`）。
- **四道 CI 机械门禁**：
  1. **同源准入**：调用 `longe app verify`（复用 `Longe.Core` `Admission` 规则）校验包格式、签名有效性与体积上限；
  2. **公钥指纹连续性锁死**：首次收录后将 `publisherFingerprint` 锁定在该 `packageId` 名下；后续版本更新 PR 必须使用同一公钥签名（若换钥必须携带可通过旧公钥校验的 D-15 `rotationProof`），彻底封死供应链抢注顶替；
  3. **D-101 开源与反混淆门禁**：核验 OSI 开源许可证，扫描内联 HTML/JS 无恶意混淆与外部隐藏脚本加载；
  4. **静态索引编译与不可变制品镜像**：合并后自动编译生成 `v1/index.json`（由 CI 从真实包清单机械提取联网域名、账户槽位与开放/消费接口，**作者无法在商店简介里谎报「纯本地零联网」**），同时按内容寻址 `packages/<digest>.longe` 镜像缓存一份签名包（国内网络无需直连 GitHub Release 也能秒下，且因宿主强验 `expectedDigest` 与作者签名，镜像节点本身零篡改能力）。

### 6.3 随附白瓷应用商店（`ai.longe.market`）界面与多源订阅

沿用 [`DESIGN.md`](../DESIGN.md) 柔雕白瓷语言（宣纸清琉 / 月夜青墨双主题）：

- **四枚机械能力透视徽章**：每张应用卡醒目标示由清单机械推出的真实边界——`纯本机`（零 `network`）或 `连 <域名>`、`工作台联动`（实现 `longe.resource.*` / `ask@1` / `note.capture@1`）、`接替模块`（含 `supersedes`）、`开源可改`（点击详情页可在**安装前**直接展开查阅 `longe-plugin.json` 与页面源码）。
- **离线缓存与内置货架融合**：利用契约 `1.1.0` `window.Longe.kv` 缓存最近同步的目录索引，断网冷启秒开上次目录并融合随附货架（随记、待办、本机 Agent 外壳），顶部诚实标注同步时刻。
- **手动检查更新与多源开放**：不设后台静默自动升级（守应用架构 v2 第 4.4 节红线）；点击「检查更新」集中列出新版并标明「平滑更新」或「权限/联网范围变宽 · 需重审」；支持在商店源设置中添加任意遵循同一 `index.json` 结构的第三方社区源或企业内部私有源（如 Xenda 团队应用目录）。

---

## 7. 四项核心取舍（2027-01-02 已全部裁定）

**负责人 2027-01-02 拍板**：Q1 至 Q3 全部选推荐项 A，并明确 Q2 应用商店接替点击左上角 `Longe` 出现的入口（合并收敛应用管理）。[#472](https://github.com/xnoetic/longe/issues/472) 将其记入 [`semantics/decisions.md`](../semantics/decisions.md) 并结案 [`semantics/host/open-questions.md`](../semantics/host/open-questions.md) 第 4–6 项。

| 编号 | 问题 | 裁定与代价 | 备选方案与反例 |
| --- | --- | --- | --- |
| **Q1** | **外部作者签名应用的信任模型，以及用户点「拆开自己改」后算谁的**（宿主待裁定第 4、5 项） | **A（已裁定）**：开放 `Signer.External`（包带作者公钥 + 封闭 OSI 开源 `license` + 可选 D-15 换钥证明），首次安装 TOFU 展示指纹并锁定 `packageId@publisherFingerprint`；用户点「拆开自己改」时**另存为本机密钥签名的独立分支版**（可选停用原版并复制草稿/`kv/` 快照，**零凭据与零接线继承**）。<br/>*代价*：本机修改分支版不再自动接收原作者后续更新；首次从陌生直链（非索引锚定）安装依赖用户核对预检信息。 | **B**：原地换成本机密钥签名并直接接管原数据、账户同意与接线。<br/>*反例*：改过一字后身份突变，永远收不到原作者升级，给 `T-2` 身份规则开后门，且恶意「贴代码魔改」教程可直接窃取原应用已获批的 OAuth 账户令牌注入权。<br/>**C**：不做外部作者公钥，一切外部包下载后均由接收者 `LocalKey` 重签。<br/>*反例*：丧失发布者身份隔离，任何同名 `packageId` 仓库均可覆盖升级已有应用并读走用户数据。 |
| **Q2** | **官方应用商店形态，以及与左上角 `Longe`「应用管理」入口的关系**（修订 `global-plan.md`「首发不设官方目录」及 D-124 左上角默认页，结案宿主待裁定第 6 项） | **A（已裁定，接替左上角入口）**：随附纯页面白瓷应用 `ai.longe.market` 经标准接口 `longe.host.market@1` 默认接替顶栏左上角 `Longe` 入口（案头不单摆商店卡）；中枢顶栏由宿主固定绘制受信 **`应用商店 | 已装与接线`** 切换条；第三方商店可经确认接替该接口；商店停用/卸载/故障、`diagnostics` 或 `--apps` / `Option` 冷启时 100% 自动回退至宿主内置受信「已装与接线」；收敛 `设置 → 应用管理` 冗余列表。<br/>*代价*：需维护宿主双态中枢顶栏、`longe.host.market@1` 回退状态机以及 `xnoetic/longe-market` 静态索引仓。 | **B**：左上角维持原工程化应用管理，另在案头摆一张「应用商店」卡片，设置里继续留第三份应用管理。<br/>*反例*：找应用、加应用、管应用分散在四个入口，日常点击左上角 `Longe` 缺乏发现生态能力，且占用案头工作卡位。<br/>**C**：把官方商店硬编码进宿主受信管理页，不做成独立可替换应用。<br/>*反例*：违背 D-3「商店本身也是普通应用、可被第三方商店替换、可独立停用卸载」的开放承诺，且目录渲染代码跑在宿主高特权上下文中扩大攻击面。 |
| **Q3** | **拆仓后第三方纯页面应用的本地存储上限** | **A（已裁定）**：维持第三方禁带无沙箱 `.NET worker`（守 D-99），新增契约 **`1.1.0`**（保持 `Data = 1` 无损升级）与 `window.Longe.kv` 受配额键值存储（单应用 `16 MiB` / `4,096` 键 / 单值 `256 KiB` + CAS `revision` + 试运行写时复制 + `.zip` 导出）。<br/>*代价*：增加契约 `1.1.0` 键值存储的 Lean 4 建模、试运行遮罩与导出实现。 | **B**：维持 24,000 字单段草稿不扩，等第三方 `worker` 沙箱成熟后再解决。<br/>*反例*：连应用商店自己的离线目录缓存或几百条业务记录都存不下，迫使应用要么塞回主仓借特权 `worker`，要么强依赖自建云端数据库。<br/>**C**：直接向外部签名应用放开 `.NET worker`。<br/>*反例*：当前无跨平台操作系统级进程沙箱验证，外部子进程可以用户身份直接读取钥匙串与 `~/.local/share/longe-host` 主凭据。 |
| **Q4** | **GitHub Repo URL 安装路径与源码未打包仓的处置** | **A（已裁定，双轨合一）**：标准仓走轨道 A（宿主 `PackageFetcher` 优先拉 Release `.longe` 签名包、次选预构建双文件，1 秒直出预检）；未打包源码仓一键转轨道 B（隔离暂存区新建初始锁定 `default` 默认权限的工作台会话，由 `longe-app-builder` 静态优先构建并调只提议不安装的 `propose_app_install` 递出受信安装卡）。<br/>*代价*：需同时实现宿主 `PackageFetcher` 受控 CDN 重定向与工作台安装提议卡片流。 | **B**：只支持贴 `.longe` 二进制包直链，不支持贴 GitHub 仓库主页或未打包源码仓。<br/>*反例*：用户看到 GitHub 开源项目仍需手动进 Releases 翻找资产链接，遇到未发 Release 的仓库直接卡死。<br/>**C**：贴源码仓后由宿主后台自动 `git clone && npm install && npm run build` 静默打包。<br/>*反例*：陌生仓库 `postinstall` 脚本在宿主后台无审批直接执行任意本机命令，构成高危远程代码执行（RCE）。 |

---

## 8. 现有模块复用、代码落点与八步实施拆票

| 模块 / 文件路径 | 现状（`6679f0b2`） | M20 复用与扩展方式 |
| --- | --- | --- |
| [`host/Longe.Core/Admission.cs`](../host/Longe.Core/Admission.cs) & [`ArchivePackage.cs`](../host/Longe.Core/ArchivePackage.cs) | 已有 `Signer.Bundled` / `Local`、封闭清单字段校验与 `1.0.0` / `2.0.0` 契约表 | 扩展 `Signer.External`、OSI 开源 `license` 校验、契约 `1.1.0`（`Data = 1`，含 `"storage.kv"`）、`longe.host.market@1` 接口登记与 D-15 `RotationProof` 核验 |
| [`host/Longe.Core/AppSource.cs`](../host/Longe.Core/AppSource.cs) & [`DeskRoutes.cs`](../host/Longe.Host/DeskRoutes.cs) | 已有「拆开看看」与 `Signer.Local` 原地升版 `RewriteAsync` | 新增外部签名包「另存为本机修改版」`ForkAsLocalAsync`（可选停用原版 + 复制草稿与 `kv/` 快照，硬剥离 `accounts`/Agent 授权/接线） |
| [`host/Longe.Core/ApplicationCenter.cs`](../host/Longe.Core/ApplicationCenter.cs) & [`HostRoutes.cs`](../host/Longe.Host/HostRoutes.cs) | 已有单写者槽位、预检封签 `/api/preview`、副本试运行 `/api/trial` 与 `/api/actions` | 新增 `KvStore` 配额分区与试运行写时复制遮罩、`PackageFetcher`（GitHub Release CDN 白名单 ≤2 跳无凭据重定向）、`proposeInstall` 路由与 `longe.host.market@1` 状态投影 |
| `runtime/workbench/Longe.Agent/` | 已有项目工具、四档权限门禁与受信卡片回执架构 | 新增只提议不安装的 `propose_app_install` 工具、轨道 B 隔离暂存会话 `default` 权限锁死及随附 `longe-app-builder` 技能 |
| [`web/shell.js`](../web/shell.js) & [`web/deskband.js`](../web/deskband.js) | 左上角 `Longe` 打开单一应用管理页，设置页重复渲染完整应用列表 | 升级左上角为 `应用商店 | 已装与接线` 双态中枢（接入 `longe.host.market@1` 与确定性离线/故障回退），收敛 `设置 → 应用管理` |
| [`tools/longe/`](../tools/longe/README.md) & `tools/market/` & `apps/market/` | 已有 `longe` 常驻服务 CLI 与随附白瓷应用打包机制 | 新增 `longe app keygen/pack/rotate-key` 独立打包签名 CLI、`xnoetic/longe-market` CI 门禁脚本，以及随附白瓷应用商店 `ai.longe.market` |

### 八步实施任务表（挂于 [里程碑 M20 `/milestone/19`](https://github.com/xnoetic/longe/milestone/19)，[任务索引 #471](https://github.com/xnoetic/longe/issues/471)）

| 顺序 | 实施任务 | 前置 | 过关证据与硬指标 |
| --- | --- | --- | --- |
| **01** | [记入四项开放生态裁定，补齐外部签名、商店接替左上角入口与配额键值存储语义包 #472](https://github.com/xnoetic/longe/issues/472) | 可立即开始 | 四项裁定记入 `decisions.md`（`D-xx`），结案 `host/open-questions.md` 第 4–6 项；更新 `milestones.md`、`semantics/host/`、`semantics/workbench/`、`semantics/market/` 与 `contracts/errors.json`；`board.py check` 与 `check-docs.py` 通过 |
| **02** | [Lean 4 证明外部发布者身份锁定、D-15 换钥连续性、商店入口回退、配额键值存储与安装提议门禁 #473](https://github.com/xnoetic/longe/issues/473) | [#472](https://github.com/xnoetic/longe/issues/472) | `formal/Formal/` 新增/扩展模型零 `sorry`、过公理审计；导出覆盖防冒名覆盖、换钥单调、分支零凭据继承、左上角确定性回退、`16 MiB` KV 配额与 CoW 试运行、双路安装提议门禁的回放向量 |
| **03** | [宿主外部发布者验签、D-15 换钥轮换、拆开另存分支版与独立打包签名 CLI #474](https://github.com/xnoetic/longe/issues/474) | [#472](https://github.com/xnoetic/longe/issues/472)、[#473](https://github.com/xnoetic/longe/issues/473) | 跨档案 `Signer.External` 验签、D-15 真实换钥与接线重确认（闭合 S-34 / A-70）、另存本机修改版零 `accounts` 继承、`longe app keygen/pack/rotate-key` CLI 与向量对拍全通 |
| **04** | [契约 1.1.0 受配额多条目本地存储（`window.Longe.kv`）、试运行写时复制与 ZIP 导出 #475](https://github.com/xnoetic/longe/issues/475) | [#472](https://github.com/xnoetic/longe/issues/472)、[#473](https://github.com/xnoetic/longe/issues/473)（可与 [#474](https://github.com/xnoetic/longe/issues/474) 并行） | `1.0.0` → `1.1.0` 无损升级；`4,096` 键 / `256 KiB` / `16 MiB` 配额与 CAS `STALE` 精确拦截；试运行失败底层磁盘 `kv/` 零字节变更；卸载 `.zip` 导出与 `StorageCleaner` 统计通过 |
| **05** | [宿主受控包获取器、GitHub Repo URL / 直链 / 深链解析与轨道 A 秒级一键预检安装 #476](https://github.com/xnoetic/longe/issues/476) | [#474](https://github.com/xnoetic/longe/issues/474) | `PackageFetcher` 支持 GitHub Release CDN 白名单 ≤2 跳无凭据重定向、拒非白名单重定向与超 `720 KiB` 载荷；`expectedDigest` / `expectedPublisher` 预检前强拦；`owner/repo` 与 `longe://install` 秒弹预检并支持手动检查更新 |
| **06** | [轨道 B 非标源码仓 AI 辅助构建：`propose_app_install` 送审工具、受信安装卡与内置构建技能 #477](https://github.com/xnoetic/longe/issues/477) | [#474](https://github.com/xnoetic/longe/issues/474)、[#476](https://github.com/xnoetic/longe/issues/476) | 源码仓转交会话强制锁定初始 `default` 权限；`longe-app-builder` 静态零执行组装优先；`propose_app_install` 错误回传自修与对话内受信安装卡点卡即装跑通 |
| **07** | [商店接替左上角入口（`longe.host.market@1`）、中立商店桥与随附白瓷应用商店（`ai.longe.market`） #478](https://github.com/xnoetic/longe/issues/478) | [#474](https://github.com/xnoetic/longe/issues/474)、[#475](https://github.com/xnoetic/longe/issues/475)、[#476](https://github.com/xnoetic/longe/issues/476)（可与 [#477](https://github.com/xnoetic/longe/issues/477) 并行） | 左上角默认展示柔雕白瓷 `ai.longe.market`（双主题三视口零溢出、离线缓存目录、四枚机械能力徽章、装前看源码、自定义源），同屏切「已装与接线」；第三方店可替换；停用/故障/`--apps` 100% 回退内置受信页；`tools/market` CI 校验器就绪 |
| **08** | [本机假市场与假 GitHub Release 全链路验收、供应链攻击注入、流转页与门禁收口 #479](https://github.com/xnoetic/longe/issues/479) | [#474](https://github.com/xnoetic/longe/issues/474)–[#478](https://github.com/xnoetic/longe/issues/478) | `./lg data seed market`、`./lg why market`、仓外真实样板应用独立签名上架与升级演练、7 项零容忍安全计数清零、`docs-site/` 流转页与本机 `bash build/verify.sh` 全部通过 |

### 里程碑总体验收红线（零容忍计数）

终验报告中除正向场景跑通外，以下七项反例实测计数**必须全部等于 `0`**：

1. 同名 `packageId` 但不同公钥且无有效 D-15 双签换钥证明的包，成功覆盖已有槽位、读取已有数据或继承已有接线的次数 `= 0`；
2. 外部签名应用执行「拆开另存为本机修改版」后，新分支槽位自动继承原应用 `accounts` 令牌授权、Agent 单本授权或跨应用接线的条数 `= 0`；
3. 契约 `1.1.0` 候选包在 `/api/trial` 试运行期间（含试运行失败、超时或取消）对磁盘真实 `kv/` 分区造成的字节修改数 `= 0`；
4. 商店桥 `proposeInstall` 或更新检查传入的 `expectedDigest` / `expectedPublisher` 与实际下载包不符时，仍弹出安装确认框的次数 `= 0`；
5. `PackageFetcher` 跟随非白名单跨域重定向、向重定向后的 CDN 域名带去 `Authorization` 头，或放行非公网（未显式允许回环除外）及超 `720 KiB` 响应的次数 `= 0`；
6. 轨道 B 构建会话在未获用户逐条审批下静默执行陌生仓库脚本，或经 `propose_app_install`、`window.Longe.proposeInstall`、`RemoteDaemon` 绕过本机 `X-Longe-Client: ui` 真人确认直接修改安装注册表的次数 `= 0`；
7. 当 `longe.host.market@1` 提供方停用、卸载、损坏，或处于 `diagnostics` / `--apps` / `Option` 冷启动时，点击左上角 `Longe`（或启动进入恢复页）出现白屏、死锁或触发静默预装的次数 `= 0`。
