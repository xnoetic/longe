/-
# Codex 越界 MCP 服务端诊断：先脱敏再截断，非字符串 name 归入协议错误（PR #1244 评审 P2，#586）

## 1. 对应 C# 源文件与成员锚点（清单见 `formal/lean/anchors/Protocols/CodexForeignMcpDiagnostic.yaml`）
- `extensions/longe-plugin-agent-codex/CodexRuntime.cs`
  - `CodexRuntime.VerifyMcpInventoryAsync`：线程 inventory 里出现 spec 以外、已连接或带工具的
    MCP 服务端时抛 `ExternalAgentsException(ProtocolError)`，错误信息列出这些服务端名（最多 8 个、
    每个最多 64 个 UTF-16 字符）。
  - `CodexRuntime.ReportName`：对已脱敏的名字做长度限幅（对应模型的 `cut`），空名用占位符 `(unnamed)`。
  - `CodexRuntime.StringOf`：`JsonValue.TryGetValue<string>`，非字符串当作缺失（对应 `fixedReadName`）。
- `extensions/longe-plugin-agent-codex/NativeMcpConfiguration.cs`
  - `NativeMcpConfiguration.RedactText`：对 spec 里每个 MCP header 值（以及 `Bearer ` 开头时
    去掉前缀后的 token）做精确子串替换，换成 `[redacted]`。

## 2. 缺陷
修复前先把每个服务端名截到 64 个字符，再对拼好的整段信息调用 `RedactText`。名字里如果带着
一个跨过第 64 个字符的 header secret，截断把它切成半截，精确匹配替换就对不上，secret 的前半段
原样进入异常信息。另外 name 用 `GetValue<string>()` 读取，inventory 里 name 是数字或对象时抛
未包装的 `InvalidOperationException`，而不是领域错误 `ProtocolError`。

## 3. 修复后的规则
每个名字先对完整文本 `RedactText`，再截断（截断点落在代理对中间时少截一个字符，不切出半个代理对）；
name 与 `runtimeStatus` 经 `JsonValue.TryGetValue<string>` 读取，非字符串当作缺失：这样的条目
不会匹配到 spec 里的服务端；已连接或带工具时按越界服务端处理，列为 `(unnamed)` 并照常 fail closed。
拼好的整段信息仍再做一次 `RedactText`（纵深防御）。

## 4. 建模假设与抽象
- 文本建模为符号列表（UTF-16 code unit 抽象成 `Nat`），secret 列表抽象 `RedactText` 用到的
  header 值与 Bearer token；替换按从左到右、不重叠，与 `string.Replace(..., Ordinal)` 一致；
  空 secret 跳过（C# 里 `header.Length == 0` 时 `continue`）。
- 截断上限是参数（C# 取 64）；反例用小上限与短 secret，规则与上限取值无关。
- 空名的占位符 `(unnamed)` 是常量、不含任何输入内容，模型里不单列。
- inventory 条目只保留 name 的 JSON 形状与「是否已连接或带工具」；工具数、toolsError、
  分页游标等其余校验不在模型内。
- 抽象掉了整段信息的拼接与第二次 `RedactText`：安全性只靠「每个名字的输出是其完整脱敏结果的前缀」
  这一条，第二次脱敏只会再替换、不会多暴露。
-/
namespace LongeFormal.Protocols.CodexForeignMcpDiagnostic

/-! ## 文本、替换与截断 -/

/-- 有界替换：把从左到右、不重叠的每处 `pat` 换成 `marker`。每步至少消耗一个符号，
    `fuel` 取输入长度即足够（结构递归，可在内核里 `decide`）。 -/
def replaceFuel (pat marker : List Nat) : Nat → List Nat → List Nat
  | 0, l => l
  | _ + 1, [] => []
  | fuel + 1, x :: xs =>
    if !pat.isEmpty && pat.isPrefixOf (x :: xs) then
      marker ++ replaceFuel pat marker fuel ((x :: xs).drop pat.length)
    else x :: replaceFuel pat marker fuel xs

/-- `string.Replace(pat, marker, Ordinal)` 的抽象。 -/
def replace (pat marker l : List Nat) : List Nat := replaceFuel pat marker l.length l

/-- `RedactText`：依次替换每个 secret。 -/
def redact (secrets : List (List Nat)) (marker l : List Nat) : List Nat :=
  secrets.foldl (fun acc secret => replace secret marker acc) l

/-- 截断到 `limit` 个 code unit；真的截断且最后一个保留的是高代理项时再少保留一个。 -/
def cut (isHigh : Nat → Bool) (limit : Nat) (l : List Nat) : List Nat :=
  if limit < l.length then
    if ((l.take limit).getLast?.map isHigh).getD false then (l.take limit).dropLast else l.take limit
  else l

/-- 修复前：先截断，再脱敏（整段信息上的 `RedactText` 等价于对每段名字各做一次）。 -/
def legacyName (limit : Nat) (secrets : List (List Nat)) (marker name : List Nat) : List Nat :=
  redact secrets marker (name.take limit)

/-- 修复后：先对完整名字脱敏，再截断。 -/
def fixedName (isHigh : Nat → Bool) (limit : Nat) (secrets : List (List Nat)) (marker name : List Nat) :
    List Nat :=
  cut isHigh limit (redact secrets marker name)

/-! ## 修复前反例 -/

/-- 反例用的 secret（像一个 Bearer token）与带前缀的服务端名：secret 跨过截断上限 6。 -/
def secret : List Nat := [71, 72, 73, 74, 75, 76, 77, 78]
def marker : List Nat := [0]
def foreignName : List Nat := [1, 2, 3, 4] ++ secret
def noHigh : Nat → Bool := fun _ => false

/-- 完整名字脱敏后只剩前缀与标记。 -/
theorem full_redaction_hides_secret : redact [secret] marker foreignName = [1, 2, 3, 4, 0] := by decide

/-- **反例**：先截断再脱敏时，secret 的前两个符号原样留在输出里。 -/
theorem legacy_leaks_secret_prefix :
    legacyName 6 [secret] marker foreignName = [1, 2, 3, 4, 71, 72] := by decide

/-- 泄露出来的片段确实是 secret 的一段，而完整脱敏结果里没有它。 -/
theorem legacy_fragment_hidden_by_full_redaction :
    [71, 72].IsInfix secret ∧ [71, 72].IsInfix (legacyName 6 [secret] marker foreignName)
      ∧ ¬ [71, 72].IsInfix (redact [secret] marker foreignName) := by
  refine ⟨⟨[], [73, 74, 75, 76, 77, 78], rfl⟩, ⟨[1, 2, 3, 4], [], by decide⟩, ?_⟩
  rw [full_redaction_hides_secret]
  rintro ⟨s, t, h⟩
  have hlen := congrArg List.length h
  simp only [List.length_append, List.length_cons, List.length_nil] at hlen
  match s, t, h with
  | [], _, h => simp at h
  | [_], _, h => simp at h
  | [_, _], _, h => simp at h
  | [_, _, _], _, h => simp at h
  | [_, _, _, _], _, h => simp at h
  | _ :: _ :: _ :: _ :: _ :: _, _, _ => simp at hlen; omega

/-- 修复前的输出不是完整脱敏结果的前缀——它多暴露了内容。 -/
theorem legacy_not_prefix_of_full_redaction :
    ¬ (legacyName 6 [secret] marker foreignName).IsPrefix (redact [secret] marker foreignName) := by
  rw [legacy_leaks_secret_prefix, full_redaction_hides_secret]
  rintro ⟨t, h⟩
  simp at h

#eval legacyName 6 [secret] marker foreignName

/-! ## 修复后回归定理 -/

/-- 截断结果总是原文的前缀（含代理对回退）。 -/
theorem cut_prefix (isHigh : Nat → Bool) (limit : Nat) (l : List Nat) : (cut isHigh limit l).IsPrefix l := by
  unfold cut
  split
  · split
    · exact (List.dropLast_prefix _).trans (List.take_prefix _ _)
    · exact List.take_prefix _ _
  · exact List.prefix_refl l

/-- **回归定理**：修复后每个名字的输出都是它完整脱敏结果的前缀。 -/
theorem fixed_name_prefix_of_full_redaction (isHigh : Nat → Bool) (limit : Nat)
    (secrets : List (List Nat)) (marker name : List Nat) :
    (fixedName isHigh limit secrets marker name).IsPrefix (redact secrets marker name) :=
  cut_prefix isHigh limit _

/-- **回归定理**：输出里出现的任何片段都已出现在完整脱敏结果里——完整脱敏藏住的 secret 片段，
    截断不会把它重新暴露出来。 -/
theorem fixed_name_reveals_nothing_beyond_full_redaction (isHigh : Nat → Bool) (limit : Nat)
    (secrets : List (List Nat)) (marker name fragment : List Nat)
    (h : fragment.IsInfix (fixedName isHigh limit secrets marker name)) :
    fragment.IsInfix (redact secrets marker name) :=
  h.trans (fixed_name_prefix_of_full_redaction isHigh limit secrets marker name).isInfix

/-- 同一个反例输入在修复后只输出前缀与标记。 -/
theorem fixed_example_redacts_before_cut :
    fixedName noHigh 6 [secret] marker foreignName = [1, 2, 3, 4, 0] := by decide

/-- 截断上限落在代理对中间（第 6 个是高代理项 99）时，整对一起去掉。 -/
theorem cut_drops_split_surrogate_pair :
    cut (fun n => n == 99) 6 [1, 2, 3, 4, 5, 99, 100, 6] = [1, 2, 3, 4, 5] := by decide

/-! ## 非字符串 name：归入协议错误，不再抛未包装异常 -/

/-- inventory 条目 name 的 JSON 形状。 -/
inductive NameShape where
  | str (value : List Nat)
  | number
  | object
  | absent
  deriving DecidableEq, Repr

/-- 一条 inventory 条目：name 形状，以及是否已连接或带工具（越界判定只看这两项）。 -/
structure InventoryEntry where
  name : NameShape
  live : Bool
  deriving DecidableEq, Repr

/-- 校验结果：通过、领域错误 `ProtocolError`、未包装异常。 -/
inductive Outcome where
  | ok
  | protocolError
  | unwrappedCrash
  deriving DecidableEq, Repr

/-- 修复前读 name：`GetValue<string>()` 对数字、对象抛异常（`none` 表示抛出）。 -/
def legacyReadName : NameShape → Option (Option (List Nat))
  | .str value => some (some value)
  | .absent => some none
  | .number | .object => none

/-- 修复后读 name：`TryGetValue<string>`，非字符串当作缺失。 -/
def fixedReadName : NameShape → Option (List Nat)
  | .str value => some value
  | _ => none

/-- spec 里的服务端名列表 `specNames` 之外、已连接或带工具即越界。 -/
def foreignFixed (specNames : List (List Nat)) (entry : InventoryEntry) : Bool :=
  entry.live && !(specNames.contains ((fixedReadName entry.name).getD []))

/-- 修复后的越界判定：任何条目越界即协议错误，否则通过；不存在异常出口。 -/
def verifyFixed (specNames : List (List Nat)) (entries : List InventoryEntry) : Outcome :=
  if entries.any (foreignFixed specNames) then .protocolError else .ok

/-- 修复前：遍历时先读 name，遇到数字或对象直接抛出。 -/
def verifyLegacy (specNames : List (List Nat)) (entries : List InventoryEntry) : Outcome :=
  match entries.mapM (fun entry => legacyReadName entry.name) with
  | none => .unwrappedCrash
  | some names =>
    if (entries.zip names).any (fun (entry, name) => entry.live && !(specNames.contains (name.getD [])))
    then .protocolError else .ok

/-- **反例**：已连接、name 是数字的越界条目让修复前的校验抛未包装异常。 -/
theorem legacy_numeric_name_crashes :
    verifyLegacy [[5]] [{ name := .str [5], live := true }, { name := .number, live := true }]
      = .unwrappedCrash := by decide

/-- 同一输入在修复后得到协议错误，仍然 fail closed。 -/
theorem fixed_numeric_name_is_protocol_error :
    verifyFixed [[5]] [{ name := .str [5], live := true }, { name := .number, live := true }]
      = .protocolError := by decide

/-- **回归定理**：修复后的校验从不走未包装异常出口。 -/
theorem fixed_never_crashes (specNames : List (List Nat)) (entries : List InventoryEntry) :
    verifyFixed specNames entries ≠ .unwrappedCrash := by
  unfold verifyFixed
  split <;> simp

/-- **回归定理**：已连接、name 不是字符串的条目在修复后一定触发协议错误（不会因读不到名字被放行）。 -/
theorem fixed_live_non_string_name_fails_closed (specNames : List (List Nat)) (entries : List InventoryEntry)
    (shape : NameShape) (hshape : ∀ value, shape ≠ .str value) (hspec : [] ∉ specNames)
    (hmem : { name := shape, live := true } ∈ entries) :
    verifyFixed specNames entries = .protocolError := by
  unfold verifyFixed
  have hread : fixedReadName shape = none := by
    cases shape with
    | str value => exact absurd rfl (hshape value)
    | number => rfl
    | object => rfl
    | absent => rfl
  have hforeign : foreignFixed specNames { name := shape, live := true } = true := by
    simp [foreignFixed, hread, hspec]
  have hany : entries.any (foreignFixed specNames) = true :=
    List.any_eq_true.mpr ⟨_, hmem, hforeign⟩
  simp [hany]

end LongeFormal.Protocols.CodexForeignMcpDiagnostic
