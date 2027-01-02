# 随附应用

和 Longe 一起来的应用有七款。源文件和签名产物都在这里，宿主构建时嵌进去，启动时逐款验签，坏了的那款自己缺席，不影响另一款（宿主 R-44）。

| 应用 | 源文件 | 签名产物 | 换签前的身份 |
| --- | --- | --- | --- |
| Agent 工作台 | `workbench/` | `development-catalog.json`：签名包、公钥、文档服务的签名摘要和随附技能目录的签名 | `retired-workbench-identities.json` |
| 技能 | 页面在 `skills/`，后台程序在 `runtime/reuse/src/Longe.Skill.Worker/` | `skills-catalog.json`：签名包、公钥和后台程序的源码摘要；`skills-program.zip`：编译好的后台程序 | `retired-skills-identities.json` |
| 笔记 | 页面在 `shiye/`，后台程序在 `runtime/app-worker/Longe.Shiye.Worker/` | `shiye-catalog.json`：签名包、公钥和后台程序的源码摘要；`shiye-program.zip`：编译好的后台程序 | `retired-shiye-identities.json` |
| 日历 | 页面在 `calendar/`，后台程序在 `runtime/app-worker/Longe.Calendar.Worker/` | `calendar-catalog.json`：签名包、公钥和后台程序的源码摘要；`calendar-program.zip`：编译好的后台程序 | `retired-calendar-identities.json` |
| 白板 | 页面在 `whiteboard/`，后台程序在 `runtime/app-worker/Longe.Whiteboard.Worker/` | `whiteboard-catalog.json`：签名包、公钥和后台程序的源码摘要；`whiteboard-program.zip`：编译好的后台程序 | `retired-whiteboard-identities.json` |
| 账本 | 页面在 `ledger/`，后台程序在 `runtime/app-worker/Longe.Ledger.Worker/` | `ledger-catalog.json`：签名包、公钥和后台程序的源码摘要；`ledger-program.zip`：编译好的后台程序 | `retired-ledger-identities.json` |
| GitHub | 页面在 `github/`，后台程序在 `runtime/app-worker/Longe.GitHub.Worker/` | `github-catalog.json`：签名包、公钥和后台程序的源码摘要；`github-program.zip`：编译好的后台程序 | `retired-github-identities.json` |

首次打开 Longe 时，宿主只为指定的工作台完成验签、试启动和预装。工作台打开以后再安静地装上技能、笔记、日历、白板、账本与 GitHub，并建立随附默认接线（宿主 R-35），用户停用或卸载过的不再装回来。独立管理入口只读取状态。安装器不接受本机任意文件自带的信任根。

## 核对

`dotnet run --project build/PrepareBundledApp` 核对七款，不创建签名，也不写文件：

- 按固定名单把同目录的脚本和样式内联到 `index.html`，签名包里的清单和页面要和组装结果逐字相同。
- 工作台另查文档服务的摘要，以及随附技能目录的签名。这个签名绑定工作台包的摘要和内嵌技能的标识、版本、原文摘要与候选产物，不符时不向应用提供该目录。
- 技能、笔记、日历、白板、账本和 GitHub 另查后台程序：压缩包的摘要要和清单里写的一样，源码摘要要和现在的源码一样。源码改了而没有重新签名，会报错提示重新签名。

后台程序连同签名一起提交，不在构建时现编：清单里写死了它的摘要，不同的 SDK 编出来的字节不一定相同。压缩包里的文件名、顺序和时间都是固定的，不带调试信息，也不带编译那台电脑上的路径。里面两份第三方程序集的许可见[声明](THIRD_PARTY_NOTICES.md)。

## 签名

| 要做的事 | 命令（接在 `dotnet run --project build/PrepareBundledApp` 后面） |
| --- | --- |
| 第一次签 | `-- workbench --write`、`-- skills --write`、`-- shiye --write`、`-- calendar --write`、`-- whiteboard --write`、`-- ledger --write`、`-- github --write` |
| 改过源码，换掉开发样例 | `-- workbench --write --rotate-development-fixture`、`-- skills --write --rotate-development-fixture`、`-- shiye --write --rotate-development-fixture`、`-- calendar --write --rotate-development-fixture`、`-- whiteboard --write --rotate-development-fixture`、`-- ledger --write --rotate-development-fixture`、`-- github --write --rotate-development-fixture` |

临时私钥不落盘，每签一次就换一个发布者身份，旧身份记进上表最后一列的文件。工作台的旧身份只在指纹匹配时提供单独导出，新的身份不能继承旧会话和授予的能力，模型提供方设置和密钥按本机用户档案保存，不受影响（[D-41](../semantics/decisions.md)）。技能库收进来的技能、拾页笔记存下的笔记本与日历存下的日志和提醒放在本机用户档案里固定的位置，换签以后还在（宿主 R-45）。普通构建和启动不会重新签名。

项目只随附开发样例。正式发行需要独立受控的稳定发布者身份，不能把本工具当作升级签名或许可签发服务。

[从桌面开始](../docs/agent.md) · [服务边界](../delivery/README.md) · [选择与批准](../semantics/workbench/03-rules.md) · [技能库](../semantics/skills/02-scenarios.md) · [拾页笔记](../semantics/shiye/02-scenarios.md) · [日历](../semantics/calendar/02-scenarios.md) · [账本](../semantics/ledger/02-scenarios.md) · [GitHub](../semantics/github/02-scenarios.md)

## 工作台内的 Longe UI 组件（R-68、D-151）

[Longe UI](https://github.com/xnoetic/longe-ui)（默认清琉风格，保留白瓷切换）的目录、十份样例、说明、绘制器和许可按固定版本随源码提交。`node tools/package/baici.mjs --check` 只核对本地文件。维护者更新时，先在受信的组件库检出里完成依赖安装，再调整脚本中的提交号，运行 `node tools/package/baici.mjs --sync ../longe-ui`，同步核对校验器和样例，按上文更新工作台开发样例。日常使用不下载代码。

## 白板里的交互卡片

白板与工作台使用同一份 `baici.generated.js`。工作台修改绘制器后同时更新白板开发样例。白板工作进程只链接声明校验源码和目录，不能读取会话。副本在本机独立保存，来自对话的按钮不参与白板操作。
