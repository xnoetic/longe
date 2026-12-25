# 协作底座：进度

M9 · [词表](01-glossary.md) · [场景](02-scenarios.md) · [规则](03-rules.md) · [验收](06-acceptance.md) · [待裁定](open-questions.md)

| 主线 / 票据 | 范围 | 状态 | 说明 |
| --- | --- | --- | --- |
| `#71`（PR 1） | 工作项所有权、租约代次、幂等回执、中断恢复与跨角色共享预算 | 完成 | `WorkOwnership.lean`（112 向量、18 定理）+ `WorkItemOwnership`（复用 R-7/D-25 单文件锁）+ 扩展 `GoLedger` 的 `CrossRoleBudgetLedger` 已通过门禁与单测 |
| `#67`（PR 1） | 可执行宪章、最小六角色职责分离、三道边界与确定性门禁 | 完成 | `CharterGate.lean`（243 向量、17 定理）+ `ExecutableCharterGate`（D-70 §2 fail-closed）已通过门禁与单测 |
| `#69`（PR 2） | 事件回放、受控重执行、故障注入、只读影子与防篡改证据包 | 完成 | `ReplayAndShadow.cs` + `CollaborationPr2Tests`（5/5）通过，待全量 `verify.sh` 转正 |
| `#72`（PR 3） | 看门狗客观进展、退出 fail-closed 策略与整轮暂停视图 | 计划中 | 待 PR 2 就绪后叠加；待裁定 4、5 与退出策略已登记 |
| `#68`（PR 3） | M9-A 合成会议室双生/盲测狗粮闭环（M9-B 未验，不关票） | 计划中 | PR 3 仅 `Refs #68`，标注「机制已验（M9-A）、真实狗粮（M9-B）未验」 |
| `#70`（PR 3） | 能力账本、技能候选沉淀/撤回、只读图谱投影与零支出影子成本对比 | 计划中 | PR 3 仅 `Refs #70`，异构真实执行与组织涌现/经济闭环另按独立出口 |
