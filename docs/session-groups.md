# Longe 会话组与会话标签设计

[全局规划](global-plan.md) · [经典工作台](workbench-classic.md) · [默认 Agent](agent.md) · [设计令牌](../DESIGN.md) · [裁定记录](../semantics/decisions.md) · [工作台语义包](../semantics/workbench/02-scenarios.md) · [工作台规则](../semantics/workbench/03-rules.md)

> **文档性质**　本文记录 [D-106](../semantics/decisions.md) 定稿的工作台组织能力 **「会话组与会话标签」**（主线 `F-14`，归属 `M2`，追踪 [#261](https://github.com/xnoetic/longe/issues/261)）的领域模型、存储与接口契约、界面交互、形式化先证性质及分步实施路线，并已吸收 [#261](https://github.com/xnoetic/longe/issues/261) 首轮评审的全部 8 项修订。所有者已明确裁定四项核心边界（**1A 会话组 + 自定义标签两层配合**、**2A 每组独立首选标签 + 对话顶栏同组切换条**、**3A 同项目内允许并入未绑定项目的「对话」会话，禁止跨不同项目混组**、**4A 允许同组跨未绑定/项目双向 `@` 手选摘录**）；其余十项工程与交互默认由 agent 代定记入 [D-106](../semantics/decisions.md)，可随时修订。当前已完成四步实施，涵盖 Lean 形式化先证、后端与宿主契约、左栏/顶栏/设置/独立窗界面与端到端浏览器验收；词表、场景、规则与验收样例以[工作台语义包](../semantics/workbench/03-rules.md)为准，进度见[工作台进度](../semantics/workbench/progress.md)。

## 1. 背景与痛点

在实际开发中，许多用户会用**多个不同的 Agent Harness 与模型分段推进同一件事情**——例如在未绑定项目的「对话」里用 Claude Code 推敲方案，在项目目录里用 pi 配合主力模型做实现，再用 Claude Code 做 Review，最后交由另一套执行者或模型做验证与收尾。

对照当前工作台实现（`web/projects.js`、`SessionCatalog.cs`、`R-12`），存在三处明显摩擦：

1. **左栏平铺且受 5 行折叠限制**：按项目分组时，属于同一件事的 4 条会话只是 4 条互不相干的平铺行；一旦同项目再开几条别的对话，早期会话便被冲散并折进「展开其余 N 个会话」，既难总览整件事又挤占可见位。
2. **缺少轻量可拆散的聚合与自定义阶段标记**：并非每个人的工作流都固定为某四步，不能硬编码流水线；用户需要的是随时可聚、随时可拆散的无损组织方式，以及一套完全自定义的标签体系。
3. **跨执行者来回切换路径过长**：多个会话聚成一组后，如果每次继续工作都要先展开分组、在一串相似标题里找当前进行到哪一步，仍会打断心流；用户需要能在一组会话里指定**首选标签**，收起态一键直达继续，打开后也能在同组不同 Agent 之间直接横跳。

同时，本能力与 M9 的自动化多 Agent 编排（Lead / TaskBoard / Legion）边界清晰：M9 解决自动派发与协作监督，本能力是**纯人工驱动、零自动派发、零隐式上下文共享**的日常会话组织与导航基础能力，覆盖全部既有执行者（Longe Agent、六辔 Agent、Codex、Claude Code、pi）并无缝承接 M7 后续接入的本机 Agent（如 Kimi Code）。

## 2. 已裁定边界与红线对照

### 2.1 所有者选定的四项核心边界（D-106）

| 维度 | 已定做法 | 否决的替代与理由 |
| --- | --- | --- |
| **分组与标签结构（1A）** | **两层配合**：会话组（`T-112`）聚拢同一件事，自定义会话标签（`T-113`）贴在单条会话上标角色/阶段；单会话也可独立贴标，拆散组后标签保留 | 纯标签驱动会导致一次性任务名与可复用角色标签混杂、标签库迅速膨胀；仅限组内标签会令单会话无法先打标且拆散即丢标 |
| **首选标签与直达（2A）** | **每组独立首选标签（`T-114`）+ 对话顶栏同组切换条**：左栏收起态显示「组名 · 首选标签」并单击直达，点左端箭头展开；展开态首选成员排首位（置顶项之后）；对话顶栏单行胶囊一键横跳与改首选 | 全局统一优先级无法适应同时推进的多件事处在不同阶段；收起态平铺全量标签胶囊在 280px 左栏会换行失掉收起意义 |
| **项目归属边界（3A）** | **同项目内分组，允许并入未绑定项目的「对话」会话，禁止跨两个不同项目混组**：未绑定会话入组后仍保持未绑定，绝不获得项目目录权限 | 严格同项目内会阻断「对话聊方案 → 项目内实现」的常见路径；任意跨项目会破坏按项目/项目树左栏结构并诱发跨目录权限误解 |
| **同组 `@` 摘录例外（4A）** | **允许同组跨「未绑定 / 锚定项目」双向手选摘录**（所有者未限定单向，先按双向落定，可随时收紧为「未绑定 → 项目」单向）：由后端 `Reference` 依据健康 `organization-v1.json` 放行，仅插入用户手选并发送前可见可删的原文，摘录弹窗明示当前会话目的地 | 维持仅同工作区会使最典型的「未绑定聊方案 → 项目内实现」仍需手工复制；不加后端校验与目录降级收紧则会放宽跨项目边界 |

### 2.2 必须守住的既有 Longe 红线

- **零隐式共享与零扩权（`R-4`、`R-10`、`R-22`、`R-51`、`D-102`）**：除 D-106 第 4 点明确批准的用户手动 `@` 摘录插入草稿外，同组会话保持各自独立的对话历史、草稿、附件、个人记忆、项目目录绑定、四档访问模式、模型选择与外发目的地同意。组名与标签名永不自动拼入提示词或发往外部模型/本机 Agent。用户手选摘录只带入选中文本，随草稿发送时照常受当前会话的 `R-10` / `R-51` 目的地约束；离开同一组或目录损坏降级时跨工作区引用立即失效。
- **单写者与不可变日志保护（`R-4`、`R-12`、`D-59`）**：组织操作不修改任何会话的 `.events` 哈希链日志；跨重启与开发签名轮换随随附工作台固定分区保留。
- **宿主轮廓隐私与双向兼容（`R-12`、`D-16`、`D-103`）**：宿主 `shell-rail-v1.json` 维持结构不动（避免触犯 `DevelopmentProfile.Json` 的 `UnmappedMemberHandling.Disallow` 与 `RespectRequiredConstructorParameters` 导致升级或回退读错），分组收起态独立存于增量文件 `shell-rail-groups-v1.json`，仅存不透明 ID，绝不写入组名、标签名、标题或路径。
- **离线可用与零干扰**：完全本机运行，不依赖网络与外部服务；从未建组、未打标的用户看到的工作台界面与此前完全一致。

## 3. 领域模型与不变量

### 3.1 核心实体

```text
SessionOrganizationCatalog（organization-v1.json）
├── version: 1
├── revision: long                             // 单调递增乐观并发版本号（orgRevision）
├── tags: SessionTag[]                         // 全局自定义标签词表（最多 64 枚）
│   └── { id, name, order }                    // id 为 16-64 位小写十六进制；name 去空白 1-24 字、忽略大小写唯一
├── groups: SessionGroup[]                     // 会话组（最多 500 组）
│   └── { id, name, anchoredWorkspace?, preferredTagId?, pinned, createdAt, updatedAt }
├── memberships: Record<sessionId, groupId>    // 单归属：每条正式会话至多属于 1 个组；单组最多 50 成员
├── sessionTags: Record<sessionId, tagId[]>    // 单会话 0-5 枚标签，按用户词表顺序去重保存
└── pendingIntents: Record<sessionId, { groupId, tagIds }>
                                               // 未发送空白会话的待归组与待贴标意图（刷新/重启保留，不入正式成员数）
```

**`anchoredWorkspace`（持久化锚定工作区）的设计理由**：
- 若分组归属仅靠「当前可读成员实时推导」，会在两处破功：① 组内唯一绑定项目 A 的成员暂时损坏/不可读时，组被误算为「对话」从而放进项目 B 会话；② `LinkProject` 写入 `.events` 后、写 `organization-v1.json` 前崩溃时，重启无法唯一分辨哪一条是后绑定的冲突成员。
- 因此 `SessionGroup` 持久记录 `anchoredWorkspace: string?`（不透明项目标识）：
  - 首个绑定项目 `W` 的成员入组（或现有成员绑定 `W`）时，`anchoredWorkspace` 置为 `W`。
  - 仅当组内所有已绑定项目成员**主动移出**、且剩余成员中**没有任何损坏成员**时，才将 `anchoredWorkspace` 置回 `null`（回归「对话」）。

### 3.2 七条核心不变量

1. **单归属**：任一 `sessionId` 在 `memberships` 中至多出现一次，且引用的 `groupId` 必存在于 `groups`；`pendingIntents` 中引用的 `groupId` 与 `tagIds` 亦必存在于 `groups` 与 `tags`。
2. **单项目不变量与损坏成员保护**：对任意组 $G$，其所有可读成员的非空 `Workspace` 与 `anchoredWorkspace` 并集基数至多为 1。
   - 建组或加成员前校并集；出现两个及以上不同非空工作区即拒绝并返回 `CROSS_PROJECT`。
   - 组内存在损坏/不可读成员时：若 `anchoredWorkspace == W`，只允许未绑定或同属 `W` 的会话入组；若 `anchoredWorkspace == null`（损坏成员真实工作区未知），保守拒绝任何已绑定项目的会话入组（`CROSS_PROJECT`），直至移出该损坏成员或拆散分组。
3. **跨文件写入次序与确定性对账**：
   - `LinkProject`、`Fork`、`Submit` 跨 `.events` 与 `organization-v1.json` 两个文件，持同一 `writer.lock` 防并发，但**不假设跨文件原子性**。三者一律遵守「**主日志先落盘，组织目录后更新**」：若第二次写盘失败、处于 `STORAGE_PAUSED` 或目录已只读降级，**主操作仍返回成功**（附 `organizationSyncPending` / `groupAttachSkipped` 供界面提示），绝不把已落盘的主操作报成失败。
   - 加载 `organization-v1.json`（及每次组织写操作前）对 `.events` 执行**确定性对账**：
     - 忽略已从磁盘消失的会话引用；
     - 若组 $G$ 的 `anchoredWorkspace == W != null` 且某可读成员的 `.events` 现已绑定 $W' \neq W$（典型原因为 `LinkProject` 后中断），确定性将该成员移出 `memberships`（保留 `sessionTags`），若 $G$ 归零则解散 $G$，可写时落盘更新并提示用户；
     - 若某极少数场景下 `anchoredWorkspace == null` 但存在多个不同非空工作区，按成员 `project` 事件时间最早（再按 `sessionId` 字典序）确定锚定工作区，移出其余冲突成员。
4. **成员准入、移出、拆散与分叉边界**：
   - `tutorial` 与 `broken` 会话禁止新入组与贴标；`archived` 会话禁止新入组、单条移出（拆散组除外）或贴标/去标，既有成员归档后保留归属，恢复归档自动回组（若原组仍在）。
   - 移出成员后剩 **1 条**成员时保留该组（保留组名、首选标签；无其他绑定或损坏成员时清空 `anchoredWorkspace`）；移空至 **0 条**成员（含已归档均无）时自动解散该组并清对应 `pendingIntents`。
   - 拆散分组（`disband`）删除组壳、`memberships` 与指向该组的 `pendingIntents`，**保留所有成员的 `sessionTags`**。
   - 分叉（`Fork`）：子会话 `.events` + `.head` 发布成功后，若父会话属于组 `G`、目录健康可写且 `G` 未满 50 成员，则加入 `G`（**不复制** `sessionTags`、草稿、授权与外发同意）。
5. **无悬空引用**：删除全局标签 `tagId` 时原子遍历移除 `sessionTags`、`pendingIntents[*].tagIds` 中的该 ID，并将匹配的 `group.preferredTagId` 置空。
6. **首选标签确定性解析**：单击收起分组时，按下列确定性规则选择目标会话：
   - 候选集 $A$ = 组内所有未归档、非损坏成员。
   - 若组设了 `preferredTagId` 且 $A_{pref} = \{s \in A \mid \text{preferredTagId} \in \text{tags}(s)\}$ 非空，则在 $A_{pref}$ 中按元组 `(busy || pending 优先, updated 降序, sessionId 字典序)` 取首项；
   - 否则若 $A$ 非空，在 $A$ 中按同一排序取首项；
   - 否则在当前筛选可见的归档成员中按同一排序取首项；全空时只展开或提示无可用会话。
7. **`@` 引用作用域（`reference_scope`）**：`SessionCatalog.Reference` 仅在满足既有状态限制（`source.Tutorial == current.Tutorial`、双方均非归档/非只读，且候选仅取 `ContextView.Candidates`）并且满足 `(source.Workspace == current.Workspace) || (!organizationBroken && SameGroup(source, current) && (source.Workspace == "" ^ current.Workspace == ""))` 时放行，其余一律返回 `DENIED`。

## 4. 存储、接口契约与容错

### 4.1 持久化位置、双向兼容与两类故障区分

- **工作台组织目录**：`<workbench-sessions-v1>/organization-v1.json`，由 `AgentDesk` 共用 `Journal` 排他锁 `writer.lock`、经 `AtomicFile`（`OwnerOnly`）原子落盘，所有写操作过 `IStorageGate`（`STORAGE_PAUSED` 下按 `change` 拒绝），随 `D-59` 跨重启与开发签名轮换保留，并纳入 `StorageCleanup` 第 4 层硬保护清单。
- **两类故障严格区分**：
  1. **文件自身结构损坏（`organizationBroken = true`）**：仅当 `organization-v1.json` 无法读取、JSON 解析失败、版本不支持、超 4 MiB 上限、名称/数量越界或内部存在悬空 ID 引用时进入只读降级态；绝不覆写原文件，界面明示元数据受损，全部会话仍在原项目下完整可读，且跨工作区 `@` 引用立即收紧回仅同工作区。
  2. **跨文件漂移（非损坏）**：`organization-v1.json` 结构完好但与 `.events` 的工作区/存在性出现偏差时，走 §3.2 第 3 点确定性对账自愈，不触发整体降级。
- **宿主收起态独立文件（`D-16` / `D-103` 升级与回退兼容）**：
  - 鉴于 `host/Longe.Core/DevelopmentProfile.cs` 同时启用了 `RespectRequiredConstructorParameters = true` 与 `UnmappedMemberHandling.Disallow`，不在 `shell-rail-v1.json`（`RailView`）中增减字段，确保旧版档案升级零出错、新版档案回退旧版 Host 亦零出错。
  - 在 `host/Longe.Host/ShellSettings.cs` 新增 `RailGroupSettings`，读写独立增量文件 `shell-rail-groups-v1.json`（`record RailGroupView(IReadOnlyList<string> CollapsedGroups, long Revision)`，仅允许 16–128 位小写十六进制不透明 ID、上限 1000 项），并在 `host/Longe.Host/Program.cs` 注册 `GET / POST /api/rail/groups`（沿用与 `/api/rail` 相同的回环鉴权、乐观并发与跨窗 `BroadcastChannel('rail')` 同步）。

### 4.2 `sessions@1` 通道与五处默认拒绝白名单

新增 `organization` 动词时，必须同步接入以下全部默认拒绝白名单，否则调用将被宿主或窗口桥拦截：

1. `host/Longe.Core/ApplicationServices.cs`：`Operations` 表登记 `[(false, "organization")] = "sessions@1"`；
2. `runtime/workbench/Longe.Agent/Ports/DesktopPortAdapters.cs`：`TryMap` 登记 `(false, "organization") => AgentOperationKind.SessionArchive`（纳入 `AccountDataPlane`）；
3. `runtime/workbench/Longe.Agent/StorageGate.cs`：`StorageRules.Begins` 登记 `"organization" => true`（保证 `STORAGE_PAUSED` 拦截一切组织写操作）；
4. `web/shell.js`：主窗口允许操作表（约 L1878）与写操作刷新广播表（约 L1902）均加入 `'organization'`；
5. `web/detached.js`：独立窗口允许操作表（约 L617）与活跃写操作表（约 L624）均加入 `'organization'`。

**接口增量设计**：

1. **`list` 响应增量字段**：
   - 顶层追加：`orgRevision`、`organizationBroken`、`reconciledDetachments`（若加载对账刚移出冲突成员，向前端给出一次性提示摘要）、`tags: [{ id, name, order }]`、`groups: [{ id, name, anchoredWorkspace, preferredTagId, pinned, createdAt, updatedAt }]`。
   - 每条 `sessions[]` 行追加：`groupId: string | null`、`tagIds: string[]`、`pendingGroupId: string | null`、`pendingTagIds: string[]`、`modelLabel: string | null`（仅已知公开展示名，绝不含密钥或地址）。
2. **`organization` 动词动作表（全部须校验 `expectedOrgRevision`）**：

| 动作 | 参数 | 关键校验与行为 |
| --- | --- | --- |
| `createTag` | `name` | 1–24 字去空白、忽略大小写去重、≤ 64 枚 |
| `renameTag` | `tagId, name` | 忽略大小写去重，不影响引用关系 |
| `reorderTags` | `tagIds[]` | 须为当前全部标签 ID 的完整排列 |
| `deleteTag` | `tagId` | 原子移除 `sessionTags`、`pendingIntents[*].tagIds` 引用并清空匹配分组的 `preferredTagId` |
| `setSessionTags` | `session, tagIds[]` | 会话非归档/非教程/非损坏；允许 `busy`；0–5 枚有效标签 |
| `setPendingIntent` | `session, groupId?, tagIds?` | 仅对未发送 `blank` 会话写入或清除 `pendingIntents`；校验组存在与项目兼容 |
| `createGroup` | `name, sessions[], preferredTagId?` | ≥ 1 条有效正式成员；校 `CROSS_PROJECT`、损坏成员保护与 ≤ 50 上限；设置 `anchoredWorkspace` |
| `renameGroup` | `groupId, name` | 1–128 字无控制字符 |
| `pinGroup` | `groupId, pinned` | 控制整组置顶 |
| `setPreferredTag` | `groupId, tagId?` | 为空即清空；非空须为词表内存在标签 |
| `addToGroup` | `groupId, sessions[]` | 允许 `busy` 成员；校 `CROSS_PROJECT`、损坏成员保护与 ≤ 50 上限；旧组变空则解散 |
| `removeFromGroup` | `session` | 剩 1 条保组（无其他绑定与损坏成员时清空 `anchoredWorkspace`），剩 0 条自动解散；保留会话标签 |
| `disbandGroup` | `groupId` | 删除组壳、`memberships` 与对应 `pendingIntents`，保留成员标签；返回可撤销快照 |
| `restoreGroup` | `snapshot` | 一键撤销恢复（重校成员有效性、`CROSS_PROJECT`、损坏成员保护与单归属） |
| `archiveGroup` | `groupId, members: [{ session, expected }]` | **预检零写入**：校验 `expectedOrgRevision`、成员清单与当前未归档非损坏成员完全一致、每条 `s.Seq == expected`、无任一 `busy`/`orphan`（分别报 `STALE` / `BUSY`）；预检通过后逐条归档，中途失败如实返回 `{ archived, failed, remaining }` 供安全重试；前端「撤销」仅恢复本次 `archived` 清单 |

3. **未发送会话复用、创建与 `Submit` 转正**：
   - 在分组点 `+` 新建会话时：若该组 `anchoredWorkspace == W != null`，通过既有 `projectSession` 机制默认绑定项目 `W`（不新增隐式权限；用户发送前可切回「对话」并保留在同组），并调用 `setPendingIntent` 持久记录目标 `groupId` 与可选 `tagIds`。
   - `apps/workbench/navigation.js` 的 `startSession` 复用空白会话时，匹配键扩展为 `(workspace, agent, pendingGroupId ?? '')`：不同分组、或分组与无分组之间绝不串用彼此草稿。
   - `Submit` 仅在本次请求令会话首次从 `blank` 转入首轮 `accepted`（**幂等重放不重复触发**）且 `accepted` 已落盘后，将 `pendingIntents[sessionId]` 转正为 `memberships` 与 `sessionTags` 并清除该意图；若目标组已拆散、满员、跨项目冲突或组织目录只读/写失败，`Submit` 照常成功并返回跳过原因提示。
4. **`search` 与 `reference` 扩展**：
   - `search` 匹配范围新增成员所属 `group.name` 与已贴 `tag.name`，前端左栏自动展开命中分组。
   - `reference` 按 §3.2 第 7 点校验 `reference_scope`；前端 `apps/workbench/controls.js` 同步过滤条件、同组置顶、标注对侧「未绑定项目」或项目名，并在 `chooseExcerpt` 弹窗明示当前会话目的地。

## 5. 界面与交互规范（对齐 `DESIGN.md`）

1. **左栏（`web/projects.js`、`web/shell.js`、`web/shell.css`）**：
   - 常规无分组会话零变化；未建组、未建标签时不出现任何常驻筛选栏或空占位。
   - **三种分组视图与项目移除**：
     - `按项目` / `按项目树`：组挂在 `anchoredWorkspace`（或 `''`「对话」）下与独立会话平级（项目树中子项目在前）；移出锚定项目（`ungroup`）时整组退入「对话」不拆散。
     - `单列表`：组仍保持可折叠聚拢，悬停提示标出所属项目。
   - **归档筛选与可见计数**：`hide`（默认）下全归档组隐藏、成员数只计未归档可见成员；`all` 显示全部非空组；`only` 仅显示含归档成员的组及其归档成员。
   - **排序与拖拽消歧**：
     - 自动排序（`updated` / `created`）：组按「整组或任一可见成员置顶优先，其次可见成员最新时间」排列。
     - 手动排序（`manual`）：不改动 `shell-rail-v1.json` 结构，组按组内排位最前的可见成员在 `order` 中的位置定位；拖曳组头将其成员作为连续块重排。
     - 拖曳外部会话经过组头**中部 60%**高亮组头为「加入此会话组」（`data-drop="into"`）；经过**上下 20% 边缘**显示发丝插入线做手动排序（`data-drop="before"/"after"`）；组内成员互拖仅作组内排序。
   - **收起态（34px）与展开态**：收起态一行显示 `[▸] [组名] [首选标签] [可见数 / 冒泡状态]`，计为 5 行折叠配额的 1 项，含 `busy`/`pending`/`finished`/当前打开成员时整组免折叠；单击行主体按 `D-96` 焦点规则直达首选解析目标，点 `▸` 切换 `collapsedGroups`。展开态成员按「置顶 → 首选标签 → 其余」排列，280px 内最多展示 1 枚主标签配 `+N`、Agent 图标与状态/时间。
   - **多选与筛选**：多选菜单新增「聚成一组…」「打标签…」；视图选项新增「按标签筛选」（默认「全部」，选中时自动展开命中组并仅列匹配成员）。
2. **对话区顶部同组切换条（`apps/workbench/workbench.js`、`navigation.js`、`workbench.css`）**：
   - 仅当前会话有 `groupId` 时渲染，单行发丝底边、横向平滑滚动（兼容 `702×587` 紧凑窗与主/独立双窗）。
   - 胶囊采用近无彩色纸笺底 + 发丝边，首选标签带克制朱砂标识，忙/待决带状态点，末端固定 `+` 与 `···`。
3. **设置与弹层（`web/settings.js`、`apps/workbench/controls.js`）**：
   - 全屏「设置 → 通用」新增「会话标签」管理区（新建、重命名、调序、删除与引用计数）。切换分类或关闭设置后，标签名草稿在本窗保留到刷新。另一扇窗口改了同一枚标签的名字时，显示最新名称、保留输入，保存前请用户核对并确认。确认针对当时看到的版本，版本过期则重新核对。
   - 会话菜单「管理标签…」弹出轻量浮层（点背景或按 `Esc` 关闭），首次词表为空时底部提供 `设计`、`实现`、`Review`、`验证` 四枚一键建议词。

## 6. 形式化先证计划

按 [AGENTS.md](../AGENTS.md) 第 5 节，动代码前先在 `formal/Formal/SessionOrganization.lean` 建立状态机模型（含「第一步 `.events` 写入完成、第二步组织目录未落盘」的中间态与确定性 `reconcile`）并导出穷举向量至 `formal/vectors/session-organization-vectors.json`，在真实 C# `SessionOrganization` 引擎上回放对拍并过公理审计（仅标准公理）：

| 编号 | 待证性质 | 对应规则 |
| --- | --- | --- |
| P-1 | 任意操作序列后，每条会话至多归属一个会话组（`single_membership`） | R-56 |
| P-2 | 任意建组、入组、移出、拆散与项目绑定序列保持单项目不变量；跨文件崩溃中间态经确定性对账必恢复单项目不变量且保留标签（`single_workspace_invariant`、`reconcile_restores_single_workspace`） | R-56、R-58 |
| P-3 | 跨项目建组/入组及损坏成员致锚定未明时加项目会话必返回 `CROSS_PROJECT` 且状态不变（`cross_project_rejected`） | R-56 |
| P-4 | 未绑定成员绑定异项目后必脱离原组且已贴标签不丢失（`rebind_other_workspace_detaches`） | R-56 |
| P-5 | 任意存在带首选标签未归档成员的组，入口解析必返回其中一条；否则必返回组内活跃成员（`preferred_tag_honored`、`preferred_target_in_group`） | R-57 |
| P-6 | 删除标签、移空解散或拆散分组后，不存在悬空 `groupId`、`tagId`、`preferredTagId` 或 `pendingIntents` 引用（`no_dangling_refs`） | R-56、R-57、R-58 |
| P-7 | 分组操作绝不改写授权与历史；`@` 引用放行当且仅当满足既有会话状态限制且工作区相同或目录健康时同组且恰有一方未绑定（`organization_preserves_isolation`、`reference_scope`） | R-56 |

## 7. 分步实施路线

后续按以下 4 个边界清晰的工程步骤推进（对应 [#261](https://github.com/xnoetic/longe/issues/261)）：

1. **步骤 1 · 形式化先证与核心目录引擎**：落地 `formal/Formal/SessionOrganization.lean`（含崩溃中间态、对账与 `reference_scope`）、向量导出与 `runtime/workbench/Longe.Agent/SessionOrganization.cs` 单写者原子存储（`organization-v1.json`、`anchoredWorkspace`、`pendingIntents`、`orgRevision` 并发、确定性对账与损坏只读降级）及单元测试 + 故障注入测试 + 向量回放。
2. **步骤 2 · `AgentDesk`、宿主设置、五处白名单与清理保护**：
   - 打通 `SessionCatalog.cs`、`AgentDesk.cs`、`StorageGate.cs`、`ApplicationServices.cs`、`DesktopPortAdapters.cs`（`list` 增量、`organization` 动词、`Reference` 同组跨未绑定/项目校验、`LinkProject`/`Fork`/`Submit` 主先次后与幂等转正、`Search` 扩展、`archiveGroup` 逐成员 `expected` 与部分失败清单）。
   - 在 `ShellSettings.cs` 与 `Program.cs` 新增独立 `shell-rail-groups-v1.json` 及 `/api/rail/groups`（附旧版 `shell-rail-v1.json` 升级与回退测试）；在 `StorageCleanup.cs` 第 4 层硬保护 `organization-v1.json`。
3. **步骤 3 · 左栏、对话顶栏同组切换条与设置界面**：实现 `web/projects.js`、`web/shell.js`、`web/detached.js`、`web/shell.css`、`web/settings.js`（补齐主/独立窗两处 `organization` 白名单、三视图与归档筛选、手动排序与拖拽消歧、设置页管理）以及 `apps/workbench/workbench.js`、`navigation.js`、`controls.js`、`workbench.css`（顶栏同组切换条、按 `(workspace, agent, pendingGroupId)` 隔离的空白会话复用、`@` 双向同组摘录与目的地提示、轻量标签弹层），同步更新随附工作台开发签名。
4. **步骤 4 · 端到端浏览器验收与看板结项**：补齐 `S-91` 至 `S-94` 浏览器自动化用例（含 1024×768 / 702×587 日夜双主题、主窗口与独立窗口双路径、双窗并发 `STALE`、跨文件崩溃故障注入、损坏降级与 `STORAGE_PAUSED`），在本机运行 `bash formal/gate/formal-gate.sh` 与 `bash build/verify.sh` 全部通过后更新 `progress.md` 与 `docs/board.md`。
