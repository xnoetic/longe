# M3 语义设计技能的用法与验收

在仓库里用 Codex 时，可以直接点名一个动作，把下面引号里的话换成自己的任务。按需要任选一项。三项共用用户选定的语义包，沿用现有编号。给出一段材料就能按此方法手工起草。技能本身不请求网络、命令执行或凭据。

| 想解决什么 | 可直接尝试的请求 | 到哪里停 |
| --- | --- | --- |
| 同一个词说的是一回事吗 | `$longe-clarify-terms` 「我关掉了窗口，为什么任务还在跑？帮我分清这里的‘结束’。」 | 给出词义、边界和场景。只想了解现状就直接解释。 |
| 这条规则有漏洞吗 | `$longe-find-counterexamples` 「两窗都能点批准，任一窗没收到回复就可以再提交。找出这句话的问题。」 | 给一对能区分结果的例子。已有依据就指出冲突，缺裁定就问人。 |
| 怎么知道它做对了 | `$longe-generate-acceptance` 「按先到的有效决定生效，给我拒绝先到和批准先到的双窗回放样例。」 | 交可读预期、机器输入和缺口。没有真实回放时不报通过。 |

普通聊天、翻译、查代码现状或一次性试做按原要求完成。例如「用假数据排两版会议卡，只看哪版更容易读」只需给出可丢弃的对照和观察，不开问卷、不改语义包。若下一句变成「把可预订的时段标绿并写回项目」，先找项目对可预订的定义。颜色试稿不能决定端点或授权写入。

## 从离线练习带到项目

先预测，后揭示。沿用[第一课](https://github.com/xnoetic/longe/blob/main/docs/agent.md)的条件。上一场 10:00 结束，新会议时长固定，同一会议室没有其他冲突。先问「10:00 能开始吗」，再让练习者切换最小间隔。给定间隔后，开始时刻须大于等于上场结束时刻加间隔。

| 最小间隔 | 09:59 | 10:00 | 10:09 | 10:10 |
| --- | --- | --- | --- | --- |
| 0 分钟 | 拒绝 | 允许 | 允许 | 允许 |
| 10 分钟 | 拒绝 | 拒绝 | 拒绝 | 允许 |

只翻转中间两格。09:59 仍重叠，10:10 恰好达到较严的要求。把 `≥` 写成 `>` 会误拒等于端点的预约。练习只改临时副本，无模型时明示离线练习。

点「带到我的项目」时迁移的是**找出能改变结论的那个条件**。例如在项目里，窗口没等到回复，能否据此认为请求失败？先选工作区和具体文件，重读该项目依据，展示当前内容与候选改动，再由用户决定是否写入。拒绝时原文件逐字节不变。项目里已有同义规则就引用它，别把会议室的间隔、新编号或答案写进去。

## 两窗编辑一条规则

下列代号只在练习中有效。依据是[窗口分工](https://github.com/xnoetic/longe/blob/main/docs/host.md)和[任务批准与恢复](https://github.com/xnoetic/longe/blob/main/docs/agent.md)的计划。这里给出测试设计，没有运行 M3。

**厘清术语**　作者想在两块屏幕上审阅同一份改动。项目 P 的任务 T 预览文件 v7 的差异 d，甲、乙看的是同一个请求 q，各自另有未提交的草稿。视图让人从另一处继续看，决定记录人是否同意这次改动，回执让两处查清实际结果。多开一个视图不会多一份任务，已批准也不能说明已经写成。关掉乙窗再打开，仍应能按 T 找到 q。

**寻找反例**　只换一个条件。甲的有效批准先到，写入已成功时，正常收到回信和丢失回信这两条路径的写入次数应相同。若丢信后乙刷新就再发命令，这两条路径可能分别写一次和两次。应当同步的是同一请求的决定与已核实的结果，刷新只查询。取不到回执时显示待核对，不能推断失败或成功。不要将宿主安装的 [D-14](https://github.com/xnoetic/longe/blob/main/semantics/decisions.md) 作废机制推给项目文件写入。

**请人裁定的例子**　假设项目未规定对方提交后如何处理乙的旧草稿。保留原文并提示重新比对，可以防止丢字，但乙继续编辑时可能仍以旧条款为准。自动把不重叠的修改合进草稿，能节约重输，但分处两行的「至少」与「不含端点」可能自相矛盾。问「乙下次编辑时，先并排看原稿与新版，还是先看到自动合并的候选稿？」把两案和代价放进模块的 `open-questions.md` 草案。人裁定前，暂停依赖该选择的改动和断言。两案都不能自动写入项目。

**生成验收**　固定 P、T、q、v7、d 和一份可写的合成文件。每次从相同副本开始。让测试夹具控制两窗提交的到达顺序和回信丢失，观察任务、决定、原请求查询、实际写入及文件内容。下列样例分别让批准和拒绝先到。`events` 描述测试安排，`expect` 只写由入口和操作记录可检验的预期。

```json
[
  {
    "example": "approve-first",
    "given": {"workspace":"P","task":"T","request":"q","base":"v7","change":{"id":"d","replace":"草稿","with":"初稿"},"file":"草稿"},
    "events": ["甲窗批准","写入成功但丢信","乙窗拒绝","刷新","查询 q 暂无结果","关闭乙窗","重开乙窗","查询 q 取回成功回执"],
    "expect": {"tasks":1,"decisions":1,"decision":"批准","beforeReceipt":"待核对","receiptFor":"q","writes":1,"resends":0,"file":"初稿"}
  },
  {
    "example": "reject-first",
    "given": {"workspace":"P","task":"T","request":"q","base":"v7","change":{"id":"d","replace":"草稿","with":"初稿"},"file":"草稿"},
    "events": ["甲窗拒绝","乙窗批准","刷新","关闭乙窗","重开乙窗","查询 q 取回拒绝记录"],
    "expect": {"tasks":1,"decisions":1,"decision":"拒绝","receiptFor":"q","writes":0,"resends":0,"file":"草稿"}
  }
]
```

如果故意重复写同样的内容，文件最终仍是「初稿」，所以单比文件发现不了重做，必须同时查写入次数。另起一例，让另一位编辑者在批准前把 v7 换成 v8，再用旧预览批准，旧差异写入应为零，先显示按 v8 重算的差异。换一个请求的成功回执也不能解除 q 的待核对。

这些是可复制的合成输入和独立预期。真实交接时以项目自己的 `A-…`、`S-…`、`R-…` 与出处取代练习代号，补回放入口和执行证据。格式可以变，结果必须能由观察判定。模型、夹具、真实窗口三层的证据分别保留。

## 交给 M3 实现时

- 三项内容各自从 `0.1.0` 草案开始，兼容项目现有的[语义包](https://github.com/xnoetic/longe/blob/main/semantics/glossary.md)布局。对话只需题面和已允许的材料，读选定项目、预览、写入和执行测试分别受原有权限约束。名字或技能元数据不能赋权。
- 新任务记录所用技能版本、内容摘要、语义包基线，教程另锁来源与章节。更新前看差异并核对签名、工具与格式兼容性。旧任务仍用旧摘要，找不到时说明缺失，不能静默改用新版或重放动作。自定义内容与人的裁定保留。练习中的选择只影响练习。
- 后续在真实「语义设计」和「教程」入口验八格、双窗两种顺序、失联与过期批准、拒绝后字节不变，以及更新后旧任务复现。这里没有提供运行时加载器、签名包、模型或窗口实现。

## 方法出处与取舍

以下为 2026-12-13 核对的维护参考。各条先说明原作者的做法，再写在 Longe 里的选择。只提炼方法，不随技能分发论文、代码、提示词或上游插件。未见单独再分发许可的页面只作阅读依据。

### 什么时候收起试做

Andrej Karpathy 的 [2025-02-02 原帖](https://x.com/karpathy/status/1886192184808149383)提出 vibe coding，[2026-02-04 周年帖](https://x.com/karpathy/status/2019137879310836075)回顾这个说法。两帖经 X 官方嵌入接口核到作者、日期和开头，长文被截断。具体取舍依据他本人发布的 [MenuGen 实作](https://karpathy.bearblog.dev/vibe-coding-menugen/)（2025-04-27）、[年终回顾第 5 节](https://karpathy.bearblog.dev/year-in-review-2025/)和 [2026-04-30 访谈整理](https://karpathy.bearblog.dev/sequoia-ascent-2026/)（作者注明经模型整理）。他描述用自然语言迅速尝试和丢弃工具，同时强调 agentic engineering 仍要对专业软件的质量负责。

**在 Longe**，先看这个选择是否会约束以后的行为。一次性的呈现只需快速比较。一旦决定数据含义、真实写入、授权、恢复或跨窗口共享，就把相关假设变成可反驳的规则，先让人看清后果。Karpathy 的 [autoresearch 实验说明](https://github.com/karpathy/autoresearch/blob/068d93da75aa45f72ba482046f108241aaaf1b8e/program.md)（2026-03-09，所查版本未见仓库许可文件）把评价程序固定在可改范围之外。这启发我们独立写预期，不把人的选择压成一个可优化的分数。

### 从业务词到能被推翻的规则

Daniel Jackson 在 [2015 年 Onward! 论文](https://dspace.mit.edu/entities/publication/562d64d6-fa4a-49b7-a5c8-a622a0b96025)（作者终稿，CC BY-NC-SA 4.0）用目的和操作原理解释概念。操作原理是一段能展示目的如何实现的典型经过。两个概念服务同一目的、一个概念承担无关目的，都值得复查。[MIT CSAIL 的方法示例](https://concepts.csail.mit.edu/)进一步区分独立行为与它们之间的反应。Eagon Meng 与 Daniel Jackson 的 [2025-08-27 论文 v2](https://arxiv.org/abs/2508.14511v2)（论文 PDF 标注 CC BY-NC 4.0）把概念间的同步显式写成事件、条件和后续动作，用同一流程的标识限制事件组合，见第 6 节。

**在 Longe**，典型经过用于找出词的作用。把经过里一个关键事实换掉，才看得清边界。分清一扇窗在看哪个任务、一次决定批准哪份差异、哪张回执能证明写入完成。每处联动都要能追溯到产品选择。无需为每个名词建一个服务，也不能因为两件事显示在同一个窗口就把它们算成同一请求。

### 让审查有证据，又能在没有实现时提问

Lauren Tan（[@poteto 提交的 PR #73](https://github.com/cursor/plugins/pull/73)，2026-05-23）把工作方式做成由任务选择步骤的 pstack。后续查阅 [pstack 0.15.51](https://github.com/cursor/plugins/tree/aa9d1dfec8a1e0a24e6cd71fb4f85d8ce66e75cb/pstack)（2026-12-04，子目录 [MIT 许可](https://github.com/cursor/plugins/blob/aa9d1dfec8a1e0a24e6cd71fb4f85d8ce66e75cb/pstack/LICENSE)）。[how](https://github.com/cursor/plugins/blob/aa9d1dfec8a1e0a24e6cd71fb4f85d8ce66e75cb/pstack/skills/how/SKILL.md) 查当前运行路径，[why](https://github.com/cursor/plugins/blob/aa9d1dfec8a1e0a24e6cd71fb4f85d8ce66e75cb/pstack/skills/why/SKILL.md) 从决策记录找动机并注明推断。[interrogate](https://github.com/cursor/plugins/blob/aa9d1dfec8a1e0a24e6cd71fb4f85d8ce66e75cb/pstack/skills/interrogate/SKILL.md) 要求用实际运行筛选审查发现，[prototype](https://github.com/cursor/plugins/blob/aa9d1dfec8a1e0a24e6cd71fb4f85d8ce66e75cb/pstack/skills/poteto-mode/playbooks/prototype.md) 则允许用低成本观察解决具体分歧。

**在 Longe**，有复现才称实现缺陷。两种解释在同一例子上结论相反，已经足够向人提出设计问题，不必等代码出错。保留现状、理由、推断的区别，不移植 Cursor 命令、固定模型分工、评审团、自动提交或插件依赖。项目的语义裁定始终由人作出。

### 从预期到证据

Kent Beck 的 [Canon TDD](https://newsletter.kentbeck.com/p/canon-tdd)（2023-12-11）先列情境，每次挑一条变成可运行检查，保持先前行为，再按需整理。[Cucumber 项目的 Gherkin 参考](https://cucumber.io/docs/gherkin/reference/)将初始条件、动作和可观察结果分开，执行还需有对应步骤。

**在 Longe**，先挑足以区分正确与错误做法的一条，再补相邻拒绝和回归。把关闭窗口写成取消、把刷新写成重试，应该各有样例会失败。按[项目约定](https://github.com/xnoetic/longe/blob/main/AGENTS.md)和 [XP 语义包](https://docs.xnoetic.com/xnoetic-platform/#/method/semantic-package)（项目基线 `ffe1fca4172f0940d347b7b47f0cb6856b7ffd04`）保留编号、待裁定与形式化边界。人决定哪种行为有意义，Agent 负责把这个选择变成可以重复检验的输入和证据。
