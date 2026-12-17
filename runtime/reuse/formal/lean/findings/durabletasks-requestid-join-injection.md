# DT-007 requestId 派生键的 `\x1f` 朴素拼接可被跨 producer 字段边界伪造 → 错误去重/误报 409

> **状态：fixed（提交 fe51e96a，测试 `RequestId_or_producer_with_unit_separator_is_rejected`）**

- **严重度**：低中。要求 producer/requestId 含 `\x1f`（U+001F）——非法但不做字符校验，
  可由客户端控制（`Idempotency-Key` 风格的 requestId、producer 名）。一旦构造成功，
  两个语义不同的 (producer, requestId) 收敛到同一 record key。
- **Lean**：`LongeFormal/DurableTasks/Idempotency.lean`
  - `join_injection_broken`（`native_decide`：两组不同字段拼出同一 canonical 串）
  - `#eval keyCollide ["H","P","C","","","p\x1fa","b"] ["H","P","C","","","p","a\x1fb"]` → `true`

## 缺陷位置与机制

`extensions/longe-plugin-durable-tasks/DurableTaskStore.cs` `DeriveRequestKey`
（行 33-43）：

```csharp
var canonical = string.Join("\x1f",
    authority.Home, authority.Profile, authority.Composition,
    authority.Cwd ?? "", authority.IdentityRef ?? "", producer, requestId);
```

所有字段原样拼接、不转义；`producer` 只校验非空非空白（`DurableTaskService.cs`
行 41 `ThrowIfNullOrWhiteSpace`），`requestId` 没有任何字符校验。

碰撞构造（authority 相同下，七个字段只对比 producer+requestId 尾部即可）：

```
A: producer="p\x1fa", requestId="b"     → "…\x1fp\x1fa\x1fb"
B: producer="p",      requestId="a\x1fb" → "…\x1fp\x1fa\x1fb"   ← 同一串 → 同一 key
```

后果（`DurableTaskService.CreateAsync` 行 127-152 `ResolveExistingAsync`）：

- 若 A 的记录 kind/owner/inputHash 恰好与 B 相同 → B 的创建被**错误去重**，返回
  A 的任务记录（Id/Outcome/Output 跨 producer 暴露给另一提交者）；
- 否则 B 收到 `task/conflict` 409——对 B 来说是语义错误的冲突（它从未提交过
  该 key）。

同样的问题存在于 `DeriveAdmissionKey` 使用的同一 join 习惯（若 admission
namespace 共享同一拼接器）。

## 建议修复

- canonical 拼接前对每字段做 `\x1f` 断言拒绝（最小变更：在 DeriveRequestKey 处
  `Contains('\x1f') → ArgumentException`）；或
- 对字段做长度前缀编码（`len:field`）/百分号转义后再 join，恢复单射。
