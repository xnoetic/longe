# 拾页笔记：规则

[词表](01-glossary.md) · [场景](02-scenarios.md) · [验收](06-acceptance.md) · [Lean 模型](../../formal/Formal/ResourceGrant.lean)

| 编号 | 规则 | 待证明的性质 | 形式化 |
| --- | --- | --- | --- |
| R-1 纯页面与正式接口 | 拾页笔记为纯页面应用，不带后台工作进程（D-69、D-99），使用正式接口 `longe.resource.read@1`，不依赖 `experimental` 或开发者模式（D-64 第三点）。 | 准入判定在开发者模式关闭时放行正式接口且无后台进程。 | 否，由宿主准入单测覆盖 |
| R-2 不透明稳定编号与已保存可见 | 笔记本与笔记分别以不透明稳定编号 `bookId`、`noteId` 标识；展示名改名不改变编号；提供方只暴露已保存数据，绝不暴露未保存草稿，也不按展示名检索。 | 同名笔记本严格隔离；改名不断链。 | 否，由应用与浏览器回归覆盖 |
| R-3 单本授权与一次性回执 | 对外只读读取必须同时持有有效会话范围授权与未消费的 `#62` 一次性回执，绑定 `(sessionId, appIdentity, appGeneration, bookId, action="read", executor, interfaceId, providerDigest, snapshotId)`；回执至多消费一次，写入、跨本、跨执行者、撤权、过期或代次变更一律拒绝；结果返回时再次核验撤权与代次，迟到旧结果丢弃不交付。 | 任一绑定缺失即拒绝；已消费/已撤回/已过期永不再消费；写动作、跨本、跨执行者永远拒绝；撤权或代次变化后迟到结果永不交付；面向 Agent 的枚举永不泄露未授权容器。 | 是（`formal/Formal/ResourceGrant.lean`） |
| R-4 受信审批与撤权提示 | 单本授权申请与撤回仅经宿主受信界面（`web/authority.js`）办理，界面不认具体应用，列出真实提供方、发布者指纹、代次、目标容器稳定编号与条目数，并明示「已交给外部模型的内容无法追回」。撤权不受 `STORAGE_PAUSED` 阻塞（Host R-27）。 | 沙箱页面不能自行授权、不能直接经 `window.Longe.call` 调用 `longe.resource.read@1`、不能绕过 `listContainers` 的受信限定。 | 否，由宿主与浏览器测试覆盖 |
| R-5 生命期与内容保留 | 停用再启用保持已保存笔记本标题与正文不变，但 `appGeneration` 推进使旧会话授权与旧回执失效；卸载再重装保持内容不变、作废接线同意（D-8、Host R-33），旧会话再次总结被拒。 | 停用/卸载/重装不丢失已保存正文，且绝不继承旧授权。 | 否，由单测与浏览器端到端覆盖 |
| R-6 页面未打开边界 | 拾页无后台工作进程，已启用且已接线但页面未打开时，Host 不静默拉起它，按 Host R-31 / D-92 第四点返回 `PROVIDER_STOPPED`。 | 未打开页面时调用明确报 `PROVIDER_STOPPED`，不静默启动。 | 否，由宿主测试覆盖 |
| R-7 零泄露拒绝 | 对未授权笔记本的读取或探测统一拒绝，不返回正文、标题、条数或存在性线索，不改变任何笔记原文。 | 跨本请求不返回多余内容、不改原文。 | 是（`unauthorized_book_never_listed`）+ 集成测试 |
| R-8 双链指针与实时回放坍缩 | `longe://note/<bookId>/<noteId>` 复用 `#228` 统一双链解析内核，不建第二套解析器；`@note:` 仅枚举已授权单本，未授权 B 无论拾页开与不开统一返回不可区分的 `(MISSING)`；已授权 A 但纯页面未打开返回 `PROVIDER_STOPPED`（不静默拉起）并在 UI 提示「拾页未打开」与一键「打开」。当轮注入 `≤ 600` 字符精简卡片 + 按需只读 `resolve`；`Journal` 仅存 URI，撤权或卸载重装后后续轮次回放历史卡片实时坍缩为 `(MISSING)`。 | 复用 `Formal.References`（292 条向量）与 `Formal.ResourceGrant`（432 条向量）。 | 是（`formal/Formal/References.lean` + 集成与浏览器测试） |
