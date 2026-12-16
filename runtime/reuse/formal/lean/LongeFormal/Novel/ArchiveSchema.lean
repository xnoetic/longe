/-
分类档案的规范字段 schema、校验器与版本迁移（M58 N03 / #1045）。

C# 锚点：
- `src/Longe.Novel.Core/NovelArchiveSchema.cs`：`NovelArchiveSchema.Fields`（按种类的规范字段表）、
  `NovelArchiveSchema.KindsFor`（规范键归属，只作录入/展示口径）、`NovelArchiveSchema.Validate`
  （只拒明确错误：谓词/客体为空、未知更高版本）、`NovelArchiveSchema.Migrate`（版本迁移函数）
- `extensions/longe-plugin-novel-core/LocalNovelStore.Archive.cs`：`NormalizeArchiveVersions`
  （写路径盖版本后再算幂等指纹）、`PlanDerived`（每批派生断言都过同一个校验器）
- `extensions/longe-plugin-novel-core/LocalNovelStore.cs`：`ApplyRecord`（读路径迁移）

建模假设：
- 谓词键按 ordinal 精确比较，不做同义归并；题目/客体是否为空的空白判定抽象成 Bool
  （C# 侧是 `string.IsNullOrWhiteSpace`），因为本模型只关心“空即拒绝”这一规则本身；
- 校验与主体种类无关：规范键写在未登记它的种类上，就是那个种类的自定义谓词
  （「沈砚 状态 重伤」是正常断言）；主体是否已建档不影响断言是否合法；
- 基数（单值/多值）只是录入与展示提示，不是拒绝依据——冲突证据必须保留双方，
  所以字段表里没有“必填”字段，`required` 恒为 false；
- 版本 0 表示没有版本字段的旧记录，读入时按当前版本 1 处理；更高版本 fail closed，
  不猜解释；版本只单调前进。

抽象掉：持久化格式（journal 行、链哈希、协作锁）与 HTTP 边界；错误码字符串；
指纹计算只保留“同一记录规格化后相同”这一结论，不建模哈希函数本身。
-/
namespace LongeFormal.Novel.ArchiveSchema

/-- 故事实体种类（与 `StoryEntityKind` 一一对应）。 -/
inductive Kind
  | character
  | location
  | organization
  | item
  | ability
  | worldRule
  | concept
  | custom
  deriving DecidableEq, Repr

/-- 规范字段的基数提示：只影响录入/展示，不参与拒绝。 -/
inductive Cardinality
  | single
  | many
  deriving DecidableEq, Repr

/-- 一条规范字段：谓词键 + 基数 + 是否必填（本 schema 里恒为 false）。 -/
structure Field where
  predicate : String
  cardinality : Cardinality
  required : Bool
  deriving DecidableEq, Repr

def field (predicate : String) (cardinality : Cardinality) : Field :=
  ⟨predicate, cardinality, false⟩

/-- 全部种类（顺序与 `StoryEntityKind` 声明顺序一致）。 -/
def allKinds : List Kind :=
  [.character, .location, .organization, .item, .ability, .worldRule, .concept, .custom]

/-- 按种类的规范字段表（与 `NovelArchiveSchema.Table` 一致）。 -/
def fields : Kind → List Field
  | .character =>
      [field "经历" .many, field "动机" .single, field "声音" .single, field "弧线" .single]
  | .worldRule => [field "条件" .many, field "例外" .many, field "代价" .single]
  | .item => [field "归属" .many, field "状态" .many]
  | .ability => [field "边界" .many]
  | .location | .organization | .concept | .custom => []

/-- 规范键归属：该谓词登记在哪些种类下（空表 = 自定义谓词）。 -/
def owners (predicate : String) : List Kind :=
  allKinds.filter (fun kind => (fields kind).any (fun entry => decide (entry.predicate = predicate)))

def ownedBy (predicate : String) (kind : Kind) : Bool :=
  (owners predicate).any (fun owner => decide (owner = kind))

/-- 一条待写入断言的可判定形状（空白判定抽象成 Bool）。 -/
structure Candidate where
  subject : Option Kind
  predicate : String
  predicateNonEmpty : Bool
  objectNonEmpty : Bool
  deriving DecidableEq, Repr

/-- 校验器模型：谓词非空 ∧ 客体非空。**与主体种类无关**——规范键写在未登记它的种类上，
就是那个种类的自定义谓词，照常接受。 -/
def admits (candidate : Candidate) : Bool :=
  candidate.predicateNonEmpty && candidate.objectNonEmpty

/-- 某种类填了哪些规范字段后满足 schema（没有必填字段，所以任何填写集合都满足）。 -/
def satisfied (kind : Kind) (filled : List String) : Bool :=
  ((fields kind).filter (fun entry => entry.required)).all (fun entry => filled.contains entry.predicate)

/-- 校验器的全部条件：谓词非空 ∧ 客体非空。 -/
theorem every_nonblank_claim_admitted (candidate : Candidate)
    (predicateOk : candidate.predicateNonEmpty = true)
    (objectOk : candidate.objectNonEmpty = true) :
    admits candidate = true := by
  unfold admits
  simp [predicateOk, objectOk]

/-- 同一断言换主体种类，接受与否完全相同：种类不是拒绝依据。 -/
theorem admits_independent_of_subject_kind
    (first second : Option Kind) (predicate : String)
    (predicateNonEmpty objectNonEmpty : Bool) :
    admits ⟨first, predicate, predicateNonEmpty, objectNonEmpty⟩
      = admits ⟨second, predicate, predicateNonEmpty, objectNonEmpty⟩ := rfl

/-- 规范键写在未登记它的种类上，就是那个种类的自定义谓词：「状态」写在人物上、
「边界」写在道具上都照常接受。 -/
theorem canonical_key_of_other_kind_is_custom_there :
    admits ⟨some .character, "状态", true, true⟩ = true
      ∧ admits ⟨some .item, "边界", true, true⟩ = true :=
  ⟨every_nonblank_claim_admitted _ rfl rfl, every_nonblank_claim_admitted _ rfl rfl⟩

/-- 自定义谓词在任何种类上都合法（题材未知，不许用修仙 schema 卡死现实题材）。 -/
theorem free_predicate_admitted_everywhere (subject : Option Kind) (predicate : String) :
    admits ⟨subject, predicate, true, true⟩ = true :=
  every_nonblank_claim_admitted _ rfl rfl

/-- 主体种类未知时放行：未知不是错误，不能因此拒收证据。 -/
theorem unknown_subject_kind_admitted
    (predicate : String) (predicateNonEmpty objectNonEmpty : Bool)
    (predicateOk : predicateNonEmpty = true)
    (objectOk : objectNonEmpty = true) :
    admits ⟨none, predicate, predicateNonEmpty, objectNonEmpty⟩ = true :=
  every_nonblank_claim_admitted _ predicateOk objectOk

/-- 空谓词拒绝。 -/
theorem blank_predicate_rejected
    (subject : Option Kind) (predicate : String) (objectNonEmpty : Bool) :
    admits ⟨subject, predicate, false, objectNonEmpty⟩ = false := by
  unfold admits
  simp

/-- 空客体拒绝。 -/
theorem blank_object_rejected
    (subject : Option Kind) (predicate : String) (predicateNonEmpty : Bool) :
    admits ⟨subject, predicate, predicateNonEmpty, false⟩ = false := by
  unfold admits
  cases predicateNonEmpty <;> simp

/-- 表里没有必填字段：全部规范字段都可空缺。 -/
theorem no_field_is_required (kind : Kind) : (fields kind).filter (fun entry => entry.required) = [] := by
  cases kind <;> rfl

/-- 一个规范字段都不填也满足 schema（「未填写」既不是「不存在」也不是「未知」）。 -/
theorem empty_archive_satisfies_schema (kind : Kind) : satisfied kind [] = true := by
  unfold satisfied
  rw [no_field_is_required]
  rfl

/-- 当前 schema 版本。 -/
def currentVersion : Nat := 1

/-- 没有版本字段的旧记录。 -/
def unversioned : Nat := 0

/-- 版本迁移：当前版本原样通过；旧记录升到当前版本；更高未知版本 fail closed。 -/
def migrateVersion (version : Nat) : Option Nat :=
  if version = currentVersion then
    some version
  else if version = unversioned then
    some currentVersion
  else
    none

/-- 迁移的结果只可能是当前版本（旧记录升版本，当前版本原样通过）。 -/
theorem migrateVersion_output (version migrated : Nat) (h : migrateVersion version = some migrated) :
    migrated = currentVersion := by
  unfold migrateVersion at h
  split at h
  · next current =>
      simp only [Option.some.injEq] at h
      rw [← h, current]
  · split at h
    · next legacy =>
        simp only [Option.some.injEq] at h
        exact h.symm
    · simp at h

/-- 当前版本原样通过。 -/
theorem current_version_is_unchanged (version : Nat) (h : version = currentVersion) :
    migrateVersion version = some version := by
  unfold migrateVersion
  simp [h]

/-- 旧记录升到当前版本。 -/
theorem legacy_record_version_migrates : migrateVersion unversioned = some currentVersion := by
  unfold migrateVersion unversioned currentVersion
  simp

/-- 更高未知版本 fail closed（不猜解释，不当旧记录读）。 -/
theorem unknown_version_rejected (version : Nat) (h : currentVersion < version) :
    migrateVersion version = none := by
  have hne : ¬ version = currentVersion := by
    intro he
    rw [he] at h
    exact Nat.lt_irrefl currentVersion h
  have hlegacy : ¬ version = unversioned := by
    have below : unversioned < version :=
      Nat.lt_trans (by decide : unversioned < currentVersion) h
    intro he
    rw [he] at below
    exact Nat.lt_irrefl unversioned below
  unfold migrateVersion
  simp [hne, hlegacy]

/-- 版本只单调前进，绝不降低。 -/
theorem migration_is_monotone (version migrated : Nat) (h : migrateVersion version = some migrated) :
    version ≤ migrated := by
  have output := migrateVersion_output version migrated h
  have legacyBound : unversioned ≤ currentVersion := by decide
  unfold migrateVersion at h
  by_cases hc : version = currentVersion
  · omega
  · by_cases hu : version = unversioned
    · omega
    · simp [hc, hu] at h

/-- 写路径规格化：旧记录与当前版本记录盖成同一个版本，幂等指纹因此对“带不带版本”不敏感。 -/
theorem normalization_absorbs_legacy :
    migrateVersion unversioned = migrateVersion currentVersion := by
  unfold migrateVersion
  simp [unversioned, currentVersion]

/-- 档案记录（实体 + 断言各自带版本）。 -/
structure Record where
  entityVersion : Nat
  claimVersion : Nat
  deriving DecidableEq, Repr

/-- 记录级迁移：两个版本都必须可迁移，任一未知即整体 fail closed。 -/
def migrateRecord (record : Record) : Option Record :=
  match migrateVersion record.entityVersion, migrateVersion record.claimVersion with
  | some entity, some claim => some ⟨entity, claim⟩
  | _, _ => none

/-- 记录级迁移的旧记录规则：两个版本都升到当前版本。 -/
theorem legacy_record_migrates_to_current : migrateRecord ⟨unversioned, unversioned⟩ =
    some ⟨currentVersion, currentVersion⟩ := by
  unfold migrateRecord
  rw [legacy_record_version_migrates]

/-- 当前版本的记录原样保留。 -/
theorem migrateRecord_current : migrateRecord ⟨currentVersion, currentVersion⟩ =
    some ⟨currentVersion, currentVersion⟩ := by
  have current : migrateVersion currentVersion = some currentVersion :=
    current_version_is_unchanged _ rfl
  unfold migrateRecord
  rw [current]

/-- 记录级迁移的输出特征：只要迁移成功，两个版本都恰好是当前版本。 -/
theorem migrateRecord_output (record migrated : Record) (h : migrateRecord record = some migrated) :
    migrated = ⟨currentVersion, currentVersion⟩ := by
  rcases record with ⟨entity, claim⟩
  rcases migrated with ⟨migratedEntity, migratedClaim⟩
  unfold migrateRecord at h
  cases heq : migrateVersion entity with
  | none => simp [heq] at h
  | some entityVersion =>
      cases hcq : migrateVersion claim with
      | none => simp [heq, hcq] at h
      | some claimVersion =>
          simp only [heq, hcq, Option.some.injEq, Record.mk.injEq] at h
          obtain ⟨rfl, rfl⟩ := h
          rw [migrateVersion_output entity entityVersion heq,
            migrateVersion_output claim claimVersion hcq]

/-- 迁移幂等：迁移后的记录再迁移一次结果不变。 -/
theorem migration_is_idempotent (record migrated : Record) (h : migrateRecord record = some migrated) :
    migrateRecord migrated = some migrated := by
  rw [migrateRecord_output record migrated h]
  exact migrateRecord_current

/-! ## 反例一：main 上的真实缺陷（没有版本概念）

修复前（基线 `5cb9eab36`）的档案记录没有 schema 版本概念：更高未知版本的记录被当作当前版本读入，
于是「读者不知道这是什么版本的档案」被静默解释成「就是当前版本」。下面用同样的抽象写出旧规则，
再给出修复后的回归定理。
-/

/-- 修复前（main）：没有版本概念，任何版本都按当前版本读。 -/
def legacyReadVersion (_version : Nat) : Nat := 1

/-- 修复前接受未知更高版本（缺陷）。 -/
theorem legacy_accepts_unknown_version : legacyReadVersion (currentVersion + 1) = currentVersion := rfl

/-- 修复后：未知更高版本 fail closed。 -/
theorem fixed_rejects_unknown_version : migrateVersion (currentVersion + 1) = none :=
  unknown_version_rejected _ (by decide)

/-! ## 反例二：评审发现的草案缺陷（跨种类拒绝）

本项第一版草案在 `admits` 里加了种类适配判定：规范键只能写在登记的种类上。这会把
「沈砚 状态 重伤」「沈砚 归属 青云门」这类正常断言判成 `novel/invalid-request`；而
`PublishDerivedAsync` 是整批抛错，一条这样的用词就让整个派生 patch 写不进去、卡死 N04 抽取。
这不是 main 的缺陷，是把「schema 支持这些字段」误读成「词只能用在某一类」。下面写出草案规则
与反例，再给出修订后规则下的回归定理。
-/

/-- 草案规则：种类适配判定（自定义谓词放行；规范键只在登记的种类上放行；主体未知放行）。 -/
def draftKindCompatible (subject : Option Kind) (predicate : String) : Bool :=
  match subject with
  | none => true
  | some kind => owners predicate = [] || ownedBy predicate kind

/-- 草案规则的校验器：非空 ∧ 种类适配。 -/
def draftAdmits (candidate : Candidate) : Bool :=
  candidate.predicateNonEmpty && candidate.objectNonEmpty
    && draftKindCompatible candidate.subject candidate.predicate

/-- 草案规则拒绝「状态」写在人物上（反例：这是正常断言）。 -/
theorem draft_rejects_status_on_character :
    draftAdmits ⟨some .character, "状态", true, true⟩ = false := by
  unfold draftAdmits draftKindCompatible owners ownedBy allKinds fields field
  decide

/-- 草案规则同时拒绝「归属」写在人物上（反例：这也是正常断言）。 -/
theorem draft_rejects_owner_on_character :
    draftAdmits ⟨some .character, "归属", true, true⟩ = false := by
  unfold draftAdmits draftKindCompatible owners ownedBy allKinds fields field
  decide

/-- 修订后的规则接受「状态」写在人物上（回归）。 -/
theorem fixed_admits_status_on_character :
    admits ⟨some .character, "状态", true, true⟩ = true :=
  every_nonblank_claim_admitted _ rfl rfl

end LongeFormal.Novel.ArchiveSchema
