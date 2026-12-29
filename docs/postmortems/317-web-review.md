# 317 - 连续联网审阅取到上一次决定

日期：2026-12-29 | 来源：#316 | 模块：Workbench / Web | 相关规则：R-22

## 现象

同步网页工具后，批准第一次联网再审阅下一步操作会收到 STALE。

## 原因

决定流程改为成功提交后清理待决项，新增的联网分支遗漏了成功标记。原双窗测试只覆盖文件操作。

## 修法

PR #316 让联网批准和拒绝都在日志写入后提交授权状态，成功返回即清理旧决定。

## 防再犯

- `tests/Longe.Agent.Tests/WebTests.cs` 中 ReadingProjectBeforeFirstSearchRequiresTwoIndependentApprovals 和 SessionGrantThenSingleApprovalAfterProjectReadAndNoInjectedCommand 核对连续操作分别进入审阅。
