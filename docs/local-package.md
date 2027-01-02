# 为 Longe Host 制作一个本机应用

[运行开发版](m1-start.md) · [应用与宿主](host.md) · [复用评审](cordis-review.md) · [接入验收](../semantics/host/06-acceptance.md)

本页介绍怎样在自己的电脑上打包和试装应用。正式版和调试版都可以在「应用管理」里打包。两边的档案和签名密钥各自独立，不能把一边打出的包直接拿到另一边安装。

> **M4 至 M15 的写法**　按 [D-51 至 D-53、D-61 至 D-64、D-68、D-92、D-93 与 D-131](../semantics/decisions.md)，清单改用一个契约版本范围 `contract`，不再接受 `api`、`data`，可以声明依赖 `dependencies`、试验接口 `experimental` 及接口与接线字段 `provides`、`consumes`、`supersedes`。本机打包密钥签的包在当前档案下受信（[宿主规则](../semantics/host/03-rules.md) R-11 至 R-36）。M8 另加了 `worker`，只供 Longe 自己出的应用用（D-99，R-37）。M15（[D-116、D-118、D-119](../semantics/decisions.md)）又纳入了联网目的地 `network`（含「要确认」路径 `requiresConfirmation` 与发布须知 `confirmNotice`，R-77 至 R-81、R-95 至 R-97）及远端账户槽位 `accounts`（R-82 至 R-86），并落地了应用交材料、收进笔记、差异确认写入与通用对外发布四条链路。调试版已按这套写法实现，以前的调试档案怎样升级见[运行开发版](m1-start.md#从-m4-之前的调试档案升级)。

## 从两个文件开始

在仓库外创建独立目录。放入 UTF-8 编码的 `longe-plugin.json` 和一个 HTML 文件，目录内没有其他文件。示例清单如下。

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

`journal.html` 可从[随记的页面](../tests/applications/notebook/note.html)改起。另一种数据结构和操作方式见[待办](../tests/applications/tasks/tasks.html)。文档从 `<!doctype html>` 开始，样式和脚本写在文件内。不要引用外部资源。表单直接提交会被拦截，按钮和键盘操作都应调用应用 API。使用普通 HTML 文本输出，避免把用户正文作为 HTML 解释。

| 字段 | 当前约束 | 改动的影响 |
| --- | --- | --- |
| `packageId` | 稳定、反向域名形式，小写，最多 128 字符。 | 和发布者公钥指纹共同决定数据归属。换 ID 会成为另一个应用。 |
| `name` 与 `version` | 名称 1 至 48 字符。版本使用三个不带前导零的非负十进制数。 | 名称可以修改。升级要求同身份且版本更高。 |
| `kind` 与 `entry` | `bundle` 和一个归档内的 HTML 相对路径。代码和清单解压后合计最多 1 MiB，压缩归档最多 512 KiB。 | 不装载 DLL，不引入宿主脚本。声明配置补丁、替换内置组件、DLL 插件、传感器配方、蓝图模板或主题的包，在确认前拒绝并说出是哪一项（D-51）。 |
| `contract` | 一个 Longe 契约版本范围，写成 `>=下界 <上界`。两端都是三段数字，不带预发布，范围不跨主版本（宿主 R-14）。只读写本应用草稿的应用写 `>=1.0.0 <2.0.0`。 | 本机 Longe 支持的契约版本不在范围内时，拒绝接入。接口和数据版本由契约版本推出。不再接受 `api`、`data`：带它们的包按清单写法过时拒绝，已装的在更新 Longe 后进入修复，换成新写法的新版本后恢复（D-53）。 |
| `capabilities` | 需要哪种能力就列出哪种。契约 1.x 只支持本应用的 `data.read` 和 `data.write`。 | 未声明、未知、重复或越界的调用不应生效。能力须属于所落的契约版本。此处未引入 Agent 授权。 |
| `dependencies` | 可省略。每项写 `publisher`（发布者公钥的 SHA-256 指纹，即预检显示的指纹）、`packageId` 和 `versions`（写法同 `contract`，可以跨主版本），同一应用只写一次，不能依赖自己（宿主 R-16）。可以指向另一位发布者的应用，预检单独标出。 | 被依赖的应用未启用、需修复或版本不在范围内时，不安装、不升级、不启用、不恢复。它还被依赖时，不能停用、卸载或升级、恢复到范围外。会让应用之间依赖成环的包被拒。本机打包的应用也可以被其他发布者的应用依赖。依赖只管在场，不能读写、调用或看见对方（D-52、D-63）。被依赖的是随附工作台时也一样：依赖它的应用还在启用、又不接受工作台的新版本时，工作台的升级和恢复在确认前被拒，管理页列出拦住它的应用和各自的发布者，包括另一位发布者的应用。先停用这些应用，再更新工作台（宿主 S-25）。 |
| `experimental` | 可省略。列出要试用的试验接口，只能写 Longe 登记过的名字（宿主 R-22）。 | 未登记的名字一律拒绝。接口正式发布或取消后，已装的应用在启动复核时进入修复，改用正式写法重新打包后恢复（D-64）。Longe 现在还没有登记试验接口。 |
| `provides` | 可省略。开放给其他应用的接口，每项写 `interface` 和 `operations`。接口名是 `<命名者的包 ID>.<名字>@<主版本>`，可以是别人起的名字，`longe.` 开头的留给 Longe。每个操作写 `name`、`effect`（`read` 或 `write`）和 `input`、`output` 两组字段名（宿主 R-29）。 | 全部操作合起来是接口的结构，由 Longe 算出摘要。改了结构或撤掉接口，用着它的接线作废，要用户重新接。不改结构的升级自动沿用。 |
| `consumes` | 可省略。要用的接口，每项写 `interface`、`scope`（用到的操作名）和 `providers`（只接一个写 `one`，可以接多个写 `many`）。不能点名是谁，要点名写 `dependencies`。 | 装上不等于能用，每条接线都要用户在应用管理里确认。升级后多用了操作或多要了能力，接线停下来等用户重新确认。 |
| `supersedes` | 可省略。写在 `provides` 里的接口名，表示安装时接替现在的提供方。 | 只有安装时生效，预检逐款列出会被改接的应用。升级、启用和恢复都不接替（D-92）。第一次没装成、再装一次的仍算安装（D-93）。使用方自己也开放这个接口时，接替它的应用停用、需修复或卸载后，使用方用回自己的（D-71）。 |
| `worker` | 可省略。带一个后台程序，写三项：入口程序集 `entry`、程序归档的 SHA-256 `digest`、自己的页面能向它要什么 `operations`（写法同 `provides` 的操作，宿主 R-37）。只有随 Longe 附带、由 Longe 签名的应用能带。 | 本机打包时声明 `worker` 会在签名前被拒绝，代码 `WORKER_NOT_ALLOWED`。后台程序以用户的身份运行，Longe 拦不住它读写别的文件。 |
| `network` | 可省略。声明应用可请 Longe 代发的远端目的地，每项写 `id`、`origin`（HTTPS 域名，仅本机打包的应用可使用已逐个允许的本机地址）、`paths`（前缀列表）、`methods`（方法白名单），以及可选的 `requiresConfirmation`（最多 16 条「要确认」路径规则）与 `confirmNotice`（1 至 8 条发布须知，每条 ≤ 200 字符）（宿主 R-77、R-95）。 | 应用页永远不能直接外联，也不能传入目标地址。安装预检逐项列出目的地与「要确认」路径；升级新增目的地、路径或方法，或削弱/移除「要确认」标记，都会触发重新确认（R-78、R-95）。 |
| `accounts` | 可省略。声明要使用的远端账户槽位，每项写 `id`、`clientId`、`destination`（须引用 `network` 中声明的目的地）、`scopes`、`paths`、`methods`，以及可选的 `issuer`（缺省等于 `destination` 的来源）与 `audience`（缺省等于 `destination` 的来源）（宿主 R-82）。 | 令牌由 Longe 受信管理并盲注入，应用页、工作进程、Agent 与日志永不接触令牌原文。升级变宽范围、变更 `issuer` / `clientId` / `audience` 须重新确认（R-82 至 R-86）。 |

## 打包与确认

1. 打开「应用管理」，点「打包」，选择上面准备的应用文件夹。首次使用正式版时，请先从「Longe」启动一次。如果档案还不存在，单独的「应用管理」窗口只读。已有档案读不出来时，先检查诊断，Longe 不会新建档案覆盖它（宿主 R-61）。
2. Longe 检查清单，通过后用当前档案的本机打包密钥签名并进入安装预检。第一次打包时才生成密钥，私钥留在这个档案里，不能导出。应用、Agent、执行者和远端会话都不能代你打包或安装。
3. 核对来源、版本、权限和依赖。发布者显示「本机打包」，提示「这份是在这台电脑上打包的，没有别人核过里面的内容。」别人发来的文件夹也能在这里打包，先核对文件再决定是否安装。
4. 确认后，Longe 复核依赖并试运行，就绪后才安装。取消时不安装。升级和重装同一版本也要预检、确认和试运行。替换生效时，原来的内容保留，旧页面失去权限。

调试版还可以在仓库根目录使用 `lg pack`。指定源码目录和一个尚不存在的输出文件，输出文件放在源码目录之外。它与同一调试档案的「打包」共用密钥和准入检查，只生成安装包。要试装，在应用管理中选择生成的文件。

```sh
./lg up --write
./lg login --open --write
./lg pack ../journal ../journal-1.0.0.longe
./lg pack ../journal ../journal-1.0.0.longe --write
```

打包和安装预检用同一套清单准入。判定不过时不签名、不写文件，`code` 与预检相同，`result.detail` 逐项给出原因，例如不支持的声明列出 `themes`、契约版本不符时并列 `required` 和 `supported`。

需要升级时，把版本改为 `1.1.0` 再打包。内容有变化而版本仍是 `1.0.0` 时，预检会标明「重装同一版本」。同一版本、相同内容的包不能重复替换，低版本也不能覆盖高版本（宿主 R-22）。

打包使用旧仓的目录快照与 ZIP 归档规则。外层 JSON 携带清单、归档与 ECDSA P-256 签名。Host 使用当前档案信任的公钥和 SHA-256 校验归档，逐字节比对内外清单。文件名、显示名和来源路径不能决定信任。

## 应用能调用什么

Host 通过独立页面通道暴露 `window.Longe`。当前每个应用的私有内容是一段最长 24,000 个 UTF-16 代码单元的文本和一个修订号。保存时提交上次读到的修订，处理拒绝后再决定是否重读。

加载完页面和必要数据后，调用 `window.Longe.ready()`。只含静态内容的页面可不调用。下例放在应用页面的内联模块脚本中。

```js
const editor = document.querySelector('textarea')
const saved = await window.Longe.read()
editor.value = saved.text
let revision = saved.revision
document.querySelector('button').onclick = async () => {
  try {
    const result = await window.Longe.save(editor.value, revision)
    revision = result.revision
  } catch (error) {
    // 保留尚未保存的文字，让用户核对，不能静默覆盖。
    document.querySelector('[role=status]').textContent = error.message === 'DENIED' ?
      '保存失败，请保留原文并重新打开。' : '请先保留原文，再核对保存结果。'
  }
}
window.Longe.ready()
```

Host 持有管理会话与应用调用凭据。应用页无权指定另一个应用、修改代次或执行管理命令。管理用户能单独导出自己的数据。停用、卸载、版本替换、进程重新启动后，旧调用一律重新校验。

### 跟着 Longe 的深浅色换

`window.Longe.theme` 是页面打开那一刻的 `light` 或 `dark`。用户后来换了，页面会收到 `longe:workspace` 事件，新的值在 `event.detail.preferences.theme`。`prefers-color-scheme` 跟的是系统，和用户在 Longe 里选的可能不一样。

```js
const paint = theme => { document.documentElement.dataset.theme = theme }
paint(window.Longe.theme)
window.addEventListener('longe:workspace', ({ detail }) => {
  if (detail.preferences?.theme) paint(detail.preferences.theme)
})
```

### 声明联网目的地并请 Longe 代发

隔离页面处于 `default-src 'none'` 沙箱中，不能直接发起 `fetch`。需要访问远端服务的应用，须在清单的 `network` 字段预先声明目的地编号、固定来源、允许的路径前缀与 HTTP 方法（[宿主规则](../semantics/host/03-rules.md) R-77 至 R-81）：

```json
{
  "network": [
    {
      "id": "dengxia",
      "origin": "https://dengxia.ai",
      "paths": ["/open/v1/"],
      "methods": ["GET"]
    }
  ]
}
```

页面通过 `window.Longe.request(destinationId, { path, method, body, headers, account })` 请 Host 代发。应用**只传目的地编号与相对路径**，不能传完整 URL：

```js
const resp = await window.Longe.request('dengxia', {
  path: '/open/v1/books',
  method: 'GET'
})
if (resp.status === 200) {
  const data = JSON.parse(resp.body)
}
```

代发链路的硬边界：

- 请求与响应正文各上限 **1 MiB**（1,048,576 字节），单次超时 **30 秒**，单应用每分钟上限 **60 次**，仅接受 JSON 与文本响应，**不跟随重定向**、**不携带或保存 Cookie**、只返回封闭响应头表。
- 远端服务只允许 `https://` 域名。直连时固定解析地址，拒绝回环、内网与链路本地地址。经系统代理时建加密隧道并核对声明域名与证书，不降级直连。
- 联调回环测试服务时，先在应用管理的「本机地址」里逐个允许。只有本机打包的应用可用，收回允许时取消在途请求。仅调试版可用 `LONGE_DEV_ORIGIN_MAP` 将清单里的域名改道至已允许的本机假服务。
- 应用停用、卸载、换代次或回环地址被移出允许列表时，在途请求立即取消。排查拒收原因用 `./lg why request`。
- 若业务接口返回单卷排版片段或长书稿，协议层应按块分页（如单页 HTML ≤ 256 KiB）或按卷提交，不要把整部大文本塞进单次 1 MiB 请求内（见[灯下联动规划](dengxia-linkage.md#102-项-2片段与-300000-字书稿体积实测1-mib-上限裁决)）。

### 使用远端账户槽位

需要代表已登录远端账户访问业务接口的应用，在清单中同时声明 `network` 与 `accounts`（[宿主规则](../semantics/host/03-rules.md) R-82 至 R-86）：

```json
{
  "accounts": [
    {
      "id": "xnoetic",
      "issuer": "https://id.xnoetic.com",
      "clientId": "longe",
      "destination": "dengxia",
      "audience": "https://dengxia.ai",
      "scopes": ["dengxia:read"],
      "paths": ["/open/v1/"],
      "methods": ["GET"]
    }
  ]
}
```

- **单站简写与统一身份**：`issuer` 与 `audience` 均可省略，省略时均默认等于 `destination` 的来源；使用统一身份提供方（如 `https://id.xnoetic.com`）时显式写出 `issuer` 与 `clientId`，同一 `(本机档案, issuer, clientId)` 在一份本机档案中只需登录一次，其余应用首次使用时仍在 Longe 受信界面逐款确认，并在需要新受众或更宽范围时拉起系统浏览器免密补确认。
- **两级凭据隔离与防回显**：主刷新令牌按 `(本机档案, issuer, clientId)` 保存在系统安全存储（超 4,096 字节自动分块），仅由 Host 发往 `issuer` 的换票与吊销端点；发往业务目的地时，Host 串行换取绑定 `(应用身份, 槽位, audience, scopes)` 的短效访问令牌并盲注入 `Authorization: Bearer` 头。响应正文或响应头中若回显任何主凭据或访问令牌（含 URL / Base64 编码变体），整条响应立即丢弃并返回 `ACCOUNT_TOKEN_ECHO_REFUSED`。
- **应用页能调的接口**：页面可通过 `window.Longe.account(slotId)` 查询自身槽位状态（仅返回是否可用、显示名与已批准范围；未获同意时不可区分「未登录」与「未同意」），在 `window.Longe.request(destId, { path, method, body, account: slotId })` 中指定槽位编号，或引导用户打开受信界面登录。排查账户拒收用 `./lg why account`。

### 渲染远端排版片段：白名单清洗

应用隔离页面运行在 `sandbox="allow-scripts"` 与内容安全策略 `default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; form-action 'none'; base-uri 'none'` 下。策略可以拦住直接外联和表单提交，但**拦不住**内联事件属性（如 `onerror`、`onclick`、`ontoggle`、`onbegin`）、`Range.createContextualFragment(<script>)` 执行、`<style>` 篡改界面以及恶意脚本借机调用 `window.Longe` 页面桥（实测见[灯下联动规划](dengxia-linkage.md#101-项-1片段显示最小样式512-kib-余量与恶意片段实测)）。

因此，应用向远端服务请求排好的 HTML 片段时，**严禁**直接赋值给 `innerHTML` 或 `createContextualFragment`，必须先用 `DOMParser('text/html')` 解析，并按白名单从零重建 DOM 节点后再插入页面。仓库提供零依赖、可随单文件 HTML 应用包携带的纯 JS 清洗实现 [fragment-sanitizer.js](../web/fragment-sanitizer.js)（最小阅读应用与后续 #339 书稿预览共用）：

- **允许保留的元素**：`h2`、`h3`、`p`、`span`、`b`、`i`、`small`、`mark`、`br`、`table`、`thead`、`tbody`、`tr`、`th`、`td`、`figure`、`figcaption`、`div`、`button`。
- **整棵移除的子树**：`script`、`style`、`iframe`、`object`、`embed`、`svg`、`math`、`template`、`noscript`、`form`、`input`、`textarea`、`select`、`link`、`meta`、`base`、`audio`、`video`、`source`、`img`（以及 `frame`、`frameset`、`applet`、`canvas`、`portal`、`dialog`）。
- **其他未列元素**（如 `a`、`details`）：丢弃元素标签及其全部属性（包括 `href="javascript:..."`、`href="data:..."` 与 `ontoggle`），只解包保留内部安全文本与允许子元素。
- **允许的属性**：仅保留受控类名白名单（`class` 按固定排版类名表过滤）、安全标识（`id`）、整数坐标（`data-at`、`data-case-at`、`data-nlen`）、受控枚举（`data-author`、`data-tone`、`data-nid`、`data-kind`、`data-ui="1"`）及无害语义属性（`lang`、`dir`、`title`、`colspan`、`rowspan`、`aria-label`、`aria-expanded`、`aria-pressed`、`aria-live`）。**一律剥离**所有 `on*` 事件属性、`style`（彻底排除 `url(` 等样式注入）、`srcdoc`、`href`、`src`、`action`、`formaction`；所有 `button` 强制置为 `type="button"` 与 `disabled`。

```js
// 单文件应用内联或引用 web/fragment-sanitizer.js 的 sanitizeFragment(rawHtml)
const fragment = sanitizeFragment(remoteResponse.html)
articleElement.replaceChildren(fragment)
```

应用随包携带最小阅读样式（不含外部 `url(...)`、`@font-face` 或 `@import`），并通过 `window.Longe.theme` / `longe:workspace` 跟随 Longe 浅色与深色主题。

### 接收指针点击定位

当用户在工作台或其他应用点击已登记种类的指针（例如 `longe://dengxia/<书>/<卷>` 或 `longe://dengxia/<书>/<卷>:<起>-<止>`）时，宿主校验目标应用的包 ID 与发布者公钥指纹与登记表一致后（[宿主规则](../semantics/host/03-rules.md) R-56、R-87），会打开（或切到）该应用，并通过 `longe:workspace` 事件把 `event.detail.reference`（`{ raw, kind, id, itemId, span }`，`raw` 是指针原文）投递给页面，由页面按坐标定位展示。

### 把材料交给 Agent

阅读或资料类应用可以把用户显式选中的一段原文连同出处交给 Agent 工作台，完整流程见[交材料流转页](../docs-site/content/flows/offer-material.md)与[工作台规则](../semantics/workbench/03-rules.md) R-5（S-97 补充）：

1. 在清单 `consumes` 中声明使用 `ai.longe.workbench.ask@1`（操作 `offer`，`providers: "one"`），同时在 `provides` 中提供 `longe.resource.read@1`（含 `readItem` 分段读取与可选 `search`），供工作台在用户点击发送时按指针重新核对原文。
2. 用户点击「问 Agent」后，页面经 `window.Longe.call('ai.longe.workbench.ask@1', 'offer', payload)` 递交材料，字段包含：出处指针 `pointer`、给人看的出处标签 `label`、选中摘录 `excerpt`（≤ 1,500 字符）、可选读书指引 `guide`（≤ 500 字符）、可选提问 `question` 与密级 `classification`（`public` 映射 `Public`，`confidential` 映射 `Confidential`，缺省或未知按 `Secret` 处理）。
3. **不自动开轮**：工作台收到 `offer` 后只在输入区放入一张待发材料卡（每会话最多 5 张），绝不立刻请求模型；用户在受信界面点击发送才算对这一段、这一次的授权，Host 随即按指针向提供方重新读取该段并与卡片摘录逐字核对（不符时停发并展示双份对照），会话日志只存指针与摘要。

如果应用还想把用户问答或阅读划线沉淀进笔记应用，可在 `consumes` 中声明 `longe.note.capture@1`（操作 `capture`，`providers: "one"`），详见[收进笔记流转页](../docs-site/content/flows/note-capture.md)与[拾页规则](../semantics/shiye/03-rules.md) R-11 至 R-13、R-19 至 R-20。宿主会自动向提供方注入不可伪造的调用方身份，笔记应用按 `<提供方应用身份>/<容器编号>` 归类并去重。

### 提供可写资源（差异确认）

希望允许 Agent 协助修改或新增条目的资料/写作类应用，不能复用只读接口，须在清单 `provides` 中**分开**声明只读接口 `longe.resource.read@1` 与写入接口 `longe.resource.write@1`（操作 `propose` 与 `apply`，仅支持修改已有条目与新增条目，禁止删除），详见[差异写入流转页](../docs-site/content/flows/diff-write.md)、[拾页规则](../semantics/shiye/03-rules.md) R-14 至 R-15 与[工作台规则](../semantics/workbench/03-rules.md) R-60：

- **独立授权**：写入授权与只读授权分开申请，按容器单本授权，绑定会话、应用代次、容器与执行者，停用/卸载/换代次后失效。
- **宿主画差异卡、逐次确认**：Agent 发起写入提议时，单次正文上限 **64 KiB**（UTF-8），必须带上读到时的内容摘要 `expectedDigest`。Host 直接向提供方读取改前原文并绘制差异卡，**无论会话处于哪一档访问模式（含「完全访问」）都必须由用户在受信界面逐次点击接受**。
- **一次性回执与 CAS 落盘**：用户点接受后，Host 二次核对代次、摘要与未过期授权，签发一次性回执再调用 `apply` 原子落盘；并发改动导致摘要变化时必须拒收并要求 Agent 重读，用户拒绝时原文逐字不变且不留下提议副本；落盘中途失联则先查最新摘要再如实定性，绝不自动重试。

### 标记「要确认」路径（对外发布等不可逆操作）

对于「提交书稿」「上架发布」「修改公开分组」「撤回下架」等对外生效、无法完全追回的写请求，应用必须在清单 `network` 条目中显式标记 `requiresConfirmation`（最多 16 条，每条写 `pathPrefix` 与 `methods`）与 `confirmNotice`（1 至 8 条发布须知，每条 ≤ 200 字符），详见[发布流转页](../docs-site/content/flows/publish.md)与[宿主规则](../semantics/host/03-rules.md) R-95 至 R-97：

```json
{
  "network": [
    {
      "id": "dengxia",
      "origin": "https://dengxia.ai",
      "paths": ["/open/v1/"],
      "methods": ["GET", "POST", "PUT"],
      "requiresConfirmation": [
        { "pathPrefix": "/open/v1/works", "methods": ["POST", "PUT"] }
      ],
      "confirmNotice": [
        "内容是自己写的或有权发布。",
        "不含针对具体个人的断语和诊疗建议。"
      ]
    }
  ]
}
```

- **阻断普通代发**：任何命中 `requiresConfirmation` 的路径与方法，经普通 `window.Longe.request()` 调用一律硬拒绝（`NETWORK_CONFIRMATION_REQUIRED`）且发出零请求。升级时收窄或移除已有「要确认」规则视为权限变宽，须重新确认。
- **通用受信确认与一次性消费**：应用只能发起带内容摘要、目标分组与动作类型的发布准备请求；由 Host 在受信界面直接向远端实时拉取分组、原样展示清单里的 `confirmNotice` 与模型写作占比（须勾选放行），并在用户点击确认后核对内容摘要未变更、一次性消费确认记录后再代发。
- **结果不明先查再决定**：首次对外写请求前先持久化「结果不明」（`unknownOutcome`）标记；中途断网绝不自动重试，由用户先只读查询远端状态再决定补办或收尾。Agent 与任何执行者都没有对外发布工具，也不存在「一次性发布许可」（[工作台规则](../semantics/workbench/03-rules.md) R-66）。

### 如何经接线调用另一款应用

清单里写了 `provides` 的应用，页面打开后用 `window.Longe.provide` 承接调用。写了 `consumes` 的应用用 `window.Longe.call` 发起。完整的例子见[接线随记](../tests/applications/wired-notes/notes.html)和[接线待办](../tests/applications/wired-tasks/tasks.html)。

```js
// 随记这一边。没有调用过 provide 的页面算没在运行。
window.Longe.provide({ 'dev.example.notes.lines@1': {
  find: async ({ query }) => ({ lines: linesContaining(query) })
} })

// 待办那一边。拒绝时 error.message 是代码，不说明对方是谁。
const { lines } = await window.Longe.call('dev.example.notes.lines@1', 'find', { query: '周三' })
```

输入和答复都是对象，只能带清单里写的字段，各不超过 64 KiB（UTF-8 字节）。提供方要在 30 秒内答复。调用期间任一边停用、升级，或用户撤回了接线，答复 `WIRING_ENDED`，结果不交付，重试是一次新的调用。可以接多个提供方时，先用 `window.Longe.connections(接口名)` 取得编号，再作为 `call` 的第四个参数传入。各个代码的含义见[宿主规则](../semantics/host/03-rules.md) R-29 至 R-36，`./lg why call` 说明眼下为什么被拒。

### 在应用管理里接线

装好以后，应用管理的「接线」列出谁要用谁的接口。点「接线」核对两边的发布者、接口和每个操作会不会改动内容，再确认。应用页和 `lg` 都不能替用户确认。

![接线列表写明谁用谁、现在能不能用和原因](assets/wiring-list-1120.png)

写了 `supersedes` 的应用，安装预检会逐款列出它要接替谁。

![安装预检逐款列出会改接的应用](assets/wiring-takeover-1120.png)

升级没有多要什么，结果里可以当场撤回。多要了一项，接线停下来等重新确认。

| 升级后继续沿用 | 升级后等重新确认 |
| --- | --- |
| ![列出沿用的接线，可以撤回](assets/wiring-upgraded-390.png) | ![写明多要了哪个操作](assets/wiring-reconfirm-dark-390.png) |

`./lg data seed m4 --write` 能造出这里用到的全部签名包，不会安装。画面取自 macOS arm64 上的浏览器用例。

### Longe 自己出的应用怎样带后台程序

要在页面以外干活的应用，例如读写一批文件，把这部分放进后台程序（宿主[带工作进程的应用](../semantics/host/03-rules.md#带工作进程的应用)）。它是单独的进程，用到时由 Longe 拉起，闲 5 分钟自动停，页面没打开也能答复别的应用。这种应用的 `provides` 都由后台程序答复，页面里不用写 `provide`。

程序引用 [Longe.AppWorker](../runtime/app-worker/Longe.AppWorker/WorkerConnection.cs)，告诉它怎样打开私有目录、怎样答复一次请求：

```csharp
return await WorkerConnection.RunAsync((home, _) =>
{
    // home 是这款应用自己的目录，已经锁好，同时只有一个后台程序在用。升级、停用和卸载都不动里面的文件。
    var library = Library.Open(home);
    return Task.FromResult<WorkerAnswer>((request, stop) => library.AnswerAsync(request, stop));
});
```

页面用 `window.Longe.worker(操作, 输入)` 找自己的后台程序，只能要清单 `worker.operations` 里写的操作，也只能找自己的那一个。

```js
const { items } = await window.Longe.worker('put', { name: 'milk', text: '周二 买牛奶' })
```

输入、答复和 30 秒的时限与接线调用相同，各不超过 64 KiB。答复更大时这一次算失败，内容多的要分几次给。后台程序起不来时答复 `PROVIDER_STOPPED`，做到一半退出了答复 `PROVIDER_FAILED`，Longe 不会替你重发。`./lg why worker` 说明眼下为什么不答复。`request.Interface` 为空表示来自自己的页面，否则是经哪个接口来的，不写是哪款应用。完整的例子见[后台随记](../tests/applications/worker-notes/notes.html)和它的[程序](../tests/Longe.AppWorker.Sample/Program.cs)，两样都只供测试。

程序编译出来的 `.dll` 打成一份 ZIP，都放在第一层，不超过 64 个，压缩后和展开后都不超过 8 MiB。它的 SHA-256 写进清单，归档本身随 Longe 附带，不放进应用包。运行时用 Longe 正在用的那一份，不要自己带。

### 如何停止页面中的任务

`window.Longe.signal` 是当前页面的 `AbortSignal`。可以在应用内用 `input.addEventListener('input', update, { signal: window.Longe.signal })` 管理监听。长任务还需监听 `abort` 并执行自己的清理。停用、卸载或切换版本后，管理页获知原实例失效时通知旧页面。重新打开会获得独立的信号。旧页面的输入仍可复制。试运行失败且原实例没有被替换时，不应停止原实例的任务。

撤权在 Host 生效，不依赖页面响应。通知到达前在途的写入仍要在提交处核对权限。若终止通知先于保存回执送达，未返回的调用以 `AbortError` 结束。写入可能已经生效，先重新打开并核对已保存的内容。收到回执时也只确认提交的那一份文字。该通知没有跨应用访问、后台常驻或强制停止任意脚本的能力。可见[验收应用](../tests/applications/observer/observer.html)。

## 用户怎样带走数据

| 问题 | M1 的约定 |
| --- | --- |
| 谁定义格式 | 应用作者定义文本含义和数据版本。Host 按应用 ID 和发布者身份保存文本及修订号，管理页只读取摘要。 |
| 停用或卸载后 | 停用保留安装包，卸载移除程序及恢复副本。两者均撤销原应用的调用权限。用户可直接取回已保存的可读内容，无需再次启用或安装。 |
| 怎样导出 | 选择「已卸载」行上的「导出数据」或详情中的同名操作。Host 下载 UTF-8 文本，文件名为应用 ID 加 `.txt`。已保存的空文本同样可以导出。未保存的编辑、完整版本历史、授权与安装包不在文件里。带后台程序的应用得到的是应用 ID 加 `.zip`：后台程序存的文件原样放在 `files/` 下，页面保存过文字的另有一份 `content.txt`（宿主 R-43）。 |
| 作者停止维护 | 已保存的文本可以离线取回。结构化内容可能是应用自定义格式。作者应说明如何解读，Host 不保证其他软件能无损还原。 |
| 升级和迁移 | 当前只接受兼容的数据版本。候选在副本上试运行，成功切换或重装同一身份才使用原数据。M1 禁止不可逆迁移，也不接管发布者换钥后的数据，见 [D-15、D-16](../semantics/decisions.md)。 |
| 另一款应用接手 | 用户可以自行保存导出文件。同名应用、不同发布者或不同 ID 均不自动接手数据。跨应用导入、撤销与回滚尚未提供。 |

T-14、T-15 的两个字段都来自 `/api/state`。每个应用的 `capabilities` 是已核验清单的声明，`installation.digest` 为空表示没有可用的当前安装包。`availableCapabilities` 只报告当前运行实例可以申请执行的操作。它不包含凭据，也不给 Agent 授权。状态无法读取或回执未核实，管理页标明待刷新或待核对。

## 仍要证明

管理页在用户确认后试运行候选入口。试运行使用同一份受限页面接口，只对临时副本操作。未就绪就抛错、未收到就绪信号或副本已过时都不能使候选生效。进程重启只恢复已经确认的运行作用域，不会在后台执行应用网页。受信管理页报告就绪，Host 绑定请求、候选和原件并另行检查 Cordis 作用域。页面在就绪后的长期健康、任意外部代码的进程隔离和正式签名者信任仍需独立证据。内联页面与浏览器沙箱不能替代第三方程序安全评审。商店、URL 分发、密钥轮换、跨版本迁移和真实交易均不在本机应用包契约内。
