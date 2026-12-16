/-
# LongeFormal.LocalStorage.DaclProvenance —— Windows DACL 来源标记归一与普通 ACE 幂等折叠

## 对应 C# 源与成员锚点
- `src/Longe.LocalStorage/WindowsPathSecurity.cs`
  - `NormalizeDaclProvenance(string)`：剥除 header 的 `AI`（auto-inherited）标记与
    ACE flags 的 `ID`（INHERITED_ACE）标记；随后对相邻、完全相同的标准普通
    （`ACCESS_ALLOWED_ACE_TYPE` / `ACCESS_DENIED_ACE_TYPE`，即 `(A;` 与 `(D;`）ACE
    进行幂等折叠；保留非普通 ACE、不同 ACE 顺序、保护位 `P`、SACL 与 owner 原样。
  - `HaveEquivalentPermissions(string?, string?)`：归一后文本全等比对。
  - `NormalizeAce(string, int, int)`：单条 ACE 的来源标记剥除与保留字段提取。
  - `IsStandardPlainAce(string)`：按前缀 `(A;` / `(D;` 识别标准普通 Allow/Deny ACE。
- `src/Longe.LocalStorage/AtomicFile.cs`
  - `WriteAsync`（PreserveExisting 分支）：syscall 后复核 `targetBefore.SamePermissions(targetAfterSyscall)`。
    在 Windows 上使用 `File.Replace` 替换非受保护（无 `P`）继承目标时，系统会
    保留显式 ACE 并重新合并父目录继承的 ACE，产生形如
    `D:AI(A;;FA;;;SID)(A;ID;FA;;;SID)` 的 published DACL。旧规则剥除 AI/ID 后产生两个
    相邻完全相同的 Allow ACE，导致与单 ACE 的 `before`（`D:(A;ID;FA;;;SID)`）在字符串上
    失配，引发 `unexpected target permissions` 假阴性拒绝。
- 真实探针与测试：
  - 真实失败：`tests/Longe.Web.Client.Tests/WebClientRosterPluginHostSettingsTests.cs`
    `TranscriptView_legacy_describes_verbatim_and_unknown_writes_normalize_to_unset`
  - 最小实机探针：`/Users/eanzhao/Code/longe-artifacts/m59/development/takeover-367b3d6a4/acl-probe/{Program.cs,probe.log}`
  - 关联 issue: #1032, #1026
  - 跨平台确定性谓词测试：`tests/Longe.LocalStorage.Tests/WindowsDaclProvenanceTests.cs`
    `Probe_case_reproducing_windows_replace_file_duplicate_aces_is_accepted`

## 建模假设与边界说明
- `isStandardPlain` 与 C# 语义对齐：
  - C# 生产代码 `IsStandardPlainAce` 仅按 `(A;` 与 `(D;` 前缀判定；在 Win32 API 产生的合法 SDDL 中，
    普通 Allow/Deny（A/D）类型均为 6 个标准分号字段，无扩展对象/条件载荷（Object/Callback ACE 另有
    独立类型 OA/OD/XA/XD）；模型中保留 `opaquePayload` 作为比较框架字段，不假称 C# 进行了字段数解析或计数；
  - 非普通 ACE（如 Audit、Alarm、Callback XA/XD、Object OA/OD，类型为 audit 或 other）不执行折叠，
    保留其原样文本。
- `evalBit` 与适用性（eligibility）精化：
  - `evalBit` 仅为普通 ACE、单权限位、匹配谓词已精化后的数学抽象，不宣称完整 Windows AccessCheck；
  - 适用性（eligibility）：Windows AccessCheck 中 `INHERIT_ONLY_ACE`（`IO`）标志在计算非容器叶子对象访问时
    不生效，以及访问令牌主体匹配等，精化为适用性断言 `eligibility : Ace → Bool`；
  - 继承来源无关性假设：`helig : ∀ a, eligibility (stripInherited a) = eligibility a` 与
    `hinv : ∀ a, opaqueEnv (stripInherited a) = opaqueEnv a`，即 ACE 的继承来源（是否带 ID 标志）
    不改变其对目标对象的适用性判定，亦不改变环境对其语义的解释；
  - 证明核心：相邻完全相同的普通 ACE 在任意适用性断言、任意前后缀序列和后续评估中恒等（幂等）；
  - 比较器接受的两组 DACL 保持相同的授权判定；
  - 旧比较器对真实探针 published DACL 产生假阴性拒绝（RED），新比较器正确接受（GREEN）。

## 抽象掉的东西（明确未建模范围）
- 操作系统访问令牌（Token）、主安全标识符与用户组（User & Group SIDs）、受限/仅拒绝（Deny-Only）SID 列表；
- 特权检查（Owner Privileges，如 SeSecurityPrivilege / SeTakeOwnershipPrivilege）；
- 通用映射（Generic Access Rights Mapping，如 GENERIC_READ → FILE_GENERIC_READ）；
- NULL DACL（完全无限制访问）与空 DACL（拒绝任何访问）的特殊边界；
- SACL 审计事件落入 Windows 安全事件日志的系统 I/O 细节；
- Win32 SDDL 字符串的具体十六进制与 GUID 字符串编解码细节；
- 文件句柄生命周期、原子发布与临时文件替换（已由 `AtomicPublish` 模块承接覆盖）。
-/

namespace LongeFormal.LocalStorage.DaclProvenance

inductive AceType where
  | allow
  | deny
  | audit
  | other
  deriving DecidableEq, Repr

structure Ace where
  type : AceType
  inherited : Bool
  flags : Nat
  rights : Nat
  sid : Nat
  opaquePayload : Nat
  deriving DecidableEq, Repr

structure Dacl where
  autoInherited : Bool
  isProtected : Bool
  aces : List Ace
  deriving DecidableEq, Repr

inductive Decision where
  | granted
  | denied
  | custom : Nat → Decision
  deriving DecidableEq, Repr

/-- 识别标准普通 ACE：仅识别类型为 Allow 或 Deny 的普通 ACE（与 C# IsStandardPlainAce 前缀判断一致）。 -/
def isStandardPlain (a : Ace) : Bool :=
  match a.type with
  | .allow | .deny => true
  | _ => false

/--
抽象单权限位 AccessCheck 评估器：
- 对标准普通 ACE，在满足适用性断言 eligibility 时执行主体与权限位匹配；
  未通过适用性检查的普通 ACE（如带 IO / INHERIT_ONLY 标志在叶子文件上不适用）
  由 eligibility 过滤并继续扫描后续 ACE；
- 对非普通 ACE（如 Audit、Callback、Object）委托给不透明环境契约 opaqueEnv；
- 扫描完毕未决时默认拒绝（Default Deny）。
-/
def evalBit
    (opaqueEnv : Ace → Option Decision)
    (eligibility : Ace → Bool)
    (caller : Nat) (bit : Nat) : List Ace → Decision
  | [] => .denied
  | ace :: rest =>
    if isStandardPlain ace then
      if eligibility ace && ace.sid == caller && Nat.testBit ace.rights bit then
        match ace.type with
        | .allow => .granted
        | .deny => .denied
        | _ => evalBit opaqueEnv eligibility caller bit rest
      else
        evalBit opaqueEnv eligibility caller bit rest
    else
      match opaqueEnv ace with
      | some d => d
      | none => evalBit opaqueEnv eligibility caller bit rest

/-- 剥除 ACE 的继承来源标志（ID），保留所有其他标志与载荷。 -/
def stripInherited (a : Ace) : Ace :=
  { a with inherited := false }

/-- 辅助函数：折叠相邻且完全相同的标准普通 ACE。 -/
def foldAdjacentHelper (prev : Option Ace) : List Ace → List Ace
  | [] => []
  | a :: rest =>
    match prev with
    | some p =>
      if isStandardPlain p && p == a then
        foldAdjacentHelper (some p) rest
      else
        a :: foldAdjacentHelper (some a) rest
    | none =>
      a :: foldAdjacentHelper (some a) rest

/-- 对 ACE 列表执行相邻普通 ACE 幂等折叠。 -/
def foldAdjacentPlain (aces : List Ace) : List Ace :=
  foldAdjacentHelper none aces

structure NormalizedDacl where
  isProtected : Bool
  aces : List Ace
  deriving DecidableEq, Repr

/-- 新归一化规则：剥除来源标记并折叠相邻完全相同的普通 ACE。 -/
def normalizeDacl (d : Dacl) : NormalizedDacl :=
  { isProtected := d.isProtected, aces := foldAdjacentPlain (d.aces.map stripInherited) }

/-- 新权限等价比较器。 -/
def equivalentDacl (d1 d2 : Dacl) : Bool :=
  normalizeDacl d1 == normalizeDacl d2

/-- 旧归一化规则（仅剥除 AI / ID，不折叠相邻重复 ACE）。 -/
def oldNormalizeDacl (d : Dacl) : NormalizedDacl :=
  { isProtected := d.isProtected, aces := d.aces.map stripInherited }

/-- 旧权限等价比较器。 -/
def oldEquivalentDacl (d1 d2 : Dacl) : Bool :=
  oldNormalizeDacl d1 == oldNormalizeDacl d2

theorem evalBit_cons
    (opaqueEnv : Ace → Option Decision)
    (eligibility : Ace → Bool)
    (caller bit : Nat) (a : Ace) (rest : List Ace) :
    evalBit opaqueEnv eligibility caller bit (a :: rest) =
      if isStandardPlain a then
        if eligibility a && a.sid == caller && Nat.testBit a.rights bit then
          match a.type with
          | .allow => .granted
          | .deny => .denied
          | _ => evalBit opaqueEnv eligibility caller bit rest
        else
          evalBit opaqueEnv eligibility caller bit rest
      else
        match opaqueEnv a with
        | some d => d
        | none => evalBit opaqueEnv eligibility caller bit rest := rfl

/-- 定理：相邻且完全相同的普通 ACE 在单位评估下对任意适用性条件完全幂等。 -/
theorem evalBit_adjacent_plain_idempotent
    (opaqueEnv : Ace → Option Decision)
    (eligibility : Ace → Bool)
    (caller bit : Nat) (a : Ace)
    (hp : isStandardPlain a = true) (rest : List Ace) :
    evalBit opaqueEnv eligibility caller bit (a :: a :: rest) =
    evalBit opaqueEnv eligibility caller bit (a :: rest) := by
  rw [evalBit_cons, evalBit_cons (a := a)]
  rw [hp]
  dsimp
  by_cases h : (eligibility a && a.sid == caller && Nat.testBit a.rights bit) = true
  · simp [h]
    cases ht : a.type
    · rfl
    · rfl
    · revert hp; simp [isStandardPlain, ht]
    · revert hp; simp [isStandardPlain, ht]
  · simp [h]

/-- 引理：对折叠辅助函数保持单位评估结果不变。 -/
theorem evalBit_foldAdjacentHelper_some
    (opaqueEnv : Ace → Option Decision)
    (eligibility : Ace → Bool)
    (caller bit : Nat) (p : Ace) (rest : List Ace) :
    evalBit opaqueEnv eligibility caller bit (p :: foldAdjacentHelper (some p) rest) =
    evalBit opaqueEnv eligibility caller bit (p :: rest) := by
  induction rest generalizing p with
  | nil => rfl
  | cons a rest ih =>
    dsimp [foldAdjacentHelper]
    by_cases hmatch : (isStandardPlain p && p == a) = true
    · have h1 : isStandardPlain p = true := (Bool.and_eq_true _ _).mp hmatch |>.1
      have h2 : p = a := of_decide_eq_true ((Bool.and_eq_true _ _).mp hmatch |>.2)
      simp [hmatch]
      rw [ih p]
      subst h2
      exact (evalBit_adjacent_plain_idempotent opaqueEnv eligibility caller bit p h1 rest).symm
    · simp [hmatch]
      rw [evalBit_cons (a := p), evalBit_cons (a := p)]
      by_cases hp : isStandardPlain p = true
      · rw [hp]
        dsimp
        by_cases hbit : (eligibility p && p.sid == caller && Nat.testBit p.rights bit) = true
        · simp [hbit]
          cases ht : p.type
          · rfl
          · rfl
          · revert hp; simp [isStandardPlain, ht]
          · revert hp; simp [isStandardPlain, ht]
        · simp [hbit]
          exact ih a
      · have hfalse : isStandardPlain p = false := Bool.eq_false_iff.mpr hp
        rw [hfalse]
        dsimp
        cases opaqueEnv p with
        | some d => rfl
        | none => exact ih a

/-- 定理：相邻普通 ACE 折叠严格保持评估决策。 -/
theorem evalBit_foldAdjacentPlain
    (opaqueEnv : Ace → Option Decision)
    (eligibility : Ace → Bool)
    (caller bit : Nat) (aces : List Ace) :
    evalBit opaqueEnv eligibility caller bit (foldAdjacentPlain aces) =
    evalBit opaqueEnv eligibility caller bit aces := by
  cases aces with
  | nil => rfl
  | cons a rest =>
    dsimp [foldAdjacentPlain, foldAdjacentHelper]
    exact evalBit_foldAdjacentHelper_some opaqueEnv eligibility caller bit a rest

/-- 定理：剥除继承标记保持评估决策（在来源无关假设下）。 -/
theorem evalBit_map_stripInherited
    (opaqueEnv : Ace → Option Decision) (hinv : ∀ a, opaqueEnv (stripInherited a) = opaqueEnv a)
    (eligibility : Ace → Bool) (helig : ∀ a, eligibility (stripInherited a) = eligibility a)
    (caller bit : Nat) (aces : List Ace) :
    evalBit opaqueEnv eligibility caller bit (aces.map stripInherited) =
    evalBit opaqueEnv eligibility caller bit aces := by
  induction aces with
  | nil => rfl
  | cons a rest ih =>
    cases a with | mk t inh fl r s op =>
    simp only [List.map]
    rw [evalBit_cons, evalBit_cons (a := ⟨t, inh, fl, r, s, op⟩)]
    dsimp [stripInherited]
    cases t with
    | allow =>
      dsimp [isStandardPlain]
      have helig' := helig ⟨AceType.allow, inh, fl, r, s, op⟩
      dsimp [stripInherited] at helig'
      simp only [helig']
      by_cases h : (eligibility ⟨AceType.allow, inh, fl, r, s, op⟩ && s == caller && Nat.testBit r bit) = true
      · simp [h]
      · simp [h, ih]
    | deny =>
      dsimp [isStandardPlain]
      have helig' := helig ⟨AceType.deny, inh, fl, r, s, op⟩
      dsimp [stripInherited] at helig'
      simp only [helig']
      by_cases h : (eligibility ⟨AceType.deny, inh, fl, r, s, op⟩ && s == caller && Nat.testBit r bit) = true
      · simp [h]
      · simp [h, ih]
    | audit =>
      dsimp [isStandardPlain]
      have hinv' := hinv ⟨AceType.audit, inh, fl, r, s, op⟩
      dsimp [stripInherited] at hinv'
      rw [hinv']
      cases opaqueEnv ⟨AceType.audit, inh, fl, r, s, op⟩ with
      | some d => rfl
      | none => exact ih
    | other =>
      dsimp [isStandardPlain]
      have hinv' := hinv ⟨AceType.other, inh, fl, r, s, op⟩
      dsimp [stripInherited] at hinv'
      rw [hinv']
      cases opaqueEnv ⟨AceType.other, inh, fl, r, s, op⟩ with
      | some d => rfl
      | none => exact ih

/-- 定理：归一化变换严格保持评估决策。 -/
theorem normalizeDacl_preserves_evalBit
    (opaqueEnv : Ace → Option Decision) (hinv : ∀ a, opaqueEnv (stripInherited a) = opaqueEnv a)
    (eligibility : Ace → Bool) (helig : ∀ a, eligibility (stripInherited a) = eligibility a)
    (caller bit : Nat) (d : Dacl) :
    evalBit opaqueEnv eligibility caller bit (normalizeDacl d).aces =
    evalBit opaqueEnv eligibility caller bit d.aces := by
  dsimp [normalizeDacl]
  rw [evalBit_foldAdjacentPlain]
  exact evalBit_map_stripInherited opaqueEnv hinv eligibility helig caller bit d.aces

/-- 定理：权限等价判定严格保持授权决策恒等。 -/
theorem equivalentDacl_preserves_authorization
    (opaqueEnv : Ace → Option Decision) (hinv : ∀ a, opaqueEnv (stripInherited a) = opaqueEnv a)
    (eligibility : Ace → Bool) (helig : ∀ a, eligibility (stripInherited a) = eligibility a)
    (d1 d2 : Dacl) (heq : equivalentDacl d1 d2 = true) (caller bit : Nat) :
    evalBit opaqueEnv eligibility caller bit d1.aces =
    evalBit opaqueEnv eligibility caller bit d2.aces := by
  have hnorm : normalizeDacl d1 = normalizeDacl d2 := of_decide_eq_true heq
  have h1 := normalizeDacl_preserves_evalBit opaqueEnv hinv eligibility helig caller bit d1
  have h2 := normalizeDacl_preserves_evalBit opaqueEnv hinv eligibility helig caller bit d2
  rw [← h1, ← h2, hnorm]

/-- 默认环境契约（无外部决策）。 -/
def defaultOpaqueEnv (_ : Ace) : Option Decision := none

/-- 默认环境契约满足来源标记无关性。 -/
theorem defaultOpaqueEnv_invariant (a : Ace) :
    defaultOpaqueEnv (stripInherited a) = defaultOpaqueEnv a := rfl

/-- 默认适用性断言（全部普通 ACE 适用）。 -/
def defaultEligibility (_ : Ace) : Bool := true

/-- 默认适用性断言满足来源标记无关性。 -/
theorem defaultEligibility_invariant (a : Ace) :
    defaultEligibility (stripInherited a) = defaultEligibility a := rfl

/-! ## 真实探针反例与回归 -/

def probeUserSid : Nat := 1002
def probeFullControl : Nat := 0x1F01FF

def probeBefore : Dacl :=
  { autoInherited := false,
    isProtected := false,
    aces := [⟨.allow, true, 0, probeFullControl, probeUserSid, 0⟩] }

def probePublished : Dacl :=
  { autoInherited := true,
    isProtected := false,
    aces := [⟨.allow, false, 0, probeFullControl, probeUserSid, 0⟩,
             ⟨.allow, true, 0, probeFullControl, probeUserSid, 0⟩] }

/-- 真实探针旧规则假阴性：旧比较器拒绝完全等价的 published DACL。 -/
theorem old_rules_reject_probe : oldEquivalentDacl probeBefore probePublished = false := by
  decide

/-- 真实探针在 Windows 授权语义下完全等价（在默认环境与适用性下）。 -/
theorem probe_authorizations_identical (caller bit : Nat) :
    evalBit defaultOpaqueEnv defaultEligibility caller bit probeBefore.aces =
    evalBit defaultOpaqueEnv defaultEligibility caller bit probePublished.aces := by
  dsimp [probeBefore, probePublished, evalBit, isStandardPlain, defaultEligibility]
  by_cases h : (probeUserSid == caller && Nat.testBit probeFullControl bit) = true
  · simp [h]
  · simp [h]

/-- 修复后新规则正确接受真实探针的 published DACL。 -/
theorem new_rules_accept_probe : equivalentDacl probeBefore probePublished = true := by
  decide

/-! ## 负例：不同权限、顺序、保护位、flags/payload 与不适用 ACE 不折叠 -/

/-- 负例 1：权限变化不折叠，被严格拒绝。 -/
theorem negative_rights_change_rejected :
    equivalentDacl
      { autoInherited := false, isProtected := false, aces := [⟨.allow, false, 0, 1, 100, 0⟩] }
      { autoInherited := false, isProtected := false, aces := [⟨.allow, false, 0, 2, 100, 0⟩] } = false := by
  decide

/-- 负例 2：Allow/Deny 相对顺序变化改变安全语义，被严格拒绝。 -/
theorem negative_order_change_rejected :
    equivalentDacl
      { autoInherited := false, isProtected := false,
        aces := [⟨.deny, false, 0, 1, 100, 0⟩, ⟨.allow, false, 0, 1, 200, 0⟩] }
      { autoInherited := false, isProtected := false,
        aces := [⟨.allow, false, 0, 1, 200, 0⟩, ⟨.deny, false, 0, 1, 100, 0⟩] } = false := by
  decide

/-- 负例 3：DACL protection 位 (P) 变化被严格拒绝。 -/
theorem negative_protection_change_rejected :
    equivalentDacl
      { autoInherited := false, isProtected := true, aces := [⟨.allow, false, 0, 1, 100, 0⟩] }
      { autoInherited := false, isProtected := false, aces := [⟨.allow, false, 0, 1, 100, 0⟩] } = false := by
  decide

/-- 负例 4：非相邻的重复 ACE 不折叠（保持次序）。 -/
theorem negative_non_adjacent_duplicates_not_folded :
    foldAdjacentPlain
      [⟨.allow, false, 0, 1, 100, 0⟩, ⟨.allow, false, 0, 2, 200, 0⟩, ⟨.allow, false, 0, 1, 100, 0⟩] =
      [⟨.allow, false, 0, 1, 100, 0⟩, ⟨.allow, false, 0, 2, 200, 0⟩, ⟨.allow, false, 0, 1, 100, 0⟩] := by
  decide

/-- 负例 5：非普通 ACE（如 audit）即使相邻且完全相同亦不折叠。 -/
theorem negative_audit_aces_not_folded :
    foldAdjacentPlain [⟨.audit, false, 0, 1, 100, 0⟩, ⟨.audit, false, 0, 1, 100, 0⟩] =
      [⟨.audit, false, 0, 1, 100, 0⟩, ⟨.audit, false, 0, 1, 100, 0⟩] := by
  decide

/-- 负例 6：保留的非 ID 标志（如 CI, OI, IO, NP 等）不同时不折叠，被严格拒绝。 -/
theorem negative_flags_change_rejected :
    equivalentDacl
      { autoInherited := false, isProtected := false, aces := [⟨.allow, false, 1, 1, 100, 0⟩] }
      { autoInherited := false, isProtected := false, aces := [⟨.allow, false, 2, 1, 100, 0⟩] } = false := by
  decide

/-- 负例 7：保留的对象 GUID、回调条件或扩展 payload 不同时不折叠，被严格拒绝。 -/
theorem negative_payload_change_rejected :
    equivalentDacl
      { autoInherited := false, isProtected := false, aces := [⟨.other, false, 0, 1, 100, 10⟩] }
      { autoInherited := false, isProtected := false, aces := [⟨.other, false, 0, 1, 100, 20⟩] } = false := by
  decide

/-- 负例 8：带扩展载荷的非普通 ACE（如回调 XA/XD 或对象 OA/OD，类型为 other）即使相邻且完全相同亦不折叠。 -/
theorem negative_payload_aces_not_folded :
    foldAdjacentPlain [⟨.other, false, 0, 1, 100, 10⟩, ⟨.other, false, 0, 1, 100, 10⟩] =
      [⟨.other, false, 0, 1, 100, 10⟩, ⟨.other, false, 0, 1, 100, 10⟩] := by
  decide

end LongeFormal.LocalStorage.DaclProvenance
