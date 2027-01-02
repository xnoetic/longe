# 拾页笔记：进度

## 主线

| 主线 | 阶段 | 备注 |
| --- | --- | --- |
| F-1 | 验收通过 | #136/#332 工作进程与私有目录多本笔记存储、同名隔离与 300,000 字分段存取。A-21 跨窗口分段重读已通过本机 macOS arm64 真实 Chrome 双窗口回归。 |
| F-2 | 形式化对拍通过 | #136 正式只读接口与 `#62`/`#63` 单本授权闭环（432 条 Lean 向量全量对拍，PR #259）。 |
| F-3 | 验收通过 | #136 越权拒绝与零泄露（PR #259）。 |
| F-4 | 验收通过 | #136 撤权即时失效、迟到丢弃与停用/卸载/重装生命期（PR #259）。 |
| F-5 | 语义定稿 | #229/#332 双链指针 `longe://note/<bookId>/<noteId>` 集成、工作进程关窗应答与新旧共存优先序。 |
| F-6 | 验收通过 | #332（M15 04）随附自动安装一次、默认接线、R-43 导出与旧身份显式迁移。 |
| F-7 | 验收通过 | #333（M15 05）收进笔记接口 `longe.note.capture@1`、宿主调用方身份注入（`Wiring.lean` 7 条定理零 `sorry` 与 285 条向量回放）、按来源书目归类、工作台入口、原处补装/补接与无痕保护已在本机 darwin-arm64 通过单测、形式化门禁与真实 Chromium 浏览器验收。 |
| F-8 | 验收通过 | #338（M15 10）写入侧资源接口 `longe.resource.write@1`、独立写入授权与逐次差异确认（2,643 条 Lean 向量全量对拍）。 |
| F-9 | 验收通过 | #336（M15 08）第 1 部分（Host、拾页、工作台工具及 Lean 21 条新定理、1,240 条向量全量对拍）与第 2 部分（灯下最小阅读应用与本机假服务搜索、超 64 KiB 扩展区汉字分段读、出处跳回原段、摘要变更拒拼、动态隐书 `(MISSING)`、`PROVIDER_STOPPED`、撤权迟到不交付、停用重授权与公开/分组密级传导）均已在 macOS arm64 通过单测与真实 Chromium 浏览器验收；真实 `dengxia.ai` 线上联调与 Linux/Windows 实机未验证。 |
| F-10 | 验收通过 | #339（M15 11）第 1 部分（书稿容器、独立副本、稳定段号与三态来源标记、同卷合单卡）与第 2 部分（试排、清洗预览、Host 按文件代发安全门禁、每份书稿一次试排同意、工作台试排工具与随附「灯下排版」技能）均已在 macOS arm64 通过 Lean 4 形式化门禁（`ManuscriptProvenance` 25 定理/128 向量 + `ManuscriptTypeset` 25 定理/328 向量）、Host/Agent/Skills 单测、假灯下服务对拍与真实 Chromium 浏览器验收；真实 `dengxia.ai` / `id.xnoetic.com` 联调（归 `#341` / `dengxia#96`）与 Windows 实机未验证；Linux x86_64 已在本机通过同一批单测、回放与真实 Chromium 验收。 |
| F-11 | 验收通过 | #337（M15 09）划线与笔记自动进拾页（宿主显式接线确认说明与调用方发布者指纹、拾页笔记本下独立「划线」栏与按卷自然序/码点升序排序、个人补充「我在拾页写的话」分离存储与「原划线已删」标注、灯下最小阅读应用 200 条本地待送队列与补收询问及自动化红线）已在 macOS arm64 通过 Host/Worker 集成测试（`NoteCaptureTests`）与真实 Chromium 端到端验收（`highlights-capture.test.mjs`）及亮/暗双主题截图目检；真实 `dengxia.ai` 线上联调、灯下网站/手机同步（`xnoetic/dengxia#95`）与 Linux/Windows 实机未验证。 |
| F-12 | 验收通过 | #340、#341（M15 12–13）发布到灯下与甲乙丙丁全链路端到端验收：未登录点发布先引导登录、试排预检门禁、普通 `request` 硬拒、通用对外发布受信确认（含 M15-14 模型写作占比与清单原样须知）、本地回执存拾页不写会话轨迹、发布后改稿即标「发布的不是当前稿」、同稿再发幂等防重、提交后/上架后断网零自动重发先查再决定、改分组与撤回（明示「已经被读到的收不回。」），以及统一幂等 `./lg data seed` 合成数据与 `m15-e2e-linkage.test.mjs` 连贯全链路验收，已在 macOS arm64 通过 Lean 形式化门禁、`dengxia-mock.test.mjs`、`ShiyePublishTests`、`manuscript-publish.test.mjs`、`m15-e2e-linkage.test.mjs` 与亮/暗双主题截图目检；真实线上 `id.xnoetic.com` / `dengxia.ai` 联调（待所有者用测试账户实测）与 Linux/Windows 实机未验证。 |
| F-13 | 验收通过 | D-145 拾页笔记引入 `vendor/suban`（`Suban.Core` 纯 C# 渲染器与作用域化样式）实现一键交给指定 Agent 转为素版展示、全局上次/最近 Agent 缓存（`shiye-suban-agents-v1.json`）、原文逐字比对、简繁本地切换、圆点夹注弹窗、对照视图与改字即标失配；已在 macOS arm64 通过 `ShiyeNoteSubanTests`、`RouteContractTests`、全量拾页 Host 测试（50/50）、`fragment-sanitizer`（含 Chromium 一致性）与 `shiye-suban.test.mjs` 真实 Chromium 验收及亮/暗双主题目检；评审修正后在 Linux x64 复跑 `ShiyeNoteSubanTests`、`LocalAgentTests` 与 `shiye-suban.test.mjs` 通过；真实外部 LLM 与本机 Agent 的登录态联调、Windows 实机未验证。 |

## 场景

| 场景 | 状态 | 备注 |
| --- | --- | --- |
| S-1 | 完成 | #136 PR #259；#332 改用工作进程与私有目录分本文件存储。R-2 分段读取遇到整条摘要变化时从头重读。 |
| S-2 | 完成 | #136　PR #259。 |
| S-3 | 完成 | #136　PR #259。 |
| S-4 | 完成 | #136　PR #259。 |
| S-5 | 完成 | #136　PR #259。 |
| S-6 | 完成 | #136　PR #259。 |
| S-7 | 进行中 | #229 |
| S-8 | 完成 | #229/#332 工作进程关窗应答与新旧共存优先序。 |
| S-9 | 进行中 | #229 |
| S-10 | 完成 | #332 随附自动安装一次、默认接线与卸载不自动装回。 |
| S-11 | 完成 | #332 旧身份显式迁移、坏文本拦截原样导出、幂等与碰撞双留。 |
| S-12 | 完成 | #332 工作进程私有目录 300,000 字分段存取与 R-43 压缩包导出。 |
| S-13 | 完成 | #333 带出处与无书问答收进笔记、同名隔离、改名保键、去重幂等、编辑保护与 64 KiB 拒绝（Host/Agent 单测与 `note-capture.test.mjs` 通过）。 |
| S-14 | 完成 | #333 卸载或撤回接线后的原处「装上并收进」/「接上并收进」受信确认与取消零写入（Host 单测与 `note-capture.test.mjs` 通过）。 |
| S-15 | 完成 | #333 无痕会话首次明示留副本、零会话指针与零日志足迹新痕迹，以及未授权材料跨应用确认（Host/Agent 单测与 `note-capture.test.mjs` 通过）。 |
| S-16 | 完成 | #333 宿主注入真实调用方身份防冒充（`Wiring.lean` 7 条定理零 `sorry` 与 285 条向量对拍）、模型伪造无动作与换钥手动关联新来源（Host/Agent 单测与 `note-capture.test.mjs` 通过）。 |
| S-17 | 完成 | #338 独立写入授权与逐次差异卡接受或拒绝。 |
| S-18 | 完成 | #338 并发编辑作废、只读拒写与四档一律确认。 |
| S-19 | 完成 | #338 撤权换代作废、中途杀进程核对与口头宣称防伪。 |
| S-20 | 完成 | #336 第 1 部分：拾页 300,000+ 码点长笔记（含扩展区汉字代理对）单容器搜索（25 条分 20+5 页）与 Unicode 码点分段完整读取对拍通过。 |
| S-21 | 完成 | #336 第 1 部分：升级接线重确认、老提供方兼容、不认识字段拒收、摘要变更拒拼、密级传导、宿主自拼出处指针、不可区分 `(MISSING)`、撤权迟到不交付与停用重授权已通过 Lean 1,240 向量与单测。 |
| S-22 | 完成 | #336 第 2 部分（A-47）：灯下最小阅读应用与本机假服务接入 `longe.resource.read@1`（含分页搜索、超 64 KiB 含扩展区汉字码点分段读、宿主自拼指针点击跳回原段、读中改文 `DIGEST_CHANGED`、动态隐书 `(MISSING)`、纯页面关闭 `PROVIDER_STOPPED` 与工作台「打开」引导、撤权迟到不交付、停用再启用重授权及 `Public`/`Confidential` 密级传导），已在 macOS arm64 通过 `tests/dengxia-mock.test.mjs`、`ShiyeResourceTests` 与 `tests/browser/dengxia-read-search.test.mjs` 真实 Chromium 验收；真实 `dengxia.ai` 线上联调与 Linux/Windows 实机未验证。 |
| S-23 | 完成 | #339 第 1 部分：书稿容器、从笔记本生成独立副本（改书稿不影响原笔记本）、只留当前稿与上次发布稿占位及打开零自动模型任务零联网已通过单测与真实 Chromium 验收（`ShiyeManuscriptTests`、`manuscript.test.mjs`）。 |
| S-24 | 完成 | #339 第 1 部分：每段稳定编号、三态来源标记（人写/模型写/模型写经人修改）、「按操作记」界面明示、拆并取最靠近模型绝不退回人写与防降级已通过 Lean 25 条定理/128 条向量 C#+JS 双端回放与真实 Chromium 验收。 |
| S-25 | 完成 | #339 第 1 部分：一卷多处修改合单张差异卡、未接受不改正文与来源、接受后精准更新段落来源标记及读写/搜索/码点分段接口互通已通过 Lean 向量回放、Host/Agent 单测与真实 Chromium 验收。 |
| S-26 | 完成 | #339 第 2 部分（A-54、A-63 至 A-68）：三卷三处格式问题书稿试排、白名单清洗只读预览（与假灯下阅读片段逐字对拍、恶意片段零脚本执行）、改任一字即标「不是这一稿的」、未登录可写不可试排且说明清楚、打开零网络请求零自动模型任务、每份书稿一次试排同意、拾页关窗照常试排、Agent 经「灯下排版」技能提 3 张差异卡并在用户接受后自动复试通过，以及撤回同意或撤回写入授权立刻拦截，均已在 macOS arm64 通过 `ManuscriptTypesetFormalVectorTests`（328 向量）、`ShiyeTypesetTests`、`ManuscriptTypesetAgentTests` 与 `manuscript-typeset.test.mjs` 真实 Chromium 验收；真实 `dengxia.ai` 联调与 Windows 实机未验证；Linux x86_64 已在本机通过同一批单测、回放与真实 Chromium 验收。 |
| S-27 | 完成 | #337 显式接线确认（含「灯下里新划的线和写的笔记会自动写进拾页」与调用方发布者指纹）、划线自动落独立「划线」栏（与问答分开、按卷自然序与码点升序）、改想法原位更新无重复、个人补充分离保护与删划线标「原划线已删」已通过 `NoteCaptureTests` 与 `highlights-capture.test.mjs` 验收（亮/暗双主题目检通过）。 |
| S-28 | 完成 | #337 撤回接线立即作废在途 `capture` 调用（`WIRING_ENDED`）且不再写入拾页，接线前已有旧划线与撤回重接后均在灯下主动询问一次要不要补收（确认前零静默写入）已通过 `NoteCaptureTests` 与 `highlights-capture.test.mjs` 验收。 |
| S-29 | 完成 | #337 拾页停用期间三条划线留本地待送队列（不落正文）、恢复后按原次序补送无重复，满 200 条明示且保留全部旧条不丢弃，冒写他人来源书目键被拒、读不到拾页内容且零自动发模型/零自动写记忆已通过 `NoteCaptureTests` 与 `highlights-capture.test.mjs` 验收；网站/手机同步属 `xnoetic/dengxia#95`，真实线上灯下联调与 Linux/Windows 实机未验证。 |
| S-30 | 完成 | #340　A-69 至 A-72：未登录点发布先走登录引导、试排未通过或有预检问题时「发布到灯下」禁用、拾页页面普通 `request` 调四类发布路径均被硬拒、确认弹窗展示书名/署名/卷数字数/实时分组/模型占比与原样发布须知、确认开着改一字作废重确认，已通过 `ShiyePublishTests` 与 `manuscript-publish.test.mjs` 验收（macOS arm64）。 |
| S-31 | 完成 | #340　A-73 至 A-75：发布回执（编号、版本、状态、分组、`/w/<id>`）仅存拾页并更新 `lastPublished`（不写会话轨迹）、改稿即标「发布的不是当前稿」、同稿再发幂等无重复版本、提交后与上架后断网持久化结果不明且零自动重发并先查远端再补办上架或收尾，已通过 `ShiyePublishTests` 与 `manuscript-publish.test.mjs` 验收（macOS arm64）；真实线上 `dengxia.ai`（归 `#341` / `dengxia#96`）未验证。 审查时补上「对方答复 5xx、关窗、换账户」三种情形，在 Linux x64 上跑过；Windows 未验证。 |
| S-32 | 完成 | #340　A-76、A-77：在拾页中经同一套受信确认完成改分组与撤回（弹窗明示「已经被读到的收不回。」）、按需手动刷新远端状态且打开零自动联网，已通过 `ShiyePublishTests`、`manuscript-publish.test.mjs` 与亮/暗双主题截图目检（macOS arm64）。 |
| S-33 | 完成 | D-145 写完纯文本笔记一键交给指定 Agent 转素版展示、原文逐字比对、简繁本地切换、圆点夹注弹窗与原文改动失配标明，已通过 `ShiyeNoteSubanTests` 与 `shiye-suban.test.mjs` 真实 Chromium 验收及亮/暗双主题目检（macOS arm64）；真实外部 LLM 联调与 Windows 实机未验证。 |
| S-34 | 完成 | D-145 全局缓存上次与最近使用的排印 Agent（独立配置 `shiye-suban-agents-v1.json`、最多 4 个最近 LRU、清空最近保留上次、不可用回退与 `STORAGE_PAUSED` 拒写），已通过 `ShiyeNoteSubanTests` 与 `shiye-suban.test.mjs` 跨重载真实 Chromium 验收（macOS arm64）。 |
