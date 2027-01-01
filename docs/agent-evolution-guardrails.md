# Longe Agent 演进护栏：面向 M7 与 M9 的前置防线

[默认 Agent](agent.md) · [构建顺序](build-order.md) · [旧仓模块的去留](legacy-modules.md) · [M9 总纲 #66](https://github.com/xnoetic/longe/issues/66) · [M7 复用清单 #125](https://github.com/xnoetic/longe/issues/125)

**状态：前置设计约束（未改动现有语义裁定）。** 本文在 [M7 · 用户本机 Agent](https://github.com/xnoetic/longe/milestone/7) 与 [M9 · Agent 协作与狗粮闭环](https://github.com/xnoetic/longe/milestone/9) 正式开工前，提前写死五类反退化护栏，防止 M2/M3 已经验证过的安全与诚实边界在接入外部执行者、AI 审批器、看门狗与多 Agent 协作后被稀释或放大出错。涉及修订现有规则或新增产品含义的条目，仍在落地前交由负责人裁定并记入 [项目裁定](../semantics/decisions.md)。

## 贯穿全篇的产品前提：诚实边界，不设隐形门禁

演进护栏约束的是**协议保真、验证强度与跨层可观测性**，不是背着用户偷加暗上限或违背已选权限档位的承诺：

- 用户在 [R-22](../semantics/workbench/03-rules.md) 下选定的访问模式（`计划模式` / `默认权限` / `允许编辑` / `完全访问`）必须如实兑现：不给 `允许编辑` 暗加文件数或行数上限，不给 `完全访问` 偷插未声明的命令拦截，也不因连续工具失败就强行中断用户的正常任务。
- 凡外部执行者做不到同等能力边界（例如无法转接逐次审批，或像 [#125](https://github.com/xnoetic/longe/issues/125) 记录的 Claude Code 仍加载用户级放行配置），按 [#63](https://github.com/xnoetic/longe/issues/63) 如实标为「受限」并在选择时明示，绝不伪装成等价能力。

---

## 一、M7 / M9 多层派发：防「代理的代理」失真与接缝断裂

当工作台把任务派发给外部本机执行者（Codex、Claude Code、Pi、Kimi Code）或在 M9 中由协调者拆分给多个子角色时，常见失效不是「单个子任务跑不通」，而是**意图逐层衰减**与**局部各自通过、合拢后接缝断裂**。

每次跨执行者或跨角色派发，统一协议须具备以下五项可核对支点（衔接 [#67](https://github.com/xnoetic/longe/issues/67)、[#71](https://github.com/xnoetic/longe/issues/71)、[#72](https://github.com/xnoetic/longe/issues/72)、[#232](https://github.com/xnoetic/longe/issues/232)、[#233](https://github.com/xnoetic/longe/issues/233)）：

| 支点 | 要求 | 要防的反例 |
| --- | --- | --- |
| **1. 对人可见的目标与判据简报** | 子任务或外部执行者拿到的目标、验收判据、禁止触碰范围与预算必须对用户可读、可追溯，不能埋在主 Agent 不可见的隐藏提示词里。 | 协调者口头转述任务时悄悄漏掉用户约束，出了事无从查对是谁改了口径。 |
| **2. 接缝不变量与合拢验收方** | 把一个任务拆成多块并发前，先冻结跨模块的契约/不变量，并明确合拢后的整体验证由谁负责；子块各自绿灯不自动推出整体通过。 | 模块 A 与 B 各自单测全绿，但接口字段、错误码或状态迁移口径在接缝处互相冲突。 |
| **3. 共享规范与权限口径透传** | 项目已确认的 `AGENTS.md` / `CLAUDE.md` 与当前访问模式约束须按同一口径透传给外部执行者；子进程若因自身机制无法对齐，在能力快照里显式标出受限项与原因（[#63](https://github.com/xnoetic/longe/issues/63)、[#125](https://github.com/xnoetic/longe/issues/125)）。 | Longe Agent 遵守项目规则和逐次审批，切到外部执行者后规则静默失效或默认放行命令。 |
| **4. 明确的可交接停点** | 对 M9 协作轮次（[#72](https://github.com/xnoetic/longe/issues/72)），遇预算触顶、证据矛盾或不可继续的阻塞时，停在可交接的显式状态（写明已核对事实、未决项与阻塞原因），不靠编造结论硬往下推。 | 外部执行者或子角色遇到关键未知时自行脑补默认值并宣称已完成。 |
| **5. 信息契约边与按依赖局部增量作废** | 有前后依赖的子任务须显式声明前置边与所消费的上游产出版本（[#232](https://github.com/xnoetic/longe/issues/232)、[#233](https://github.com/xnoetic/longe/issues/233)）：上游未完工时确定性拒派下游（防投机并行）；上游返工重改后仅按依赖边传递作废消费旧产物的下游结论（绑定当前候选与输入版本重验），保留无关独立分支的有效回执。 | 把串行依赖硬跑成并发投机碰撞；或上游返工后下游仍挂着针对旧输入的绿勾被合拢，抑或一处小返工推倒整队重跑。 |

---

## 二、`auto-review`（AI 审批器）的边界红线

[旧仓模块的去留](legacy-modules.md) 与 [D-40](../semantics/decisions.md) 预留了将来评估 `auto-review` 进入权限体系的可能，但现行 [执行者接口](../semantics/workbench/04-agent.md) 明确拒绝自动批准。在负责人正式裁定修订该规则前，不引入任何自动放行逻辑；即使后续立项接入，也必须死守四条硬红线：

1. **绝不替代构造级安全边界**：路径越界、保护目录、版本竞态（文件在预览后被改）、代次失效与签名校验只能由受信代码确定性判定（[#62](https://github.com/xnoetic/longe/issues/62)），AI 审批器没有绕过权。
2. **绝不替人扩权**：AI 审批器不能批准超出当前会话权限边界的操作，也不能把「仅提议/只读」升级成写入或外发。
3. **默认 fail-closed**：AI 审批器超时、报错、返回格式不合法或置信不足时，一律退回人工受信审批，绝不因异常默认放行。
4. **独立审计与显式标识**：由 AI 审批器处理的记录须在轨迹与回执中与人工批准明确区分，标明所用模型、依据与摘要，且默认关闭、须用户显式开启。

---

## 三、看门狗与门禁防「绿色仪式」：内建合成故障探针

一个连续几周全绿、从未报过红的看门狗或验收门禁，与一个已经失效、什么都不拦的门禁，在日常表面上**完全看不出区别**。

围绕 [#69](https://github.com/xnoetic/longe/issues/69)（失败回放与故障注入）、[#72](https://github.com/xnoetic/longe/issues/72)（看门狗）与本机验收门禁 `lg verify`，建立**故障探针（Synthetic Probes）**机制：

- **验收与看门狗必须能被反例撞红**：每条关键守卫（权限校验、文件版本锁、未闭合工具保护、截断标记、无进展停机、独立复核拒收坏候选）都要配至少一组刻意构造的合成故障探针。
- **探针不红即门禁故障**：在定期回归或门禁自检中注入合成反例（例如：越界路径、读写间篡改文件、漏跑验收命令却自称通过、未授权切换目的地、卡死子进程）。若探针被放过而未触发预期拦截，直接判门禁失效并阻断放行。
- **与真实运行隔离**：探针只在隔离临时副本与合成夹具上运行，不碰真实项目、不发真实付费外网请求，不污染正常会话日志。

---

## 四、防「内循环」吞噬真实产出：有效交付比度量

多 Agent 协作、看门狗、自动摘要与评估体系极易滑向「内循环」——大量步数、token 和工程精力花在自我讨论、重复重试、重拟计划和元看板上，真正交付给用户并验收通过的成果反而没有增加。

衔接 [#70](https://github.com/xnoetic/longe/issues/70) 的成本与产出对照口径：

- **直接从权威日志核算**：基于既有 `Journal` 事件统计「有效交付比」，将**经核验并被用户采纳的改动/交付**与**重试尝试、失败调用、反复重拟计划、监督与复核开销**并列呈现，不另造第二套运行日志（[#66](https://github.com/xnoetic/longe/issues/66)）。
- **只记真实成本，不自颁奖励**：对照单 Agent 与多 Agent / 异构方案时，计入全部失败重跑与人工介入时间；绝不把消息条数、待办打勾数、发现建议条数或模型自评分当作产出价值。
- **反例淘汰机制**：凡新增的协作环节、看门狗规则或复核步骤，在同样本对照中若不能提高真实通过率或降低返工成本，应当精简或撤回，避免规则与流程持续「结壳」。
- **双向误判度量（误放行与误拒并列）**：对照账本在统计漏过真缺陷（误放行）的同时，必须单列统计复核或门禁把合规候选误判打回的次数、由此空耗的请求与 token，以及迫使用户手动跳过（如点「直接交」）的次数（[#70](https://github.com/xnoetic/longe/issues/70)、[#418](https://github.com/xnoetic/longe/issues/418)），防止严苛却高误报的门禁逼用户养成习惯性跳过。

---

## 五、跨阶段平滑迁移：双轨并行、外部铅垂线与继承清单

从 M2/M3（单一 `Longe Agent`）演进到 M7（多本机执行者）与 M9（多 Agent 协作）时，底层小缺陷（如上下文截断丢规范、报错丢失、自评放水）在多层编排下会呈倍放大。演进过程遵守三条迁移纪律：

1. **双轨并行，按对照结果切换**：新执行者适配、新编排策略或新压缩方案上线前，利用 [#68](https://github.com/xnoetic/longe/issues/68) 与 [#69](https://github.com/xnoetic/longe/issues/69) 的影子运行和同题对照，与现有稳定基线并行跑同一组样本，按「真实通过率、人类介入次数、返工率、端到端耗时」对比达标后再切默认，不按日历硬切。
2. **保留独立外部铅垂线**：维护一组独立于待测 Agent 之外的代表性任务与验收夹具（执行者无权修改测试预期与计分逻辑，见 [#67](https://github.com/xnoetic/longe/issues/67)、[#68](https://github.com/xnoetic/longe/issues/68)）。每次跨越里程碑前跑一遍铅垂线复核，确保新层级没有在继承旧缺陷的同时掩盖回归。
3. **跨执行者迁移的「继承清单」**：当同一个项目工作流在 `Longe Agent`、Codex、Claude Code、Pi 或 Kimi Code 之间迁移或对照时：
   - **必须继承**：项目语义包（词表、场景、规则、验收反例）、项目裁定（`decisions.md`）、以及每条规范背后的理由（Why）；
   - **独立重建，不硬搬**：针对某单一模型或旧执行者写的提示词补丁、工具调用话术、重试微调与适配器胶水。

---

## 六、单执行者底座的配套加固（Harness 与 Loop 前置立项）

多层编排会原样放大单执行者底座的摩擦与漏检。在扩大多 Agent 图编排前，单执行者层优先补齐以下四项有界加固：

1. **默认 `Longe Agent` 契约执行闭环（[#419](https://github.com/xnoetic/longe/issues/419)）**：不给普通自由对话偷加暗门禁；仅在会话已绑定用户确认的冻结计划契约（`ActivePlan != null`）、且末次写入后漏跑或跑挂冻结验证命令时，于交卷前自动打回**至多 1 次**确定性结构化工单（遇命令审批被拒、停止或切回计划模式则直接收尾并如实出核对卡）。
2. **六辔第三版同错二次复发停手（[#418](https://github.com/xnoetic/longe/issues/418)）**：跨轮跟踪未决重错的确定性定位锚点，区分「文件改过」与「重错消掉」；同一条重错在下一轮挑错时原样未消且无 `settle_finding` 新反证的，直接按「走不动了」出交付卡交人，不空烧第三轮同质重试。
3. **状态外置：宿主权威契约与未结清账钉入检查点与续跑头（[#64](https://github.com/xnoetic/longe/issues/64)）**：单回合分段检查点与 `ActiveWorkSnapshot` / `R-59` 重放头直接由宿主零模型成本投影基底修订、冻结计划未过命令、`TurnCheck` 已改未验文件与未结重错锚点，不靠摘要模型从长聊天流里猜当前状态，且摘要文本不可覆盖权威未过结论。
4. **项目工具窄接口可恢复错误（[#420](https://github.com/xnoetic/longe/issues/420)）**：`ProjectTools` 在当前访问模式已授权可见范围内，对不存在路径附带至多 3 条有界近似候选相对路径与一步恢复指引，严守零越界存在性探测与 `R-54` 未授权容器不可区分 `(MISSING)` 红线。

---

## 与现有里程碑及 Issue 的衔接

| 护栏 | 衔接里程碑与 Issue | 开工前仍须负责人裁定的点 |
| --- | --- | --- |
| 多层派发五支点、依赖边与局部增量作废 | M7（[#125](https://github.com/xnoetic/longe/issues/125)）、M9（[#67](https://github.com/xnoetic/longe/issues/67)、[#71](https://github.com/xnoetic/longe/issues/71)、[#72](https://github.com/xnoetic/longe/issues/72)、[#232](https://github.com/xnoetic/longe/issues/232)、[#233](https://github.com/xnoetic/longe/issues/233)） | Claude Code 等外部执行者用户级配置是直接屏蔽还是按受限披露（[#125](https://github.com/xnoetic/longe/issues/125) 第三节）；`#232`/`#233` 正式合入主线裁定 |
| `auto-review` 边界红线 | M9 / 后续权限批次（[legacy-modules.md](legacy-modules.md)） | 是否修订 [执行者接口](../semantics/workbench/04-agent.md)「拒绝自动批准」及开启范围 |
| 合成故障探针 | M9（[#69](https://github.com/xnoetic/longe/issues/69)、[#72](https://github.com/xnoetic/longe/issues/72)）、`lg verify` | 无新增业务语义，随门禁与看门狗实现直接落地 |
| 有效交付比与双向误判度量 | M9（[#66](https://github.com/xnoetic/longe/issues/66)、[#70](https://github.com/xnoetic/longe/issues/70)）、六辔对照（[#418](https://github.com/xnoetic/longe/issues/418)） | 整轮预算计量单位（[#66](https://github.com/xnoetic/longe/issues/66) 待裁定 3）；六辔同题对照真实模型样本与额度授权 |
| 双轨并行、铅垂线与继承清单 | M7、M9（[#68](https://github.com/xnoetic/longe/issues/68)、[#69](https://github.com/xnoetic/longe/issues/69)、[#70](https://github.com/xnoetic/longe/issues/70)） | M9 首个真实小任务的执行与验收角色归属（[#66](https://github.com/xnoetic/longe/issues/66) 待裁定 2） |
| 单执行者底座四项配套加固 | M2 / 六辔（[#64](https://github.com/xnoetic/longe/issues/64)、[#418](https://github.com/xnoetic/longe/issues/418)、[#419](https://github.com/xnoetic/longe/issues/419)、[#420](https://github.com/xnoetic/longe/issues/420)） | `#419` 单次交卷工单生效范围（仅冻结计划轮 vs 含改后失败未复跑）；`#418` 同错二次复发直接停手细项确认 |
