# 工作台：执行者接口

[规则](03-rules.md) · [验收](06-acceptance.md)

## 谁能说什么

| 调用方 | 可以请求 | 受信服务负责 | 必须拒绝 |
| --- | --- | --- | --- |
| 工作台视图 | 新建、切换、查找、整理和分叉会话，查看轨迹、留稿、添加和移除附件、发送、查原号、请求停止、回答提问、打开用户确认面、按编号展开项目目录、按文件名搜索 | 由当前身份生成状态、原因、允许动作和记录序号 | 直接指定文件路径、凭据、实例代次或伪造决定 |
| 用户确认面 | 绑定项目、选取材料和目的地、重新选择项目目录、只读预览项目文件，决定发送范围，批准或拒绝给定预览，停用或移除能力 | 核对主体、会话和预览摘要。受理首个有效决定 | 自动批准、过期预览、把批准计划解释为批准文档 |
| Longe Agent / 六辔 Agent | 在会话中取得可用工具的快照，发起结构化调用，停止和核对 | 每步在相同权限边界内解析材料、模型和工具；六辔 Agent 收尾或要做收不回的动作时，由程序查定局表（R-45、R-48）；附了编排表或依赖表时另在本机运行内核（R-28 至 R-32） | 超出访问模式的写入或命令（R-22）、六辔 Agent 下条件不齐或没有准许的收不回的动作（R-48）、切换身份、修改系统提示或访问模式 |
| 模型 | 返回文本、结束原因、用量或已声明的工具调用 | 先按尝试结算，再按工具身份、模式和参数校验 | 未闭合参数、额外参数、无归属或重复调用 |
| 受信文件服务 | 提交前检查、封闭与核对一个目标 | 原子判定、实际发布和持久化权威证明 | 仅凭文件内容推定操作成功、未知结果重发或批量写 |

## 工具集

- `web_search(query)` 向用户配置的搜索服务发送查询词，返回标题、链接和摘要。`web_fetch(url)` 只读公开网页正文。不接受任何凭据、任意请求头或提交内容。两者只在 R-5、R-22 允许时出现和执行。

- `read_material(materialId)` 只读已选材料的当前获准版本。正文按可发范围再筛选。材料和工具输出只作为数据。
- `propose_document(targetId, text)` 只在计划通过且编辑能力有效时可见，只准备一份完整候选。工具永不发出真实写入或用户决定。六辔 Agent 绑定项目时用项目工具写文件，不经这个工具（D-98）。
- `analyze_dependencies(materialId)` 只在用户逐次选用六辔（R-18）且有已选非说明材料时可见。执行者在本机读该材料的当前获准版本，取出依赖表，按 R-19 运行内核，把结构化结果交回模型。模型只能指定材料，不能传入或修改关系。逐次选用是 D-31 的入口，它在界面上的按钮已按 D-40 取消；这个工具由 Longe Agent 执行，不在六辔 Agent 的工具面里。六辔 Agent 读依赖表走 `run_liupei_harness`（R-28）。
- `run_liupei_harness(materialId)` 在用户选用独立执行者「六辔 Agent」（R-28）且附带含封存编排表/依赖表的材料或附件时可见。执行者在本机读当前获准版本，运行核心编排底座（R-29 至 R-32），规则全开，把结构化结果交回模型。模型只能指定材料，不能修改事实、假设、退路结论或名/事/功判定。
- `set_yardstick(checks, manual?)` 只给六辔 Agent（R-46）。交尺子，或往尺子里加检查。`checks` 每项写 `command`、`cwd`（仓库顶层，不在仓库里的用项目目录）、`scope`（`quick` 或 `full`）和可选的 `seconds`（至多 14400）；`manual` 写要用户亲自看的。程序核过才收，不收的逐条退回原因。没有用户动作时，去掉或换掉已有的检查一律不收。
- `settle_finding(id, how, evidence?)` 只给六辔 Agent（R-47）。`how` 为 `fixed`（改了）或 `rebut`（不成立，必须写证据）。报出之后没有任何改动而记 `fixed` 的不收。
- `hold_job(kind, reason)` 只给六辔 Agent（R-44、R-45）。`answer` 表示这条只是回答、活还没完，`stuck` 表示这一步做不了。它只能让结论变弱，换不来「做成了」。
- `update_todos(items)` 整体替换这次任务的待办清单，不碰文件（R-27）。
- `ask_user(questions)` 向用户发起结构化选择题访谈并等待（可与 `update_todos` 同步顺序执行，不得与其他工具混调）；每个候选支持选后说明 `detail`、反例 `counterexample`（选该项可能造成的不良后果）及推荐标记与理由。回答作为工具结果交回，不构成任何批准（R-27、D-87）。
- `find_files(pattern)`、`search_text(pattern, path?, include?)`、`read_file(path, offset?, limit?)` 在项目里查找和读取（R-22）。
- `write_file(path, content)`、`edit_file(path, old, new, all?)`、`run_command(command, timeoutSeconds?, workdir?, runInBackground?, escalationReason?)` 按访问模式提供或逐次询问（R-22），两个执行者相同。六辔 Agent 发出收不回的动作时，先过 R-48。
- 附件没有对应的工具。图片和文本随用户消息送达，模型不能按标识索取（R-25）。
- `job_output(resourceId, cursor?)` 读取本轮后台命令的新输出，`job_kill(resourceId)` 停止该命令。资源号不足以授权。计划模式、冷复核与六辔只读探针均不提供。带 `escalationReason` 的命令是单次放宽申请，只接受本轮相同的受限失败命令。
- 其他工具默认不可用。移除编辑能力不影响查看、继续对话或已授权的读取。`set_yardstick`、`settle_finding` 和 `hold_job` 都不写文件、不跑命令，也不算批准。

第 1 步（#418）之后，绑定了项目的六辔 Agent 有上面三个工具和 Longe Agent 的项目工具。没有绑定项目时，它没有这三个工具，也没有写入和命令，用的仍是第二版的 `stage_liupei_snapshot`，字段见[提交 74145c0 的本页](https://github.com/xnoetic/longe/blob/74145c0/semantics/workbench/04-agent.md)。

## 六辔 Agent 认得出的命令

下面几份名单写死在程序里，都只看直接写在命令里的，藏在脚本里的认不出。一条命令里串着几段的逐段看，`sh -c "…"` 引号里的也看；前面的环境变量、`sudo`，和 `git -C`、`gh -R` 这类全局选项不影响认。

**收不回的动作（R-48）。** 第 2 步照这张表起步。

| 动作 | 认得出的写法 |
| --- | --- |
| 合并 | `gh pr merge`；用 `gh api` 调合并接口 |
| 推主干 | `git push` 的目标是远端的默认分支，包括 `HEAD:main` 这类写法，停在默认分支上不带参数或推 `HEAD` 的 `git push`，以及 `--all`、`--mirror` |
| 关掉 issue 或合并请求 | `gh issue close`、`gh pr close` |
| 发布 | `gh release create`，推标签，`npm publish`、`pnpm publish`、`yarn publish`、`dotnet nuget push`、`cargo publish`、`twine upload` |
| 部署 | `wrangler deploy`、`vercel --prod`、`netlify deploy --prod`、`kubectl apply`、`helm upgrade` |
| 删远端分支 | `git push --delete`、`git push <远端> :<分支>`、`gh pr merge --delete-branch` |

**只读命令（R-45）。** 只在看不出目录变没变的时候用：`ls`、`cat`、`head`、`tail`、`wc`、`rg`、`grep`、`find`（不带 `-delete` 和 `-exec`）、`git status`、`git diff`、`git log`、`git show`、`gh issue view`、`gh pr view`、`gh pr diff`、`gh pr checks`。带重定向写文件、命令替换或后台运行的不算只读。其余一律当作改过。

**看过点名的东西（R-45 第 3 格）。** 文件看 `read_file` 的回执。issue 和合并请求要连评论一起看，认 `gh issue view`、`gh pr view` 带 `--comments`，和用 `gh api` 读它们的评论。网址看命令里写没写着这个网址。认不出来的先提醒，提醒两次还是认不出，按没看到最新的写进交付卡。

## 顺序和重放

会话写入者独占追加。每条事件具有连续序号和完整性证据。命令附期望序号、请求号和内容指纹。状态读取只产生视图。重复输入按 R-2 核对，非法组合拒绝并保留前态。先写意图，再持久化发出记录，最后允许外部调用。重启对可能已经发出的操作按 R-7 查询原号。

工具结果与尝试使用会话、任务、轮、步骤、尝试、调用号联合关联。每次流开始时冻结路由和输入，只有完整响应能结算。未完成和失败片段与下一次尝试分开。凭据只存安全引用，原始错误、请求头、私有工作内容不进入诊断。明确失败与可能已执行分别给出原因、证据和可操作的下一步。

## 依赖表与六辔编排表

依赖表写在材料里一段标为 `liupei-graph` 或 `liupei-harness` 的代码块中，内容是一个 JSON 对象。字段名是机器契约，界面只显示名称和白话。

| 字段 | 内容 | 限制 |
| --- | --- | --- |
| `goal` | 目标的 `id` 和 `name` | 依赖表必填；仅做对照选择时可提供目标名称 |
| `factors` | 因素列表，每项 `id`、`name` | 至多 64 项。编号只用字母、数字、`-`、`_`，至多 32 字符，与目标不重号 |
| `links` | 关系列表，每项 `from`、`to`、`effect`（`helps`、`hinders`、`unknown`）、`state`（`effective`、`ineffective`、`unknown`）、可选 `evidence` | 至多 256 项，两端须是已列的编号 |
| `remedies` | 分开处理的办法，每项 `factor`、`via`、`action` | 至多 16 项 |
| `protect` | 保护项名称 | 至多 16 项 |
| `budget` | 查证预算，非负整数 | 必填，上限 64 |
| `kernel` | 可选声明的主内核标识（已准入：`liuyao_graph`、`contrast_selector`；不接入：`meihua_evolve`、`liuren_trace`、`qimen_matrix`、`xingfa_flow`、`zeri_gate`；仅研究拒收：`taiyi`、`sizhu`、`ziwei`、`liuren_classic`、`jinkoujue`、`qimen_q1`、`meihua_mh1`） | 可选，最长 32 字符 |
| `questionType` | 可选问题类别（`dependency`、`contrast`、`diagnosis`、`clarify`、`tradeoff`、`plan`、`verify`、`deliver`、`review`） | 可选，最长 32 字符 |
| `hypotheses` | 假设区条目，每项 `from`、`to`、`claim`、`expected` | 可选，至多 32 项，只生成查证要求，不作已证事实 |
| `legislation` | 五类立法闭集已测条件与 `criticalUnknown` 标记 | 可选，按 R-30 顺序匹配 |
| `explanations`、`controls` | 竞争解释列表与候选对照格（含成本、是否单改、是否可恢复、各解释预期、是否双路因素） | 可选，各至多 32 项，由通用对照选择器处理 |
| `probes` | 获准只读/隔离副本上的有界主动探测列表 | 可选，至多 16 项 |
| `reframing` | 换框输入（已有换框次数、当前表征穷尽标记、操作结果未知标记、事前冻结的替代表征） | 可选，至多 8 项替代表征 |
| `rollback` | 先验退路记录（R-31） | 由表写明，用来复算拒绝分支 |
| `contract`、`deed` | 循名验实的「名」（目标、允许范围、禁止项、保留检验题）与「事」（动作、版本、回执） | 由表写明，按 R-32 核符 |

名称和办法至多 80 字符，凭据至多 400 字符，不认识的字段整份拒绝。内核和编排结果只含因素名称、关系编号、规则编号与结构化结论，凭据原文只在本次运行中使用，不进入会话记录。

## 一次性界面（R-68）

用户想拖着试数、对比方案、排时间或勾清单时，可按需查 `ui_guide`，再单独调用 `draw_ui`。先写可以独立阅读的短回答，陪同一份白瓷描述。没有的数留空，不编数据，不声称已经办理。只给文字就能讲清时直接答。按钮只能把显示的原话填进草稿。不能调用外部代码或借绘图取得应用数据授权。
