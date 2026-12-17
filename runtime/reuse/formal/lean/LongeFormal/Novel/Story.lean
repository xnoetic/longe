/-
故事档案的三轴过滤、作者决策与派生边界（M58 N03）。

C# 锚点：
- `src/Longe.Novel.Core/NovelArchive.cs`：`StoryTime` / `NovelReaderReveal` / `NovelActorKnowledge` /
  `StoryClaimStatus` / `NovelDerivationCoverage`
- `extensions/longe-plugin-novel-core/LocalNovelStore.Archive.cs`：`TimeVerdict`、`RevealVerdict`、
  `KnowledgeVerdict`、`ClaimsAt`/`VisibleAt`、`PinnedSources`、`HasFullCoverage`、
  `PlanDerived`（作者决策不被降级、撤回累积）

建模假设：
- 三轴判定都是三值（命中/不命中/未知），**未知一律保守排除**，不做布尔近似；章序不当作世界时间；
- 断言可见性按来源向量判定（`source.Revision ≤ 快照里该文档的修订`），作者决策/撤回额外受时间线约束；
- 覆盖率 = 同一 extractor 版本对**精确修订**的全部块都处理过且没有待处理块。

抽象掉：字符串内容与哈希计算（引文比较抽象成块内容摘要相等）、结构树的父子关系
（阅读位置抽象成章下标 + 章内场景下标）。
-/
namespace LongeFormal.Novel.Story

/-- 三值判定：未知既不是命中也不是不命中。 -/
inductive Verdict
  | hit
  | miss
  | unknown
  deriving DecidableEq, Repr

/-- 故事时间表达（未知 / 事件锚点 / 区间），只保留判定需要的字段。 -/
structure StoryTime where
  kind : Nat
  eventId : Option String
  before : List String
  after : List String

/-- 故事时点判定：只承认同一事件、声明的 before/after 顺序与标签相等。 -/
def timeVerdict (claim : Option StoryTime) (query : Option StoryTime) : Verdict :=
  match query with
  | none => Verdict.hit
  | some q =>
      match claim with
      | none => Verdict.unknown
      | some c =>
          if c.kind = 0 then Verdict.unknown
          else if c.eventId.isSome && c.eventId = q.eventId then Verdict.hit
          else
            match q.eventId with
            | none => Verdict.unknown
            | some e =>
                if c.before.contains e then Verdict.hit
                else if c.after.contains e then Verdict.miss
                else Verdict.unknown

/-- 只有命中才纳入结果；未知与不命中的处理完全相同（保守排除）。 -/
def admitsTime (claim : Option StoryTime) (query : Option StoryTime) : Bool :=
  timeVerdict claim query = Verdict.hit

theorem unknown_time_is_excluded (query : Option StoryTime) :
    admitsTime none query = (query = none) := by
  cases query <;> simp [admitsTime, timeVerdict]

theorem no_query_time_admits_every_claim (claim : Option StoryTime) :
    admitsTime claim none = true := by
  simp [admitsTime, timeVerdict]

/-- 插叙：显式声明“早于查询点”的断言在查询点仍然成立（不按章序推断）。 -/
theorem explicit_before_is_admitted :
    admitsTime
        (some { kind := 1, eventId := some "e-ch1", before := ["e-ch5"], after := [] })
        (some { kind := 1, eventId := some "e-ch5", before := [], after := [] }) = true := by
  decide

/-- 只声明顺序不成立的事件：不猜先后（未知 → 排除）。 -/
theorem unrelated_events_are_unknown :
    timeVerdict
        (some { kind := 1, eventId := some "e-ch10", before := [], after := [] })
        (some { kind := 1, eventId := some "e-ch5", before := [], after := [] }) = Verdict.unknown := by
  decide

/-- 读者获知位置：章下标 + 章内场景下标 + 粒度（`clueOnly`）。 -/
structure Reveal where
  chapter : Nat
  scene : Option Nat
  clueOnly : Bool

/-- 粒度：线索级获知可以被线索级边界放行；明确获知只有明确边界才放行。 -/
def granularityAllows (reveal boundary : Bool) : Bool := reveal = true || boundary = false

/-- 读者边界判定（章内场景序 + 粒度）。 -/
def revealVerdict (r b : Reveal) : Verdict :=
  if r.chapter < b.chapter then Verdict.hit
  else if r.chapter > b.chapter then Verdict.miss
  else
    match b.scene with
    | none => if granularityAllows r.clueOnly b.clueOnly then Verdict.hit else Verdict.miss
    | some bs =>
        match r.scene with
        | none => Verdict.unknown
        | some rs =>
            if rs < bs then Verdict.hit
            else if rs > bs then Verdict.miss
            else if granularityAllows r.clueOnly b.clueOnly then Verdict.hit else Verdict.miss

theorem later_chapter_is_excluded (r b : Reveal) (h : r.chapter > b.chapter) :
    revealVerdict r b = Verdict.miss := by
  unfold revealVerdict
  simp [Nat.not_lt.mpr (Nat.le_of_lt h), h]

/-- 线索级边界不放行“明确获知”。 -/
theorem clue_boundary_excludes_explicit :
    revealVerdict ⟨5, none, false⟩ ⟨5, none, true⟩ = Verdict.miss := by
  decide

/-- 线索级获知在线索级边界内可见。 -/
theorem clue_reveal_visible_at_clue_boundary :
    revealVerdict ⟨5, none, true⟩ ⟨5, none, true⟩ = Verdict.hit := by
  decide

/-- 同章场景序：第三场景的明确获知在第二场景边界前不可见。 -/
theorem later_scene_is_excluded :
    revealVerdict ⟨3, some 3, false⟩ ⟨3, some 2, false⟩ = Verdict.miss := by
  decide

/-- 章级获知在场景级边界内位置不可判定：保守排除（不是命中）。 -/
theorem chapter_reveal_under_scene_boundary_is_unknown :
    revealVerdict ⟨3, none, false⟩ ⟨3, some 2, false⟩ = Verdict.unknown := by
  decide

/-- 角色知情状态。 -/
inductive Knowledge
  | knows
  | suspects
  | misbelieves
  | forgotten
  | unaware
  deriving DecidableEq, Repr

structure KnowledgeEntry where
  actor : String
  state : Knowledge
  time : Option StoryTime

/-- 该角色的知情是否成立：只看该角色自己的记录，按最后一条适用记录裁决。 -/
def knowsAt (entries : List KnowledgeEntry) (actor : String) (query : Option StoryTime) : Bool :=
  match (entries.reverse.filter (fun e => e.actor = actor)).find? (fun e => timeVerdict e.time query ≠ Verdict.miss) with
  | none => false
  | some e =>
      match e.state with
      | Knowledge.knows => true
      | Knowledge.suspects => true
      | Knowledge.misbelieves => true
      | Knowledge.forgotten => false
      | Knowledge.unaware => false

theorem missing_knowledge_is_not_omniscience :
    knowsAt [] "lin" none = false := by
  decide

/-- 第二章的误信在该时点算“该角色已知”（误信不是客观事实，但仍是知情状态）。 -/
theorem misbelief_counts_as_known :
    knowsAt
        [⟨"lin", Knowledge.misbelieves, none⟩] "lin" none = true := by
  decide

/-- 遗忘之后不再算知情。 -/
theorem forgotten_supersedes_knows :
    knowsAt
        [⟨"lin", Knowledge.knows, none⟩, ⟨"lin", Knowledge.forgotten, none⟩] "lin" none = false := by
  decide

/-- 别的角色的知情记录不影响该角色。 -/
theorem knowledge_is_per_actor :
    knowsAt [⟨"qi", Knowledge.knows, none⟩] "lin" none = false := by
  decide

/-- 断言状态与语义类别（作者决策只改状态，不改类别）。 -/
inductive Status
  | provisional
  | confirmed
  | contested
  | retracted
  deriving DecidableEq, Repr

inductive Kind
  | objective
  | observation
  | belief
  | rumor
  | inference
  | plan
  deriving DecidableEq, Repr

inductive Decision
  | confirm
  | contest
  | retract
  | restore
  deriving DecidableEq, Repr

def decideStatus (_status : Status) (decision : Decision) : Status :=
  match decision with
  | Decision.confirm => Status.confirmed
  | Decision.contest => Status.contested
  | Decision.retract => Status.retracted
  | Decision.restore => Status.provisional

/-- 断言：语义类别 + 状态。 -/
structure Claim where
  kind : Kind
  status : Status

def applyDecision (c : Claim) (d : Decision) : Claim :=
  { c with status := decideStatus c.status d }

/-- 作者决策只改状态：语义类别在决策前后保持不变（belief 不会因为确认变成 objective）。 -/
theorem decision_keeps_kind (c : Claim) (d : Decision) :
    (applyDecision c d).kind = c.kind := rfl

theorem decision_sets_status (c : Claim) (d : Decision) :
    (applyDecision c d).status = decideStatus c.status d := rfl

/-- 派生只能写 provisional：作者已决策（confirmed/contested/retracted）的断言不可派生覆盖。 -/
def derivable (status : Status) : Bool :=
  match status with
  | Status.provisional => true
  | _ => false

theorem derivation_never_overwrites_author_decision (s : Status) (h : s ≠ Status.provisional) :
    derivable s = false := by
  cases s <;> simp_all [derivable]

theorem derivation_may_update_provisional :
    derivable Status.provisional = true := by
  decide

/-- 来源撤回累积：撤回是一个“来源 → 是否已撤回”的谓词，多次撤回按或合并。 -/
def remainingSources (sources : List String) (retracted : String → Bool) : List String :=
  sources.filter (fun s => !retracted s)

def combineRetractions (first second : String → Bool) : String → Bool :=
  fun s => first s || second s

def retractionStatus (remaining : List String) (current : Status) : Status :=
  if remaining.isEmpty then Status.retracted else current

/-- 两次撤回等价于一次撤回其并集（累积而不是互相覆盖）。 -/
theorem retraction_accumulates (sources : List String) (first second : String → Bool) :
    remainingSources (remainingSources sources first) second
      = remainingSources sources (combineRetractions first second) := by
  unfold remainingSources combineRetractions
  induction sources with
  | nil => simp
  | cons head tail ih =>
      by_cases h1 : first head <;> by_cases h2 : second head <;> simp [h1, h2, ih]

theorem no_retraction_keeps_all (sources : List String) :
    remainingSources sources (fun _ => false) = sources := by
  simp [remainingSources]

theorem independent_source_keeps_claim (remaining : List String) (s : Status) (h : remaining.isEmpty = false) :
    retractionStatus remaining s = s := by
  simp [retractionStatus, h]

theorem last_retraction_retires (s : Status) :
    retractionStatus [] s = Status.retracted := by
  simp [retractionStatus]

/-- 覆盖率：同一 extractor 版本、精确修订、全部块都处理过且没有待处理块。 -/
def fullyCovered (blocks indexed pending : List String) : Bool :=
  decide (∀ b ∈ blocks, b ∈ indexed) && decide (pending = [])

/-- 有一个块没被索引 → 不算覆盖（“只处理一个块”不能冒充整篇）。 -/
theorem missing_block_is_not_coverage (blocks indexed pending : List String) (b : String)
    (hmem : b ∈ blocks) (hnot : b ∉ indexed) :
    fullyCovered blocks indexed pending = false := by
  unfold fullyCovered
  have hforall : ¬ (∀ x ∈ blocks, x ∈ indexed) := fun h => hnot (h b hmem)
  simp [hforall]

/-- 还有待处理块 → 不算覆盖。 -/
theorem pending_block_is_not_coverage (blocks indexed pending : List String) (h : pending ≠ []) :
    fullyCovered blocks indexed pending = false := by
  unfold fullyCovered
  simp [h]

/-- 全部块都被索引且没有待处理块 → 覆盖成立。 -/
theorem full_coverage (blocks indexed pending : List String)
    (hindexed : ∀ b ∈ blocks, b ∈ indexed) (hpending : pending = []) :
    fullyCovered blocks indexed pending = true := by
  unfold fullyCovered
  simp [hpending, decide_eq_true_eq]
  exact hindexed

/-- 来源在快照修订上仍然有效：块仍在，且该修订上的内容摘要与引文一致。 -/
def sourceValidAt (blockHash pinnedHash : Nat) (blockPresent : Bool) : Bool :=
  blockPresent && blockHash = pinnedHash

theorem rewritten_source_is_not_valid (blockHash pinnedHash : Nat) (h : blockHash ≠ pinnedHash) :
    sourceValidAt blockHash pinnedHash true = false := by
  simp [sourceValidAt, h]

theorem deleted_block_is_not_valid (blockHash pinnedHash : Nat) :
    sourceValidAt blockHash pinnedHash false = false := by
  simp [sourceValidAt]

/-- 断言版本可见性：来源必须在快照向量内；作者决策还要发生在快照修订之前。 -/
structure ClaimVersion where
  revision : Nat
  decision : Bool
  hasSources : Bool
  maxSourceRevision : Nat

def visible (v : ClaimVersion) (snapshotRevision snapshotDocRevision : Nat) : Bool :=
  if v.decision && decide (v.revision > snapshotRevision) then false
  else if v.hasSources then decide (v.maxSourceRevision ≤ snapshotDocRevision)
  else decide (v.revision ≤ snapshotRevision)

/-- 作者决策不会泄漏到更早的快照。 -/
theorem author_decision_hidden_before_its_revision (v : ClaimVersion) (snapshotRevision docRevision : Nat)
    (h : v.decision = true) (hlater : v.revision > snapshotRevision) :
    visible v snapshotRevision docRevision = false := by
  simp [visible, h, hlater]

/-- 依据旧来源的派生版本仍旧快照可见（后来的新输入不遮蔽历史证据）。 -/
theorem older_derivation_stays_visible (old newer : ClaimVersion) (snapshotRevision docRevision : Nat)
    (hold : visible old snapshotRevision docRevision = true) :
    List.any [old, newer] (fun v => visible v snapshotRevision docRevision) = true := by
  simp [hold]

/-- 来源超出快照向量的版本不可见（不读未来稿）。 -/
theorem future_source_hidden (v : ClaimVersion) (snapshotRevision docRevision : Nat)
    (hsources : v.hasSources = true) (hfuture : v.maxSourceRevision > docRevision) :
    visible v snapshotRevision docRevision = false := by
  simp [visible, hsources, Nat.not_le.mpr hfuture]

end LongeFormal.Novel.Story
