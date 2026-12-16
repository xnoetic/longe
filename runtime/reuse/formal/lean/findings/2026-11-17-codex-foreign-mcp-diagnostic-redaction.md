# Codex 越界 MCP 服务端诊断先截断再脱敏，可能漏出 secret 前半段（PR #1244 评审 P2，#586）

- **发现日期**：2026-11-17（PR #1244 评审）
- **关联**：<https://github.com/xnoetic/longe/pull/1244>、<https://github.com/xnoetic/longe/issues/586>
- **状态**：已修复（模型留作回归定理）
- **形式化模型**：`formal/lean/LongeFormal/Protocols/CodexForeignMcpDiagnostic.lean`

## 现象

`CodexRuntime.VerifyMcpInventoryAsync` 在线程 inventory 里发现 spec 以外、已连接或带工具的 MCP 服务端时
fail closed，错误信息列出这些服务端名（最多 8 个、每个最多 64 个字符）。修复前先把每个名字截到
64 个字符，再对拼好的整段信息调用 `NativeMcpConfiguration.RedactText`。`RedactText` 按 spec 里 MCP
header 的值做精确子串替换；名字里如果带着跨过第 64 个字符的 header secret，截断把它切成半截，替换就
对不上，secret 的前半段原样进入异常信息。

另外 name 用 `GetValue<string>()` 读取：inventory 里 name 是数字或对象时抛未包装的
`InvalidOperationException`，不是领域错误 `ProtocolError`。

## 反例（修复前规则）

```
legacy_leaks_secret_prefix :
  legacyName 6 [secret] marker foreignName = [1, 2, 3, 4, 71, 72]

legacy_fragment_hidden_by_full_redaction :
  [71, 72] 是 secret 的片段，出现在修复前的输出里，却不在完整脱敏结果里

legacy_not_prefix_of_full_redaction

legacy_numeric_name_crashes :
  已连接、name 是数字的越界条目 → .unwrappedCrash
```

## 修复后规则

每个名字先对完整文本脱敏，再截断（截断点落在代理对中间时少截一个字符）；name 与 `runtimeStatus`
经 `JsonValue.TryGetValue<string>` 读取，非字符串当作缺失，已连接或带工具时按越界服务端处理并
fail closed。拼好的整段信息仍再做一次 `RedactText`。

```
fixed_name_prefix_of_full_redaction :
  fixedName … name 是 redact … name 的前缀

fixed_name_reveals_nothing_beyond_full_redaction :
  输出里的任何片段都已在完整脱敏结果里

cut_drops_split_surrogate_pair、fixed_example_redacts_before_cut

fixed_never_crashes、fixed_numeric_name_is_protocol_error、fixed_live_non_string_name_fails_closed
```

## 测试对应

`tests/Longe.ExternalAgentProviders.Tests/NativeMcpTests.cs`：假 Codex 返回一个名字里嵌着 spec header
secret、且 secret 跨过第 64 个字符的越界服务端，断言异常里没有 secret 的任何 8 字符片段；name 为
JSON 数字时断言得到 `ExternalAgentsException(ProtocolError)`。

## 局限

模型只看单个名字的「脱敏 + 截断」与越界判定；整段信息的拼接和第二次 `RedactText` 不在模型内
（它只会再替换、不会多暴露）。`RedactText` 只脱敏完整出现的 secret，名字里本来就只含半个 secret
时，修复前后都会原样显示那一半，这不是本次修复要解决的问题。
