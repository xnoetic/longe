# 007 - 多条插话合并退回时正文和附件被截断

日期：2026-12-29 | 来源：#296 | 模块：Workbench / Agent | 相关规则：R-2、R-25、D-109

## 现象

评审时发现，任务停止或重启恢复时，两条分别符合草稿限制的插话合并后可能丢失末尾文字或附件引用。

## 原因

受理只检查条数和单条内容。退回时对合并结果截取前 32000 个码元和前 10 个附件。已有测试使用短消息和少量附件，未覆盖多条合并超限。

## 修法

在 #296 中把完整退回一份草稿的容量纳入排队检查，计入正文分隔符、附件数量和总字节数。超限时保留当前输入，停止与恢复时完整还原已受理内容。

## 防再犯

- `tests/Longe.Agent.Tests/TurnSteeringTests.cs` 的 `Idempotency_QueueCap_AndFifoOrderMergeDelivery` 覆盖合并后超出一个码元的拒收与草稿保留。
- `tests/Longe.Agent.Tests/TurnSteeringTests.cs` 的 `SteerWithAttachments_EnforcesR25AndR51_AndDeliversBytesToBothWires_PreventingAlma588` 检查累计 11 个附件时保留待发的 9 个。
