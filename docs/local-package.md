# 为 Longe Host 制作一个本机应用

[运行开发版](m1-start.md) · [应用与宿主](host.md) · [复用评审](cordis-review.md) · [接入验收](../semantics/host/06-acceptance.md)

本页描述 M1 调试版的第一份本机契约。只处理用户自己在当前档案下明确打包的内容。它还没有第三方信任、跨机器分发、原生程序或远程安装能力。

## 从两个文件开始

在仓库外创建独立目录。放入 UTF-8 编码的 `longe-plugin.json` 和一个 HTML 文件，目录内没有其他文件。示例清单如下。

```json
{
  "packageId": "dev.example.journal",
  "name": "日记",
  "version": "1.0.0",
  "kind": "bundle",
  "entry": "journal.html",
  "api": 1,
  "data": 1,
  "capabilities": ["data.read", "data.write"]
}
```

`journal.html` 可从[随记的页面](../tests/applications/notebook/note.html)改起。另一种数据结构和操作方式见[待办](../tests/applications/tasks/tasks.html)。文档从 `<!doctype html>` 开始，样式和脚本写在文件内。不要引用外部资源。表单直接提交会被拦截，按钮和键盘操作都应调用应用 API。使用普通 HTML 文本输出，避免把用户正文作为 HTML 解释。

| 字段 | 当前约束 | 改动的影响 |
| --- | --- | --- |
| `packageId` | 稳定、反向域名形式，小写，最多 128 字符。 | 和发布者公钥指纹共同决定数据归属。换 ID 会成为另一个应用。 |
| `name` 与 `version` | 名称 1 至 48 字符。版本使用三个不带前导零的非负十进制数。 | 名称可以修改。升级要求同身份且版本更高。 |
| `kind` 与 `entry` | `bundle` 和一个归档内的 HTML 相对路径。代码和清单合计最多 512 KiB，压缩归档也受同一上限约束。 | 不装载 DLL，不引入宿主脚本。 |
| `api` 与 `data` | 都为 1。 | 无法读写现有数据或依赖其他接口时，拒绝接入。 |
| `capabilities` | 需要哪种能力就列出哪种。当前只支持本应用的 `data.read` 和 `data.write`。 | 未声明、未知、重复或越界的调用不应生效。此处未引入 Agent 授权。 |

## 打包与确认

从新仓根目录启动开发版，再指定应用源码目录和一个尚不存在的输出文件。输出文件放在源码目录之外。第一次打包会建立当前档案的本地开发签名密钥。只为自己审阅过的源码签名。

```sh
./lg up --write
./lg pack ../journal ../journal-1.0.0.longe
./lg pack ../journal ../journal-1.0.0.longe --write
./lg login --open --write
```

打包使用旧仓的目录快照与 ZIP 归档规则。外层 JSON 携带清单、归档与 ECDSA P-256 签名。Host 使用当前档案信任的公钥和 SHA-256 校验归档，逐字节比对内外清单。文件名、显示名和来源路径不能决定信任。管理页显示预检结果，用户再决定是否安装。将版本改为 `1.1.0` 并使用新的输出文件，才能在已安装该应用时提出升级。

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
    document.querySelector('[role=status]').textContent = '保存失败，请先保留原文。'
  }
}
window.Longe.ready()
```

Host 持有管理会话与应用调用凭据。应用页无权指定另一个应用、修改代次或执行管理命令。管理用户能单独导出自己的数据。停用、卸载、版本替换、进程重新启动后，旧调用一律重新校验。

## 仍要证明

管理页在用户确认后试运行候选入口。试运行使用同一份受限页面接口，只对临时副本操作。未就绪就抛错、未收到就绪信号或副本已过时都不能使候选生效。进程重启只恢复已经确认的运行作用域，不会在后台执行应用网页。受信管理页报告就绪，Host 绑定请求、候选和原件并另行检查 Cordis 作用域。页面在就绪后的长期健康、任意外部代码的进程隔离和正式签名者信任仍需独立证据。内联页面与浏览器沙箱不能替代第三方程序安全评审。商店、URL 分发、密钥轮换、跨版本迁移和真实交易均不在本机开发契约内。
