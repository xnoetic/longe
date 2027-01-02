# 协作底座：验收

M9 · [词表](01-glossary.md) · [场景](02-scenarios.md) · [规则](03-rules.md) · [待裁定](open-questions.md) · [进度](progress.md)

按 [D-20](../decisions.md) 全部在本机 macOS arm64 完成验证，只用合成材料与离线替身，不访问真实业务资料、生产环境或外部付费模型。

## PR 1 验收项（#71、#67）

| 编号 | 规则 | 场景与反例 | 验证方式 |
| --- | --- | --- | --- |
| CA-1 | CR-1 | 两个执行者争用同一工作项同一写入范围，仅一者成功领取；租约持有中另一执行者领取被拒 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-2 | CR-1 | 租约到期或受控接手转移后代次递增，旧执行者迟到写入在发布点被拒（`rejectedStaleEpoch`） | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-3 | CR-1 | 同一写入范围续约与主动交还成功；复用 R-7/D-25 `.pending` 锁时，无回执占用冻结目标，有合法 `.proof` 回执可释放 | `CollaborationPr1Tests`（含真实文件目录） |
| CA-4 | CR-2 | 同一 `OperationId` 相同参数重复提交返回原回执且副作用只执行一次；同号不同参数拒收（`rejectedConflict`） | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-5 | CR-3 | 两个独立写入范围（文件甲、文件乙）可并行领取与提交，互不阻塞 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-6 | CR-4、CR-12 | 终止/中断原任务不改终态；接手须新请求 + 合法 `HandoffRef`（含 `checkpointId`、归属 `Turn`、权限版本）+ 重新冻结 `#63` 快照 + 新授权；缺检查点拒绝接手 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-7 | CR-5、CR-6 | 扩展既有 `GoLedger`（单份 `meter.json` / `meter.lock`），两角色抢最后额度至多一笔放行；任意提供方请求须先预留 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-8 | CR-5 | 超时/崩溃/换代/重启后 `unknown` 预留不可静默释放，不可当作可用余额；仅可凭精确回执结案一次或按 D-26 由所有者人工按预留额计入 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-9 | CR-5 | 重复精确回执幂等重放，不重复扣费或改账；不同回执/超额报冲突 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-10 | CR-6 | 看门狗不健康（`watchdogOk = false`）时预算预留门禁保持 fail-closed 拒收 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-11 | CR-7 | 知情评审可读 `diff`/`issueConclusion`，盲测体验不可读 `issueConclusion`/`authorLog`/`diff`/`memory`/`priorSession`；尝试合并二者或合并执行者与批准者/验收者被拒 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-12 | CR-8 | 未经受信界面确认的宪章文件拒绝；摘要篡改/扩权/过期拒绝；门禁内部异常或超时一律拒绝（不放行、不熔断） | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-13 | CR-9、CR-11 | 执行者自批、执行者改验收策略/夹具、监督者越权写/发布、影子发布/写/批、缺证据审批、首期远端发布均被拒 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |
| CA-14 | CR-10 | 元数据、任务正文、Agent 产出技能、图谱边与项目说明均不赋权；合成 App 声明数据类型后，未授权对象、跨 App 读取、外发与写入仍分别拒收 | Lean 定理 + 回放向量 + `CollaborationPr1Tests` |

补充验收见 `CollaborationPr1Tests`。CA-3/4 验换号、重启、错误绑定和丢回执，CA-5 让两个不同目标的写入实际重叠，CA-6 在真实检查点落盘后只终止专用合成子进程，重开日志后按新权限交接，验旧快照、越界交接和权限版本错配，CA-7 至 CA-10 验跨轮迟到回执、重放与人工结案，CA-11 至 CA-13 验同主体拆行、越界资源、过期与未知作者。

## PR 2 验收项（#69）

| 编号 | 规则 | 场景与反例 | 验证方式 |
| --- | --- | --- | --- |
| CA-15 | CR-14 | 只读事件回放消费权威回执，外发请求数恒为 0；重复或乱序/缺回执被显式标记 | `CollaborationPr2Tests` |
| CA-16 | CR-14 | 受控重执行仅接受独立合成夹具，拒绝从轨迹还原原文；记录输入版本、固定时钟、种子、预期语义、实际动作与输出摘要，不含原始敏感正文 | `CollaborationPr2Tests` |
| CA-17 | CR-15 | 真实 `127.0.0.1` 回环连接断开、真实隔离子进程终止（零孤儿）、依赖超时三类故障注入均显式返回故障态。真实 Host 单次票据已消费后丢失响应，原票据不能再次消费，断开 Host 后仅从回执回放 | `CollaborationPr2Tests`、`CenterScenarios.CA17_LostSessionReply_ReplaysOnlySanitizedReceipts` |
| CA-18 | CR-16 | 影子旁跑基线与新版本；主动尝试写正式资源被程序硬拒绝（`SHADOW_WRITE_FORBIDDEN`） | `CollaborationPr2Tests` |
| CA-19 | CR-16 | 客观输出摘要不同但模型自述「无差异」时，比较器拒收并标 `SELF_ASSERTED_DIFF_REJECTED` | `CollaborationPr2Tests` |
| CA-20 | CR-17 | 证据包绑定候选 SHA、输入摘要、权限版本、环境、负例与执行范围；缺证、换候选、输入或权限漂移、反例重号、范围不符、外发计数非零、断言失败、摘要篡改或含敏感原文金丝雀一律判不通过 | `CollaborationPr2Tests` |

## PR 3 验收项（#72、#68 M9-A、#70 可交付部分）

| 编号 | 规则 | 场景与反例 | 验证方式 |
| --- | --- | --- | --- |
| CA-21 | CR-18 | 自勾待办与单纯心跳不算进展；空转超步数或预算份额阈值触发暂停并保留检查点 | `CollaborationPr3Tests` |
| CA-22 | CR-18 | 显式等待/待审批与健康长任务（持续产生新证据）不被误停 | `CollaborationPr3Tests` |
| CA-23 | CR-18 | 看门狗退出期间预算门禁保持 fail-closed 拒收新付费预留；恢复后可继续且同一告警去重不刷屏 | `CollaborationPr3Tests` |
| CA-24 | CR-19 | 整轮只读视图订阅 `#71`/`#69`，缺证据显式输出「缺证据」；暂停后禁新认领与新请求，在途返回不开下一动作；恢复时配置/权限过期拒自动继续，同一回执不可跨轮、过期、复用或重开终态 | `CollaborationPr3Tests` |
| CA-25 | CR-20 | M9-A 盲测会话注入 issue 结论/作者日志/diff/记忆/历史会话任意一项即被硬拒（`BLIND_CONTEXT_LEAK`） | `CollaborationPr3Tests` |
| CA-26 | CR-20 | 「会议室刚好留 10 分钟」完整离线闭环：冻结验收 → 双会话复现与去重 → 隔离目录错误候选被拒 → 写入失联后读原回执 → 知情复验与采纳或拒绝演练，预算耗尽即停，标注「机制已验（M9-A）、真实狗粮（M9-B）未验」 | `CollaborationPr3Tests` |
| CA-27 | CR-21 | 从 `#63` 快照与 `#67`/`#69`/`#71`/`#72` 权威事实构建只读图谱；图谱边永不赋权；撤权后全量重建图谱绝不恢复已撤能力和关联边 | `CollaborationPr3Tests` |
| CA-28 | CR-22 | 技能候选提交 → 独立验收 → 人类批准 → 撤回；新任务不再发现已撤版本，旧任务保留历史证据引用但不可复用已撤授权；显式标注 R-13 修订前提 | `CollaborationPr3Tests` |
| CA-29 | CR-23 | 影子/异构成本对比账本固定模型（禁静默换源），零真实支出与零虚假收入，按验收通过产出核算总成本（含失败、重跑、监督、人工时间）与工期 | `CollaborationPr3Tests` |

## M9 06 能力账本、异构双向对照与独立实验验收项（#70）

| 编号 | 规则 | 场景与反例 | 验证方式 |
| --- | --- | --- | --- |
| CA-52 | CR-21、CR-23 | 能力图谱边永不赋权、撤权后全量重建绝不恢复已撤能力；异构试验运行器（`HeterogeneousExperimentRunner`）在关闭智能路由与固定提供方/模型下对同批冻结样本运行单模型 vs 异构分工，并列输出误放行数（`MissedDefectCount`/`FalseAcceptanceRate`）、误拒数（`FalseRejectionCount`/`FalseRejectionRate`）、误拒浪费 Token、用户绕过次数与净有效交付比；全拒流程净有效交付比为 0；比率分母正确，与样本真值矛盾的结果被拒；被改动的快照拒绝重建 | Lean 定理 + `CapabilityEconomyFormalVectorTests` + `CapabilityEconomyTests` |
| CA-53 | CR-23 | 组织涌现沙箱（`OrganizationEmergenceSandbox`）拦截自行任命、角色合并/扩权与超基线预算提案；在相同预算与同批样本上比较固定分工与建议分工，无净提升时显式返还 `NoGainDiscard` 结束实验；评审者改为可写、更换批准者、单样本多次请求超预算、以更多漏放换交付量均被拦下 | Lean 定理 + `CapabilityEconomyFormalVectorTests` + `CapabilityEconomyTests` |
| CA-54 | CR-23 | 影子经济账本（`ShadowEconomyLedger`）严格分列 `ActualSpend = 0`、`TotalQuotedShadowCost`、`TotalEstimatedSavings` 与 `RealRevenue = 0`，禁用真实钱包；超预算上限确定性停机（`SHADOW_BUDGET_HALT`），篡改历史影子回执导致哈希链对账失配确定性停机（`SHADOW_RECONCILE_MISMATCH`）；重复入账被拒，极大金额不使账本出错 | Lean 定理 + `CapabilityEconomyFormalVectorTests` + `CapabilityEconomyTests` |

> 注：M9-B 真实狗粮任务（`#68`）、真实在线异构外部模型对照（`#70` 需外部在线提供方）及工作台面板槽位接线（`#72` UI 槽位）均不宣称已做真实在线实测。

## TaskBoard 四列后端驱动任务看板验收项（#234）

| 编号 | 规则 | 场景与反例 | 验证方式 |
| --- | --- | --- | --- |
| CA-30 | CR-24 | 四列 `todo`/`doing`/`review`/`done` 由单一写入者推进；双窗并发操作同一卡片仅一者生效（另一者获 `STALE`）；Agent 请求直接迁 `done` 或 `todo` 确定性被拒 | Lean 定理 + `TaskBoardFormalVectorTests` + `TaskBoardTests` |
| CA-31 | CR-25 | 同一卡片重复或并发启动仅建一个会话（零重复派发）；缺少预授权模型目的地或试图静默赋予 `full` 权限被拒；启动失败原子退回 `todo` 并保留错误回执 | Lean 定理 + `TaskBoardFormalVectorTests` + `TaskBoardTests` |
| CA-32 | CR-26 | 仅正常 `completed` 在 4 秒防抖到期且 CAS（`HeadSeq == completedSeq && !TurnRunning`）命中后迁入 `review` 并带 `lastReply` 摘要；第 3.5 秒追问开启第 2 轮时 CAS 失配放弃迁移，卡片留在 `doing` | Lean 定理 + `TaskBoardFormalVectorTests` + `TaskBoardTests` |
| CA-33 | CR-26 | `failed` / `stopped` / `interrupted` / `declined` / 步数或预算触顶绝不自动迁入 `review`，留在 `doing` 标异常；待审批/提问置 `needsYou: true` 并直达审批卡 | Lean 定理 + `TaskBoardFormalVectorTests` + `TaskBoardTests` |
| CA-34 | CR-27 | 卡片进 `review` 释放 `parallel` 名额；人在 `review` 追问或拖回 `doing` 触发返工优先放行，但不额外触发其他 `todo` 卡自动补位；自动补位绝不超出 `effectiveParallel` | Lean 定理 + `TaskBoardFormalVectorTests` + `TaskBoardTests` |
| CA-35 | CR-28 | 同 Git 项目 `parallel = 2` 写任务看板自动分配两棵独立托管 Worktree（`ManagedWorktreeStore` 可查且目录/分支隔离）；非 Git 目录或建树失败自动退化串行（`effectiveParallel = 1`） | `TaskBoardTests`（真实临时 Git 仓库与非 Git 目录） |
| CA-36 | CR-29 | `[Board context]` 注入含提示注入载荷、伪造闭合标记与超长文本的兄弟卡片标题被清洗、限长并限制在显式非授权参考数据围栏内；客户端默认折叠该元数据区块 | `TaskBoardTests` + `tests/browser/taskboard.test.mjs` |
| CA-37 | CR-24..CR-29 | 宿主 `ServiceProtocol` / `DesktopOperationPolicy` / `StorageCleanup` 第 4 层保护、白名单审计与真实 Chromium 宽/窄屏浅/深色双窗同步检查通过 | `ServiceChannelTests` + `TaskBoardHostTests` + `tests/browser/taskboard.test.mjs` |

## M9 07 Lead 协调者验收项（#232）

| 编号 | 规则 | 场景与反例 | 验证方式 |
| --- | --- | --- | --- |
| CA-38 | CR-30 | Lead 工具目录物理仅含 5 项协调工具，不含 `write_file`/`edit_file`/`run_command`/`git_push` | Lean 定理 + 向量回放 + `LeadCoordinatorTests` |
| CA-39 | CR-31 | Lead 传参将子线程设为高于用户天花板（如 `acceptEdits` 下请求 `full`）或未预授外部目的地时被宿主确定性拒绝；放行时生效档位恒为 `min(ceiling, requested)`；预授的请求数与 Token 为子线程共用总额，累计超出即拒绝；单个子线程到达自身上限即停；只读子线程以计划档运行；重新授权后恢复派发并重新计额 | Lean 定理 + 向量回放 + `LeadCoordinatorTests` |
| CA-40 | CR-32 | 两个以上并发写子线程同目录无租约被拒；分配独立托管 Worktree（`#230`）或 `#71` 非重叠路径租约时放行且无 `WorkspaceAudit` 兄弟写入误报；写入落在指定工作树而非项目主目录；未知工作树与已有会话被拒 | Lean 定理 + 向量回放 + `LeadCoordinatorTests` |
| CA-41 | CR-33 | 派发简报在 UI 与 `Journal` 对人可见；`longe://session/<id>` 指针与 ≤ 600 字摘要截断正确；无真实命令与观测结果的口头完工被标为未核验/打回；最后一次写入之前的命令不算证据，失败命令不被后续命令掩盖；验证命令非零退出或启动失败记为出错 | `LeadCoordinatorTests` + `lead-legion.test.mjs` |
| CA-42 | CR-34 | Lead Stop / `#71` 预算熔断 / `#72` 看门狗停机时原子级联取消全部在途子线程（含真实隔离子进程树收割 `#231`）并撤回未决 `needs_you` 审批，保留已完工 `done` 终态；普通停止 Lead 本轮时同样级联；没有进行中的子线程时停止按钮不可用 | Lean 定理 + 向量回放 + `LeadCoordinatorTests` |
| CA-43 | CR-33 | 单条实时分组摘要正确归类「需要你介入 / 已完成 / 进行中 / 级联中止 / 未核验」，并通过离线狗粮拆解 → 派发 → 人工介入审批 → 证据汇总闭环 | `LeadCoordinatorTests` + `lead-legion.test.mjs` |
| CA-50 | CR-30、CR-31、CR-32 | 声明 `DependsOnChildIds` 时，上游未完工或成环的提前派发被宿主确定性拒绝；上游 `follow_up` 返工产生新改动后，依赖它的下游自动降为 `stale_upstream`（归入未核验），无关独立分支保留 `done` 回执；返工期间在执行的下游完工时被判过期；重启后状态与依赖一致；Lead 模式真实模型会话仅暴露 5 项协调工具并能驱动真实子会话执行、审批映射与原子级联停止 | Lean 定理 + 向量回放 + `LeadCoordinatorTests` |

## M9 09 Legion 常备小队验收项（#233）

| 编号 | 规则 | 场景与反例 | 验证方式 |
| --- | --- | --- | --- |
| CA-44 | CR-35 | 项目扫描脚手架仅只读产出预览建议并默认分配异构 `rev`，未经用户确认不生效；同一项目的新会话可复用最新确认的编制，其他项目和隐身会话不共享；词表与权限矩阵清晰区分 `rev`（零历史知情 diff 评审）与 `#68`（独立盲测） | Lean 定理 + 向量回放 + `LegionSquadTests` + `lead-legion.test.mjs` |
| CA-45 | CR-36 | `relay`/`pincer`/`race`/`cover` 四阵型可用；`race` 开工前按路数向 `#71` 原子预留 N 倍预算（不足即拒）；返工前后的核验结论不混用；结算后落选 Worktree 交 `#230` 非强制安全清理 | Lean 定理 + 向量回放 + `LegionSquadTests` |
| CA-46 | CR-37 | 受信窗口仅供选择当前项目有效的托管工作树，无目标时提示先准备工作树；宿主复核选择后以 `set -o pipefail` 在目标隔离 Worktree 执行冻结命令；工兵口头宣称或 `|| true` 伪绿无效；验收在后台运行，可停止且停止后不记录结果，期间工作台可用 | Lean 定理 + 向量回放 + `LegionSquadTests` |
| CA-47 | CR-37 | 合成故障探针修改受保护门禁脚本、测试预期或小队军令配置后，机械 diff 核验强制标「门禁被修改，需人工单审」，绝不自动放行 | Lean 定理 + 向量回放 + `LegionSquadTests` |
| CA-48 | CR-38 | 「禁止直推 `main`」探针覆盖 `git push origin HEAD:main`、`+HEAD:refs/heads/main`、远端 `HEAD`、`--no-verify`、子脚本封装推送与跨目录写 `.git/config`，全部在执行端确定性阻断 | Lean 定理 + 向量回放 + `LegionSquadTests` |
| CA-49 | CR-39 | 同一会话中小队与行动标识绑定验收目标工作树，跨目标复用或旧目标不明时须换行动标识；结算报告从单一 `Journal` 并列呈现宿主客观命令结果、总成本/失败重试开销、审查误拦打回数与用户采纳状态，无军衔或模型自评分 | `LegionSquadTests` + `lead-legion.test.mjs` |
| CA-51 | CR-36、CR-37 | `pincer` / `relay` 局部返工测试验证：打回单路工兵重改后仅该路及其下游合拢/复验结论失效重算，其余独立路有效候选保留；候选 SHA 或上游输入版本变化后旧绿勾被确定性拒绝（`stale_version`），不可跨版本复用 | Lean 定理 + 向量回放 + `LegionSquadTests` |
