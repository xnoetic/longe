# 003 - 宿主中断后回合核对卡误报「均退出 0」与重绘抛出 NotFoundError

日期：2026-12-20 | 来源：PR #162 / f83778f7 | 模块：Workbench / Agent | 相关规则：Workbench R-3、D-89

## 现象

1. 宿主在命令或文件写入中途中断、重启后尚未完成原操作核对时，回合核对卡把没有返回结果的命令仍算成「均退出 0」，把结果未知的写入显示成「只读」，误导用户以为改动安全完成。
2. 对尚无助手答复的回合重绘核对卡时，浏览器端抛出 `NotFoundError`，导致 `render()` 后半段渲染被整个跳过，页面状态停滞。

## 原因

- `TurnCheck.Project` 在「会话忙但无运行中任务（孤儿中断回合）」场景下，未把已开始但缺 `toolResult` 的工具标记为「结果未知 / 中断」，导致写后命令失败判定与改动标签统计失真。
- 前端 `apps/workbench/conversation.js` 对无答复回合以核对卡的下一个兄弟节点为插入参照；当卡片签名变化时先移除旧卡再按旧参照插入，参照节点已脱离文档树而触发 `NotFoundError`。
- 此前 `TurnCheckTests` 只覆盖正常结束或显式带非零退出码的回合，未构造宿主中途崩溃后尚未核对的孤儿日志。

## 修法

提交 `f83778f7`（PR #162）修正后端投影与前端重绘：

- `TurnCheck.cs` 与 `ProjectWork.cs` 对孤儿回合中未闭合的工具统一按「结果未知」结算：未闭合命令标为 `Interrupted` 并触发 `post_write_failed` 警示，未闭合写入标为「写入结果未知 N 项」，不再归为「只读」。
- `conversation.js` 改为先确定稳定的插入参照节点，再移除旧核对卡；`AgentDesk.cs` 按日志序号缓存回合核对投影，避免轮询重复全量重算。

## 防再犯

- 回归测试：`tests/Longe.Agent.Tests/TurnCheckTests.cs` 中的 `OrphanedTurnNeverReportsAnUnfinishedCommandAsExitZero` 与 `OrphanedWriteWithUnknownOutcomeIsNotCalledReadOnly`。
- 两者直接构造宿主中断后缺 `toolResult` 的事件流，回归误报为「均退出 0」或「只读」时必然失败。
