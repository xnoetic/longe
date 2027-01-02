# 317 - 连续联网审阅取到上一次决定

日期：2026-12-29 | 来源：#316 | 模块：Workbench / Web | 相关规则：R-6、R-7、R-22、S-31

## 现象

同步网页工具后，批准第一次联网再审阅下一步操作会收到 STALE。

甲窗的决定写入失败后，乙窗仍能看到待审操作，却无法拒绝。若日志已落盘、内存还没更新，乙窗还会看到已经做过的决定。

## 原因

决定流程改为成功提交后清理待决项，新增的联网分支遗漏了成功标记。原双窗测试只覆盖文件操作。

日志追加失败后，原会话对象会变为只读。仅比较内存序号既不能证明日志未落盘，也不能让旧对象继续写。此前只测了故障后重启，漏掉了另一扇窗口仍在操作的情况。

## 修法

PR #316 让联网批准和拒绝都在日志写入后提交授权状态，成功返回即清理旧决定。

追加失败时先检查日志是否已落盘。只有重读得到可写、同链头、同任务的待审会话，才让原任务使用重读后的会话继续等待。保留旧对象的只读标记，不重试用户的操作。

## 防再犯

- `tests/Longe.Agent.Tests/WebTests.cs` 中 ReadingProjectBeforeFirstSearchRequiresTwoIndependentApprovals 和 SessionGrantThenSingleApprovalAfterProjectReadAndNoInjectedCommand 核对连续操作分别进入审阅。
- `tests/Longe.Agent.Tests/WindowApprovalTests.cs` 的 S31 用例在决定日志落盘前后注入故障，检查乙窗的相反决定、原任务状态和实际写入次数。
- `tests/browser/windows.test.mjs` 在宿主批准后丢弃回信，检查旧窗口不能重复提交。双窗用例等到当前任务完成才检查文件，避免把前一轮相同的回复当成写入回执。
