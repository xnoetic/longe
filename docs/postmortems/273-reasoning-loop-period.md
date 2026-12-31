# 273 - 推理段落内部的重复尾缀掩盖整段复读

日期：2026-12-29 | 来源：#273 / PR #295 | 模块：Workbench / Agent | 相关规则：D-108

## 现象

将一个 A 和 999 个 b 组成的段落重复四遍，达到 4000 字符仍未检出。

## 原因

算法只核对末尾 200 字符最近一次匹配，得到周期 1。遇到 A 就停止扫描，漏掉周期 1000。

## 修法

PR #295 反向计算窗口内各后缀的最短周期，检查重复跨度和遍数。

## 防再犯

`tests/Longe.Agent.Core.Tests/TurnDegenerationGuardTests.cs` 的 ReasoningLoopGuard_RepeatedSuffixWithinEachCopyDoesNotHideTheFullPeriod 同时核对四段命中与改写后的反例。
