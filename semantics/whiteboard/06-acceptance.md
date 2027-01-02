# 思维白板：验收样例

[词表](01-glossary.md) · [场景](02-scenarios.md) · [规则](03-rules.md) · [界面](05-ui.md) · [待裁定](open-questions.md) · [进度](progress.md)

| 编号 | 对应场景与规则 | 验收标准 | 校验方式 |
| --- | --- | --- | --- |
| A-1 | S-1，R-12、R-13 | 从案头第一次打开是空的「白板 1」。双击写一张卡片，Tab、Enter 接出导图，刷新 Longe 后文字和位置都在。连着从键盘放几张，谁也不压着谁。「看看示例」另开一块，原来那块不变。 | `tests/browser/whiteboard.test.mjs`、`tests/browser/whiteboard-page.test.mjs` |
| A-2 | S-2，R-7、R-13 | 从 Excel 复制的单元格粘成表格，截图粘成图片，`.docx` 拖进来能打开看到字。拖动分区，框里的跟着走。全程不向 Longe 以外发请求。 | `tests/browser/whiteboard.test.mjs`、`tests/browser/whiteboard-page.test.mjs`、`tests/browser/whiteboard-files.test.mjs` |
| A-3 | S-3，R-9 | 标「待确认」的卡片出现在「待定」里，写了结论变成「已确认」并留下日期。写到一半时动了别的内容，写了的字还在。「复制纪要」能成。放映按分区走，方向键翻，Esc 退出。放映和看文件的时候，粘贴和拖放都不往白板上放东西。 | `tests/browser/whiteboard.test.mjs`、`tests/browser/whiteboard-page.test.mjs` |
| A-4 | S-4，R-1、R-6 | 三十万字的白板存好以后，换一个后台进程读回来逐字节相同；界面里写三张各五万字的便签，刷新后一字不少。后台程序还没答复时不写「已保存」，也不换到别的白板。换白板的当口写下的字和放下的文件，不进另一块。调用失败时写出原因，内容还在屏幕上，再试一次能存上。 | `WhiteboardTests`、`tests/browser/whiteboard.test.mjs`、`tests/browser/whiteboard-page.test.mjs` |
| A-5 | S-5，R-3 | 用旧修订存不进去，磁盘上不变；同样的内容再传一次不算冲突。界面里选「另存」后两份都在。这边没有没存的改动时换成新的，撤销不会把旧的带回来，在「详情」里接着写的字存进新的那份。连了一半的线不带到别的白板。 | `WhiteboardTests`、`tests/browser/whiteboard.test.mjs`、`tests/browser/whiteboard-page.test.mjs` |
| A-6 | S-6，R-2、R-4、R-5 | 删掉的白板放回来，名字、内容和修订不变，彻底删除后磁盘上没有它。改动前一天的样子留成副本，恢复得到新白板，最多七份。文件只剩半份时写明读不出来，别的白板照常打开；目录坏了按现有白板重建；更新的 Longe 写的目录和单独一块白板，都不读也不改。界面上读不出来的那块不画成空白板，也写不进去。有一项认不出时，头一次存之前先把原样另留一块，留不成就不存。 | `WhiteboardTests`、`tests/browser/whiteboard.test.mjs`、`tests/browser/whiteboard-page.test.mjs` |
| A-7 | S-7，R-2、R-10 | 每种内容都读得到文字，写着分区、上级、状态、负责人、结论和连到谁。分段按码点读，拼起来与整段相同，搜索翻页不重不漏。删掉的读不到，坏的白板是读取失败，不是空的。新建白板默认云端可读。锁定后再复制、另存和重开，仍显示「仅本机」。在设置中修改后，已打开的白板同步显示，未保存的改动保留。 | `WhiteboardTests` |
| A-8 | S-8，R-8、R-11 | 每次存完都有一份能直接读的 Markdown，名字再长也有；改名以后旧的那份不留，彻底删除以后也不留。别处来的白板数据成为一块新白板，认不出的不收并写明少了几项。复制到另一块白板，连线和位置跟着过去。 | `WhiteboardTests`、`tests/browser/whiteboard-page.test.mjs` |
| A-9 | R-6、R-7 | 名字、项数、大小和块数到了上限，一份文件超过 20 MiB，各给出对应的原因。一百块白板都用最长的名字，列表仍拿得到。同一份图片只存一次。满两千项以后，双击、粘贴、拖放、再来一份和加到待办都放不进来，并写明原因。 | `WhiteboardTests`、`tests/browser/whiteboard-page.test.mjs` |
| A-10 | R-7 | Word、Excel、PowerPoint 和文本的内容按文字显示，文件里写的脚本和标签不起作用。网页在隔离的框里显示，里面的图片、样式、自动跳转、链接和表单都不往外发请求。坏的压缩包、撑得过大的压缩包、旧格式和打不开的类型各给出原因。 | `tests/browser/whiteboard-files.test.mjs`、`tests/browser/whiteboard-page.test.mjs` |
| A-11 | [DESIGN.md](../../DESIGN.md) | 字号、字重和行高取自令牌。340 到 1400 像素宽，入口和工具都露全，互不压着。浅色和深色都清楚。 | `build/check-typography.py`、`tests/browser/whiteboard-page.test.mjs`；深浅色由人看 `whiteboard-light.png` 和 `whiteboard-dark.png` |
| A-12 | [随附应用](../../apps/README.md) | 签名包、清单、页面和后台程序与源码一致，压缩后不超过 512 KiB。 | `dotnet run --project build/PrepareBundledApp` |
| A-13 | [界面](05-ui.md) 第 12 条 | 不用鼠标能选中、多选、连线、接上下级、改宽、改名和打开菜单。按过的按钮在重画以后仍有焦点，那个按钮没了就回到画布，不落到别的按钮上。输入法选字用的回车不当成回车。锁住的内容不动，并写明原因。 | `tests/browser/whiteboard-page.test.mjs` |
| A-14 | S-2、S-3，R-1、R-5，[界面](05-ui.md) 第 16 条 | 正在编辑或刚加完列，右键另一格删列，第一帧就看到新的表头和每行的值。详情里的行列操作也一样。原来的输入框不会改到别的格，撤销、重做和重开后的内容一致。剩一列时不能再删列。加列自动调宽时不盖到右边的卡片，右键菜单里的操作不被提示遮住。编辑中按住加行、加列、待办勾选或筛选按钮，等画面刷新后松开，第一次点击就生效且只执行一次。移出按钮再松开不会改动内容。 | `tests/browser/whiteboard-page.test.mjs`、`tests/browser/whiteboard.test.mjs` |
| A-15 | S-4、S-5、S-6，R-1、R-2、R-3、R-5 | 切板时还没松手的拖动和晚到的改名答复不会改到新板，撤销也带不回旧板。另存冲突稿或删除当前白板期间不接收新编辑或重复操作，失败后原稿仍可改。白板恢复后重试成功会收起放弃改动的提示。白板文件已写成、目录写失败时，旧修订不能盖掉它。新版目录即使换了结构也原样保留。 | `WhiteboardTests`、`tests/browser/whiteboard-page.test.mjs` |
| A-16 | S-1、S-3、S-8，R-5、R-9、R-11 | 剪切导图带上被剪走的全部下级和内部连线，锁住的内容不会被连带删除或改写。从目录定位下级时，若上级收起且已锁定，停在该上级并提示解锁。放映时点待办不会改进度。旧结论在纪要和 Markdown 中可辨认，分区说明里写了「里面有」也能完整导出。 | `WhiteboardTests`、`tests/browser/whiteboard-page.test.mjs` |
| A-17 | S-2、S-8，R-6、R-7、R-8 | 粘贴和预览表格时，字段中间的双引号不改变行列，带引号的多行文字也能读回。预览保留长数字、午夜时间和列表层级。「未完成」不会标为完成。导入时同编号卡片不借用当前板的高度，截短的名字保留完整的表情。 | `tests/browser/whiteboard-files.test.mjs`、`tests/browser/whiteboard-page.test.mjs` |

## 交互卡片

| 编号 | 场景 | 输入 | 结果 |
| --- | --- | --- | --- |
| A-18 | S-9 | 选择甲板（乙板不动），或直接新建白板送入并重放同一次交付 | 选甲板时甲板只有一张新卡且乙板不变；直接新建时只创建一块含该卡片的新白板，同次重试不重复建板或插卡，原回答不变。 |
| A-19 | S-10 | 拖动金额、撤销、更改后保存并重开 | 公式重算，保留最后保存的值。模型的白板读取与搜索看不到这些值。 |
