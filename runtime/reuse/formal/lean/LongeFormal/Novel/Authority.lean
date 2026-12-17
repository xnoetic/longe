/-
小说作品权威（M58 N01/N03）：块级 CAS 的事务语义、提交幂等、来源区间安全切片。

C# 锚点（扩展包 `extensions/longe-plugin-novel-core`）：
- `LocalNovelStore.Commits.cs`：`PlanCommit`、`ApplyBlockPatches`（原始 blockVersions 做块级 CAS）、
  `NovelRestoreRequest` 的恢复路径
- `LocalNovelStore.cs`：`RunPlannedAsync`（requestId 幂等 + payloadHash）、`VerifyAndApply`（journal 链）
- `LocalNovelStore.Archive.cs`：`TrySlice`（区间安全校验）、`SourceFailure` / `PinnedSources`（来源核验）

建模假设：
- 块版本是每个块的单调计数器（`String → Nat`），块级 CAS 在同一事务里**只用事务入口的原始版本**判定，
  因此同一事务的 `unlock → upsert → lock` 链不会被自己的前一步判成 stale；
- requestId 幂等只在载荷哈希相等时命中，同键不同载荷一律拒绝；
- 来源切片在 Int32 上运算，溢出按 C# 环绕语义（`wrappedAdd`）。

抽象掉：JSON 序列化、真实文件 I/O 与 fsync、跨进程租约、哈希抗碰撞（把哈希当不透明 `Nat`）。
journal 的**提交点 → 缓存失效 → 重放/恢复**由本模块末尾的极简状态模型覆盖；LocalStorage 模型只
覆盖“文件如何原子发布”，不代替这里的顺序语义（两者不可互相顶替）。
-/
namespace LongeFormal.Novel.Authority

/-- 文档状态：修订号 + 每块版本（`version : String → Nat`）。 -/
structure DocState where
  revision : Nat
  version : String → Nat

/-- 把某块版本 +1（其它块不变）。 -/
def bumpVersion (d : DocState) (id : String) : DocState :=
  { d with version := fun x => if x = id then d.version x + 1 else d.version x }

theorem bump_increases (d : DocState) (id : String) :
    (bumpVersion d id).version id = d.version id + 1 := by
  simp [bumpVersion]

theorem bump_leaves_others (d : DocState) (id x : String) (h : x ≠ id) :
    (bumpVersion d id).version x = d.version x := by
  simp [bumpVersion, h]

/-- 块级 CAS（修复后）：按事务入口的原始版本判定，不读工作副本。 -/
def applyBlockCas (original working : DocState) (id : String) (expected : Nat) : Option DocState :=
  if original.version id = expected then some (bumpVersion working id) else none

theorem block_cas_reads_original
    (original working : DocState) (id : String) (expected : Nat) :
    (applyBlockCas original working id expected).isSome ↔ original.version id = expected := by
  unfold applyBlockCas
  split <;> simp_all

/-- 同一事务里 unlock → upsert → lock 都声明原始版本：三步全部接受。 -/
theorem same_transaction_chain_accepts
    (original : DocState) (id : String) (expected : Nat)
    (h : original.version id = expected) :
    ∃ s1 s2,
      applyBlockCas original original id expected = some s1 ∧
      applyBlockCas original s1 id expected = some s2 := by
  refine ⟨bumpVersion original id, bumpVersion (bumpVersion original id) id, ?_, ?_⟩
  · simp [applyBlockCas, h]
  · simp [applyBlockCas, h]

/-- 修复前的规则：按工作副本版本判定。 -/
def applyBlockCasStale (working : DocState) (id : String) (expected : Nat) : Option DocState :=
  if working.version id = expected then some (bumpVersion working id) else none

/-- 反例（修复前）：同事务第二条补丁会被自己前一步的版本推进判成 stale。 -/
theorem stale_rule_rejects_chain
    (original : DocState) (id : String) (expected : Nat)
    (h : original.version id = expected) :
    applyBlockCasStale (bumpVersion original id) id expected = none := by
  unfold applyBlockCasStale
  have : (bumpVersion original id).version id ≠ expected := by
    rw [bump_increases, h]
    omega
  simp [this]

/-- 文档级 CAS：期望修订不符时不写入。 -/
def applyDocCas (original : DocState) (expected : Nat) (next : DocState) : Option DocState :=
  if original.revision = expected then some { next with revision := expected + 1 } else none

theorem doc_cas_mismatch_no_write (original next : DocState) (expected : Nat)
    (h : original.revision ≠ expected) :
    applyDocCas original expected next = none := by
  simp [applyDocCas, h]

/-- 提交回执（幂等键 = requestId + 载荷哈希）。 -/
structure Receipt where
  requestId : String
  payloadHash : Nat
  revision : Nat

structure Store where
  doc : DocState
  receipts : List Receipt

/-- 提交：先查 requestId 回执；同键同载荷是重放，同键异载荷拒绝；否则做文档 CAS。 -/
def commit (s : Store) (requestId : String) (hash : Nat) (expected : Nat) : Option Store :=
  match s.receipts.find? (fun r => r.requestId = requestId) with
  | some r => if r.payloadHash = hash then some s else none
  | none =>
      if s.doc.revision = expected then
        some
          { doc := { s.doc with revision := expected + 1 },
            receipts := { requestId := requestId, payloadHash := hash, revision := expected + 1 } :: s.receipts }
      else none

/-- 幂等重放返回原状态（不重跑 CAS、不双写）。 -/
theorem replay_is_noop (s : Store) (requestId : String) (expected : Nat) (r : Receipt)
    (hfind : s.receipts.find? (fun x => x.requestId = requestId) = some r) :
    commit s requestId r.payloadHash expected = some s := by
  simp [commit, hfind]

/-- 同 requestId 不同载荷一律拒绝（不允许静默覆盖）。 -/
theorem conflicting_replay_rejected (s : Store) (requestId : String) (hash expected : Nat) (r : Receipt)
    (hfind : s.receipts.find? (fun x => x.requestId = requestId) = some r)
    (hne : r.payloadHash ≠ hash) :
    commit s requestId hash expected = none := by
  simp [commit, hfind, hne]

/-- 跨进程写者的 stale 判定：期望修订不符即拒绝，绝不盲写。 -/
theorem stale_writer_rejected (s : Store) (next : DocState)
    (h : s.doc.revision ≠ next.revision) :
    applyDocCas s.doc next.revision next = none := by
  exact doc_cas_mismatch_no_write s.doc next next.revision h

/-! ### 来源区间安全切片（int 溢出反例） -/

/-- Int32 环绕加法：模拟 C# `span.Start + span.Length`。 -/
def wrappedAdd (start length : Int) : Int :=
  ((start + length + 2147483648) % 4294967296) - 2147483648

/-- 修复后的判定：先校验起点在界内，再用 `length ≤ textLen - start`。 -/
def sliceSafe (start length textLen : Nat) : Bool :=
  start ≤ textLen && length ≤ textLen - start

/-- 修复前的判定：`start + length ≤ textLen`（Int32 溢出后可能为负而误判通过）。 -/
def oldAccepts (start length textLen : Nat) : Bool :=
  wrappedAdd (start : Int) (length : Int) ≤ (textLen : Int)

/-- 修复后：通过即两个边界都成立（不会越界）。 -/
theorem slice_safe_bounds (start length textLen : Nat)
    (h : sliceSafe start length textLen = true) :
    start ≤ textLen ∧ start + length ≤ textLen := by
  simp only [sliceSafe, Bool.and_eq_true, decide_eq_true_eq] at h
  obtain ⟨hstart, hlength⟩ := h
  have hsum : length + start ≤ textLen := (Nat.le_sub_iff_add_le hstart).mp hlength
  omega

/-- 最小反例：`start = 2^31-1, length = 10` 在 Int32 上回绕成负数，旧判定误放行。 -/
theorem old_check_accepts_overflow :
    oldAccepts 2147483647 10 4 = true ∧ sliceSafe 2147483647 10 4 = false := by
  refine ⟨?_, ?_⟩ <;> decide

/-- 修复后：同样的输入被拒绝（回到 `novel/source-unresolved`，无副作用）。 -/
theorem overflow_rejected (start length textLen : Nat)
    (h : textLen - start < length) (hs : start ≤ textLen) :
    sliceSafe start length textLen = false := by
  simp [sliceSafe, hs]
  omega


/-! ### 作者基线指针依赖（P3 反馈 #6） -/

/-- 分支上的作者基线指针（Canon/Intent）。 -/
structure Baselines where
  canon : Option String
  intent : Option String
  deriving DecidableEq, Repr

/-- 提交声明的基线依赖（可选）：只有基于基线的生成才声明它。 -/
structure BaselineDependency where
  canon : Option String
  intent : Option String
  deriving DecidableEq, Repr

def pointerChanged (expected : BaselineDependency) (current : Baselines) : Bool :=
  decide (expected.canon ≠ current.canon) || decide (expected.intent ≠ current.intent)

/-- 生成基于旧基线、而指针已经改指：必须拒绝（即使旧基线文档本身没改）。 -/
theorem pointer_change_rejects_dependent_generation (expected : BaselineDependency) (current : Baselines)
    (h : expected.canon ≠ current.canon ∨ expected.intent ≠ current.intent) :
    pointerChanged expected current = true := by
  rcases h with h | h
  · simp [pointerChanged, h]
  · simp [pointerChanged, h]

theorem unchanged_pointer_accepts_dependent_generation (expected : BaselineDependency) (current : Baselines)
    (hc : expected.canon = current.canon) (hi : expected.intent = current.intent) :
    pointerChanged expected current = false := by
  simp [pointerChanged, hc, hi]

/-- 不声明基线依赖的普通保存不受指针变化影响（不全书粗串行）。 -/
def baselineGate (dependency : Option BaselineDependency) (current : Baselines) : Bool :=
  match dependency with
  | none => true
  | some expected => !pointerChanged expected current

theorem ordinary_save_ignores_baseline_pointer (current : Baselines) :
    baselineGate none current = true := by
  simp [baselineGate]

theorem dependent_generation_checks_pointer (expected : BaselineDependency) (current : Baselines)
    (h : pointerChanged expected current = true) :
    baselineGate (some expected) current = false := by
  simp [baselineGate, h]


/-! ### journal 提交点 / 缓存失效 / 重放（本模块自证，不外包给 LocalStorage） -/

/-- 极简 journal 状态：已提交记录（append-only）、内存缓存视图、缓存是否可信。 -/
structure Journal where
  committed : List Nat
  cache : List Nat
  trusted : Bool

/-- 正常提交：先追加到盘（提交点），再更新缓存。 -/
def commitRecord (journal : Journal) (record : Nat) : Journal :=
  { committed := journal.committed ++ [record]
    cache := journal.cache ++ [record]
    trusted := journal.trusted }

/-- 提交点**之前**失败：盘上没有记录，缓存必须被标为不可信（不得再据旧内存写）。 -/
def crashBeforeCommit (journal : Journal) : Journal :=
  { journal with trusted := false }

/-- 提交点**之后**失败：盘上已有记录，缓存不可信，下次严格从盘重放补齐。 -/
def crashAfterCommit (journal : Journal) (record : Nat) : Journal :=
  { committed := journal.committed ++ [record], cache := journal.cache, trusted := false }

/-- 恢复：以盘上已提交记录重建缓存，并把缓存重新标为可信。 -/
def replay (journal : Journal) : Journal :=
  { committed := journal.committed, cache := journal.committed, trusted := true }

/-- 只有可信缓存才允许继续基于内存写；未知/失效必须先重放。 -/
def canWriteFromCache (journal : Journal) : Bool := journal.trusted

theorem crash_before_commit_hides_write (journal : Journal) :
    (crashBeforeCommit journal).committed = journal.committed := rfl

theorem crash_before_commit_distrusts_cache (journal : Journal) :
    (crashBeforeCommit journal).trusted = false := rfl

theorem crash_after_commit_keeps_record (journal : Journal) (record : Nat) :
    (crashAfterCommit journal record).committed = journal.committed ++ [record] := rfl

/-- 提交后崩溃：重放把该记录补齐到缓存（恰好一次，不重复也不丢）。 -/
theorem replay_after_commit_applies_record_once (journal : Journal) (record : Nat) :
    (replay (crashAfterCommit journal record)).cache = journal.committed ++ [record] := rfl

/-- 提交前崩溃：重放后缓存里没有这条记录（无可见写）。 -/
theorem replay_after_precommit_crash_hides_record (journal : Journal) :
    (replay (crashBeforeCommit journal)).cache = journal.committed := rfl

/-- 重放把缓存恢复成与盘完全一致，并重新可信。 -/
theorem replay_restores_exact_committed (journal : Journal) :
    (replay journal).cache = journal.committed ∧ (replay journal).trusted = true :=
  ⟨rfl, rfl⟩

/-- 缓存不可信时不得以旧内存为基础继续写（必须先重放）。 -/
theorem stale_cache_cannot_write (journal : Journal) (h : journal.trusted = false) :
    canWriteFromCache journal = false := by
  simp [canWriteFromCache, h]

theorem trusted_cache_can_write (journal : Journal) (h : journal.trusted = true) :
    canWriteFromCache journal = true := by
  simp [canWriteFromCache, h]

/-- 缓存落后的提交在重放后不丢记录：盘上内容不受内存状态影响。 -/
theorem replay_is_disk_authoritative (journal : Journal) :
    (replay { journal with cache := [], trusted := false }).cache = journal.committed := rfl

end LongeFormal.Novel.Authority
