# 为 Longe Host 制作一个本机应用

[运行开发版](m1-start.md) · [应用与宿主](host.md) · [复用评审](cordis-review.md) · [接入验收](../semantics/host/06-acceptance.md)

本页描述 M1 调试版的第一份本机契约。只处理用户自己在当前档案下明确打包的内容。它还没有第三方信任、跨机器分发、原生程序或远程安装能力。

> **M4 草案**　按 [D-51 至 D-53](../semantics/decisions.md)，清单改用一个契约版本范围 `contract`，不再接受 `api`、`data`，并可声明依赖 `dependencies`。下文的示例和字段表已按草案改写。宿主实现合入前，调试版仍只认旧的 `api`、`data` 写法。按 [D-57](../semantics/decisions.md)，这是 [#108](https://github.com/xnoetic/longe/issues/108) 至 [#112](https://github.com/xnoetic/longe/issues/112) 的讨论稿，与[应用架构 v2 草案](https://github.com/xnoetic/longe/blob/main/docs/app-architecture.md)不一致的地方在讨论中对齐，见[待裁定问题](../semantics/host/open-questions.md)。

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
| `contract` | 一个 Longe 契约版本范围，写成 `>=下界 <上界`。两端都是三段数字，不带预发布，范围不跨主版本（草案，宿主 R-14）。只读写本应用草稿的应用写 `>=1.0.0 <2.0.0`。 | 本机 Longe 支持的契约版本不在范围内时，拒绝接入。接口和数据版本由契约版本推出。不再接受 `api`、`data`：带它们的包按清单写法过时拒绝，已装的在更新 Longe 后进入修复，换成新写法的新版本后恢复（D-53）。 |
| `capabilities` | 需要哪种能力就列出哪种。契约 1.x 只支持本应用的 `data.read` 和 `data.write`。 | 未声明、未知、重复或越界的调用不应生效。能力须属于所落的契约版本。此处未引入 Agent 授权。 |
| `dependencies` | 可省略。每项写 `publisher`（发布者公钥的 SHA-256 指纹，即预检显示的指纹）、`packageId` 和 `versions`（写法同 `contract`，可以跨主版本），同一应用只写一次（草案，宿主 R-15）。 | 被依赖的应用未启用或版本不在范围内时，不安装、不升级。它还被依赖时，不能停用、卸载或升级到范围外。依赖只管在场，不能读写、调用或看见对方（D-52）。 |

## 打包与确认

从新仓根目录启动开发版，再指定应用源码目录和一个尚不存在的输出文件。输出文件放在源码目录之外。第一次打包会建立当前档案的本地开发签名密钥。只为自己审阅过的源码签名。

```sh
./lg up --write
./lg pack ../journal ../journal-1.0.0.longe
./lg pack ../journal ../journal-1.0.0.longe --write
./lg login --open --write
```

打包使用旧仓的目录快照与 ZIP 归档规则。外层 JSON 携带清单、归档与 ECDSA P-256 签名。Host 使用当前档案信任的公钥和 SHA-256 校验归档，逐字节比对内外清单。文件名、显示名和来源路径不能决定信任。管理页显示预检结果，用户再决定是否安装。将版本改为 `1.1.0` 并使用新的输出文件，才能在已安装该应用时提出升级。生产版里，本机开发密钥签的包要在开发者模式下才受信，同一版本也只有在开发者模式下才能反复重装（D-56，草案见宿主 S-19 至 S-22），密钥从哪里来尚待裁定。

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

### 如何停止页面中的任务

`window.Longe.signal` 是当前页面的 `AbortSignal`。可以在应用内用 `input.addEventListener('input', update, { signal: window.Longe.signal })` 管理监听。长任务还需监听 `abort` 并执行自己的清理。停用、卸载或切换版本后，管理页获知原实例失效时通知旧页面。重新打开会获得独立的信号。旧页面的输入仍可复制。试运行失败且原实例没有被替换时，不应停止原实例的任务。

撤权在 Host 生效，不依赖页面响应。通知到达前在途的写入仍要在提交处核对权限。若终止通知先于保存回执送达，未返回的调用以 `AbortError` 结束。写入可能已经生效，先重新打开并核对已保存的内容。收到回执时也只确认提交的那一份文字。该通知没有跨应用访问、后台常驻或强制停止任意脚本的能力。可见[验收应用](../tests/applications/observer/observer.html)。

## 用户怎样带走数据

| 问题 | M1 的约定 |
| --- | --- |
| 谁定义格式 | 应用作者定义文本含义和数据版本。Host 按应用 ID 和发布者身份保存文本及修订号，管理页只读取摘要。 |
| 停用或卸载后 | 停用保留安装包，卸载移除程序及恢复副本。两者均撤销原应用的调用权限。用户可直接取回已保存的可读内容，无需再次启用或安装。 |
| 怎样导出 | 选择「已卸载」行上的「导出数据」或详情中的同名操作。Host 下载 UTF-8 文本，文件名为应用 ID 加 `.txt`。已保存的空文本同样可以导出。未保存的编辑、完整版本历史、授权与安装包不在文件里。 |
| 作者停止维护 | 已保存的文本可以离线取回。结构化内容可能是应用自定义格式。作者应说明如何解读，Host 不保证其他软件能无损还原。 |
| 升级和迁移 | 当前只接受兼容的数据版本。候选在副本上试运行，成功切换或重装同一身份才使用原数据。M1 禁止不可逆迁移，也不接管发布者换钥后的数据，见 [D-15、D-16](../semantics/decisions.md)。 |
| 另一款应用接手 | 用户可以自行保存导出文件。同名应用、不同发布者或不同 ID 均不自动接手数据。跨应用导入、撤销与回滚尚未提供。 |

T-14、T-15 的两个字段都来自 `/api/state`。每个应用的 `capabilities` 是已核验清单的声明，`installation.digest` 为空表示没有可用的当前安装包。`availableCapabilities` 只报告当前运行实例可以申请执行的操作。它不包含凭据，也不给 Agent 授权。状态无法读取或回执未核实，管理页标明待刷新或待核对。

## 仍要证明

管理页在用户确认后试运行候选入口。试运行使用同一份受限页面接口，只对临时副本操作。未就绪就抛错、未收到就绪信号或副本已过时都不能使候选生效。进程重启只恢复已经确认的运行作用域，不会在后台执行应用网页。受信管理页报告就绪，Host 绑定请求、候选和原件并另行检查 Cordis 作用域。页面在就绪后的长期健康、任意外部代码的进程隔离和正式签名者信任仍需独立证据。内联页面与浏览器沙箱不能替代第三方程序安全评审。商店、URL 分发、密钥轮换、跨版本迁移和真实交易均不在本机开发契约内。
