# Alma 的借鉴来源台账、复看基线与许可边界

[任务 #281](https://github.com/xnoetic/longe/issues/281) · [基线清单](../tests/alma/baselines.json) · [复看脚本](../build/review-alma.py) · [第三方许可声明](../THIRD-PARTY-NOTICES.md) · [工作台对照](workbench-reference.md) · [项目裁定](../semantics/decisions.md)

本页仿照 [docs/workbench-reference.md](workbench-reference.md) 的体例，为 Longe 借鉴 [yetone/alma](https://github.com/yetone/alma)（MIT）的全部规划与实现票（`#224`–`#247`、`#261`、`#273`–`#282`）建立可机检的来源台账、复看基线、刻意排除边界与许可署名规则。本页属于工程台账，不产生产品语义，不改动已开出的原始 issue。

## 哪一版对哪一版

| 来源 | 快照 | 用途与核对事实 |
| --- | --- | --- |
| Longe 主干 | [a123a7d2](https://github.com/xnoetic/longe/commit/a123a7d2c09393cac2d3f3a808ce35768940fd60) | 同步本台账时的 `main` 主干快照；该批次中 [#224](https://github.com/xnoetic/longe/issues/224)、[#225](https://github.com/xnoetic/longe/issues/225)、[#226](https://github.com/xnoetic/longe/issues/226)、[#227](https://github.com/xnoetic/longe/issues/227)（PR #250、PR #251）以及 [#236](https://github.com/xnoetic/longe/issues/236)、[#244](https://github.com/xnoetic/longe/issues/244)、[#228](https://github.com/xnoetic/longe/issues/228)、[#229](https://github.com/xnoetic/longe/issues/229)、[#230](https://github.com/xnoetic/longe/issues/230)、[#231](https://github.com/xnoetic/longe/issues/231)、[#235](https://github.com/xnoetic/longe/issues/235)、[#237](https://github.com/xnoetic/longe/issues/237)、[#239](https://github.com/xnoetic/longe/issues/239)、[#242](https://github.com/xnoetic/longe/issues/242)、[#243](https://github.com/xnoetic/longe/issues/243) 已合入 `main`（均经核对为「只借思路」独立实现，无逐字移植文件），其余借鉴票的进度见下表。 |
| Alma 初始钉版 | [e5e84ba5](https://github.com/yetone/alma/tree/e5e84ba580b0196df01ff47992bf2cacbb267dd1) | `2026-12-25`（MIT）。初始批次 `#224`–`#247` 撰票时的上游钉版。 |
| Alma 复看基线 | [5e3ffa42](https://github.com/yetone/alma/tree/5e3ffa4251efebffe32a1e52a1af7836df50fbcd) | `2026-12-26`（MIT，较初始钉版前进 303 个提交）。新批次 `#273`–`#282` 与本台账的当前锁定锚点；根 [`LICENSE`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/LICENSE) blob 为 `f5a50156ae763f959f5ade367cc5fc746f9b2631`。 |

从初始钉版 `e5e84ba5` 到复看基线 `5e3ffa42` 的真实漂移已核实如下（`tests/alma/baselines.json` 逐文件记录了 `initialPinBlob` 与当前 `blob`）：

- **已有条目发生内容变化（5 份）**：`electron/turn-skill-gate.ts`、`docs/lead.md`、`server-go/internal/support/defense.go`、`server-go/internal/turns/dsml.go`、`server-go/internal/turns/runner.go`。
- **钉版后新增并进入新票范围（4 份）**：`electron/refusedParamsFallback.ts`、`electron/refusedParamsFallback.test.ts`、`postmortem/569-a-gateway-refused-what-alma-added.md`（将 `#227` 的 `cache_control` 单点回退泛化为通用被拒字段回退，见 `#282`）与 `postmortem/588-image-sent-while-replying-never-reaches-the-model.md`（插话带图反例，见 `#278`）。

## 完整对照表

下表与 [tests/alma/baselines.json](../tests/alma/baselines.json) 保持逐项一一对应（共 61 份上游文件，覆盖 13 个监视目录），并由 `python3 -B build/review-alma.py --check` 离线核对路径、完整 40 位 SHA 永久链接、blob 摘要与借法分档。借法严格分为三档：**只借思路**、**移植测试向量**、**移植代码或正则**；后两档触发 MIT 文件头署名与 `THIRD-PARTY-NOTICES.md` 登记义务。

| Longe 票号 | Alma 路径（永久链接） | Blob 摘要 | 借法 | 当前状态 |
| --- | --- | --- | --- | --- |
| [#224](https://github.com/xnoetic/longe/issues/224)、[#235](https://github.com/xnoetic/longe/issues/235) | [`electron/active-work.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/active-work.ts) | `18d24ddb8f0135c4e0a72dd678242ab5a213b5a5` | 只借思路 | 已合入 main（PR #250，仅借思路；#235 已由 PR #268 复用于 Worker） |
| [#224](https://github.com/xnoetic/longe/issues/224) | [`electron/compaction-checkpoint.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/compaction-checkpoint.ts) | `10a115920629f98aa4eab9e1a093cb830b789300` | 只借思路 | 已合入 main（PR #250，仅借思路，无移植文件） |
| [#224](https://github.com/xnoetic/longe/issues/224)、[#235](https://github.com/xnoetic/longe/issues/235) | [`server-go/internal/compaction/testdata/active_work_vectors.json`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/compaction/testdata/active_work_vectors.json) | `50c2fbe90dd86e1818ddd1a094cb362b1239f63c` | 只借思路 | 已合入 main（PR #250；Longe 独立编写 18 组原生向量，未逐字移植；#235 已由 PR #268 复用） |
| [#225](https://github.com/xnoetic/longe/issues/225) | [`docs/rearview-design.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/docs/rearview-design.md) | `7374cd5dd13656a966f1aede701ccfa0d8d10fe0` | 只借思路 | 已合入 main（PR #251，仅借思路，无移植文件） |
| [#225](https://github.com/xnoetic/longe/issues/225) | [`electron/rearview.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/rearview.ts) | `5effcf73d42e220b425f86a8ec296e20d84c4325` | 只借思路 | 已合入 main（PR #251，仅借思路，无移植文件） |
| [#226](https://github.com/xnoetic/longe/issues/226)、[#235](https://github.com/xnoetic/longe/issues/235) | [`shared/lib/threadStateLedger.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/shared/lib/threadStateLedger.ts) | `058ba6afe0e21c9ea024ac149095bf2fd8a43d2f` | 只借思路 | 已合入 main（PR #250，仅借思路；#235 已由 PR #268 复用于 Worker） |
| [#226](https://github.com/xnoetic/longe/issues/226) | [`postmortem/011-thread-state-snapshot-clobber.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/postmortem/011-thread-state-snapshot-clobber.md) | `04eb999386691e5fc3e19c3d4744e6dc2a54371d` | 只借思路 | 已合入 main（PR #250，仅借思路参考） |
| [#226](https://github.com/xnoetic/longe/issues/226) | [`postmortem/012-ambiguous-broadcast-semantics.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/postmortem/012-ambiguous-broadcast-semantics.md) | `fb400eb61160aa503a55501e90ea61dfba9e07f4` | 只借思路 | 已合入 main（PR #250，仅借思路参考） |
| [#226](https://github.com/xnoetic/longe/issues/226) | [`postmortem/364-sent-bubble-floats-in-twice.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/postmortem/364-sent-bubble-floats-in-twice.md) | `a333408fb1f8c18431d4754e15b3d84657934453` | 只借思路 | 已合入 main（PR #250，仅借思路参考） |
| [#227](https://github.com/xnoetic/longe/issues/227)、[#235](https://github.com/xnoetic/longe/issues/235)、[#281](https://github.com/xnoetic/longe/issues/281)、[#282](https://github.com/xnoetic/longe/issues/282) | [`electron/cacheControlFallback.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/cacheControlFallback.ts) | `c7651f3860b4e110e08e278f25ff9ab7a72b6e2d` | 只借思路 | 已合入 main（PR #250，仅借思路；#235 已由 PR #268 复用，#282 泛化实现中，PR #293） |
| [#227](https://github.com/xnoetic/longe/issues/227)、[#235](https://github.com/xnoetic/longe/issues/235) | [`electron/turn-tool-gate.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/turn-tool-gate.ts) | `8582a69cf067d7a8333fd96f491f99f265ff3145` | 只借思路 | 已合入 main（PR #250，仅借思路；#235 已由 PR #268 复用于 Worker） |
| [#227](https://github.com/xnoetic/longe/issues/227) | [`electron/turn-skill-gate.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/turn-skill-gate.ts) | `d240e1281093e3f4cdac5f571028a6f60467d2f6` | 只借思路 | 已合入 main（PR #250，仅借思路，复看时上游已更新且不抄 load_skill） |
| [#228](https://github.com/xnoetic/longe/issues/228)、[#229](https://github.com/xnoetic/longe/issues/229) | [`shared/lib/references/core.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/shared/lib/references/core.ts) | `764128f6efbd7dbadd6082b8e1be0a1122d85dcf` | 只借思路 | 已合入 main（PR #253、PR #269，仅借思路，无移植文件） |
| [#228](https://github.com/xnoetic/longe/issues/228)、[#229](https://github.com/xnoetic/longe/issues/229) | [`electron/references/context.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/references/context.ts) | `4ac111ab51ab6087af2e86a408c1d47508b0cd09` | 只借思路 | 已合入 main（PR #253、PR #269，仅借思路，无移植文件） |
| [#230](https://github.com/xnoetic/longe/issues/230) | [`electron/worktree-auto-cleanup.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/worktree-auto-cleanup.ts) | `ff4bfb4803134c2846d9c570e295beb01f2de202` | 只借思路 | 已合入 main（PR #249，仅借思路，无移植文件） |
| [#231](https://github.com/xnoetic/longe/issues/231) | [`electron/acp-turn-processes.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/acp-turn-processes.ts) | `914ee3619ff40a06aa5e22724488dafaa6f262ae` | 只借思路 | 已合入 main（PR #249，仅借思路，无移植文件） |
| [#231](https://github.com/xnoetic/longe/issues/231) | [`electron/acp-replay-budget.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/acp-replay-budget.ts) | `6d56de63a8dc7bbddc49578142ea18a8dc6208fa` | 只借思路 | 已合入 main（PR #249，仅借思路，无移植文件） |
| [#231](https://github.com/xnoetic/longe/issues/231) | [`electron/acp-compact-guard.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/acp-compact-guard.ts) | `cc68c3caa2606c821b5eb6da2250acf0ed49dab3` | 只借思路 | 已合入 main（PR #249，仅借思路，无移植文件） |
| [#231](https://github.com/xnoetic/longe/issues/231) | [`electron/acp-turn-guard.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/acp-turn-guard.ts) | `4196b56de1e131721176c46a5060481d1e2253fa` | 只借思路 | 已合入 main（PR #249，仅借思路，无移植文件） |
| [#232](https://github.com/xnoetic/longe/issues/232) | [`docs/lead.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/docs/lead.md) | `704f2b98acd9cb67a768ebd8c941246ab1f8fa31` | 只借思路 | 实现中（PR #313；复看时上游已更新） |
| [#233](https://github.com/xnoetic/longe/issues/233) | [`docs/legion.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/docs/legion.md) | `0d6742c4eb5f43d7ae16eb355c1129ad911174d4` | 只借思路 | 实现中（PR #313） |
| [#234](https://github.com/xnoetic/longe/issues/234) | [`docs/board.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/docs/board.md) | `9557e704ffe5f9c8209cfed7361c640eef6039d4` | 只借思路 | 实现中（PR #314） |
| [#236](https://github.com/xnoetic/longe/issues/236) | [`docs/perf/baseline-639fe6a95.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/docs/perf/baseline-639fe6a95.md) | `29e47b7ead2f15c509d0d2c353d6909ba58ff219` | 只借思路 | 已合入（仅借思路，无移植文件） |
| [#237](https://github.com/xnoetic/longe/issues/237)、[#243](https://github.com/xnoetic/longe/issues/243) | [`electron/support/defense.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/support/defense.ts) | `8f643563dec68da2ea1731fad28fe511e3c62632` | 只借思路 | 已合入 main（PR #252、PR #260，仅借思路；正则未见逐字移植，筛查函数名与 terminate/warn 分级沿用上游叫法） |
| [#237](https://github.com/xnoetic/longe/issues/237) | [`server-go/internal/support/defense.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/support/defense.go) | `87b4d6b1048239449c56cc58885fb7c6d1fb9e9a` | 只借思路 | 已合入 main（PR #252，仅借思路；正则未见逐字移植，筛查函数名与 terminate/warn 分级沿用上游叫法） |
| [#239](https://github.com/xnoetic/longe/issues/239) | [`server-go/contract/ROUTES.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/contract/ROUTES.md) | `319f969a7d762c7a1f742a6564b07c1f44aeb3ea` | 只借思路 | 第一阶段已合入 main（PR #258，仅借思路，无移植文件） |
| [#242](https://github.com/xnoetic/longe/issues/242)、[#243](https://github.com/xnoetic/longe/issues/243) | [`docs/team-workspace-design.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/docs/team-workspace-design.md) | `705657c170dd1c3a6fae066ab3f94a2f6309ac47` | 只借思路 | 已合入 main（PR #256、PR #260，仅借思路，无移植文件） |
| [#244](https://github.com/xnoetic/longe/issues/244) | [`server-go/internal/relaye2e/crypto.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/relaye2e/crypto.go) | `fd5c6073ab942e17ccdf4578e23e4cecbe76f9c2` | 只借思路 | 已合入（仅借思路，Longe 独立重写并加固） |
| [#244](https://github.com/xnoetic/longe/issues/244) | [`server-go/internal/relaye2e/frames.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/relaye2e/frames.go) | `00ea73fd89c7f1e0941edd0f939a78ee3d02a100` | 只借思路 | 已合入（仅借思路，Longe 独立重写并加固） |
| [#244](https://github.com/xnoetic/longe/issues/244) | [`server-go/internal/relaye2e/session.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/relaye2e/session.go) | `db0cbd69ea7e7b40cefdbbd7bd822c4a3fe2794b` | 只借思路 | 已合入（仅借思路，Longe 独立重写并加固） |
| [#244](https://github.com/xnoetic/longe/issues/244) | [`server-go/internal/relaye2e/compress_test.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/relaye2e/compress_test.go) | `6c283962c8a1c03322051293d3205813c20d1b88` | 只借思路 | 已合入（仅借思路，Longe 独立重写并加固） |
| [#273](https://github.com/xnoetic/longe/issues/273) | [`electron/repeatedToolCall.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/repeatedToolCall.ts) | `df113860ae6034d4cf5b3a0359b0db072be5415a` | 只借思路 | 实现中（PR #295） |
| [#273](https://github.com/xnoetic/longe/issues/273) | [`electron/reasoningLoop.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/reasoningLoop.ts) | `e0fbb9a181e62755dd5e35adb2ab8c4f2b7b1f18` | 只借思路 | 实现中（PR #295） |
| [#273](https://github.com/xnoetic/longe/issues/273) | [`electron/runaway-tool-input.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/runaway-tool-input.ts) | `e4fe2491f532dd7874ff55d2194346f75bc3f2f4` | 只借思路 | 实现中（PR #295） |
| [#273](https://github.com/xnoetic/longe/issues/273) | [`electron/cutOffStreak.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/cutOffStreak.ts) | `1b21c26c85563cdbb1141c37ab57cd99c524de52` | 只借思路 | 不采纳（见「刻意没抄的部分」） |
| [#273](https://github.com/xnoetic/longe/issues/273) | [`server-go/internal/turns/repeatcall.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/turns/repeatcall.go) | `52fe22800c4da507687ec6dc9f240bef29e5b7e4` | 只借思路 | 实现中（PR #295） |
| [#273](https://github.com/xnoetic/longe/issues/273) | [`server-go/internal/turns/reasoningloop.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/turns/reasoningloop.go) | `15ffc596d0f54332da7178f340ed6a56ff8fda88` | 只借思路 | 实现中（PR #295） |
| [#273](https://github.com/xnoetic/longe/issues/273) | [`server-go/internal/turns/runaway.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/turns/runaway.go) | `e8b4bffd047929cc7ce39263d154ee6cce1b06ad` | 只借思路 | 实现中（PR #295） |
| [#274](https://github.com/xnoetic/longe/issues/274) | [`electron/stream-inactivity.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/stream-inactivity.ts) | `3860bf2e9a3c3ff8e9934f07f64fdd203d9f893e` | 只借思路 | 实现中（PR #295） |
| [#274](https://github.com/xnoetic/longe/issues/274) | [`electron/stream-idle-timeout.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/stream-idle-timeout.ts) | `818d8eee98b6fb45d50a1dc6d7d734b32b59d8d1` | 只借思路 | 实现中（PR #295） |
| [#274](https://github.com/xnoetic/longe/issues/274) | [`electron/eventLoopLag.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/eventLoopLag.ts) | `703f60e0f5f40b53372f124c6640eb60481d3077` | 只借思路 | 实现中（PR #295） |
| [#275](https://github.com/xnoetic/longe/issues/275) | [`electron/retry-classify.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/retry-classify.ts) | `68e10ccc1225a2006990ea64de902a5a356dc72d` | 移植代码或正则 | 实现中（PR #295；落地移植词表/正则时须署名） |
| [#275](https://github.com/xnoetic/longe/issues/275) | [`electron/retry-classify.test.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/retry-classify.test.ts) | `d75cecf1b207c121f4e001591b48acee9cba8202` | 移植测试向量 | 实现中（PR #295；落地移植测试向量时须署名） |
| [#275](https://github.com/xnoetic/longe/issues/275) | [`electron/scheduledSend.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/scheduledSend.ts) | `be7cf685a59e8f2675e7ed029af2e3030851711f` | 只借思路 | 不采纳（见「刻意没抄的部分」） |
| [#276](https://github.com/xnoetic/longe/issues/276) | [`electron/dsml-tool-calls.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/dsml-tool-calls.ts) | `cdd240c936306fc93083c66f04b7e0702288888a` | 移植代码或正则 | PR #294 已登记识别逻辑和测试向量 |
| [#276](https://github.com/xnoetic/longe/issues/276) | [`electron/dsml-tool-calls.test.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/dsml-tool-calls.test.ts) | `266b4366335add14e33dea6da4a3b181c8cd1b83` | 移植测试向量 | 实现中（PR #294；落地移植测试向量时须署名） |
| [#276](https://github.com/xnoetic/longe/issues/276) | [`electron/hermes-split-tool-calls.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/hermes-split-tool-calls.ts) | `6a13cc5259a86a1a69a458ef0d8468ffb03191de` | 移植代码或正则 | PR #294 已登记识别逻辑和测试向量 |
| [#276](https://github.com/xnoetic/longe/issues/276) | [`server-go/internal/turns/dsml.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/turns/dsml.go) | `d08bf42e0569e97baaad88cf9fae06446835a298` | 移植代码或正则 | 实现中（PR #294；复看时上游已更新，落地移植须署名） |
| [#277](https://github.com/xnoetic/longe/issues/277) | [`electron/announced-next-step.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/announced-next-step.ts) | `b951ce2002c817705a8ee3473b5583f3ac702f73` | 移植代码或正则 | PR #294 已登记识别逻辑和测试向量 |
| [#277](https://github.com/xnoetic/longe/issues/277) | [`server-go/internal/turns/runner.go`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/server-go/internal/turns/runner.go) | `4383bc9ca198163a9f47464e8d1d71078dd17258` | 只借思路 | 实现中（PR #294；复看时上游已更新） |
| [#278](https://github.com/xnoetic/longe/issues/278) | [`electron/steerFold.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/steerFold.ts) | `29d01b59c7d2f92e193e2ccc5690cdc6c9289c05` | 只借思路 | 实现中（PR #296） |
| [#278](https://github.com/xnoetic/longe/issues/278) | [`electron/steeringModelMessages.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/steeringModelMessages.ts) | `fac3a836d9f40c27438299f9ea8ad179adb687e5` | 只借思路 | 实现中（PR #296） |
| [#278](https://github.com/xnoetic/longe/issues/278) | [`postmortem/588-image-sent-while-replying-never-reaches-the-model.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/postmortem/588-image-sent-while-replying-never-reaches-the-model.md) | `9a39cce9046b69591d705bdb70a20846eaaf499f` | 只借思路 | 实现中（PR #296；钉版后上游新增） |
| [#279](https://github.com/xnoetic/longe/issues/279) | [`CLAUDE.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/CLAUDE.md) | `0308a4b4dbb603234c97645315e4196d9656a170` | 只借思路 | 已随 PR #292 落地 |
| [#279](https://github.com/xnoetic/longe/issues/279) | [`postmortem/033-postmortem-workflow.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/postmortem/033-postmortem-workflow.md) | `3570e41215c2ff270549885a4cff7cfeac133482` | 只借思路 | 不采纳（见「刻意没抄的部分」） |
| [#280](https://github.com/xnoetic/longe/issues/280) | [`electron/lifecycleLog.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/lifecycleLog.ts) | `69cd45410f747f3061e0bd4c7c5bcc53168cadf1` | 只借思路 | 实现中（PR #291） |
| [#280](https://github.com/xnoetic/longe/issues/280) | [`postmortem/466-quit-forgot-the-turns-it-cut-off.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/postmortem/466-quit-forgot-the-turns-it-cut-off.md) | `3e4e65208b7efdde8175d155e909ee054525d8e7` | 只借思路 | 实现中（PR #291） |
| [#281](https://github.com/xnoetic/longe/issues/281)、[#282](https://github.com/xnoetic/longe/issues/282) | [`electron/refusedParamsFallback.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/refusedParamsFallback.ts) | `16dbc61b554d07f47efaf015c034f3d7aa1d8c57` | 移植代码或正则 | 实现中（PR #293；已登记移植正则与 MIT 署名） |
| [#282](https://github.com/xnoetic/longe/issues/282) | [`electron/refusedParamsFallback.test.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/refusedParamsFallback.test.ts) | `b4d82b12dc64fa182cd7c3a05433281186b96667` | 移植测试向量 | 实现中（PR #293；已登记移植向量与 MIT 署名） |
| [#282](https://github.com/xnoetic/longe/issues/282) | [`electron/reasoning-replay.ts`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/reasoning-replay.ts) | `20bd46ebe03f66ab14393e5ec444aa0ec9907267` | 只借思路 | 不采纳（见「刻意没抄的部分」） |
| [#279](https://github.com/xnoetic/longe/issues/279)、[#281](https://github.com/xnoetic/longe/issues/281)、[#282](https://github.com/xnoetic/longe/issues/282) | [`postmortem/569-a-gateway-refused-what-alma-added.md`](https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/postmortem/569-a-gateway-refused-what-alma-added.md) | `dd6d48eb2c9793cd016d5f7e19eee397eed5d2c3` | 只借思路 | 已随 PR #292 落地（钉版后上游新增，复看样例） |

同批次中其余票据核对说明：[#229](https://github.com/xnoetic/longe/issues/229) 承接 `#228` 的指针卡片与按需授权解析理念（已在 `#228` 两份文件行并列记账）；[#238](https://github.com/xnoetic/longe/issues/238)、[#240](https://github.com/xnoetic/longe/issues/240)、[#241](https://github.com/xnoetic/longe/issues/241)、[#245](https://github.com/xnoetic/longe/issues/245)、[#246](https://github.com/xnoetic/longe/issues/246)、[#247](https://github.com/xnoetic/longe/issues/247) 与 [#261](https://github.com/xnoetic/longe/issues/261) 为同期立项的 Longe 原生任务或索引票，未直接引用额外 `yetone/alma` 上游文件。

## 刻意没抄的部分

本节固定记录已经评估并明确排除的 Alma 机制及对应的 Longe 规则或裁定号，防止后续误当成遗漏项重复提出：

| 刻意排除的 Alma 机制 | 来源票 / 文件 | 对应 Longe 规则或裁定 | 排除原因 |
| --- | --- | --- | --- |
| Skill-first 与模型侧 `load_skill` 技能加载工具 | `#227` / `electron/turn-skill-gate.ts` | 工作台 R-13，D-70、D-78、D-88 | Longe 明确禁止模型自行按名触发或加载技能；桌面技能由用户在 `/` 逐条手选，服务端 Worker 由配置冻结注入。`#227` 只保留「未选/停用技能不进提示词、受限模式不暴露技能路径」的裁切门。 |
| 参数切断后自动续写（AutoContinue 与 `cutOffStreak`） | `#273` / `electron/cutOffStreak.ts` | 工作台 R-9 | 截断属于立即停止条件，不进自动重试类；模型输出退化或参数失控时须停在可交接状态由用户决定，不背着用户自动发起续写付费请求。 |
| 额度恢复后自动代发「继续」（`scheduledSend`） | `#275` / `electron/scheduledSend.ts` | 工作台 R-9、R-10，D-122 | 禁止定时自动代发消息与冷恢复后自动付费续跑；遇到额度用尽第一次即停并如实披露，由用户自行决定何时继续。按 [D-122](../semantics/decisions.md)（`#376`）仅设一项严格受控例外：用户于受信界面显式批准时段、单一模型与严格预算的「动脑时段」（宿主 R-102），仅在时段内以只读身份执行、额度用完即停且绝不自动续跑。 |
| 用 GitHub Actions 调模型 API 自动生成复盘 | `#279` / `postmortem/033-postmortem-workflow.md` | D-20 | Longe 不用 GitHub Actions（不建 `.github/workflows/`），也不自动外发仓内内容；事故复盘一律在 PR 中由人或 agent 手写并由人审。 |
| 定时任务（5 倍）与生图（3 倍）静默看门狗分档 | `#274` / `electron/stream-idle-timeout.ts` | 工作台 R-9、R-11 | Longe 桌面工作台没有对应客户端定时任务和内置生图执行面，只按「是否开启推理」区分普通（1 倍）与推理（4 倍）两档，不引入无执行面支撑的分档。 |
| 经 Bash 跑 `alma ref resolve` 解析双链指针 | `#228` / `electron/references/context.ts` | 工作台 R-5、R-22，宿主 R-29 至 R-36 | Longe 拒绝借 shell 命令跨边界读取引用，改为经 Host 统一授权的结构化只读解析通道，实时复核接线、应用代次与敏感水位。 |
| 单线程多分支树式 `slotId` 语义 | `#228` / `shared/lib/references/core.ts` | 工作台 R-4、R-12 | M2/M10 单写者线性 `Journal` 仅用 `slotId` 作同会话逻辑轮次槽位、不跨分叉跳转；多写者版本槽位限定在 M13 团队流水（`#243`）。 |
| 自动探测回传 `reasoning_content`（`reasoning-replay`） | `#282` / `electron/reasoning-replay.ts` | 工作台 R-8，D-30、D-35 | Longe 的提供方 `compat` 为显式声明配置，不隐式猜测并回传私有思考内容，也不把运行时静音变化藏成暗门。 |
| 将本地底座改写为 Go / MyGo 路线 | `#239` / `server-go/contract/ROUTES.md` | D-76 | 仅借全路由契约覆盖门禁与渐进切流纪律，桌面底座继续坚持 `.NET 10 NativeAOT` + Swift 薄外壳。 |
| 低熵短配对码与不区分认证头的通用压缩 | `#244` / `server-go/internal/relaye2e/` | D-104，Relay R-1、R-6 | 拒绝低熵短码以防离线爆破，强制 ≥ 128-bit CSPRNG；对认证/凭据控制帧设置 `FLAG_CONTROL_AUTH` 并禁止压缩以防 CRIME/BREACH 侧信道。 |
| 向日志、轨迹、复盘或异常回显上游错误正文或真实数据 | `#227`、`#235`、`#275`、`#279`、`#282` | 工作台 R-8，Worker R-8 | 上游 400/422/429 正文只在受信边界内做有限字节读取与封闭词表布尔判定，绝不把原文、网关地址、密钥或真实业务数据写入外部可见面。 |

## 复看节奏与许可边界

### 开工前复看与漂移比对

按 [D-20](../semantics/decisions.md)，本机验证与门禁严禁联网。`build/review-alma.py` 明确分为离线检查与人工复看两类入口：

```sh
# 离线一致性门禁（已接入 build/check-workspace.sh 与 build/tests/test_alma_review.py，不联网）
python3 -B build/review-alma.py --check

# 开工前人工复看（手动联网拉取指定 SHA 树，或使用离线导出的 tree JSON）
python3 -B build/review-alma.py --compare-sha <new-alma-sha>
python3 -B build/review-alma.py --compare-tree /path/to/alma-tree.json
```

每张 Alma 借鉴票正式开工前，先运行一次 `--compare-sha` 对照上游最新提交：

1. 核对台账中对应文件的 blob 摘要是否变化，以及是否有文件被删除；
2. 核对所在监视目录（`watchedDirectories`）是否新增了同主题文件或新复盘（如 `e5e84ba5` → `5e3ffa42` 中新增的 `electron/refusedParamsFallback.ts` 与 `postmortem/569-a-gateway-refused-what-alma-added.md`）；
3. 把「钉版之后上游对该模块做了什么修正或新增了哪些反例」记入对应 Longe issue 评论后再动手；刷新基线时同步更新本页与 `tests/alma/baselines.json` 并过 `--check`。

### 许可与署名边界

- **上游许可**：`yetone/alma` 采用 MIT License，完整许可原文已收录于根路径 [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)（`LICENSE` blob `f5a50156ae763f959f5ade367cc5fc746f9b2631`）。
- **署名触发条件**：借法为「只借思路」不要求代码文件头署名；凡借法为「移植测试向量」或「移植代码或正则」且在实现中实际移植了上游文件、词表、正则或向量，必须在目标文件头注明 `yetone/alma` 完整 40 位 SHA 永久链接与 MIT 声明，并在 `tests/alma/baselines.json` 对应条目的 `portedTargets` 登记，由 `review-alma.py --check` 离线核查。
- **当前主干核查**：截至 `a123a7d2`，已合入的 `#224`（`ActiveWorkCompactor.cs` 与 18 组原生向量 `tests/active-work/active_work_vectors.json`）、`#225`（`host/Longe.Core/Rearview.cs`）、`#226`（`apps/workbench/thread-state-ledger.js`）、`#227`（`ProviderDefense.cs`）、`#236`、`#244`，以及 `#228`–`#231`、`#235`、`#237`、`#239`、`#242`、`#243` 均归为「只借思路」。后一组的依据是把这些票对应的 16 份钉版上游文件与仓库的 2333 个文本文件按 14 词元片段比对：代码只命中通用写法，没有成段移植；`semantics/team/03-rules.md` 有一个短句与 `docs/team-workspace-design.md` 相近；`#237` 的 `CredentialPhishingScreener.cs` 另与 `defense.ts`、`defense.go` 对照过正则，未见逐字相同，但函数名与 `terminate`/`warn` 分级沿用上游叫法。片段比对查不出改写后的移植。PR #293 的拒收正则与测试向量已按移植登记。PR #294 的识别规则与测试向量同样按移植登记。
- **Longe 自身许可**：按 [D-125](../semantics/decisions.md)，Longe 自身采用 MIT License，原文见根目录 [LICENSE](../LICENSE)。从上游移植的内容仍按上面的条件署名。
