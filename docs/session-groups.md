# Longe 会话组与会话标签设计

[全局规划](global-plan.md) · [经典工作台](workbench-classic.md) · [默认 Agent](agent.md) · [设计令牌](../DESIGN.md) · [裁定记录](../semantics/decisions.md) · [工作台语义包](../semantics/workbench/02-scenarios.md) · [工作台规则](../semantics/workbench/03-rules.md)

> **文档性质**　本文记录 [D-106](../semantics/decisions.md) 定稿的工作台组织能力 **「会话组与会话标签」**（主线 `F-14`，归属 `M2`）的领域模型、存储与接口契约、界面交互、形式化先证性质及分步实施路线。所有者已明确选定三项核心边界（**1A 会话组 + 自定义标签两层配合**、**2A 每组独立首选标签 + 对话顶栏同组切换条**、**3A 同项目内允许并入未绑定项目的「对话」会话，禁止跨不同项目混组**）；其余十项工程与交互默认由 agent 代定记入 [D-106](../semantics/decisions.md)，可随时修订。当前处于语义定稿阶段，运行时代码与界面尚未改动；词表、场景、规则与验收样例以[工作台语义包](../semantics/workbench/03-rules.md)为准，进度见[工作台进度](../semantics/workbench/progress.md)。

## 1. 背景与痛点

在实际开发中，许多用户会用**多个不同的 Agent Harness 与模型分段推进同一件事情**——例如在未绑定项目的「对话」里用 Claude Code 推敲方案，在项目目录里用 pi 配合主力模型做实现，再用 Claude Code 做 Review，最后交由另一套执行者或模型做验证与收尾。

对照当前工作台实现（`web/projects.js`、`SessionCatalog.cs`、`R-12`），存在三处明显摩擦：

1. **左栏平铺且受 5 行折叠限制**：按项目分组时，属于同一件事的 4 条会话只是 4 条互不相干的平铺行；一旦同项目再开几条别的对话，早期会话便被冲散并折进「展开其余 N 个会话」，既难总览整件事又挤占可见位。
2. **缺少轻量可拆散的聚合与自定义阶段标记**：并非每个人的工作流都固定为某四步，不能硬编码流水线；用户需要的是随时可聚、随时可拆散的无损组织方式，以及一套完全自定义的标签体系。
3. **跨执行者来回切换路径过长**：多个会话聚成一组后，如果每次继续工作都要先展开分组、在一串相似标题里找当前进行到哪一步，仍会打断心流；用户需要能在一组会话里指定**首选标签**，收起态一键直达继续，打开后也能在同组不同 Agent 之间直接横跳。

同时，本能力与 M9 的自动化多 Agent 编排（Lead / TaskBoard / Legion）边界清晰：M9 解决自动派发与协作监督，本能力是**纯人工驱动、零自动派发、零隐式上下文共享**的日常会话组织与导航基础能力，覆盖全部既有执行者（Longe Agent、六辔 Agent、Codex、Claude Code、pi）并无缝承接 M7 后续接入的本机 Agent（如 Kimi Code）。

## 2. 已裁定边界与红线对照

### 2.1 所有者选定的三项核心边界（D-106）

| 维度 | 已定做法 | 否决的替代与理由 |
| --- | --- | --- |
| **分组与标签结构** | **两层配合**：会话组（`T-112`）聚拢同一件事，自定义会话标签（`T-113`）贴在单条会话上标角色/阶段；单会话也可独立贴标，拆散组后标签保留 | 纯标签驱动会导致一次性任务名与可复用角色标签混杂、标签库迅速膨胀；仅限组内标签会令单会话无法先打标且拆散即丢标 |
| **首选标签与直达** | **每组独立首选标签（`T-114`）+ 对话顶栏同组切换条**：左栏收起态显示「组名 · 首选标签」并单击直达，点左端箭头展开；展开态首选成员排首位（置顶项之后）；对话顶栏单行胶囊一键横跳与改首选 | 全局统一优先级无法适应同时推进的多件事处在不同阶段；收起态平铺全量标签胶囊在 280px 左栏会换行失掉收起意义 |
| **项目归属边界** | **同项目内分组，允许并入未绑定项目的「对话」会话，禁止跨两个不同项目混组**：未绑定会话入组后仍保持未绑定，绝不获得项目目录权限 | 严格同项目内会阻断「对话聊方案 → 项目内实现」的常见路径；任意跨项目会破坏按项目/项目树左栏结构并诱发跨目录权限误解 |

### 2.2 必须守住的既有 Longe 红线

- **零隐式共享与零扩权（`R-4`、`R-10`、`R-22`、`R-51`、`D-102`）**：同组会话保持各自独立的对话历史、草稿、附件、个人记忆、项目目录绑定、四档访问模式、模型选择与外发目的地同意。组名与标签名永不自动拼入提示词或发往外部模型/本机 Agent。
- **单写者与不可变日志保护（`R-4`、`R-12`、`D-59`）**：组织操作不修改任何会话的 `.events` 哈希链日志；跨重启与开发签名轮换随随附工作台固定分区保留。
- **宿主轮廓隐私隔离（`R-12`）**：宿主 `shell-rail-v1.json` 继续只存不透明标识（仅增存 `collapsedGroups` ID 列表），绝不写入组名、标签名、标题或路径。
- **离线可用与零干扰**：完全本机运行，不依赖网络与外部服务；从未建组、未打标的用户看到的工作台界面与此前完全一致。

## 3. 领域模型与不变量

### 3.1 核心实体

```text
SessionOrganizationCatalog（organization-v1.json）
├── version: 1
├── revision: long                    // 单调递增乐观并发版本号（orgRevision）
├── tags: SessionTag[]                // 全局自定义标签词表（最多 64 枚）
│   └── { id, name, order }           // id 为 16-64 位十六进制不透明标识；name 去空白 1-24 字、忽略大小写唯一
├── groups: SessionGroup[]            // 会话组（最多 500 组）
│   └── { id, name, preferredTagId?, pinned, createdAt, updatedAt }
├── memberships: Record<sessionId, groupId>      // 单归属：每条会话至多属于 1 个组；单组最多 50 成员
└── sessionTags: Record<sessionId, tagId[]>      // 单会话 0-5 枚标签，按用户词表顺序去重保存
```

分组的归属项目 `EffectiveWorkspace(G)` **按当前成员实时推导**（而非缓存易漂移字段）：
- 收集组 `G` 中所有存在且非损坏成员的非空 `Workspace` 集合 $W_{nonempty}(G)$。
- 按不变量 $|W_{nonempty}(G)| \le 1$：若集合为空则分组归属「对话」（`""`）；若恰含唯一元素 $W$ 则分组锚定于项目 $W$。

### 3.2 六条核心不变量

1. **单归属**：任一 `sessionId` 在 `memberships` 中至多出现一次，且引用的 `groupId` 必存在于 `groups`。
2. **单项目不变量**：对任意组 $G$，$|W_{nonempty}(G)| \le 1$ 恒成立。
   - 建组或加成员前先校验并集；若出现两个及以上不同非空工作区，拒绝并返回 `CROSS_PROJECT`。
   - 未绑定成员（`Workspace == ""`）日后经 `LinkProject` 绑定到项目 $W'$：若所在组 $G$ 已锚定于 $W \neq W'$，**项目绑定照常成功**，并在同一次持锁更新中自动将该成员从 `memberships` 移除（保留其 `sessionTags`），向调用方返回 `detachedFromGroup` 提示；若 $G$ 因此剩 0 成员则同步移除 $G$。
3. **成员准入边界**：`tutorial` 与 `broken` 会话拒绝入组与贴标（`BAD_INPUT` / `READ_ONLY`）；`archived` 会话拒绝新入组、移出（拆散组除外）或贴标/去标（`READ_ONLY`），但已有成员被归档后保留归属记录，恢复归档时自动回到原组（若原组尚未拆散）。
4. **组内成员增减与拆散语义**：
   - 移出成员后组内剩 **1 条**成员：保留该组（保留组名与 `preferredTagId`，便于用户替换成员）。
   - 移出或清理后组内剩 **0 条**成员（含已归档均无）：自动解散空组。
   - 拆散分组（`disband`）：删除 `groups` 条目及对应 `memberships`，**保留所有成员的 `sessionTags`**，客户端可用返回的撤销快照一键重建。
   - 分叉（`Fork`）：若源会话属于组 `G`，子会话在创建时默认写入 `memberships[childId] = G`（前提是不超单组 50 上限），但**不复制**父会话的 `sessionTags`、草稿、权限与外发授权。
5. **无悬空引用**：删除全局标签 `tagId` 时原子遍历移除所有 `sessionTags` 中的该 ID，并将所有 `group.preferredTagId == tagId` 置空。
6. **首选标签确定性解析**：单击收起分组时，按下列确定性规则选择目标会话：
   - 候选集 $A$ = 组内所有未归档、非损坏成员。
   - 若组设了 `preferredTagId` 且 $A_{pref} = \{s \in A \mid \text{preferredTagId} \in \text{tags}(s)\}$ 非空，则在 $A_{pref}$ 中按元组 `(busy || pending 优先, updated 降序, sessionId 字典序)` 取首项；
   - 否则若 $A$ 非空，在 $A$ 中按同一排序取首项；
   - 否则在当前筛选可见的归档成员中按同一排序取首项；全空时只展开或提示无可用会话。

## 4. 存储、接口契约与容错

### 4.1 持久化位置与保护

- **工作台目录文件**：`<workbench-sessions-v1>/organization-v1.json`，由 `AgentDesk` 共用 `Journal` 的排他锁 `writer.lock`、通过 `AtomicFile` 以 `OwnerOnly` 权限原子落盘，所有写操作经 `IStorageGate`（`STORAGE_PAUSED` 下按 `change` 拒绝）。
- **随 `D-59` 持久与前向兼容**：与随附工作台会话共享固定用户档案位置，重启与开发签名轮换后保留；文件不存在按空目录启动（`revision = 0`），旧版 Longe 忽略该文件不报错。
- **清理保护**：纳入 `StorageCleanup` 第 4 层硬保护清单，自动回收与手动清理永不删除 `organization-v1.json`。
- **损坏只读降级**：读取时若 JSON 解析失败、版本不支持、超字节上限（如 4 MiB）或违反结构不变量，不覆盖原文件、标记 `organizationBroken = true` 并在只读降级态下返回空分组/空标签，保证全部会话仍在各自项目下正常访问。
- **宿主视图偏好**：`host/Longe.Host/ShellSettings.cs` 的 `RailView` 仅新增 `IReadOnlyList<string> CollapsedGroups`（校验 16–128 位小写十六进制不透明 ID，最多 1000 项），沿用 `shell-rail-v1.json` 乐观并发。

### 4.2 `sessions@1` 通道扩展

不新增特权端口，沿用既有 `sessions@1` 服务（`ApplicationServices.cs`）：

1. **`list` 响应增量字段**：
   - 顶层追加：`orgRevision`、`organizationBroken`、`tags: [{ id, name, order }]`、`groups: [{ id, name, workspace, preferredTagId, pinned, createdAt, updatedAt, memberCount }]`。
   - 每条 `sessions[]` 行追加：`groupId: string | null`、`tagIds: string[]`、`modelLabel: string | null`（仅已知公开展示名，绝不含密钥或服务地址，供悬停提示显示）。
2. **新增组织动作（可由独立 `organization` 动词统一承载，统一校 `expectedOrgRevision`）**：

| 动作 | 参数 | 关键校验与行为 |
| --- | --- | --- |
| `createTag` | `name` | 1–24 字去空白、忽略大小写去重、≤ 64 枚 |
| `renameTag` | `tagId, name` | 忽略大小写去重，不影响引用关系 |
| `reorderTags` | `tagIds[]` | 须为当前全部标签 ID 的完整排列 |
| `deleteTag` | `tagId` | 原子移除全部会话引用并清空匹配分组的 `preferredTagId` |
| `setSessionTags` | `session, tagIds[]` | 会话非归档/非教程/非损坏；允许 `busy`；0–5 枚有效标签 |
| `createGroup` | `name, sessions[], preferredTagId?` | ≥ 1 条有效成员；单归属（已在其他组时先明确移出或单次迁入）；校 `CROSS_PROJECT`；≤ 50 成员 |
| `renameGroup` | `groupId, name` | 1–128 字无控制字符 |
| `pinGroup` | `groupId, pinned` | 控制整组在项目内置顶 |
| `setPreferredTag` | `groupId, tagId?` | 为空即清空；非空须为词表内存在标签 |
| `addToGroup` | `groupId, sessions[]` | 允许 `busy` 成员；校 `CROSS_PROJECT` 与 ≤ 50 上限；从旧组迁入时旧组若变空则解散 |
| `removeFromGroup` | `session` | 剩 1 条保组，剩 0 条自动解散；保留会话标签 |
| `disbandGroup` | `groupId` | 删除组壳与归属，保留各成员标签；返回可撤销摘要 |
| `restoreGroup` | `snapshot` | 支持拆散/移空后的一键撤销恢复（重校成员有效性、`CROSS_PROJECT` 与单归属） |
| `archiveGroup` | `groupId` | 若任一未归档成员为 `busy` 或 `orphan`，整批拒绝并返回 `BUSY` 与冲突会话列表；否则逐条归档非归档成员 |

3. **`create`（未发送同组会话）**：
   - 未发送会话仍按 `D-33` 仅在界面保留待归组意图（`pendingGroupId`、`pendingTagIds`），发首条消息（`submit`）受理成功后由 `AgentDesk` 在同一次流转中挂入目标组与标签（若此时目标组已拆散或项目冲突则静默放弃归组而不阻断消息发送，并提示用户）。
4. **`search` 扩展**：
   - 关键词匹配范围新增成员所属 `group.name` 与已贴 `tag.name`，前端左栏对命中的分组自动展开。

## 5. 界面与交互规范（对齐 `DESIGN.md`）

1. **左栏（`web/projects.js`、`web/shell.css`）**：
   - 常规无分组会话零变化；未建组、未建标签时不出现任何常驻筛选栏或空占位。
   - **收起态组行（34px）**：`[▸ 展开钮] [组名（截断）] [首选标签微胶囊] [成员数 / 冒泡状态]`。单击行主体触发 `open` 打开首选标签解析目标（遵循 `D-96`，鼠标点击焦入输入框，键盘操作留左栏）；点 `▸` 仅切换 `collapsedGroups`。
   - **展开态**：组头提供 `+`（新建同组会话）与 `···`（设首选标签 / 重命名 / 整组置顶 / 整组归档 / 拆散此组）；成员行略微内缩，按「置顶 → 含首选标签 → 其余（跟随当前排序）」排列；行内最多显 1 枚标签胶囊（280px 防溢出，多余折成 `+N` 并在 `title` 列出全部）+ D-101 Agent 图标 + 状态/时间。
   - **拖拽**：拖单条会话到已有分组头上（高亮边框）松手即入组；不同项目拖放直接拒收并提示原因。
   - **多选与筛选**：多选操作菜单新增「聚成一组…」「打标签…」；视图选项菜单新增「按标签筛选」（默认「全部」，选中单枚标签时顶部显紧凑清除条）。
2. **对话区顶部同组切换条（`apps/workbench/workbench.js`、`navigation.js`、`workbench.css`）**：
   - 仅当前会话有 `groupId` 时渲染；单行高度紧凑（不挤占正文高度），发丝底边，水平溢出平滑滚动。
   - 成员胶囊以近无彩色纸笺底 + 发丝边呈现，当前打开项采用选中底，带本组首选标签项以克制朱砂小点/细边标识，忙/待决状态以统一状态色点示警；右侧固定 `+` 与 `···`。
3. **设置与弹层（`web/settings.js`、`apps/workbench/`）**：
   - 全屏「设置 → 通用」新增「会话标签」区块，集中做新建、重命名、调序、删除与引用数展示。
   - 会话菜单「管理标签…」弹出轻量浮层（点背景或按 `Esc` 关闭），首次词表为空时底部提供 `设计`、`实现`、`Review`、`验证` 四枚一键添加建议词，点击即建，不点不生。

## 6. 形式化先证计划

按 [AGENTS.md](../AGENTS.md) 第 5 节，动代码前先在 `formal/Formal/SessionOrganization.lean` 建立状态机模型并导出穷举向量至 `formal/vectors/session-organization-vectors.json`，在真实 C# `SessionOrganization` 引擎上回放对拍，并过公理审计（仅标准公理）：

| 编号 | 待证性质 | 对应规则 |
| --- | --- | --- |
| P-1 | 任意操作序列后，每条会话至多归属一个会话组（`single_membership`） | R-56 |
| P-2 | 任意建组、入组、移出、拆散与项目绑定序列后，每组非空工作区集合基数 ≤ 1（`single_workspace_invariant`） | R-56 |
| P-3 | 跨项目建组或入组必返回 `CROSS_PROJECT` 且状态不变（`cross_project_rejected`） | R-56 |
| P-4 | 未绑定成员绑定异项目后必脱离原组且已贴标签不丢失（`rebind_other_workspace_detaches`） | R-56 |
| P-5 | 任意存在带首选标签未归档成员的组，入口解析必返回其中一条；否则必返回组内活跃成员（`preferred_tag_honored`、`preferred_target_in_group`） | R-57 |
| P-6 | 删除标签、移空解散或拆散分组后，不存在悬空 `groupId`、`tagId` 或 `preferredTagId`（`no_dangling_refs`） | R-56、R-57 |

## 7. 分步实施路线

后续按以下 4 个边界清晰的工程步骤推进（可在单个草稿 PR 内分提交完成，或按需拆分）：

1. **步骤 1 · 形式化模型与核心引擎**：落地 `formal/Formal/SessionOrganization.lean`、向量导出与 `runtime/workbench/Longe.Agent/SessionOrganization.cs` 单写者原子存储（`organization-v1.json`、`orgRevision` 并发、不变量校验与损坏只读降级）及单元测试 + 向量回放。
2. **步骤 2 · `AgentDesk` / 宿主接入与清理保护**：打通 `SessionCatalog.cs`、`AgentDesk.cs`、`StorageGate.cs`（`list` 增量、`organization` 动词、`LinkProject` 异项目离组、`Search` 扩展、`Fork` 留组、`archiveGroup` 忙拦截）、`ShellSettings.cs`（`CollapsedGroups`）与 `StorageCleanup.cs` 第 4 层保护。
3. **步骤 3 · 左栏、同组切换条与设置界面**：实现 `web/projects.js` / `shell.js` / `shell.css` / `settings.js` 的左栏分组折叠直达、冒泡、拖拽、多选建组、标签筛选与设置页管理，以及 `apps/workbench/` 的对话顶栏同组切换条、同组新建、`@` 同组置顶与标签浮层，同步更新随附工作台开发签名。
4. **步骤 4 · 端到端浏览器验收与看板结项**：补齐 `S-91` 至 `S-94` 浏览器自动化用例（含 1024×768、702×587 日夜双主题与双窗并发、损坏降级回归），在本机运行 `bash build/verify.sh` 与 `bash formal/gate/formal-gate.sh` 全部通过后更新 `progress.md` 与 `docs/board.md`。
