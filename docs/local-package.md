# 为 Longe Host 制作一个本机应用

[运行开发版](m1-start.md) · [应用与宿主](host.md) · [复用评审](cordis-review.md) · [接入验收](../semantics/host/06-acceptance.md)

本页描述 M1 调试版的第一份本机契约。只处理用户自己在当前档案下明确打包的内容。它还没有第三方信任、跨机器分发、原生程序或远程安装能力。

> **M4 的写法**　按 [D-51 至 D-53、D-61 至 D-64、D-68、D-92 与 D-93](../semantics/decisions.md)，清单改用一个契约版本范围 `contract`，不再接受 `api`、`data`，可以声明依赖 `dependencies`、试验接口 `experimental` 及接口与接线字段 `provides`、`consumes`、`supersedes`，本机开发密钥签的包要在开发者模式下才受信。下文的示例和字段表已按 M4 改写，判定见[宿主规则](../semantics/host/03-rules.md) R-11 至 R-36。M8 另加了 `worker`，只供 Longe 自己出的应用用（D-99，R-37）。调试版已按这套写法实现，以前的调试档案怎样升级见[运行开发版](m1-start.md#从-m4-之前的调试档案升级)。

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
| `kind` 与 `entry` | `bundle` 和一个归档内的 HTML 相对路径。代码和清单合计最多 512 KiB，压缩归档也受同一上限约束。 | 不装载 DLL，不引入宿主脚本。声明配置补丁、替换内置组件、DLL 插件、传感器配方、蓝图模板或主题的包，在确认前拒绝并说出是哪一项（D-51）。 |
| `contract` | 一个 Longe 契约版本范围，写成 `>=下界 <上界`。两端都是三段数字，不带预发布，范围不跨主版本（宿主 R-14）。只读写本应用草稿的应用写 `>=1.0.0 <2.0.0`。 | 本机 Longe 支持的契约版本不在范围内时，拒绝接入。接口和数据版本由契约版本推出。不再接受 `api`、`data`：带它们的包按清单写法过时拒绝，已装的在更新 Longe 后进入修复，换成新写法的新版本后恢复（D-53）。 |
| `capabilities` | 需要哪种能力就列出哪种。契约 1.x 只支持本应用的 `data.read` 和 `data.write`。 | 未声明、未知、重复或越界的调用不应生效。能力须属于所落的契约版本。此处未引入 Agent 授权。 |
| `dependencies` | 可省略。每项写 `publisher`（发布者公钥的 SHA-256 指纹，即预检显示的指纹）、`packageId` 和 `versions`（写法同 `contract`，可以跨主版本），同一应用只写一次，不能依赖自己（宿主 R-16）。可以指向另一位发布者的应用，预检单独标出。 | 被依赖的应用未启用、需修复或版本不在范围内时，不安装、不升级、不启用、不恢复。它还被依赖时，不能停用、卸载或升级、恢复到范围外。会让应用之间依赖成环的包被拒。普通应用不能依赖靠开发者模式安装的应用。依赖只管在场，不能读写、调用或看见对方（D-52、D-63）。被依赖的是随附工作台时也一样：依赖它的应用还在启用、又不接受工作台的新版本时，工作台的升级和恢复在确认前被拒，管理页列出拦住它的应用和各自的发布者，包括另一位发布者的应用。先停用这些应用，再更新工作台（宿主 S-25）。 |
| `experimental` | 可省略。列出要试用的试验接口，只能写 Longe 登记过的名字（宿主 R-22）。 | 开发者模式关闭时有内容就拒绝。接口正式发布或取消后，已装的应用在启动复核时进入修复，改用正式写法重新打包后恢复（D-64）。Longe 现在还没有登记试验接口。 |
| `provides` | 可省略。开放给其他应用的接口，每项写 `interface` 和 `operations`。接口名是 `<命名者的包 ID>.<名字>@<主版本>`，可以是别人起的名字，`longe.` 开头的留给 Longe。每个操作写 `name`、`effect`（`read` 或 `write`）和 `input`、`output` 两组字段名（宿主 R-29）。 | 全部操作合起来是接口的结构，由 Longe 算出摘要。改了结构或撤掉接口，用着它的接线作废，要用户重新接。不改结构的升级自动沿用。 |
| `consumes` | 可省略。要用的接口，每项写 `interface`、`scope`（用到的操作名）和 `providers`（只接一个写 `one`，可以接多个写 `many`）。不能点名是谁，要点名写 `dependencies`。 | 装上不等于能用，每条接线都要用户在应用管理里确认。升级后多用了操作或多要了能力，接线停下来等用户重新确认。 |
| `supersedes` | 可省略。写在 `provides` 里的接口名，表示安装时接替现在的提供方。 | 只有安装时生效，预检逐款列出会被改接的应用。升级、启用和恢复都不接替（D-92）。第一次没装成、再装一次的仍算安装（D-93）。使用方自己也开放这个接口时，接替它的应用停用、需修复或卸载后，使用方用回自己的（D-71）。 |
| `worker` | 可省略。带一个后台程序，写三项：入口程序集 `entry`、程序归档的 SHA-256 `digest`、自己的页面能向它要什么 `operations`（写法同 `provides` 的操作，宿主 R-37）。只有随 Longe 附带、由 Longe 签名的应用能带。 | 你自己打包的写了它就拒绝，代码 `WORKER_NOT_ALLOWED`，开发者模式打开时也一样，打包时不签名：后台程序以用户的身份运行，Longe 拦不住它读写别的文件。 |

## 打包与确认

从新仓根目录启动开发版。开发者模式默认打开，调试版也一样（宿主 R-47）。你关掉以后，只能在应用管理里看过说明后再打开，`lg`、应用和 Agent 都不能替你打开（宿主 R-22）。指定应用源码目录和一个尚不存在的输出文件，输出文件放在源码目录之外。第一次打包时 Longe 生成本机开发密钥。只为自己审阅过的源码签名。

```sh
./lg up --write
./lg login --open --write
./lg pack ../journal ../journal-1.0.0.longe
./lg pack ../journal ../journal-1.0.0.longe --write
```

打包和安装预检用同一套清单准入。判定不过时不签名、不写文件，`code` 与预检相同，`result.detail` 逐项给出原因，例如不支持的声明列出 `themes`、契约版本不符时并列 `required` 和 `supported`。开发者模式关闭时答复 `DENIED`，`result.detail.developerMode` 为 `false`。

打包使用旧仓的目录快照与 ZIP 归档规则。外层 JSON 携带清单、归档与 ECDSA P-256 签名。Host 使用当前档案信任的公钥和 SHA-256 校验归档，逐字节比对内外清单。文件名、显示名和来源路径不能决定信任。管理页显示预检结果，用户再决定是否安装。将版本改为 `1.1.0` 并使用新的输出文件，才能在已安装该应用时提出升级。本机开发密钥签的包只在开发者模式打开时受信，生产版和调试版都一样，同一版本也只有在开发者模式下才能反复重装（宿主 S-19 至 S-24）。开发者模式里，应用管理的「打包」用同一把本机开发密钥、按同一套清单准入签名：判定不过就不签，逐项说明原因。`lg pack` 是调试版的同一功能，签出的包属于同一位发布者。私钥留在档案里，不能导出。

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

当用户在工作台或其他应用点击已登记种类的指针（例如 `longe://dengxia/<书>/<卷>` 或 `longe://dengxia/<书>/<卷>:<起>-<止>`）时，宿主校验目标应用的包 ID 与发布者公钥指纹与登记表一致后，会打开（或切到）该应用，并通过 `longe:workspace` 事件把 `event.detail.reference`（`{ raw, kind, id, itemId, span }`，`raw` 是指针原文）投递给页面，由页面按坐标定位展示。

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

管理页在用户确认后试运行候选入口。试运行使用同一份受限页面接口，只对临时副本操作。未就绪就抛错、未收到就绪信号或副本已过时都不能使候选生效。进程重启只恢复已经确认的运行作用域，不会在后台执行应用网页。受信管理页报告就绪，Host 绑定请求、候选和原件并另行检查 Cordis 作用域。页面在就绪后的长期健康、任意外部代码的进程隔离和正式签名者信任仍需独立证据。内联页面与浏览器沙箱不能替代第三方程序安全评审。商店、URL 分发、密钥轮换、跨版本迁移和真实交易均不在本机开发契约内。
