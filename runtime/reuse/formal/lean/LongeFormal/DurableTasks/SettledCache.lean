/-
# DurableTasks SettledCache — 任务记录解码复用缓存

性能发现 sfind-6bcf955a54c94917ab84aea922ef0263（调度器每 750ms 全量读解码）与
sfind-8a4b70ded46c45f886ed18b7cb94b48f（列表/终态查询逐条读、WaitAsync 120ms 轮询）。

## 1. Corresponding C# Files & Member Anchors
- `src/Longe.Storage/StorageDomain.cs`：`ReadDecodedRecordAsync`——每次经 backend 权威读取（owner-only、路径链、
  完整性、schema version 校验照常），payload 原文、etag、version 与上次逐字节相同才复用解码值（`readDecoded`）。
- `extensions/longe-plugin-durable-tasks/DurableTaskStore.cs`：`ReadCachedAsync` 回填（`fillDecoded`）；
  `ScanAllAsync` / `ScanAllTombstonesAsync` 每轮重新列键并 `Prune`；`ObserveTaskChangeAsync` 先登记后读。
- `extensions/longe-plugin-durable-tasks/DurableTaskScheduler.cs`：`GarbageCollectAsync` / `SweepTombstonesAsync`
  删除前按 etag 复核（`gcGuarded`）。
- `extensions/longe-plugin-durable-tasks/DurableTaskService.cs`：`WaitAsync` 先登记后读（`wake_not_lost`），120ms 兜底。

## 2. Modeling Assumptions
- codec 与 decoded 校验对同一原文是确定性纯函数（`decode`）；源生成 JSON codec、无 `ValidateDecoded`。
- 上一节的 TTL 模型与 stat 令牌模型只作为已拒绝方案的反例保留。

## 3. What Is Abstracted Away
- owner-only 打开、身份与完整性校验（读取路径未改，由 `Longe.LocalStorage` 与 JSON backend 既有模型覆盖）。
-/

namespace LongeFormal.DurableTasks.SettledCache

/-- 记录状态的抽象：非终态 / 终态（吸收态）。 -/
inductive St where
  | live
  | terminal
  deriving DecidableEq, Repr

/-- 记录：状态 + 内容（etag = 内容哈希，抽象为内容本身）。 -/
structure Rec where
  st : St
  body : Nat
  deriving DecidableEq, Repr

/-- 介质：键 → 记录。 -/
abbrev Medium := Nat → Option Rec

/-- 缓存：键 → (记录, 校验时刻)。 -/
abbrev Cache := Nat → Option (Rec × Nat)

/-- 缓存不变量：缓存只持有终态记录，且与介质当前值一致。 -/
def Consistent (m : Medium) (c : Cache) : Prop :=
  ∀ k r t, c k = some (r, t) → r.st = St.terminal ∧ m k = some r

/-- 条目是否仍在时效内（`GetElapsedTime(ValidatedAt) < RecordCacheTtl`）。 -/
def fresh (ttl now t : Nat) : Bool := decide (now < t + ttl)

/-- `ReadSettledOrFreshAsync`：结果与介质读取次数。 -/
def readOne (ttl now : Nat) (m : Medium) (c : Cache) (k : Nat) : Option Rec × Nat :=
  match c k with
  | some (r, t) => if fresh ttl now t then (some r, 0) else (m k, 1)
  | none => (m k, 1)

/-- 介质写入 / 删除（`none`）。 -/
def put (m : Medium) (k : Nat) (r : Option Rec) : Medium :=
  fun k' => if k' = k then r else m k'

/-- 本实例写路径与 hub 变更的失效。 -/
def invalidate (c : Cache) (k : Nat) : Cache :=
  fun k' => if k' = k then none else c k'

/-- 未命中后的回填：只缓存终态记录，否则剔除。 -/
def fill (now : Nat) (c : Cache) (k : Nat) (r : Option Rec) : Cache :=
  fun k' =>
    if k' = k then
      match r with
      | some r => if r.st = St.terminal then some (r, now) else none
      | none => none
    else c k'

/-- 带 epoch 守卫的回填：读期间发生过失效则只剔除不回填。 -/
def fillGuarded (epochAtRead epochNow now : Nat) (c : Cache) (k : Nat) (r : Option Rec) : Cache :=
  if epochAtRead = epochNow then fill now c k r else invalidate c k

/-- 全量枚举前按键列表剔除。 -/
def prune (keys : List Nat) (c : Cache) : Cache :=
  fun k => if k ∈ keys then c k else none

/-- 键列表是介质当前键集的精确快照。 -/
def Listed (m : Medium) (keys : List Nat) : Prop :=
  ∀ k, k ∈ keys ↔ (m k).isSome = true

/-- **读一致性**：不变量成立时，缓存读结果恒等于介质当前值。 -/
theorem readOne_exact (ttl now : Nat) (m : Medium) (c : Cache) (k : Nat)
    (h : Consistent m c) : (readOne ttl now m c k).1 = m k := by
  unfold readOne
  cases hc : c k with
  | none => rfl
  | some p =>
    obtain ⟨r, t⟩ := p
    have hm := (h k r t hc).2
    by_cases hf : fresh ttl now t = true
    · simp [hf, hm]
    · simp [hf]

/-- 非终态记录永不命中缓存：每次都从介质读取（跨进程取消/推进与此前同一时延可见）。 -/
theorem readOne_live_reads_medium (ttl now : Nat) (m : Medium) (c : Cache) (k : Nat) (r0 : Rec)
    (h : Consistent m c) (hm : m k = some r0) (hl : r0.st = St.live) :
    readOne ttl now m c k = (some r0, 1) := by
  unfold readOne
  cases hc : c k with
  | none => simp [hm]
  | some p =>
    obtain ⟨r, t⟩ := p
    have ⟨ht, hm'⟩ := h k r t hc
    rw [hm] at hm'
    cases hm'
    rw [hl] at ht
    cases ht

/-- 回填保持不变量（读到的就是介质当前值时）。 -/
theorem fill_preserves (now : Nat) (m : Medium) (c : Cache) (k : Nat)
    (h : Consistent m c) : Consistent m (fill now c k (m k)) := by
  intro k' r' t' hc
  unfold fill at hc
  by_cases hk : k' = k
  · subst hk
    simp only [↓reduceIte] at hc
    cases hm : m k' with
    | none => rw [hm] at hc; cases hc
    | some r =>
      rw [hm] at hc
      by_cases hs : r.st = St.terminal
      · simp only [hs, ↓reduceIte, Option.some.injEq, Prod.mk.injEq] at hc
        obtain ⟨rfl, _⟩ := hc
        exact ⟨hs, rfl⟩
      · simp [hs] at hc
  · simp only [hk, ↓reduceIte] at hc
    exact h k' r' t' hc

/-- 本实例写入 / 删除并失效：保持不变量。 -/
theorem write_invalidate_preserves (m : Medium) (c : Cache) (k : Nat) (r : Option Rec)
    (h : Consistent m c) : Consistent (put m k r) (invalidate c k) := by
  intro k' r' t' hc
  unfold invalidate at hc
  by_cases hk : k' = k
  · simp [hk] at hc
  · simp only [hk, ↓reduceIte] at hc
    have := h k' r' t' hc
    exact ⟨this.1, by simp [put, hk, this.2]⟩

/-- 另一进程改写一条**非终态**记录（如 `AbortAsync` 的 SetAbort）：无需任何失效即保持不变量。 -/
theorem external_live_write_preserves (m : Medium) (c : Cache) (k : Nat) (r : Option Rec) (r0 : Rec)
    (h : Consistent m c) (hm : m k = some r0) (hl : r0.st = St.live) :
    Consistent (put m k r) c := by
  intro k' r' t' hc
  have ⟨ht, hm'⟩ := h k' r' t' hc
  by_cases hk : k' = k
  · subst hk
    rw [hm] at hm'
    cases hm'
    rw [hl] at ht
    cases ht
  · exact ⟨ht, by simp [put, hk, hm']⟩

/-- 另一进程删除一条记录：下一次全量枚举的列键剔除即恢复不变量。 -/
theorem external_delete_pruned (m : Medium) (c : Cache) (k : Nat) (keys : List Nat)
    (h : Consistent m c) (hl : Listed (put m k none) keys) :
    Consistent (put m k none) (prune keys c) := by
  intro k' r' t' hc
  unfold prune at hc
  by_cases hin : k' ∈ keys
  · simp only [hin, ↓reduceIte] at hc
    have hsome := (hl k').1 hin
    have hk : k' ≠ k := by
      intro hk
      subst hk
      simp [put] at hsome
    have := h k' r' t' hc
    exact ⟨this.1, by simp [put, hk, this.2]⟩
  · simp [hin] at hc

/-- 时效上界：条目过期后读结果恒为介质当前值（覆盖不可观测的跨进程删除重建）。 -/
theorem ttl_expired_exact (ttl now t : Nat) (m : Medium) (c : Cache) (k : Nat) (r : Rec)
    (hc : c k = some (r, t)) (hexp : t + ttl ≤ now) :
    readOne ttl now m c k = (m k, 1) := by
  have hf : fresh ttl now t = false := by
    unfold fresh
    exact decide_eq_false (by omega)
  simp [readOne, hc, hf]

/-- epoch 守卫回填保持不变量：未发生失效时读值即介质当前值；发生过失效则只剔除。 -/
theorem fillGuarded_preserves (e0 e1 now : Nat) (m : Medium) (c : Cache) (k : Nat) (r : Option Rec)
    (h : Consistent m c) (hread : e0 = e1 → r = m k) :
    Consistent m (fillGuarded e0 e1 now c k r) := by
  unfold fillGuarded
  by_cases he : e0 = e1
  · simp only [he, ↓reduceIte]
    rw [hread he]
    exact fill_preserves now m c k h
  · simp only [he, ↓reduceIte]
    intro k' r' t' hc
    unfold invalidate at hc
    by_cases hk : k' = k
    · simp [hk] at hc
    · simp only [hk, ↓reduceIte] at hc
      exact h k' r' t' hc

/-! ### 成本：旧规则每轮读 N 条；新规则在缓存已热时只读非终态与缺失键 -/

/-- 键上是否为终态记录。 -/
def isTerminalAt (m : Medium) (k : Nat) : Bool :=
  match m k with
  | some r => r.st == St.terminal
  | none => false

/-- `ScanAllAsync` 每轮的介质读次数。 -/
def readAll (ttl now : Nat) (m : Medium) (c : Cache) : List Nat → Nat
  | [] => 0
  | k :: ks => (readOne ttl now m c k).2 + readAll ttl now m c ks

/-- 旧规则（逐键 `ReadAsync`）的介质读次数。 -/
def oldReadAll (keys : List Nat) : Nat := keys.length

/-- 非终态（含缺失）键数。 -/
def liveCount (m : Medium) : List Nat → Nat
  | [] => 0
  | k :: ks => (if isTerminalAt m k then 0 else 1) + liveCount m ks

/-- 缓存已热：每个终态键都有时效内的条目。 -/
def Warm (ttl now : Nat) (m : Medium) (c : Cache) (keys : List Nat) : Prop :=
  ∀ k ∈ keys, ∀ r, m k = some r → r.st = St.terminal → ∃ t, c k = some (r, t) ∧ fresh ttl now t = true

theorem readOne_cost (ttl now : Nat) (m : Medium) (c : Cache) (k : Nat)
    (h : Consistent m c)
    (hw : ∀ r, m k = some r → r.st = St.terminal → ∃ t, c k = some (r, t) ∧ fresh ttl now t = true) :
    (readOne ttl now m c k).2 = if isTerminalAt m k then 0 else 1 := by
  cases hm : m k with
  | none =>
    have hc : c k = none := by
      cases hc : c k with
      | none => rfl
      | some p =>
        obtain ⟨r, t⟩ := p
        have := (h k r t hc).2
        rw [hm] at this
        cases this
    simp [readOne, hc, isTerminalAt, hm]
  | some r =>
    cases hs : r.st with
    | live =>
      have := readOne_live_reads_medium ttl now m c k r h hm hs
      rw [this]
      simp [isTerminalAt, hm, hs]
    | terminal =>
      obtain ⟨t, hc, hf⟩ := hw r hm hs
      simp [readOne, hc, hf, isTerminalAt, hm, hs]

/-- **成本定理**：缓存已热时，一次全量枚举的介质读次数恰为非终态（含缺失）键数。 -/
theorem readAll_warm_cost (ttl now : Nat) (m : Medium) (c : Cache) (keys : List Nat)
    (h : Consistent m c) (hw : Warm ttl now m c keys) :
    readAll ttl now m c keys = liveCount m keys := by
  induction keys with
  | nil => rfl
  | cons k ks ih =>
    simp only [readAll, liveCount]
    rw [readOne_cost ttl now m c k h (hw k (List.mem_cons_self ..)),
      ih (fun k' hk' => hw k' (List.mem_cons_of_mem _ hk'))]

/-- 三条终态记录的介质。 -/
def settled3 : Medium := fun k => if k < 3 then some ⟨St.terminal, k⟩ else none

/-- 对应的热缓存（t = 0）。 -/
def settled3Cache : Cache := fun k => if k < 3 then some (⟨St.terminal, k⟩, 0) else none

/-- **旧规则反例**：空闲时（全是终态）每轮仍读 3 次。 -/
theorem old_rule_idle_reads_all : oldReadAll [0, 1, 2] = 3 := rfl

/-- 新规则在同一空闲场景每轮读 0 次。 -/
theorem new_rule_idle_reads_none : readAll 30 5 settled3 settled3Cache [0, 1, 2] = 0 := by decide

/-! ### GC 删除守卫 -/

/-- 旧写法：按扫描视图无条件删除。 -/
def gcOld (m : Medium) (k : Nat) : Medium := put m k none

/-- 新写法（`GarbageCollectAsync` / `SweepTombstonesAsync`）：介质仍是同一 exact 版本才删除。 -/
def gcGuarded (m : Medium) (k : Nat) (view : Rec) : Medium :=
  if m k = some view then put m k none else m

/-- 守卫删除只会删掉与视图相同的记录。 -/
theorem gcGuarded_only_deletes_view (m : Medium) (k : Nat) (view : Rec)
    (h : gcGuarded m k view ≠ m) : m k = some view := by
  unfold gcGuarded at h
  by_cases hv : m k = some view
  · exact hv
  · simp [hv] at h

/-- 视图为终态时，守卫删除永不删除非终态记录（同键重建的活记录不会被误删）。 -/
theorem gcGuarded_keeps_live (m : Medium) (k : Nat) (view r0 : Rec)
    (hv : view.st = St.terminal) (hm : m k = some r0) (hl : r0.st = St.live) :
    gcGuarded m k view = m := by
  unfold gcGuarded
  have : m k ≠ some view := by
    rw [hm]
    intro he
    cases he
    rw [hl] at hv
    cases hv
  simp [this]

/-- 同键被另一进程删除重建为非终态的介质。 -/
def recreated : Medium := put settled3 0 (some ⟨St.live, 7⟩)

/-- **已知鸿沟反例**：两次列键之间的跨进程删除重建，TTL 内全量枚举仍返回旧终态视图。 -/
theorem stale_window_counterexample :
    (readOne 30 5 recreated (prune [0, 1, 2] settled3Cache) 0).1 = some ⟨St.terminal, 0⟩
      ∧ recreated 0 = some ⟨St.live, 7⟩ := by decide

/-- 同一场景下 TTL 过期后读回介质当前值。 -/
theorem stale_window_closes_after_ttl :
    (readOne 30 30 recreated (prune [0, 1, 2] settled3Cache) 0).1 = some ⟨St.live, 7⟩ := by decide

/-- **旧写法反例**：按陈旧终态视图无条件删除，会误删同键重建的活记录。 -/
theorem gcOld_deletes_recreated_live : gcOld recreated 0 0 = none := by decide

/-- 新写法在同一场景保留活记录。 -/
theorem gcGuarded_keeps_recreated_live :
    gcGuarded recreated 0 ⟨St.terminal, 0⟩ 0 = some ⟨St.live, 7⟩ := by decide

/-! ### 回填 epoch 守卫反例 -/

/-- 本实例在读与回填之间删除重建（epoch 0 → 2）后的介质。 -/
def inProcessRecreated : Medium := put (put settled3 0 none) 0 (some ⟨St.live, 9⟩)

/-- **无守卫反例**：读到旧终态后无条件回填，缓存与介质不一致（随后读到旧视图）。 -/
theorem unguarded_fill_is_stale :
    (readOne 30 1 inProcessRecreated
        (fill 0 (invalidate (invalidate settled3Cache 0) 0) 0 (some ⟨St.terminal, 0⟩)) 0).1
      = some ⟨St.terminal, 0⟩ := by decide

/-- 有守卫：epoch 已变则不回填，读回介质当前值。 -/
theorem guarded_fill_reads_current :
    (readOne 30 1 inProcessRecreated
        (fillGuarded 0 2 0 (invalidate (invalidate settled3Cache 0) 0) 0 (some ⟨St.terminal, 0⟩)) 0).1
      = some ⟨St.live, 9⟩ := by decide

/-! ### WaitAsync 唤醒不丢失 -/

/-- 等待者被唤醒 ⇔ 写入晚于登记（`ObserveTaskChangeAsync` 的 TCS 在登记后由失效完成）。 -/
def woken (subscribeAt writeAt : Nat) : Bool := decide (subscribeAt < writeAt)

/-- 先登记后读：读之后的任何写入都会唤醒等待者。 -/
theorem wake_not_lost (s rd w : Nat) (hs : s < rd) (hw : rd < w) : woken s w = true := by
  unfold woken
  exact decide_eq_true (by omega)

/-- **反序反例**：先读后登记时，夹在两者之间的写入不会唤醒（只能等兜底重读）。 -/
theorem read_then_subscribe_loses_wake : woken 3 2 = false := by decide


/-! ### 已拒绝方案：stat 修订令牌（身份 + 时间戳格） -/

/-- 一次介质发布：内容、身份（可复用的 inode）、发布时刻。 -/
structure Pub where
  content : Rec
  ident : Nat
  time : Nat
  deriving DecidableEq, Repr

/-- 令牌：身份 + 时间戳所在粒度格。 -/
def token (g : Nat) (p : Pub) : Nat × Nat := (p.ident, p.time / g)

/-- racy 判据：探查时刻 `now` 时，发布所在粒度格已完整过去才给出令牌。 -/
def stableToken (g now : Nat) (p : Pub) : Option (Nat × Nat) :=
  if (p.time / g + 1) * g ≤ now then some (token g p) else none

/-- 旧终态发布（inode 5、t=10）与同键重建（复用 inode 5、t=13，同一 4 单位粒度格）。 -/
def oldPub : Pub := ⟨⟨St.terminal, 0⟩, 5, 10⟩
def recreatedSameTick : Pub := ⟨⟨St.live, 7⟩, 5, 11⟩
def recreatedLater : Pub := ⟨⟨St.live, 7⟩, 5, 13⟩

/-- **inode-only 反例**：只用身份作令牌时，复用 inode 的同键重建与旧令牌相同 → 误命中旧视图。 -/
theorem inodeOnly_reuse_counterexample :
    oldPub.ident = recreatedLater.ident ∧ oldPub.content ≠ recreatedLater.content := by decide

/-- **无 racy 判据反例**：同一粒度格内重建，令牌（身份+时间格）相同。 -/
theorem sameTick_token_collision : token 4 oldPub = token 4 recreatedSameTick := by decide

/-- **时钟回拨反例**：令牌在 t=12 时已"稳定"，回拨后（t=9）同 inode 重建落入同一时间格，令牌相同 → 误命中旧视图。
    stat 令牌的区分性依赖时钟单调，不是可证明的不变量，因此不采用。 -/
theorem clockRollback_token_collision :
    stableToken 4 12 oldPub = some (token 4 oldPub)
      ∧ token 4 ⟨⟨St.live, 7⟩, 5, 9⟩ = token 4 oldPub
      ∧ (⟨St.live, 7⟩ : Rec) ≠ oldPub.content := by decide

/-- **旧 TTL 规则反例**（已撤销的上一版实现）：同键重建后 TTL 内仍返回旧终态视图。 -/
theorem ttl_rule_stale_counterexample :
    (readOne 30 5 recreated (prune [0, 1, 2] settled3Cache) 0).1 = some ⟨St.terminal, 0⟩ := by decide

/-! ### 采用方案：每次权威读取，原文相同才复用解码结果 -/

section Decoded
variable {α : Type} (decode : List Nat → Option α)

/-- 缓存条目有效：值恰为其原文的解码结果。 -/
def DValid (e : List Nat × α) : Prop := decode e.1 = some e.2

/-- `ReadDecodedRecordAsync`：每次读介质原文 `raw`；与条目原文相同则复用其值，否则解码。 -/
def readDecoded (prev : Option (List Nat × α)) (raw : Option (List Nat)) : Option α :=
  match raw with
  | none => none
  | some b =>
    match prev with
    | some (b', v) => if b' = b then some v else decode b
    | none => decode b

/-- **结果等价**：条目有效时，复用读与「读原文后直接解码」逐一相同（缺失 / 解码失败 / 成功）。
    不依赖任何时间、身份或修订假设。 -/
theorem readDecoded_eq_direct (prev : Option (List Nat × α)) (raw : Option (List Nat))
    (h : ∀ e, prev = some e → DValid decode e) :
    readDecoded decode prev raw = raw.bind decode := by
  cases raw with
  | none => rfl
  | some b =>
    cases prev with
    | none => rfl
    | some p =>
      obtain ⟨b', v⟩ := p
      show (if b' = b then some v else decode b) = decode b
      by_cases hb : b' = b
      · subst hb
        have hv : decode b' = some v := h _ rfl
        rw [if_pos rfl, hv]
      · rw [if_neg hb]

/-- 回填：原文相同保留条目，否则存 (原文, 解码值)；缺失或解码失败则剔除。 -/
def fillDecoded (prev : Option (List Nat × α)) (raw : Option (List Nat)) : Option (List Nat × α) :=
  match raw with
  | none => none
  | some b =>
    match prev with
    | some (b', v) => if b' = b then some (b', v) else (decode b).map (fun v => (b, v))
    | none => (decode b).map (fun v => (b, v))

/-- **不变量保持**：任意交错下回填后的条目仍有效（并发最多留下较旧原文的有效条目）。 -/
theorem fillDecoded_valid (prev : Option (List Nat × α)) (raw : Option (List Nat))
    (h : ∀ e, prev = some e → DValid decode e) :
    ∀ e, fillDecoded decode prev raw = some e → DValid decode e := by
  intro e he
  cases raw with
  | none => cases he
  | some b =>
    have hnew : ∀ e, (decode b).map (fun v => (b, v)) = some e → DValid decode e := by
      intro e he
      cases hd : decode b with
      | none => rw [hd] at he; cases he
      | some v => rw [hd] at he; cases he; exact hd
    cases prev with
    | none => exact hnew e he
    | some p =>
      obtain ⟨b', v⟩ := p
      have hf : fillDecoded decode (some (b', v)) (some b)
          = if b' = b then some (b', v) else (decode b).map (fun v => (b, v)) := rfl
      rw [hf] at he
      by_cases hb : b' = b
      · rw [if_pos hb] at he
        cases he
        exact h _ rfl
      · rw [if_neg hb] at he
        exact hnew e he

end Decoded

/-- 解码次数：原文未变为 0，首见或变化为 1；介质读取次数恒为 1（与直读相同）。 -/
def decodes (prev : Option (List Nat × Nat)) (raw : Option (List Nat)) : Nat :=
  match raw, prev with
  | some b, some (b', _) => if b' = b then 0 else 1
  | some _, none => 1
  | none, _ => 0

/-- 空闲（原文未变）时不解码。 -/
theorem unchanged_decodes_none (b : List Nat) (v : Nat) : decodes (some (b, v)) (some b) = 0 := by
  simp [decodes]

/-- 同键删除重建为不同原文：必然重新解码，结果为新原文的解码值。 -/
theorem recreated_redecodes :
    decodes (some ([0], 0)) (some [7]) = 1
      ∧ readDecoded (fun b => b.head?) (some ([0], 0)) (some [7]) = some 7 := by decide

end LongeFormal.DurableTasks.SettledCache
