# 303 - 日志层允许未归档或仍有待办的会话取得删除占位

日期：2026-12-29 | 来源：#303 / cb21dcdc | 模块：Workbench / Agent | 相关规则：R-12、D-113

## 现象

直接向日志申请删除占位时，未归档、任务运行中、操作发出中、结果未知和等待审批的合成会话都取得了占位。一旦保留标记到重启，恢复流程就会继续删除。

## 原因

在线和离线调用方检查了会话状态。日志层只检查存储暂停、重复占位与文件存在。原有前置条件测试从工作台发起，调用方已拒绝请求，测试没有走到日志层。

## 修法

持有写租约后读取会话，按现有 SessionDeletionCore 判定归档和未结事项。拒绝时在写入删除标记前返回对应错误。

## 防再犯

- 回归测试：`tests/Longe.Agent.Tests/SessionDeletionReservationTests.cs` 中的 `Preconditions_RejectUnarchivedBusyUnresolvedPendingAndStoragePausedWithoutStoppingTasks` 直接检查五种拒因、零占位及独立重读的日志链头。
