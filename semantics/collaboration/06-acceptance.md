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

> 注：M9-B 真实狗粮任务（`#68`）、异构外部执行端对接（`#70` 需 M7）、组织涌现与经济闭环实验（`#70`）及工作台面板槽位接线（`#72` UI 槽位）均不在 PR 3 宣称完成。
