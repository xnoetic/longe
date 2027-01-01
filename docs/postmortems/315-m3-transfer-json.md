# 315 - 第一课迁移路由使宿主 NativeAOT 严格发布失败

日期：2026-12-29 | 来源：#315 / f2738505 | 模块：Host | 相关规则：R-63

## 现象

合入第一课迁移后，宿主严格发布在十个响应处报告 IL2026 和 IL3050。普通 JIT 测试仍能预览和批准文件。

## 原因

宿主已登记 TransferSessionView，但路由调用的 Results.Json 重载仍允许反射和动态代码。已有双轨请求只触发读权限拒绝或找不到迁移会话，无法执行成功响应的序列化。

新增的预览探针初版在 umask 0002 下会创建同组可写的目录，宿主拒绝读取，预览返回 503。

## 修法

PR #367 在十个处理器中显式传入 HostJsonContext.Strict.TransferSessionView。双轨探针另用临时项目预览并回读同一会话，逐层以 0700 创建项目目录和语义包目录。

## 同类问题

#389 的技能工具用 `JsonArray.Add<string>` 逐个添加必填字段。普通对话测试通过，严格发布时仍会触发 IL2026 和 IL3050。创建工具声明时改用显式的 JSON 节点数组，保留原来的必填字段。

## 防再犯

- `build/verify.py` 的 nativeaot_parity 严格发布会拦住动态序列化警告。
- `tools/aot/run-route-parity.py` 的 transfer_preview 检查进度、差异、回读和文件原文，并对拍两种运行时的响应。
- `tests/Longe.Host.Tests/M3RoutesTests.cs` 的 M3Routes_RequireUiSessionAndRunTransferRoundtrip 检查会话鉴权与单文档批准。
