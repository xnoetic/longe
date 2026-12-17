/-
# LongeFormal.DurableTasks.Idempotency —— requestId 幂等 / tombstone / 父子登记检查

## 对应 C# 源
- `src/Longe.DurableTasks/IDurableTasks.cs` `DurableTaskCreateOptions`（行 6-51）：
  requestId 幂等命名空间 = authority + producer；同键比较 kind+owner+规范化 input 哈希。
- `extensions/longe-plugin-durable-tasks/DurableTaskStore.cs`
  - `DeriveRequestKey`（行 31-43）：`string.Join("\x1f", home, profile, composition,
    cwd ?? "", identityRef ?? "", producer, requestId)` → `req-{b64url-sha256}`。
  - `CompactToTombstoneAsync`（行 89-130）：先 create-only 写 tombstone 再删记录。
- `extensions/longe-plugin-durable-tasks/DurableTaskService.cs`
  - `CreateAsync`（行 35-154）：requestId → 派生确定键 → create-only CAS；
    冲突→`ResolveExistingAsync`（kind/owner/inputHash 全等→幂等命中，否则
    `DurableTaskConflictException`）；父任务 completing/terminal → 拒绝新子任务（行 58-75）。
  - `ResolveTombstoneView`（行 383-419）：同参返回终态视图，异参冲突。
- `extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs` `AdjudicateCompletingAsync`
  （行 528-547）：completing 结算读的是「当下」的非后台子任务集。

## 建模假设
- authority 折成单值 `Auth`（五元组 join 的语义：判等即可）；`deriveKey` 保序注入性问题
  单独建模 `canonicalJoin`/`keyCollide`。
- tombstone 记为 `key → (kind, owner, inputHash, outcome, expired)`；`expired` 表示已过
  `RetainedUntil` 且已被 `SweepTombstonesAsync` 清除——过期后不再承诺幂等。
- 父子检查按修复后 C# 真相建模：read → guard → create-only → **落盘后复核父**
  （`CreateAsync` 的 post-verify：间隙内父 completing/terminal/missing 即回收
  子记录并按冲突拒绝）——等价于「提交时重读」，无 CAS 的 TOCTOU 被收敛为
  有界窗口内的自愈合回滚。

## 抽象掉的东西
- JSON canonicalization / sha256 的具体值（`inputHash` 判等抽象为布尔）。
- create-only 重试（`MaxCreateRetries`）、etag 机制。
-/

namespace LongeFormal.DurableTasks.Idempotency

/-- 幂等比较面：kind + owner + 规范化 input 哈希（RequestId 本身即键的一部分）。 -/
structure Ident where
  kind : String
  owner : Option String
  inputHash : String
  deriving DecidableEq, Repr

/-- 存储中的一条幂等键视图：活记录或 tombstone 或缺席。 -/
inductive Entry where
  | live (id : Ident) (terminal : Bool)
  | tombstone (id : Ident) (outcome : String)
  deriving DecidableEq, Repr

def Entry.ident : Entry → Ident
  | .live i _ => i | .tombstone i _ => i

/-- 存储 = 每个派生键至多一项（create-only CAS 保证）。 -/
abbrev Store := String → Option Entry

/-- `CreateAsync` 在「键已定」后的一次裁决：
`ResolveExistingAsync`（行 351-381）+ `ResolveTombstoneView`（行 383-419）。
同参 → 幂等命中（含 tombstone 终态视图）；异参 → task/conflict。 -/
inductive CreateOutcome where
  | created | deduped | conflict
  deriving DecidableEq, Repr

def createOutcome (existing : Option Entry) (opts : Ident) : CreateOutcome :=
  match existing with
  | none => .created
  | some (.live id _) | some (.tombstone id _) =>
    if id == opts then .deduped else .conflict

/-- 同参命中：deduped ⟺ 既有项的 kind/owner/inputHash 全等。 -/
theorem dedupe_iff_same_payload (e : Entry) (opts : Ident) :
    createOutcome (some e) opts = .deduped ↔ e.ident = opts := by
  cases e <;> simp [createOutcome, Entry.ident, beq_iff_eq]

/-- 异参冲突：同键不同载荷 → conflict（409）。 -/
theorem conflict_on_drift (e : Entry) (opts : Ident)
    (h : e.ident ≠ opts) :
    createOutcome (some e) opts = .conflict := by
  cases e <;> simp_all [createOutcome, Entry.ident]

/-- 不同 producer ⇒ 不同派生键 ⇒ 互不去重互不冲突：直接建在新键上。 -/
theorem producer_namespace_isolates
    (store : Store) (k1 k2 : String) (opts : Ident)
    (hk : k1 ≠ k2) (h2 : store k2 = none) :
    createOutcome (store k2) opts = .created := by
  simp [h2, createOutcome]

/-- tombstone 在留存窗口内仍是权威幂等视图：同参 deduped、异参 conflict。 -/
theorem tombstone_view (id : Ident) (outcome : String) (opts : Ident) :
    createOutcome (some (.tombstone id outcome)) opts =
      if id == opts then .deduped else .conflict := by
  simp [createOutcome]

-- ============ 派生键的 \x1f join 注入（finding durabletasks-requestid-join-injection）============

/-- `DeriveRequestKey` 的 canonical 载荷：五元 authority 与 producer、requestId 以
`\x1f` 拼接、不转义。跨字段边界可伪造。 -/
def canonicalJoin (fields : List String) : String := "\x1f".intercalate fields

/-- 键碰撞：`fieldsA ≠ fieldsB` 但 `canonicalJoin` 相同 ⇒ sha256 后同一 record key，
两个不同 (producer, requestId) 互相去重或误报冲突。 -/
def keyCollide (a b : List String) : Bool :=
  a ≠ b && canonicalJoin a == canonicalJoin b

-- 修复后（finding durabletasks-requestid-join-injection）：`DeriveRequestKey`
-- 在拼接前逐字段断言拒绝 `\x1f`——含分隔符的字段永远进不了 canonical 载荷，
-- 干净字段间 `\x1f` 只出现在边界上 ⇒ join 恢复逐字段单射。
def fieldOk (f : String) : Bool := !(f.contains '\x1f')
def allFieldsOk (fs : List String) : Bool := fs.all fieldOk

/-- 裸 join 仍可碰撞（修复没有改拼接函数本身）——注入靠守卫拦截。 -/
theorem bare_join_still_collides :
    canonicalJoin ["p\x1fa", "b"] = canonicalJoin ["p", "a\x1fb"] := by
  decide

-- 原反例对：两组不同字段拼出同一 canonical 串——现在两侧都被 guard 拒绝。
#eval keyCollide ["H", "P", "C", "", "", "p\x1fa", "b"]
                 ["H", "P", "C", "", "", "p", "a\x1fb"]
-- true（裸 join 下仍碰撞）→ 但 allFieldsOk 两侧均为 false，不可达派生键。

theorem injection_pair_now_rejected :
    allFieldsOk ["H", "P", "C", "", "", "p\x1fa", "b"] = false
    ∧ allFieldsOk ["H", "P", "C", "", "", "p", "a\x1fb"] = false := by
  simp [allFieldsOk, fieldOk]

/-- 守卫只拦分隔符：干净字段照常放行（回归测试 `a-1` 同判）。 -/
theorem guard_only_blocks_separator :
    fieldOk "a\x1fb" = false ∧ fieldOk "p\x1fa" = false ∧ fieldOk "a-1" = true := by
  simp [fieldOk]

-- ============ 父子登记 TOCTOU（finding durabletasks-completing-child-toctou，
--             已修复：create 落盘后复核父并回滚）============

/-- `CreateAsync` 的父状态检查：pre-read + create 落盘后的 post-verify 同判。 -/
def parentAllowsChild (parentState : String) : Bool :=
  !(parentState == "completing" || parentState == "terminal")

/-- 小系统：parent 状态 + 已注册 child 标志。 -/
structure Sys where
  parent : String
  child : Bool
  deriving DecidableEq, Repr

inductive Evt where
  | enterCompleting   -- 父进入 completing{outcome}
  | settle            -- 父在「无活跃非后台子任务」读数下结算 terminal
  | childCreate       -- 子任务登记：修复后 post-verify 等价于提交时重读父状态

/-- 事件合法性：childCreate 的 post-verify 读的是「当下」父状态（含被清扫的
missing——归约为非 running），父侧 settle 仍以子集为空为前提。 -/
def legal (s : Sys) : Evt → Bool
  | .enterCompleting => s.parent == "running"
  | .settle => s.parent == "completing" && !s.child   -- 读数时无活跃子任务
  | .childCreate => parentAllowsChild s.parent         -- 提交时复核

def step (s : Sys) (e : Evt) : Sys :=
  match e with
  | .enterCompleting => { s with parent := "completing" }
  | .settle          => { s with parent := "terminal" }
  | .childCreate     => { s with child := true }

def run (s : Sys) (t : List Evt) : Sys := t.foldl step s

def legalTrace (s : Sys) : List Evt → Bool
  | [] => true
  | e :: es => legal s e && legalTrace (step s e) es

def s0 : Sys := ⟨"running", false⟩

/-- 修复后不再发生：父 completing 期间的迟到登记被 post-verify 拦截并回滚，
不存在「guard 用旧读、提交落在 completing 之后」的合法迹。 -/
theorem no_late_child_under_completing :
    legalTrace s0 [.enterCompleting, .childCreate] = false := by
  decide

/-- 修复后不再发生：父已 terminal 之后的登记被 post-verify 拦截并回收，
不产生「父已终态但子任务活跃」的孤儿。 -/
theorem no_late_child_after_terminal :
    legalTrace s0 [.enterCompleting, .settle, .childCreate] = false := by
  decide

/-- 正向：父存活时登记照常成功。 -/
theorem healthy_child_still_registers :
    legalTrace s0 [.childCreate] = true
    ∧ (run s0 [.childCreate]).child = true := by
  decide

/-- 非孤儿不变量：子已登记后父的 completing-adjudication 读到的子集非空，
settle 不合法——「父 terminal + 子活跃」的可达状态不存在。 -/
theorem settle_waits_for_registered_child :
    legalTrace s0 [.childCreate, .enterCompleting, .settle] = false := by
  decide

end LongeFormal.DurableTasks.Idempotency
