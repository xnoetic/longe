# 拾页笔记：验收

[词表](01-glossary.md) · [场景](02-scenarios.md) · [规则](03-rules.md)

| 编号 | 验收项 | 覆盖方式 |
| --- | --- | --- |
| A-1 | 语义包先落地：私有存储（多本笔记）、正式只读工具接口、单本授权申请与撤回规则齐全。 | 本目录与宿主/工作台语义包评审 |
| A-2 | 打开笔记不自动读给 Agent；仅在指定会话 + 单本 `bookId` + `read` 获批后总结该本，结果带来源。 | `ResourceGrantTests` + `tests/browser/shiye.test.mjs` |
| A-3 | 两本同名《山谷书店》彻底隔离，改名后原 `bookId` 不断链。 | `tests/browser/shiye.test.mjs` |
| A-4 | 跨本读取、写回本册、转交其他执行者（`liupei`）分别被拒，无多余数据返回，原文不变。 | `ResourceGrantFormalVectorTests` + `ResourceGrantTests` + `tests/browser/shiye.test.mjs` |
| A-5 | 另一窗口撤权后新读取被拒、迟到旧结果不交付；授权界面明示已交给外部模型的内容无法追回。 | `ResourceGrantTests` + `tests/browser/shiye.test.mjs` |
| A-6 | 停用再启用后标题和正文保留，Agent 须重新申请授权。 | `tests/browser/shiye.test.mjs` |
| A-7 | 卸载再本机重装后原文保留，旧会话再次总结被拒。 | `tests/browser/shiye.test.mjs` |
| A-8 | 审批复用不认应用的 `#62` 一次性回执与 `#63` 当轮冻结能力快照。 | `ResourceGrantTests` + `HarnessProtocolTests` |
| A-9 | `longe.resource.read@1` 为正式接口，受信发布者签名的拾页包在 `experimental` 为空时通过准入并正常安装（D-64 第三点）。 | `ShiyeResourceTests` |
| A-10 | 合成数据可由 `./lg data seed shiye` 预览与 `--write` 生成。 | `tests/lg.test.mjs` + 实测 |
| A-11 | 沙箱页面不能直接经 `window.Longe.call` 调用 `longe.resource.read@1`。 | `ShiyeResourceTests` |
| A-12 | `STORAGE_PAUSED` 下仍可立即撤回单本授权（Host R-27）。 | `ResourceGrantTests` |
| A-13 | `longe://note/<bookId>/<noteId>` 复用 `#228` 统一双链解析内核（C# 与 `web/references.js` 共用 `contracts/reference-parser-vectors.json`），改名后仍正常解析。 | `ReferenceProtocolTests` + `tests/references.test.mjs` + `ShiyePointerTests` |
| A-14 | 授权 A 后 `@note:` 仅列 A，同名 B 完全不可见，同项目另一会话解析 A 也返回 `(MISSING)` 且不调用提供方；随附拾页带工作进程时，窗口关着也能直接列出并解析已授权 A，未授权 B 仍是不可区分的 `(MISSING)`；旧身份纯页面提供方在页面未打开时返回 `PROVIDER_STOPPED`（UI 提示「拾页未打开」+ 一键「打开」），未授权 B 无论开与不开一律 `(MISSING)`。 | `ShiyePointerTests` + `ShiyeWorkerMigrationTests` + `tests/browser/shiye-pointers.test.mjs` |
| A-15 | 当轮注入 `≤ 600` 字符卡片并支持按需只读 `resolve`；`Journal` 仅存 URI，撤权或卸载重装后再次 `resolve` 被拒且历史 `<referenced_objects>` 摘要实时坍缩为 `(MISSING)`，拾页独立打开仍完整可读。 | `ShiyePointerTests` + `tests/browser/shiye-pointers.test.mjs` |
| A-16 | 全新安装 Longe，打开工作台以后拾页已自动装好、已建立 `longe.resource.read@1` 默认接线；卸载后任意次重启和升级都不会自己回来。 | `BundledScenarios` + `ShiyeWorkerMigrationTests` + `tests/browser/shiye.test.mjs` |
| A-17 | 从没有拾页的旧版 Longe 升上来，同样只自动装一次并建立默认接线。 | `ShiyeWorkerMigrationTests` |
| A-18 | 旧身份拾页装着两本同名《山谷书店》和一本《秋日手札》，经受信界面迁移后三本都在、原 `bookId`/`noteId` 不变、不含应用身份的旧指针 `longe://note/...` 按随附新拾页优先序仍能解析（不看启动先后）；再迁一次没有重复；编号碰撞而内容不同时两份都留；旧应用与旧内容不动，旧授权与旧接线不带过来（D-8）。 | `ShiyeWorkerMigrationTests` + `ShiyePointerTests` + `tests/browser/shiye.test.mjs` |
| A-19 | 旧文本改坏一个字符后迁移，被拦下说明并能原样导出，没有生成空笔记本。 | `ShiyeWorkerMigrationTests` + `tests/browser/shiye.test.mjs` |
| A-20 | 迁移中途杀掉进程，重开后旧内容完好，可以重来且最终结果无重复、无缺失。 | `ShiyeWorkerMigrationTests` |
| A-21 | 随附拾页写入 300,000 字长笔记（页面与工作进程每次往返 ≤ 64 KiB 分段存取），保存、重开与 R-43 导出压缩包（含 `files/` 原始文件与人可读文本）内容逐字一致；另一窗口在读取两段之间改写首尾并保存，编辑器显示完整新版，绝不混入旧段；Agent 读超过 64 KiB 笔记截断并注明。 | `ShiyeWorkerMigrationTests` + `tests/browser/shiye.test.mjs` |
| A-22 | 随附拾页停用、卸载、重装后私有目录内容完好留存，旧授权与旧接线不恢复；新拾页首次打开发现旧内容时提示一次「把旧笔记搬过来」，点「以后再说」不再弹、入口留在新拾页内。 | `ShiyeWorkerMigrationTests` + `tests/browser/shiye.test.mjs` |
| A-23 | `./lg data seed shiye` 同步更新（输出旧身份纯页面样例包、双同名合成数据与损坏样例）；`ResourceGrant` / `AppWorker` Lean 向量回放一致，`bash build/verify.sh` 通过。 | `tests/lg.test.mjs` + `formal/gate/formal-gate.sh` + `bash build/verify.sh` |
| A-24 | 语义包定稿，`Formal/Wiring.lean` 补充调用方身份性质与定理（零 `sorry`），公理审计通过且向量回放一致。 | `formal/gate/formal-gate.sh` + `WiringFormalVectorTests` |
| A-25 | 收一条带出处的问答，拾页出现以书名命名的笔记本和这一条副本（含出处与会话指针）；再点一次返回 `existing` 不重复；原会话删后笔记仍在。 | `NoteCaptureTests` + `tests/browser/note-capture.test.mjs` |
| A-26 | 两部同名的书各收一次，按不同 `sourceKey` 落在两本独立笔记本里；把其中一本改名后再收仍落回该本；一问涉及多部书落在第一条出处那部书下并保留其余出处；拾页「把这本关联到新来源」可手动换绑。 | `NoteCaptureTests` + `tests/browser/note-capture.test.mjs` |
| A-27 | 不带书的问答落在「未归类」；拾页窗口关着时照样经工作进程收得进。 | `NoteCaptureTests` + `tests/browser/note-capture.test.mjs` |
| A-28 | 测试应用自报工作台或灯下的身份（或冒写他人 `sourceKey`）去写被拒；页面与工作进程两条路径均由宿主填入真实 `callerIdentity`；答复不暴露拾页已有内容或原笔记本在不在。 | `NoteCaptureTests` + `WiringScenarios` |
| A-29 | 撤回接线或卸载拾页后点工作台入口，确认前零写入；点「接上并收进」/「装上并收进」后这一条到了且只有一条；取消则什么都没变。 | `NoteCaptureTests` + `tests/browser/note-capture.test.mjs` |
| A-30 | 无痕会话里收一条：首次点击先有「会在拾页留下这一条的副本」说明，收进拾页的那条查不出来自哪段会话（无 `sessionPointer`、内存随机去重键），会话日志与倒后镜足迹里无新痕迹；涉及未授权给拾页的其他应用材料时先弹窗写明来源应用再收。 | `NoteCaptureTests` + `NoteCaptureAgentTests` + `tests/browser/note-capture.test.mjs` |
| A-31 | Agent 工具清单不含收进笔记工具；模型输出看似调用「收进笔记」或伪造出处的文字时什么也不发生。 | `NoteCaptureAgentTests` + `NoteCaptureTests` + `tests/browser/note-capture.test.mjs` |
| A-32 | 单条超 64 KiB 拒绝并明确说明、绝不截断；用户已在拾页编辑过的条目再收绝不覆盖；`./lg data seed shiye` 补上带 `sourceKey` 的合成笔记本。 | `NoteCaptureTests` + `tests/lg.test.mjs` |
| A-33 | 写入侧语义包（词表、场景、规则 R-14/R-15、界面、工作台 R-60、应用架构 v2 第 2.1 节例外与 `docs/apps.md`）、`Formal.ResourceWrite` Lean 模型（保留 `ResourceGrant.lean` 的 `write_always_denied` 不动）、公理审计与向量回放齐备通过。 | `formal/gate/formal-gate.sh` + `ResourceWriteFormalVectorTests` |
| A-34 | 拒绝差异卡后笔记原文逐字不变且拒绝正文不留在提供方；接受后才原子落盘并更新摘要（修改与新增均通过，删除被拒）。 | `ResourceWriteTests` + `ResourceWriteHostTests` + `tests/browser/resource-write.test.mjs` |
| A-35 | Agent 提出差异卡后用户先在拾页改了同一条并保存，再点接受，写入立即作废并提示让 Agent 重读，原用户新内容完好不变。 | `ResourceWriteTests` + `ResourceWriteHostTests` + `tests/browser/resource-write.test.mjs` |
| A-36 | 只有只读授权的会话提出写入被拒；最宽访问模式（「完全访问」）下提出写入仍须用户在受信差异卡点接受；沙箱页面不能直接经 `window.Longe.call` 调用 `longe.resource.write@1`。 | `ResourceWriteTests` + `ResourceWriteHostTests` + `tests/browser/resource-write.test.mjs` |
| A-37 | 撤回写入授权后迟到提议不出差异卡、既有待决卡全部作废（`STORAGE_PAUSED` 下仍可立即撤权）；停用再启用拾页后代次变化，旧写入授权失效须重新申请。 | `ResourceWriteTests` + `ResourceWriteHostTests` + `tests/browser/resource-write.test.mjs` |
| A-38 | 落盘中途杀掉拾页工作进程或超时后，绝不自动重试、不假显示成已接受；重开核对最新摘要后如实说明磁盘上是旧文或新文；落盘内容与接受不一致算失败。 | `ResourceWriteTests` + `ResourceWriteHostTests` |
| A-39 | 模型在回复中声称「我已经改好了」而无已接受差异卡时，界面绝不显示已修改；单条超过 64 KiB 与单轮超过 10 张待决差异卡均被拒；改动超过一半时卡片默认先展示字数变化与改后全文、差异可展开。 | `ResourceWriteTests` + `ResourceWriteHostTests` + `tests/browser/resource-write.test.mjs` |
| A-40 | 每张差异卡均记入会话轨迹（提议者、目标条目、摘要、用户决定）；一张一次性落盘回执至多生效一次。 | `ResourceWriteFormalVectorTests` + `ResourceWriteTests` + `tests/browser/resource-write.test.mjs` |
| A-41 | `longe.resource.read@1` 在同一次接口结构修改中加入可选 `search` 与 `readItem` 可选码点范围输入（不出 `@2`）；`Formal.ResourceGrant` 补全搜索与分段读定理（零 `sorry`、过公理审计）且 1,240 条穷举向量回放一致。 | `formal/gate/formal-gate.sh` + `ResourceGrantFormalVectorTests` |
| A-42 | 升级后已有接线因结构摘要/范围变化仅要求重新确认一次，确认前旧授权不生效；老版本无 `search`/无范围字段的提供方仍按原方式只读，工作台不暴露 `search_resource` 且不报错；不认识字段照旧拒绝。 | `ShiyeResourceTests` + `ResourceGrantTests` |
| A-43 | 未授权容器与不存在/远端不可见容器的读、搜、探测存在性返回完全不可区分的 `(MISSING)`，未授权时不调用提供方、不泄露提供方是否启动。 | `ResourceGrantFormalVectorTests` + `ResourceGrantTests` + `ShiyeResourceTests` |
| A-44 | 拾页 300,000 字长笔记（含 CJK 扩展区代理对汉字）可按词搜索（单次最多 20 条 + `nextCursor` 续取）并按 Unicode 码点左闭右开分段完整读完，切口不断裂扩展区汉字，拼接全文摘要与整条内容摘要一致。 | `ShiyeWorkerMigrationTests` + `ResourceGrantTests` |
| A-45 | 分段读取中途条目内容变更导致整条摘要变化时，后续分段立即被拒（`DIGEST_CHANGED`），绝不把两版内容拼在一起。 | `ResourceGrantFormalVectorTests` + `ResourceGrantTests` |
| A-46 | 搜索与分段读答复带密级（公开 `Public`、受限 `Confidential`、缺省按 `Secret`）并在交付模型前核对外发授权；出处指针由 Longe 按已授权容器与返回范围拼接，忽略提供方自写指针；提供方未启动答复 `PROVIDER_STOPPED`；撤权后迟到结果不交付；停用再启用须重授权。已锁定的笔记本直接复制成书稿时保留「仅本机」。切换书稿、重开和调整权限后，页面显示与保存的密级一致。 | `ResourceGrantTests` + `ShiyeResourceTests` |
| A-47 | 灯下最小阅读应用与假服务接入 `longe.resource.read@1`（含搜索、分段读、跳转原段与远端不可见变 `(MISSING)`）。 | 待 `#334` 合并后于 `#336` 第 2 个 PR 实现并验收（当前未验证） |
| A-48 | 书稿语义包（`T-19..T-22`、`F-10`、`S-23..S-26`、`R-16..R-18`、`A-48..A-54`）定稿，`Formal.ManuscriptProvenance` Lean 模型、公理审计（零 `sorry`）、确定性向量生成与 C#（`Longe.Shiye.Worker`）+ JS（`apps/shiye/provenance.js`）双端全量向量回放一致。 | `formal/gate/formal-gate.sh` + `ManuscriptProvenanceFormalVectorTests` + `tests/shiye-provenance.test.mjs` |
| A-49 | 书稿与笔记本并列存储（书名、署名、简介、封面配色、有序分卷、每卷正文与 `lastPublished` 占位，不留每次差异历史）；从笔记本生成独立书稿副本后修改书稿，原笔记本逐字不变；R-43 导出包含书稿文件与人可读全文。 | `ShiyeManuscriptTests` + `tests/browser/manuscript.test.mjs` |
| A-50 | 补写段落接受后记为 `model`（模型写）；用户改动模型段落任一字后记为 `model_edited`（模型写经人修改）；拆成两段后两段均非 `human`；并段按 `human < model_edited < model` 取最靠近模型的一种（绝不退回 `human`）；粘贴新段按 `human` 记且界面明示「按操作记」；工作进程拒绝降级伪造。 | `ManuscriptProvenanceFormalVectorTests` + `tests/shiye-provenance.test.mjs` + `ShiyeManuscriptTests` + `tests/browser/manuscript.test.mjs` |
| A-51 | Agent 对书稿同一卷提出多处修改（含同轮多次提议改同一卷）合并为该卷一张差异卡；未接受（待决、拒绝、撤权）时书稿正文与来源零变更；接受后原人写修改段变 `model_edited`、未动人写段保持 `human`、新增段记 `model`。 | `ResourceWriteTests` + `ShiyeManuscriptTests` + `tests/browser/manuscript.test.mjs` |
| A-52 | 打开书稿与切换编辑分卷零自动模型任务、零网络请求（真实浏览器网络监听与模型回环计数均为 0）。 | `tests/browser/manuscript.test.mjs` |
| A-53 | 书稿容器无缝接入 `#336` 只读接口（`listContainers`、`listItems`、`readContainer`、Unicode 码点分段 `readItem`、`search`）与 `#338` 写入差异接口；`./lg data seed shiye` 补上书稿合成样例。 | `ShiyeManuscriptTests` + `tests/lg.test.mjs` |
| A-54 | `Formal.ManuscriptTypeset`（R-21、宿主 R-94、工作台 R-65）Lean 模型零 `sorry`、过公理审计，证明：无对应 `(书稿, 目的地, 账户)` 有效试排同意永不发请求；Agent 无该书稿写入授权永不发试排；收回同意、换账户/目的地或撤写入授权后立刻拒发；工作进程返回目录外路径、符号链接或摘要不符一律拒绝且零请求发出；试排同意永不替代发布同意；C# 真实实现全量向量回放一致。 | `formal/gate/formal-gate.sh` + `ManuscriptTypesetFormalVectorTests` |
| A-55 | 划线自动收进语义包（`T-23..T-25`、`F-11`、`S-27..S-29`、`R-19..R-20`、`A-55..A-62` 与界面第 10 节）定稿，复用 `#333` 已定好的 `longe.note.capture@1` 接口结构不变。 | 本目录评审 + `build/check-docs.py` + `board/board.py check` |
| A-56 | 灯下应用不在随附目录，宿主 R-35 不为其建立默认接线；用户在应用管理确认灯下到拾页的 `longe.note.capture@1` 接线时，确认界面清晰展示「灯下里新划的线和写的笔记会自动写进拾页」及调用方发布者与公钥指纹。 | `NoteCaptureTests` + `tests/browser/highlights-capture.test.mjs` |
| A-57 | 接线后在灯下划一条线、写一句想法，拾页对应书名笔记本下的独立「划线」一栏多一条（与问答分开、按卷号自然序与码点升序排序）；在灯下修改想法后拾页内同一条原位更新、无重复。 | `NoteCaptureTests` + `tests/browser/highlights-capture.test.mjs` |
| A-58 | 用户在拾页该条下的「个人补充」区写下自己的话并保存，随后在灯下再改想法、再删划线：拾页保留原条并清晰标注「原划线已删」，外部想法更新生效，用户自己写的话完整无损保留。 | `NoteCaptureTests` + `tests/browser/highlights-capture.test.mjs` |
| A-59 | 撤回灯下到拾页接线后，在途 `capture` 调用立即作废（`WIRING_ENDED`）且不再写入拾页；撤回后再划线拾页不再新增；接线前已有旧划线或撤回重接后，灯下主动询问一次要不要补收，用户确认前绝不静默写入，确认后补收完成。 | `NoteCaptureTests` + `tests/browser/highlights-capture.test.mjs` |
| A-60 | 拾页停用期间在灯下依次划三条线，全部留在本地待送队列（不落正文）；重新启用拾页后三条按原次序全部自动到达拾页且无重复（未收答复重送靠去重键不重复）。 | `NoteCaptureTests` + `tests/browser/highlights-capture.test.mjs` |
| A-61 | 本地待送队列满 200 条时在灯下应用界面明示队列已满且保留原有全部 200 条旧条不丢弃；灯下冒写其他应用来源书目键被拒，且经 `longe.note.capture@1` 读不到拾页任何内容。 | `NoteCaptureTests` + `tests/browser/highlights-capture.test.mjs` |
| A-62 | 划线自动推送全过程绝不触发模型调用、绝不自动写入记忆；拾页划线栏在亮/暗双主题真实 Chromium 截图排版清晰无溢出；`bash build/verify.sh` 通过。 | `tests/browser/highlights-capture.test.mjs` + `bash build/verify.sh` |
| A-63 | 建一份三卷合成书稿（含三处不合灯下格式的问题，可通过 `./lg data seed shiye --write` 幂等生成）；试排列出三处；在宿主受信界面同意一次后让工作台 Agent 使用「灯下排版」技能排版：三处以差异卡呈现，用户接受后 Agent 自动复试并通过，全过程用户只点了同意与接受；任务依据记录本次试排的格式版本。 | `ShiyeTypesetTests` + `tests/browser/manuscript-typeset.test.mjs` |
| A-64 | 未同意试排时 Agent 发不起试排并在原处给出同意按钮；收回试排同意、换账户/换目的地或撤掉该书稿写入授权后 Agent 立刻发不起试排；拾页窗口关闭时用户或授权 Agent 照常通过后台工作进程完成试排；Agent 单轮试排上限 20 次并守灯下频率上限，轨迹逐次可见且可随时停止。 | `ShiyeTypesetTests` + `ManuscriptTypesetAgentTests` + `tests/browser/manuscript-typeset.test.mjs` |
| A-65 | 恶意或故障工作进程返回指向私有目录外路径（含 `..`）、符号链接、多硬链接或摘要不符的文件时，Host 一律拒绝，本机假灯下服务抓包/请求计数为 0；正常试排完成后私有目录临时文件立即被删除。 | `ShiyeTypesetTests` + `ManuscriptTypesetFormalVectorTests` |
| A-66 | 试排通过或列出问题后，改动书稿任意一个字（正文、分卷标题或书稿头信息），旧试排结果立即标明「不是这一稿的」。 | `ShiyeTypesetTests` + `tests/browser/manuscript-typeset.test.mjs` |
| A-67 | 试排预览片段与假灯下服务阅读片段里的同一段正文逐字一致（明注对着本机假服务，真实 `dengxia.ai` 标「未验证」）；向假服务开启恶意片段模式时，拾页预览区经 `web/fragment-sanitizer.js` 白名单清洗后显示为真正的段落元素、不出现标签原文、不带远端 `id`，且零脚本执行、零 `window.Longe` 桥调用、零样式篡改。 | `tests/dengxia-mock.test.mjs` + `tests/browser/manuscript-typeset.test.mjs` |
| A-68 | 未登录灯下账户时能新建与编辑书稿但不能试排，界面与 Agent 均清晰说明缺什么并给出原处登录入口；真实浏览器网络监听证实打开书稿、切换分卷与编辑全程零外部请求、零自动模型任务；试排同意永远不能触发发布。 | `ShiyeTypesetTests` + `tests/browser/manuscript-typeset.test.mjs` |
| A-69 | 语义包（宿主 `T-102..T-104`、`F-23`、`S-91..S-92`、`R-95..R-97`、`A-159..A-163`，拾页 `T-27..T-28`、`F-12`、`S-30..S-32`、`R-23..R-24`、`A-69..A-77`，工作台 `F-18`、`S-99`、`R-66`）、Lean 模型（`Admission`、`AppNetwork`、`ExternalPublish` 零 `sorry`、过公理审计）与全量 C# 向量回放齐备通过。 | `formal/gate/formal-gate.sh` + `ExternalPublishFormalVectorTests` |
| A-70 | 未登录点「发布到灯下」先进入宿主受信登录界面；登录后预检有问题（未试排、试排未通过或改字后试排过时）时「发布到灯下」按钮不可用且宿主预检拒绝；打开已发布书稿全程零网络请求。 | `ShiyePublishTests` + `tests/browser/manuscript-publish.test.mjs` |
| A-71 | 拾页页面直接经 `window.Longe.request` 调用提交、上架、改分组、撤回任一标了「要确认」的路径均被宿主硬拒绝（`NETWORK_CONFIRMATION_REQUIRED`），假灯下服务收到请求数为 0；令牌严格由宿主盲注入，不经应用页。 | `ShiyePublishTests` + `AppNetworkTests` + `tests/browser/manuscript-publish.test.mjs` |
| A-72 | 确认界面展示书名、署名、卷数、字数、实时查得的分组（不缓存不推断）、模型写作段落数/比例（M15-14）与清单原样发布须知（未勾选不可发布）；确认界面开着时改动书稿任一字，点发布被拒（`PUBLISH_DRAFT_CHANGED`）并要求重新确认，零出站请求。 | `ShiyePublishTests` + `tests/browser/manuscript-publish.test.mjs` |
| A-73 | 发布成功后拾页本地留有回执（编号、版本、摘要、状态、分组、地址 `/w/<id>` 与日期）并更新 `lastPublished`，工作台会话轨迹不另记；确认以后改稿不影响已发版本且拾页标明「发布的不是当前稿」；同一份内容再发一次，假服务没有多出一版；整份超 1 MiB 拒绝不拆分。 | `ShiyePublishTests` + `tests/dengxia-mock.test.mjs` + `tests/browser/manuscript-publish.test.mjs` |
| A-74 | 分别在新建书稿提交后、既有书稿提交后与请求上架后断网（故障注入）：宿主记录结果不明（`PUBLISH_OUTCOME_UNKNOWN`）且绝不自动重发；对方答复 5xx、确认后关窗同样如此，换了账户时不查也不清这条记录；恢复后点「查询远端状态」先查灯下书稿/版本再决定收尾、补办第二步上架或重新确认，假服务无重复提交。 | `ShiyePublishTests` + `tests/browser/manuscript-publish.test.mjs` |
| A-75 | 已上架书稿可经宿主受信确认完成「改分组」（实时查分组）与「撤回」（确认界面写明「已经被读到的收不回」），并支持按需「刷新状态」更新退回/被撤下理由与状态；亮/暗双主题真实浏览器截图目检无重叠溢出。 | `ShiyePublishTests` + `tests/browser/manuscript-publish.test.mjs` |
| A-76 | 让工作台 Agent「帮我发布」（包括已获写入授权且已同意试排、试排通过的书稿），Agent 无发布工具也无一次性发布许可，发不出去且假灯下服务收到发布请求数为 0（M15-13）。 | `ManuscriptTypesetAgentTests` + `ShiyePublishTests` + `tests/browser/manuscript-publish.test.mjs` |
| A-77 | 对着真实 `id.xnoetic.com` 与线上灯下开放接口发布（分组内读者看得到、组外读者得到和不存在一样的页面）：本机无线上联调环境时诚实标「未验证」，归 `#341` / `dengxia#96`。 | 实机线上联调（本机标「未验证」） |
| A-78 | `vendor/suban` submodule 指向 `xnoetic/suban` 含 `Suban.Core` 与 `SubanFragmentRenderer` 的最新提交；`Longe.Host` 引用 `Suban.Core.csproj` 零警告通过编译，`PrepareBundledApp` 直接从 `vendor/suban/src/Suban/wwwroot/` 封装素版样式内联进拾页，`check-typography.py` 通过。 | `dotnet build host/Longe.slnx` + `PrepareBundledApp` + `check-typography.py` |
| A-79 | 全局排印 Agent 缓存（`lastAgentId`、最多 4 条 LRU `recentAgents`、`autoRunOnPick`）落盘于宿主 `shiye-suban-agents-v1.json`，跨笔记本、跨笔记与重启保持一致；切换 Agent、清空最近、不可用 Agent 拒绝与 `STORAGE_PAUSED` 保护全部正确。 | `ShiyeNoteSubanTests` + 浏览器回归 |
| A-80 | 在拾页写完普通纯文本笔记后一键交给指定 Agent 转为素版排版，宿主经 `SubanFragmentRenderer` 产出简/繁双版并持久化至拾页工作进程（零联网），拾页经 `fragment-sanitizer.js` 白名单展示并支持三态切换、夹注弹窗、简繁/套印/字号微调；排版稿与原文逐字比对并如实标明；同一篇不并发排印；渲染失败保留旧结果；改动原文任一字即标 `stale`；打开笔记零自动模型调用。 | `ShiyeNoteSubanTests` + `tests/fragment-sanitizer.test.mjs` + 浏览器回归 |

## 明确未覆盖（留给后续 M6 / M15 任务）

- 链接安装（替换链接指向的包、用同一链接重装）。
- 发布者真实换钥证明（D-15）。
- 第三方商店。
- 灯下网站与手机端经账户同步过来的划线（属 `xnoetic/dengxia#95`，不在 `#337` 范围）。
