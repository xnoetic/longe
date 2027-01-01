# 303 - 日志层允许未归档或仍有待办的会话取得删除占位

日期：2026-12-29 | 来源：#303 / cb21dcdc | 模块：Workbench / Agent | 相关规则：R-12、D-113

## 现象

直接向日志申请删除占位时，未归档、任务运行中、操作发出中、结果未知和等待审批的合成会话都取得了占位。一旦保留标记到重启，恢复流程就会继续删除。已归档会话还有两种情况会误删。确认后另一写入者更新了草稿，旧确认仍能删除新版本。日志尾部没写完整时，仅凭可读部分也能取得占位。

## 原因

在线和离线调用方检查了会话状态。日志层只检查存储暂停、重复占位与文件存在。原有前置条件测试从工作台发起，调用方已拒绝请求，测试没有走到日志层。调用方读取版本和取得写租约之间还允许其他写入者完成更新。

## 修法

持有写租约后读取会话，按现有 SessionDeletionCore 判定归档和未结事项。在线和离线入口将刚核对的日志链头交给占位方法，租约内再次比对并拒绝只读记录。拒绝时在写入删除标记前返回对应错误。

## 防再犯

- 回归测试：`tests/Longe.Agent.Tests/SessionDeletionReservationTests.cs` 中的 `Preconditions_RejectUnarchivedBusyUnresolvedPendingAndStoragePausedWithoutStoppingTasks` 直接检查五种拒因、零占位及独立重读的日志链头。
- 同文件的 `OfflineDeletion_RejectsNewerArchivedRevisionBeforePublishingMarker`、`Journal_RejectsReadOnlyArchiveWithoutRemovingTail` 和 `Journal_RejectsUnresolvedOperationFromEarlierTurn` 分别覆盖写入者交接、日志截尾和跨轮待核对。
