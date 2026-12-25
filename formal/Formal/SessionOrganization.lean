/-
工作台 · 会话组与自定义会话标签：R-56、R-57、R-58（D-106，F-14，#261）的形式化模型。先于实现写成，照语义包写。

实现到模型的映射表（实现名在 `runtime/workbench/Longe.Agent/SessionOrganization.cs`）：
  WorkspaceId          → 会话的 `Workspace` 标识（`none` 表示未绑定项目的「对话」，`some w` 表示绑定项目 `w`）
  SessionView          → 磁盘 `.events` 投影出的会话公开事实（工作区、归档、教程、损坏、空白、忙/待决、更新时间、历史/授权印记）
  GroupRecord          → `SessionGroupRecord`（含持久化 `anchoredWorkspace` 与 `preferredTagId`）
  PendingIntent        → `PendingIntentRecord`（未发送空白会话的待归组与待贴标意图）
  Catalog              → `organization-v1.json` 内存态与 `organizationBroken` 只读降级标志
  canAddWorkspace      → `SessionOrganizationRules.TryAcceptWorkspace`（单项目不变量与损坏成员保护）
  canReference         → `SessionOrganizationRules.CanReference`（同组跨未绑定/锚定项目双向 `@` 摘录强校验）
  resolvePreferred     → `SessionOrganizationRules.ResolvePreferredTarget`（收起态首选标签确定性解析）
  reconcileWorld       → `SessionOrganization.Reconcile`（跨文件崩溃/漂移后的确定性对账自愈）
  step                 → `SessionOrganization` 各写操作及 `LinkProject` / `Fork` / `Submit` 跨文件联动

方向前提：
  * `organization-v1.json` 由 `AgentDesk` 共用 `Journal` 单写者排他锁原子写盘；模型不重复建模文件锁与乐观并发版本号冲突。
  * 词表与分组数量上限（64 标签 / 500 组 / 50 成员 / 5 标签）及字符串清洗规则在 C# 实现与单元测试中核对；模型聚焦单归属、单项目不变量、损坏成员保护、无悬空引用、首选解析、隔离性与 `@` 引用作用域。
  * `linkProjectCrashBeforeOrg` 显式建模「第一步 `.events` 落盘成功、第二步 `organization-v1.json` 未落盘即崩溃」的中间态，证明确定性 `reconcileWorld` 必恢复单项目不变量且保留会话标签。
-/
namespace Formal.SessionOrganization

abbrev SessionId := Nat
abbrev GroupId := Nat
abbrev TagId := Nat
abbrev WorkspaceId := Nat

structure SessionView where
  existsOnDisk : Bool := true
  workspace : Option WorkspaceId := none
  archived : Bool := false
  tutorial : Bool := false
  broken : Bool := false
  blank : Bool := false
  busy : Bool := false
  pending : Bool := false
  updated : Nat := 0
  historyStamp : Nat := 0
  grantStamp : Nat := 0
  deriving DecidableEq, Repr

structure GroupRecord where
  id : GroupId
  anchoredWorkspace : Option WorkspaceId := none
  preferredTagId : Option TagId := none
  pinned : Bool := false
  deriving DecidableEq, Repr

structure PendingIntent where
  groupId : GroupId
  tagIds : List TagId := []
  deriving DecidableEq, Repr

structure Catalog where
  tags : List TagId := []
  groups : List GroupRecord := []
  memberships : List (SessionId × GroupId) := []
  sessionTags : List (SessionId × List TagId) := []
  pendingIntents : List (SessionId × PendingIntent) := []
  broken : Bool := false
  deriving DecidableEq, Repr

structure World where
  sessions : List (SessionId × SessionView) := []
  catalog : Catalog := {}
  deriving DecidableEq, Repr

inductive AddWorkspaceResult where
  | allow (nextAnchored : Option WorkspaceId)
  | crossProject
  deriving DecidableEq, Repr

/-- R-56 §2. 校验单个候选工作区能否并入当前会话组（含损坏成员保护）。 -/
def canAddWorkspace (anchored : Option WorkspaceId) (hasBrokenMember : Bool)
    (candidateWs : Option WorkspaceId) : AddWorkspaceResult :=
  match candidateWs with
  | none => .allow anchored
  | some w =>
    match anchored with
    | some a => if a == w then .allow (some a) else .crossProject
    | none => if hasBrokenMember then .crossProject else .allow (some w)

/-- R-56 §5 (D-106). `@` 会话摘录引用作用域判定。 -/
def canReference (srcTutorial curTutorial srcArchived srcReadOnly curArchived curReadOnly : Bool)
    (srcWs curWs : Option WorkspaceId) (sameGroup orgBroken : Bool) : Bool :=
  (srcTutorial == curTutorial) && !srcArchived && !srcReadOnly && !curArchived && !curReadOnly &&
  ((srcWs == curWs) || (!orgBroken && sameGroup && (srcWs.isNone != curWs.isNone)))

structure PreferredCandidate where
  id : SessionId
  archived : Bool := false
  broken : Bool := false
  busy : Bool := false
  pending : Bool := false
  updated : Nat := 0
  hasPreferredTag : Bool := false
  visible : Bool := true
  deriving DecidableEq, Repr

/-- R-57 §3. 成员优先次序：(busy || pending 优先, updated 降序, id 升序)。 -/
def candidateBetter (a b : PreferredCandidate) : Bool :=
  let aUrgent := a.busy || a.pending
  let bUrgent := b.busy || b.pending
  if aUrgent != bUrgent then aUrgent
  else if a.updated != b.updated then a.updated > b.updated
  else a.id < b.id

def pickBestAux (best : PreferredCandidate) : List PreferredCandidate → PreferredCandidate
  | [] => best
  | x :: xs => pickBestAux (if candidateBetter x best then x else best) xs

def pickBest : List PreferredCandidate → Option PreferredCandidate
  | [] => none
  | x :: xs => some (pickBestAux x xs)

/-- R-57 §3. 收起态分组入口的确定性首选目标解析。 -/
def resolvePreferred (preferredTagId : Option TagId)
    (members : List PreferredCandidate) : Option SessionId :=
  let active := members.filter fun m => !m.archived && !m.broken
  let preferred :=
    if preferredTagId.isSome then active.filter fun m => m.hasPreferredTag
    else []
  let pool :=
    if !preferred.isEmpty then preferred
    else if !active.isEmpty then active
    else members.filter fun m => m.visible && !m.broken
  (pickBest pool).map (·.id)

/-! ## 关联表与列表工具 -/

def assocGet {α β : Type} [BEq α] : List (α × β) → α → Option β
  | [], _ => none
  | (k, v) :: rest, key => if k == key then some v else assocGet rest key

def assocErase {α β : Type} [BEq α] (xs : List (α × β)) (key : α) : List (α × β) :=
  xs.filter fun (k, _) => !(k == key)

def assocSet {α β : Type} [BEq α] (xs : List (α × β)) (key : α) (val : β) : List (α × β) :=
  (key, val) :: assocErase xs key

def noDupKeys {α β : Type} : List (α × β) → Prop
  | [] => True
  | (k, _) :: rest => (∀ p ∈ rest, p.1 ≠ k) ∧ noDupKeys rest

def dedupNat (xs : List Nat) : List Nat :=
  xs.foldl (fun acc x => if acc.contains x then acc else acc ++ [x]) []

def lookupSession (w : World) (sid : SessionId) : Option SessionView :=
  assocGet w.sessions sid

def hasGroup (gs : List GroupRecord) (gid : GroupId) : Bool :=
  gs.any fun g => g.id == gid

def findGroup (gs : List GroupRecord) (gid : GroupId) : Option GroupRecord :=
  gs.find? fun g => g.id == gid

def updateGroup (gs : List GroupRecord) (g' : GroupRecord) : List GroupRecord :=
  gs.map fun g => if g.id == g'.id then g' else g

def eraseGroup (gs : List GroupRecord) (gid : GroupId) : List GroupRecord :=
  gs.filter fun g => !(g.id == gid)

def memberGroup (c : Catalog) (sid : SessionId) : Option GroupId :=
  assocGet c.memberships sid

def membersOf (c : Catalog) (gid : GroupId) : List SessionId :=
  (c.memberships.filter fun (_, g) => g == gid).map (·.1)

def tagsOf (c : Catalog) (sid : SessionId) : List TagId :=
  (assocGet c.sessionTags sid).getD []

def sessionHasBroken (w : World) (sid : SessionId) : Bool :=
  match lookupSession w sid with
  | some s => s.existsOnDisk && s.broken
  | none => false

def groupHasBroken (w : World) (gid : GroupId) : Bool :=
  (membersOf w.catalog gid).any (sessionHasBroken w)

def groupHasBoundWs (w : World) (gid : GroupId) : Option WorkspaceId :=
  (membersOf w.catalog gid).findSome? fun sid =>
    match lookupSession w sid with
    | some s => if s.existsOnDisk && !s.broken then s.workspace else none
    | none => none

def recomputeAnchor (w : World) (g : GroupRecord) : Option WorkspaceId :=
  match groupHasBoundWs w g.id with
  | some ws => some ws
  | none => if groupHasBroken w g.id then g.anchoredWorkspace else none

def cleanupEmptyGroup (c : Catalog) (gid : GroupId) : Catalog :=
  if (membersOf c gid).isEmpty then
    { c with
      groups := eraseGroup c.groups gid
      pendingIntents := c.pendingIntents.filter fun (_, intent) => !(intent.groupId == gid) }
  else c

def refreshGroupAnchor (w : World) (gid : GroupId) : Catalog :=
  let c := cleanupEmptyGroup w.catalog gid
  match findGroup c.groups gid with
  | none => c
  | some g =>
    let nextAnchor := recomputeAnchor { w with catalog := c } g
    { c with groups := updateGroup c.groups { g with anchoredWorkspace := nextAnchor } }

/-! ## 状态机操作与对账 -/

inductive OrgError where
  | readOnly
  | badInput
  | conflict
  | crossProject
  deriving DecidableEq, Repr

inductive OrgOut where
  | ok
  | err (e : OrgError)
  deriving DecidableEq, Repr

inductive OrgEvent where
  | createTag (tid : TagId)
  | deleteTag (tid : TagId)
  | setSessionTags (sid : SessionId) (tids : List TagId)
  | setPendingIntent (sid : SessionId) (gid : Option GroupId) (tids : List TagId)
  | createGroup (gid : GroupId) (sids : List SessionId) (pref : Option TagId)
  | addToGroup (gid : GroupId) (sids : List SessionId)
  | removeFromGroup (sid : SessionId)
  | disbandGroup (gid : GroupId)
  | setPreferredTag (gid : GroupId) (tid : Option TagId)
  | linkProject (sid : SessionId) (ws : WorkspaceId)
  | linkProjectCrashBeforeOrg (sid : SessionId) (ws : WorkspaceId)
  | reconcile
  | markBroken (sid : SessionId)
  | markCatalogBroken
  | submitPromote (sid : SessionId)
  | forkSession (parent child : SessionId)
  deriving DecidableEq, Repr

def isEligibleForGroup (w : World) (sid : SessionId) : Option SessionView :=
  match lookupSession w sid with
  | some s =>
    if s.existsOnDisk && !s.archived && !s.tutorial && !s.broken && !s.blank then some s
    else none
  | none => none

def checkCandidates (w : World) (anchored : Option WorkspaceId) (hasBroken : Bool) :
    List SessionId → Except OrgError (Option WorkspaceId)
  | [] => .ok anchored
  | sid :: rest =>
    match isEligibleForGroup w sid with
    | none => .error .badInput
    | some s =>
      match canAddWorkspace anchored hasBroken s.workspace with
      | .crossProject => .error .crossProject
      | .allow next => checkCandidates w next hasBroken rest

def applyMemberships (ms : List (SessionId × GroupId)) (gid : GroupId) :
    List SessionId → List (SessionId × GroupId)
  | [] => ms
  | sid :: rest => applyMemberships (assocSet ms sid gid) gid rest

def cleanupAllGroups (w : World) : Catalog :=
  w.catalog.groups.foldl (fun c g => refreshGroupAnchor { w with catalog := c } g.id) w.catalog

def minBoundWsAux (best : SessionId × WorkspaceId) : List (SessionId × WorkspaceId) → WorkspaceId
  | [] => best.2
  | (sid, ws) :: rest =>
    if sid < best.1 then minBoundWsAux (sid, ws) rest else minBoundWsAux best rest

def deterministicAnchorFor (w : World) (g : GroupRecord) (ms : List SessionId) : Option WorkspaceId :=
  match g.anchoredWorkspace with
  | some a => some a
  | none =>
    let bound : List (SessionId × WorkspaceId) := ms.filterMap fun sid =>
      match lookupSession w sid with
      | some s =>
        if s.existsOnDisk && !s.broken then
          match s.workspace with
          | some ws => some (sid, ws)
          | none => none
        else none
      | none => none
    match bound with
    | [] => none
    | x :: xs => some (minBoundWsAux x xs)

def keepMemberForAnchor (w : World) (gid : GroupId) (anchor : Option WorkspaceId)
    (p : SessionId × GroupId) : Bool :=
  if p.2 != gid then true
  else match anchor, lookupSession w p.1 with
    | some a, some s =>
      if s.existsOnDisk && !s.broken then
        match s.workspace with
        | some ws => ws == a
        | none => true
      else true
    | _, _ => true

def reconcileGroupStep (w : World) (acc : List GroupRecord × List (SessionId × GroupId))
    (g : GroupRecord) : List GroupRecord × List (SessionId × GroupId) :=
  let (gsAcc, msAcc) := acc
  let gms := (msAcc.filter fun p => p.2 == g.id).map (·.1)
  let anchor := deterministicAnchorFor w g gms
  let msNext := msAcc.filter (keepMemberForAnchor w g.id anchor)
  let rem := (msNext.filter fun p => p.2 == g.id).map (·.1)
  if rem.isEmpty then (gsAcc, msNext)
  else
    let remBroken := rem.any (sessionHasBroken w)
    let remHasBound := rem.any fun sid =>
      match lookupSession w sid with
      | some s => s.existsOnDisk && !s.broken && s.workspace.isSome
      | none => false
    let finalAnchor := if remHasBound || remBroken then anchor else none
    (gsAcc ++ [{ g with anchoredWorkspace := finalAnchor }], msNext)

/-- R-56 §3, R-58 §4. 跨文件崩溃或 `.events` 漂移后的确定性对账。
保留所有存续会话的 `sessionTags`，恢复单项目不变量，清理空组与失效引用。 -/
def reconcileWorld (w : World) : World :=
  if w.catalog.broken then w
  else
    let c0 := w.catalog
    let alive (sid : SessionId) : Bool :=
      match lookupSession w sid with
      | some s => s.existsOnDisk
      | none => false
    let validTags := dedupNat c0.tags
    let cleanGroups0 := c0.groups.map fun g =>
      { g with preferredTagId := g.preferredTagId.filter fun t => validTags.contains t }
    let msAlive := c0.memberships.filter fun (sid, gid) => alive sid && hasGroup cleanGroups0 gid
    let stAlive := (c0.sessionTags.filter fun (sid, _) => alive sid).map fun (sid, ts) =>
      (sid, (dedupNat ts).filter fun t => validTags.contains t)
    let reconciledPair := cleanGroups0.foldl (reconcileGroupStep w) ([], msAlive)
    let groupsFinal := reconciledPair.1
    let msFinal := reconciledPair.2.filter fun (_, gid) => hasGroup groupsFinal gid
    let piFinal := (c0.pendingIntents.filter fun (sid, intent) =>
        alive sid && hasGroup groupsFinal intent.groupId).map fun (sid, intent) =>
      (sid, { intent with tagIds := (dedupNat intent.tagIds).filter fun t => validTags.contains t })
    { w with
      catalog :=
        { tags := validTags
          groups := groupsFinal
          memberships := msFinal
          sessionTags := stAlive
          pendingIntents := piFinal
          broken := false } }

def setSessionView (w : World) (sid : SessionId) (s : SessionView) : World :=
  { w with sessions := assocSet w.sessions sid s }

def step (w : World) : OrgEvent → World × OrgOut
  | .createTag tid =>
    if w.catalog.broken then (w, .err .readOnly)
    else if w.catalog.tags.contains tid then (w, .err .conflict)
    else ({ w with catalog := { w.catalog with tags := w.catalog.tags ++ [tid] } }, .ok)

  | .deleteTag tid =>
    if w.catalog.broken then (w, .err .readOnly)
    else if !w.catalog.tags.contains tid then (w, .err .badInput)
    else
      let c := w.catalog
      let c' : Catalog :=
        { c with
          tags := c.tags.filter fun t => !(t == tid)
          groups := c.groups.map fun g =>
            if g.preferredTagId == some tid then { g with preferredTagId := none } else g
          sessionTags := c.sessionTags.map fun (sid, ts) => (sid, ts.filter fun t => !(t == tid))
          pendingIntents := c.pendingIntents.map fun (sid, intent) =>
            (sid, { intent with tagIds := intent.tagIds.filter fun t => !(t == tid) }) }
      ({ w with catalog := c' }, .ok)

  | .setSessionTags sid tids =>
    if w.catalog.broken then (w, .err .readOnly)
    else match isEligibleForGroup w sid with
      | none => (w, .err .readOnly)
      | some _ =>
        let clean := dedupNat tids
        if !clean.all fun t => w.catalog.tags.contains t then (w, .err .badInput)
        else
          let st' := if clean.isEmpty then assocErase w.catalog.sessionTags sid
            else assocSet w.catalog.sessionTags sid clean
          ({ w with catalog := { w.catalog with sessionTags := st' } }, .ok)

  | .setPendingIntent sid gidOpt tids =>
    if w.catalog.broken then (w, .err .readOnly)
    else match lookupSession w sid with
      | some s =>
        if !s.existsOnDisk || !s.blank || s.tutorial || s.broken || s.archived then (w, .err .badInput)
        else match gidOpt with
          | none =>
            ({ w with catalog := { w.catalog with pendingIntents := assocErase w.catalog.pendingIntents sid } }, .ok)
          | some gid =>
            match findGroup w.catalog.groups gid with
            | none => (w, .err .badInput)
            | some g =>
              let clean := dedupNat tids
              if !clean.all fun t => w.catalog.tags.contains t then (w, .err .badInput)
              else match canAddWorkspace g.anchoredWorkspace (groupHasBroken w gid) s.workspace with
                | .crossProject => (w, .err .crossProject)
                | .allow _ =>
                  let pi' := assocSet w.catalog.pendingIntents sid ⟨gid, clean⟩
                  ({ w with catalog := { w.catalog with pendingIntents := pi' } }, .ok)
      | none => (w, .err .badInput)

  | .createGroup gid sids pref =>
    if w.catalog.broken then (w, .err .readOnly)
    else
      let uniqueSids := dedupNat sids
      if uniqueSids.isEmpty || hasGroup w.catalog.groups gid then (w, .err .badInput)
      else if match pref with | none => false | some t => !w.catalog.tags.contains t then (w, .err .badInput)
      else match checkCandidates w none false uniqueSids with
        | .error e => (w, .err e)
        | .ok anchored =>
          let newGroup : GroupRecord := ⟨gid, anchored, pref, false⟩
          let ms' := applyMemberships w.catalog.memberships gid uniqueSids
          let c1 := { w.catalog with groups := w.catalog.groups ++ [newGroup], memberships := ms' }
          let c2 := cleanupAllGroups { w with catalog := c1 }
          ({ w with catalog := c2 }, .ok)

  | .addToGroup gid sids =>
    if w.catalog.broken then (w, .err .readOnly)
    else
      let uniqueSids := dedupNat sids
      if uniqueSids.isEmpty then (w, .err .badInput)
      else match findGroup w.catalog.groups gid with
        | none => (w, .err .badInput)
        | some g =>
          match checkCandidates w g.anchoredWorkspace (groupHasBroken w gid) uniqueSids with
          | .error e => (w, .err e)
          | .ok nextAnchored =>
            let ms' := applyMemberships w.catalog.memberships gid uniqueSids
            let gs' := updateGroup w.catalog.groups { g with anchoredWorkspace := nextAnchored }
            let c1 := { w.catalog with groups := gs', memberships := ms' }
            let c2 := cleanupAllGroups { w with catalog := c1 }
            ({ w with catalog := c2 }, .ok)

  | .removeFromGroup sid =>
    if w.catalog.broken then (w, .err .readOnly)
    else match lookupSession w sid with
      | some s =>
        if s.archived then (w, .err .readOnly)
        else match memberGroup w.catalog sid with
          | none => (w, .err .badInput)
          | some gid =>
            let ms' := assocErase w.catalog.memberships sid
            let c1 := { w.catalog with memberships := ms' }
            let c2 := refreshGroupAnchor { w with catalog := c1 } gid
            ({ w with catalog := c2 }, .ok)
      | none => (w, .err .badInput)

  | .disbandGroup gid =>
    if w.catalog.broken then (w, .err .readOnly)
    else if !hasGroup w.catalog.groups gid then (w, .err .badInput)
    else
      let c := w.catalog
      let c' : Catalog :=
        { c with
          groups := eraseGroup c.groups gid
          memberships := c.memberships.filter fun (_, g) => !(g == gid)
          pendingIntents := c.pendingIntents.filter fun (_, intent) => !(intent.groupId == gid) }
      ({ w with catalog := c' }, .ok)

  | .setPreferredTag gid tidOpt =>
    if w.catalog.broken then (w, .err .readOnly)
    else match findGroup w.catalog.groups gid with
      | none => (w, .err .badInput)
      | some g =>
        if match tidOpt with | none => false | some t => !w.catalog.tags.contains t then (w, .err .badInput)
        else
          let gs' := updateGroup w.catalog.groups { g with preferredTagId := tidOpt }
          ({ w with catalog := { w.catalog with groups := gs' } }, .ok)

  | .linkProject sid ws =>
    match lookupSession w sid with
    | none => (w, .err .badInput)
    | some s =>
      if !s.existsOnDisk || s.tutorial || s.broken || s.workspace.isSome then (w, .err .badInput)
      else
        let w1 := setSessionView w sid { s with workspace := some ws }
        if w1.catalog.broken then (w1, .ok)
        else match memberGroup w1.catalog sid with
          | none => (w1, .ok)
          | some gid =>
            match findGroup w1.catalog.groups gid with
            | none => (w1, .ok)
            | some g =>
              match canAddWorkspace g.anchoredWorkspace (groupHasBroken w1 gid) (some ws) with
              | .allow nextAnchored =>
                let gs' := updateGroup w1.catalog.groups { g with anchoredWorkspace := nextAnchored }
                ({ w1 with catalog := { w1.catalog with groups := gs' } }, .ok)
              | .crossProject =>
                let ms' := assocErase w1.catalog.memberships sid
                let c1 := { w1.catalog with memberships := ms' }
                let c2 := refreshGroupAnchor { w1 with catalog := c1 } gid
                ({ w1 with catalog := c2 }, .ok)

  | .linkProjectCrashBeforeOrg sid ws =>
    match lookupSession w sid with
    | none => (w, .err .badInput)
    | some s =>
      if !s.existsOnDisk || s.tutorial || s.broken || s.workspace.isSome then (w, .err .badInput)
      else (setSessionView w sid { s with workspace := some ws }, .ok)

  | .reconcile => (reconcileWorld w, .ok)

  | .markBroken sid =>
    match lookupSession w sid with
    | none => (w, .err .badInput)
    | some s => (setSessionView w sid { s with broken := true }, .ok)

  | .markCatalogBroken =>
    ({ w with catalog := { w.catalog with broken := true } }, .ok)

  | .submitPromote sid =>
    match lookupSession w sid with
    | none => (w, .err .badInput)
    | some s =>
      if !s.existsOnDisk || !s.blank || s.archived || s.broken || s.tutorial then (w, .err .badInput)
      else
        let w1 := setSessionView w sid { s with blank := false, historyStamp := s.historyStamp + 1 }
        if w1.catalog.broken then (w1, .ok)
        else match assocGet w1.catalog.pendingIntents sid with
          | none => (w1, .ok)
          | some intent =>
            let piCleared := assocErase w1.catalog.pendingIntents sid
            let cBase := { w1.catalog with pendingIntents := piCleared }
            let cFinal :=
              match findGroup cBase.groups intent.groupId with
              | none => cBase
              | some g =>
                match canAddWorkspace g.anchoredWorkspace (groupHasBroken { w1 with catalog := cBase } g.id) s.workspace with
                | .crossProject => cBase
                | .allow nextAnchored =>
                  let ms' := assocSet cBase.memberships sid g.id
                  let gs' := updateGroup cBase.groups { g with anchoredWorkspace := nextAnchored }
                  let validIntentTags := intent.tagIds.filter fun t => cBase.tags.contains t
                  let st' := if validIntentTags.isEmpty then cBase.sessionTags
                    else assocSet cBase.sessionTags sid validIntentTags
                  { cBase with groups := gs', memberships := ms', sessionTags := st' }
            ({ w1 with catalog := cFinal }, .ok)

  | .forkSession parent child =>
    match lookupSession w parent with
    | none => (w, .err .badInput)
    | some ps =>
      if !ps.existsOnDisk || ps.archived || ps.broken || ps.tutorial || (lookupSession w child).isSome then
        (w, .err .badInput)
      else
        let childView : SessionView :=
          { existsOnDisk := true, workspace := ps.workspace, archived := false, tutorial := false,
            broken := false, blank := false, busy := false, pending := false, updated := ps.updated + 1,
            historyStamp := ps.historyStamp, grantStamp := 0 }
        let w1 := setSessionView w child childView
        if w1.catalog.broken then (w1, .ok)
        else match memberGroup w1.catalog parent with
          | none => (w1, .ok)
          | some gid =>
            match findGroup w1.catalog.groups gid with
            | none => (w1, .ok)
            | some g =>
              match canAddWorkspace g.anchoredWorkspace (groupHasBroken w1 gid) childView.workspace with
              | .crossProject => (w1, .ok)
              | .allow nextAnchored =>
                let ms' := assocSet w1.catalog.memberships child gid
                let gs' := updateGroup w1.catalog.groups { g with anchoredWorkspace := nextAnchored }
                ({ w1 with catalog := { w1.catalog with groups := gs', memberships := ms' } }, .ok)

def run (init : World) (es : List OrgEvent) : World :=
  es.foldl (fun w e => (step w e).1) init

/-! ## 核心不变量定义 -/

/-- 单归属不变量：`memberships` 中每条会话至多出现一次。 -/
def SingleMembershipInv (c : Catalog) : Prop :=
  noDupKeys c.memberships

/-- 单项目不变量：对任意会话组，所有可读已绑定成员的工作区必等于该组的 `anchoredWorkspace`。 -/
def SingleWorkspaceInv (w : World) : Prop :=
  ∀ sid gid g s ws,
    (sid, gid) ∈ w.catalog.memberships →
    g ∈ w.catalog.groups →
    g.id = gid →
    lookupSession w sid = some s →
    s.existsOnDisk = true →
    s.broken = false →
    s.workspace = some ws →
    g.anchoredWorkspace = some ws

/-- 无悬空引用不变量：归属、标签、首选标签与待归组意图均指向存在的组和标签。 -/
def NoDanglingInv (c : Catalog) : Prop :=
  (∀ sid gid, (sid, gid) ∈ c.memberships → hasGroup c.groups gid = true) ∧
  (∀ sid ts t, (sid, ts) ∈ c.sessionTags → t ∈ ts → t ∈ c.tags) ∧
  (∀ g t, g ∈ c.groups → g.preferredTagId = some t → t ∈ c.tags) ∧
  (∀ sid intent, (sid, intent) ∈ c.pendingIntents →
    hasGroup c.groups intent.groupId = true ∧ ∀ t ∈ intent.tagIds, t ∈ c.tags)

/-- 组列表中的组标识互不重复。 -/
def GroupIdsDistinct (gs : List GroupRecord) : Prop :=
  gs.Pairwise fun a b => a.id ≠ b.id

/-! ## 基础引理 -/

theorem noDupKeys_filter {α β : Type} (p : α × β → Bool) (xs : List (α × β))
    (h : noDupKeys xs) : noDupKeys (xs.filter p) := by
  induction xs with
  | nil => simp [noDupKeys]
  | cons kv rest ih =>
    rcases kv with ⟨k, v⟩
    rcases h with ⟨hfresh, hrest⟩
    simp only [List.filter_cons]
    cases hp : p (k, v)
    · exact ih hrest
    · refine ⟨?_, ih hrest⟩
      intro q hq
      exact hfresh q (List.mem_filter.mp hq).1

theorem noDupKeys_erase {α β : Type} [BEq α] (xs : List (α × β)) (key : α)
    (h : noDupKeys xs) : noDupKeys (assocErase xs key) :=
  noDupKeys_filter _ xs h

theorem noDupKeys_set {α β : Type} [BEq α] [LawfulBEq α] (xs : List (α × β))
    (key : α) (val : β) (h : noDupKeys xs) : noDupKeys (assocSet xs key val) := by
  refine ⟨?_, noDupKeys_erase xs key h⟩
  intro q hq
  have hfilt := (List.mem_filter.mp hq).2
  intro heq
  subst heq
  simp at hfilt

theorem noDupKeys_applyMemberships (ms : List (SessionId × GroupId)) (gid : GroupId)
    (sids : List SessionId) (h : noDupKeys ms) : noDupKeys (applyMemberships ms gid sids) := by
  induction sids generalizing ms with
  | nil => exact h
  | cons sid rest ih => exact ih _ (noDupKeys_set ms sid gid h)

theorem cleanupEmpty_memberships (c : Catalog) (gid : GroupId) :
    (cleanupEmptyGroup c gid).memberships = c.memberships := by
  unfold cleanupEmptyGroup
  split <;> rfl

theorem cleanupEmpty_sessionTags (c : Catalog) (gid : GroupId) :
    (cleanupEmptyGroup c gid).sessionTags = c.sessionTags := by
  unfold cleanupEmptyGroup
  split <;> rfl

theorem refreshGroupAnchor_memberships (w : World) (gid : GroupId) :
    (refreshGroupAnchor w gid).memberships = w.catalog.memberships := by
  unfold refreshGroupAnchor
  dsimp only
  cases findGroup (cleanupEmptyGroup w.catalog gid).groups gid <;>
    exact cleanupEmpty_memberships w.catalog gid

theorem refreshGroupAnchor_sessionTags (w : World) (gid : GroupId) :
    (refreshGroupAnchor w gid).sessionTags = w.catalog.sessionTags := by
  unfold refreshGroupAnchor
  dsimp only
  cases findGroup (cleanupEmptyGroup w.catalog gid).groups gid <;>
    exact cleanupEmpty_sessionTags w.catalog gid

theorem noDupKeys_cleanupAllGroups (w : World) (h : noDupKeys w.catalog.memberships) :
    noDupKeys (cleanupAllGroups w).memberships := by
  unfold cleanupAllGroups
  suffices ∀ (gs : List GroupRecord) (c : Catalog), noDupKeys c.memberships →
      noDupKeys (gs.foldl (fun c g => refreshGroupAnchor { w with catalog := c } g.id) c).memberships by
    exact this w.catalog.groups w.catalog h
  intro gs
  induction gs with
  | nil => intro c hc; exact hc
  | cons g rest ih =>
    intro c hc
    apply ih
    rw [refreshGroupAnchor_memberships]
    exact hc

theorem noDupKeys_reconcileGroupStep (w : World) (acc : List GroupRecord × List (SessionId × GroupId))
    (g : GroupRecord) (h : noDupKeys acc.2) :
    noDupKeys (reconcileGroupStep w acc g).2 := by
  rcases acc with ⟨gsAcc, msAcc⟩
  unfold reconcileGroupStep
  dsimp only
  split <;> exact noDupKeys_filter _ msAcc h

theorem noDupKeys_reconcile (w : World) (h : noDupKeys w.catalog.memberships) :
    noDupKeys (reconcileWorld w).catalog.memberships := by
  unfold reconcileWorld
  split
  · exact h
  · dsimp only
    apply noDupKeys_filter
    suffices ∀ (gs : List GroupRecord) (acc : List GroupRecord × List (SessionId × GroupId)),
        noDupKeys acc.2 → noDupKeys (gs.foldl (reconcileGroupStep w) acc).2 by
      exact this _ _ (noDupKeys_filter _ _ h)
    intro gs
    induction gs with
    | nil => intro acc hacc; exact hacc
    | cons g rest ih =>
      intro acc hacc
      exact ih _ (noDupKeys_reconcileGroupStep w acc g hacc)

theorem pickBestAux_mem (best : PreferredCandidate) (xs : List PreferredCandidate) :
    pickBestAux best xs = best ∨ pickBestAux best xs ∈ xs := by
  induction xs generalizing best with
  | nil => exact Or.inl rfl
  | cons x rest ih =>
    simp only [pickBestAux]
    cases ih (if candidateBetter x best then x else best) with
    | inl heq =>
      rw [heq]
      split
      · exact Or.inr List.mem_cons_self
      · exact Or.inl rfl
    | inr hmem => exact Or.inr (List.mem_cons_of_mem x hmem)

theorem pickBest_mem {xs : List PreferredCandidate} {m : PreferredCandidate}
    (h : pickBest xs = some m) : m ∈ xs := by
  cases xs with
  | nil => simp [pickBest] at h
  | cons x rest =>
    simp only [pickBest, Option.some.injEq] at h
    subst h
    cases pickBestAux_mem x rest with
    | inl heq => rw [heq]; exact List.mem_cons_self
    | inr hmem => exact List.mem_cons_of_mem x hmem

theorem pickBest_isSome_of_nonempty {xs : List PreferredCandidate} (h : xs ≠ []) :
    ∃ m, pickBest xs = some m := by
  cases xs with
  | nil => contradiction
  | cons x rest => exact ⟨pickBestAux x rest, rfl⟩

/-! ## 定理证明（对应 R-56、R-57、R-58 与设计文档 §6 P-1 至 P-7） -/

/-- P-1 / R-56: 任意操作步保持单归属不变量（每条会话至多归属一个会话组）。 -/
theorem single_membership (w : World) (e : OrgEvent)
    (h : SingleMembershipInv w.catalog) :
    SingleMembershipInv (step w e).1.catalog := by
  unfold SingleMembershipInv at *
  cases e with
  | createTag tid =>
    simp only [step]
    split
    · exact h
    · split <;> exact h
  | deleteTag tid =>
    simp only [step]
    split
    · exact h
    · split <;> exact h
  | setSessionTags sid tids =>
    simp only [step]
    split
    · exact h
    · cases isEligibleForGroup w sid
      · exact h
      · dsimp only; split <;> exact h
  | setPendingIntent sid gidOpt tids =>
    simp only [step]
    split
    · exact h
    · cases lookupSession w sid with
      | none => exact h
      | some s =>
        dsimp only; split
        · exact h
        · cases gidOpt with
          | none => exact h
          | some gid =>
            dsimp only
            cases findGroup w.catalog.groups gid with
            | none => exact h
            | some g =>
              dsimp only; split
              · exact h
              · cases canAddWorkspace g.anchoredWorkspace (groupHasBroken w gid) s.workspace <;> exact h
  | createGroup gid sids pref =>
    simp only [step]
    split
    · exact h
    · split
      · exact h
      · cases pref with
        | none =>
          dsimp only; split
          · exact h
          · cases checkCandidates w none false (dedupNat sids) with
            | error _ => exact h
            | ok anchored =>
              dsimp only
              exact noDupKeys_cleanupAllGroups _ (noDupKeys_applyMemberships _ gid _ h)
        | some t =>
          dsimp only; split
          · exact h
          · cases checkCandidates w none false (dedupNat sids) with
            | error _ => exact h
            | ok anchored =>
              dsimp only
              exact noDupKeys_cleanupAllGroups _ (noDupKeys_applyMemberships _ gid _ h)
  | addToGroup gid sids =>
    simp only [step]
    split
    · exact h
    · split
      · exact h
      · cases findGroup w.catalog.groups gid with
        | none => exact h
        | some g =>
          dsimp only
          cases checkCandidates w g.anchoredWorkspace (groupHasBroken w gid) (dedupNat sids) with
          | error _ => exact h
          | ok nextAnchored =>
            dsimp only
            exact noDupKeys_cleanupAllGroups _ (noDupKeys_applyMemberships _ gid _ h)
  | removeFromGroup sid =>
    simp only [step]
    split
    · exact h
    · cases lookupSession w sid with
      | none => exact h
      | some s =>
        dsimp only; split
        · exact h
        · cases memberGroup w.catalog sid with
          | none => exact h
          | some gid =>
            dsimp only
            rw [refreshGroupAnchor_memberships]
            exact noDupKeys_erase _ sid h
  | disbandGroup gid =>
    simp only [step]
    split
    · exact h
    · split
      · exact h
      · exact noDupKeys_filter _ _ h
  | setPreferredTag gid tidOpt =>
    simp only [step]
    split
    · exact h
    · cases findGroup w.catalog.groups gid with
      | none => exact h
      | some g =>
        dsimp only
        cases tidOpt with
        | none => exact h
        | some t =>
          dsimp only; split <;> exact h
  | linkProject sid ws =>
    simp only [step, setSessionView]
    cases lookupSession w sid with
    | none => exact h
    | some s =>
      dsimp only; split
      · exact h
      · split
        · exact h
        · cases memberGroup w.catalog sid with
          | none => exact h
          | some gid =>
            dsimp only
            cases findGroup w.catalog.groups gid with
            | none => exact h
            | some g =>
              dsimp only
              cases canAddWorkspace g.anchoredWorkspace _ (some ws) with
              | allow _ => exact h
              | crossProject =>
                dsimp only
                rw [refreshGroupAnchor_memberships]
                exact noDupKeys_erase _ sid h
  | linkProjectCrashBeforeOrg sid ws =>
    simp only [step]
    cases lookupSession w sid
    · exact h
    · dsimp only; split <;> exact h
  | reconcile => exact noDupKeys_reconcile w h
  | markBroken sid =>
    simp only [step]
    cases lookupSession w sid <;> exact h
  | markCatalogBroken => exact h
  | submitPromote sid =>
    simp only [step, setSessionView]
    cases lookupSession w sid with
    | none => exact h
    | some s =>
      dsimp only; split
      · exact h
      · split
        · exact h
        · cases assocGet w.catalog.pendingIntents sid with
          | none => exact h
          | some intent =>
            dsimp only
            cases findGroup w.catalog.groups intent.groupId with
            | none => exact h
            | some g =>
              dsimp only
              cases canAddWorkspace g.anchoredWorkspace _ s.workspace with
              | crossProject => exact h
              | allow _ => exact noDupKeys_set _ sid g.id h
  | forkSession parent child =>
    simp only [step, setSessionView]
    cases lookupSession w parent with
    | none => exact h
    | some ps =>
      dsimp only; split
      · exact h
      · split
        · exact h
        · cases memberGroup w.catalog parent with
          | none => exact h
          | some gid =>
            dsimp only
            cases findGroup w.catalog.groups gid with
            | none => exact h
            | some g =>
              dsimp only
              cases canAddWorkspace g.anchoredWorkspace _ ps.workspace with
              | crossProject => exact h
              | allow _ => exact noDupKeys_set _ child g.id h

/-- P-1 推论：任意长度操作序列后单归属不变量始终成立。 -/
theorem single_membership_run (init : World) (es : List OrgEvent)
    (h : SingleMembershipInv init.catalog) :
    SingleMembershipInv (run init es).catalog := by
  induction es generalizing init with
  | nil => exact h
  | cons e rest ih => exact ih _ (single_membership init e h)

/-- P-2a / R-56: 任意建组或加成员前通过 `checkCandidates` 的候选集合均满足单项目不变量。 -/
theorem single_workspace_invariant (w : World) (anchored nextAnchored : Option WorkspaceId)
    (hasBroken : Bool) (sids : List SessionId)
    (hcheck : checkCandidates w anchored hasBroken sids = .ok nextAnchored) :
    (∀ a, anchored = some a → nextAnchored = some a) ∧
    (∀ sid ∈ sids, ∀ s ws, lookupSession w sid = some s → s.workspace = some ws →
      nextAnchored = some ws) := by
  induction sids generalizing anchored with
  | nil =>
    simp only [checkCandidates, Except.ok.injEq] at hcheck
    subst hcheck
    exact ⟨fun _ ha => ha, fun _ hmem => by cases hmem⟩
  | cons sid rest ih =>
    simp only [checkCandidates] at hcheck
    cases helig : isEligibleForGroup w sid with
    | none => rw [helig] at hcheck; cases hcheck
    | some s0 =>
      rw [helig] at hcheck
      dsimp only at hcheck
      cases hadd : canAddWorkspace anchored hasBroken s0.workspace with
      | crossProject => rw [hadd] at hcheck; cases hcheck
      | allow mid =>
        rw [hadd] at hcheck
        dsimp only at hcheck
        have ⟨hmono, hrest⟩ := ih mid hcheck
        have hstepMono : ∀ a, anchored = some a → mid = some a := by
          intro a ha
          unfold canAddWorkspace at hadd
          cases hws : s0.workspace with
          | none => rw [hws] at hadd; cases hadd; exact ha
          | some w0 =>
            rw [hws, ha] at hadd
            dsimp only at hadd
            by_cases hEq : a == w0
            · simp [hEq] at hadd; exact hadd.symm
            · simp [hEq] at hadd
        have hheadWs : ∀ ws, s0.workspace = some ws → mid = some ws := by
          intro ws hws
          unfold canAddWorkspace at hadd
          rw [hws] at hadd
          cases ha : anchored with
          | none =>
            rw [ha] at hadd
            cases hasBroken <;> simp at hadd
            exact hadd.symm
          | some a =>
            rw [ha] at hadd
            by_cases hEq : a == ws
            · simp [hEq] at hadd
              have : a = ws := beq_iff_eq.mp hEq
              rw [← hadd, this]
            · simp [hEq] at hadd
        refine ⟨fun a ha => hmono a (hstepMono a ha), ?_⟩
        intro sid' hmem s ws hlook hws
        cases List.mem_cons.mp hmem with
        | inl heq =>
          subst heq
          simp only [isEligibleForGroup, hlook] at helig
          split at helig
          · cases helig
            exact hmono ws (hheadWs ws hws)
          · cases helig
        | inr htail =>
          exact hrest sid' htail s ws hlook hws

theorem foldl_reconcile_inv (w : World) (gs : List GroupRecord)
    (gsAcc : List GroupRecord) (msAcc : List (SessionId × GroupId))
    (hPrior : ∀ sid gid g s ws,
      (sid, gid) ∈ msAcc → g ∈ gsAcc → g.id = gid →
      lookupSession w sid = some s → s.existsOnDisk = true → s.broken = false →
      s.workspace = some ws → g.anchoredWorkspace = some ws)
    (hDisjoint : ∀ g ∈ gs, ∀ g' ∈ gsAcc, g.id ≠ g'.id)
    (hDist : GroupIdsDistinct gs) :
    let res := gs.foldl (reconcileGroupStep w) (gsAcc, msAcc)
    ∀ sid gid g s ws,
      (sid, gid) ∈ res.2 → g ∈ res.1 → g.id = gid →
      lookupSession w sid = some s → s.existsOnDisk = true → s.broken = false →
      s.workspace = some ws → g.anchoredWorkspace = some ws := by
  induction gs generalizing gsAcc msAcc with
  | nil => exact hPrior
  | cons g0 rest ih =>
    dsimp only [List.foldl_cons]
    unfold GroupIdsDistinct at hDist
    rcases List.pairwise_cons.mp hDist with ⟨hHeadNeq, hRestDist⟩
    let gms := (msAcc.filter fun p => p.2 == g0.id).map (·.1)
    let anchor := deterministicAnchorFor w g0 gms
    let msNext := msAcc.filter (keepMemberForAnchor w g0.id anchor)
    let rem := (msNext.filter fun p => p.2 == g0.id).map (·.1)
    let remBroken := rem.any (sessionHasBroken w)
    let remHasBound := rem.any fun sid =>
      match lookupSession w sid with
      | some s => s.existsOnDisk && !s.broken && s.workspace.isSome
      | none => false
    let finalAnchor := if remHasBound || remBroken then anchor else none
    have hStep : reconcileGroupStep w (gsAcc, msAcc) g0 =
        if rem.isEmpty then (gsAcc, msNext)
        else (gsAcc ++ [{ g0 with anchoredWorkspace := finalAnchor }], msNext) := rfl
    rw [hStep]
    have hMsSub : ∀ p, p ∈ msNext → p ∈ msAcc := fun p hp => (List.mem_filter.mp hp).1
    split
    · exact ih gsAcc msNext
        (fun sid gid g s ws hms hg hgid hlook hex hbr hws =>
          hPrior sid gid g s ws (hMsSub _ hms) hg hgid hlook hex hbr hws)
        (fun g hg g' hg' => hDisjoint g (List.mem_cons_of_mem g0 hg) g' hg')
        hRestDist
    · exact ih (gsAcc ++ [{ g0 with anchoredWorkspace := finalAnchor }]) msNext
        (by
          intro sid gid g s ws hms hg hgid hlook hex hbr hws
          cases List.mem_append.mp hg with
          | inl hgOld =>
            exact hPrior sid gid g s ws (hMsSub _ hms) hgOld hgid hlook hex hbr hws
          | inr hgNew =>
            simp only [List.mem_singleton] at hgNew
            subst hgNew
            dsimp only at hgid ⊢
            subst hgid
            have hSidInRem : sid ∈ rem := by
              simp only [rem, List.mem_map, List.mem_filter]
              exact ⟨(sid, g0.id), ⟨hms, by simp⟩, rfl⟩
            have hBoundTrue : remHasBound = true := by
              simp only [remHasBound, List.any_eq_true]
              exact ⟨sid, hSidInRem, by simp [hlook, hex, hbr, hws]⟩
            have hFinalEq : finalAnchor = anchor := by
              simp [finalAnchor, hBoundTrue]
            rw [hFinalEq]
            have hKeep := (List.mem_filter.mp hms).2
            unfold keepMemberForAnchor at hKeep
            dsimp only at hKeep
            have hGidNeq : (g0.id != g0.id) = false := by simp
            rw [hGidNeq] at hKeep
            simp only [Bool.false_eq_true, ↓reduceIte] at hKeep
            cases hAnc : anchor with
            | some a =>
              rw [hAnc, hlook] at hKeep
              simp only [hex, hbr, Bool.not_false, Bool.and_self, ↓reduceIte, hws] at hKeep
              exact congrArg some (beq_iff_eq.mp hKeep).symm
            | none =>
              have hSidInGms : sid ∈ gms := by
                simp only [gms, List.mem_map, List.mem_filter]
                exact ⟨(sid, g0.id), ⟨hMsSub _ hms, by simp⟩, rfl⟩
              dsimp only [anchor, deterministicAnchorFor] at hAnc
              cases hg0Anc : g0.anchoredWorkspace with
              | some a => rw [hg0Anc] at hAnc; cases hAnc
              | none =>
                rw [hg0Anc] at hAnc
                dsimp only at hAnc
                have hBoundNonEmpty : (sid, ws) ∈ gms.filterMap (fun sid =>
                    match lookupSession w sid with
                    | some s =>
                      if s.existsOnDisk && !s.broken then
                        match s.workspace with
                        | some ws => some (sid, ws)
                        | none => none
                      else none
                    | none => none) := by
                  rw [List.mem_filterMap]
                  exact ⟨sid, hSidInGms, by simp [hlook, hex, hbr, hws]⟩
                cases hList : gms.filterMap (fun sid =>
                    match lookupSession w sid with
                    | some s =>
                      if s.existsOnDisk && !s.broken then
                        match s.workspace with
                        | some ws => some (sid, ws)
                        | none => none
                      else none
                    | none => none) with
                | nil => rw [hList] at hBoundNonEmpty; cases hBoundNonEmpty
                | cons hd tl => rw [hList] at hAnc; cases hAnc)
        (by
          intro g hg g' hg'
          cases List.mem_append.mp hg' with
          | inl hgOld => exact hDisjoint g (List.mem_cons_of_mem g0 hg) g' hgOld
          | inr hgNew =>
            simp only [List.mem_singleton] at hgNew
            subst hgNew
            exact Ne.symm (hHeadNeq g hg))
        hRestDist

theorem groupIdsDistinct_map_pref (gs : List GroupRecord) (f : GroupRecord → Option TagId)
    (h : GroupIdsDistinct gs) :
    GroupIdsDistinct (gs.map fun g => { g with preferredTagId := f g }) := by
  unfold GroupIdsDistinct at *
  induction gs with
  | nil => exact List.Pairwise.nil
  | cons g rest ih =>
    rcases List.pairwise_cons.mp h with ⟨hhead, htail⟩
    apply List.pairwise_cons.mpr
    refine ⟨?_, ih htail⟩
    intro g' hg'
    rcases List.mem_map.mp hg' with ⟨g0, hg0, rfl⟩
    exact hhead g0 hg0

/-- P-2b / R-56 §3, R-58 §4: 任意健康目录状态（包含 `LinkProject` 写 `.events` 后崩溃的中间态）
经确定性 `reconcileWorld` 对账后，必恢复 `SingleWorkspaceInv`。 -/
theorem reconcile_restores_single_workspace (w : World)
    (hHealthy : w.catalog.broken = false)
    (hDistinct : GroupIdsDistinct w.catalog.groups) :
    SingleWorkspaceInv (reconcileWorld w) := by
  unfold SingleWorkspaceInv reconcileWorld
  simp only [hHealthy, Bool.false_eq_true, ↓reduceIte]
  intro sid gid g s ws hms hg hgid hlook hex hbr hws
  have hms' := (List.mem_filter.mp hms).1
  let cleanGs := w.catalog.groups.map fun g =>
    { g with preferredTagId := g.preferredTagId.filter fun t => (dedupNat w.catalog.tags).contains t }
  have hCleanDist : GroupIdsDistinct cleanGs :=
    groupIdsDistinct_map_pref w.catalog.groups _ hDistinct
  have hMain := foldl_reconcile_inv w cleanGs []
    (w.catalog.memberships.filter fun (sid, gid) =>
      (match lookupSession w sid with | some s => s.existsOnDisk | none => false) &&
      hasGroup cleanGs gid)
    (fun _ _ _ _ _ _ hgEmpty => by cases hgEmpty)
    (fun _ _ _ hgEmpty => by cases hgEmpty)
    hCleanDist
  exact hMain sid gid g s ws hms' hg hgid hlook hex hbr hws

/-- P-3 / R-56 §2: 跨项目加成员、以及组无锚定工作区且含损坏成员时加项目会话，必拒返 `CROSS_PROJECT` 且状态不变。 -/
theorem cross_project_rejected (w : World) (gid : GroupId) (sid : SessionId)
    (g : GroupRecord) (s : SessionView) (ws : WorkspaceId)
    (hHealthy : w.catalog.broken = false)
    (hGroup : findGroup w.catalog.groups gid = some g)
    (hElig : isEligibleForGroup w sid = some s)
    (hWs : s.workspace = some ws)
    (hConflict : (∃ a, g.anchoredWorkspace = some a ∧ a ≠ ws) ∨
      (g.anchoredWorkspace = none ∧ groupHasBroken w gid = true)) :
    step w (.addToGroup gid [sid]) = (w, .err .crossProject) := by
  have hCan : canAddWorkspace g.anchoredWorkspace (groupHasBroken w gid) (some ws) = .crossProject := by
    rcases hConflict with ⟨a, ha, hne⟩ | ⟨hnone, hbr⟩
    · simp only [canAddWorkspace, ha]
      have : (a == ws) = false := beq_false_of_ne hne
      simp [this]
    · simp only [canAddWorkspace, hnone, hbr, ↓reduceIte]
  have hDedup : dedupNat [sid] = [sid] := rfl
  simp only [step, hHealthy, Bool.false_eq_true, ↓reduceIte, hDedup, List.isEmpty_cons,
    hGroup, checkCandidates, hElig, hWs, hCan]

/-- P-4 / R-56 §3: 未绑定成员绑定异项目后，主操作成功、必脱离原组且已贴标签不丢失。 -/
theorem rebind_other_workspace_detaches (w : World) (sid : SessionId) (gid : GroupId)
    (g : GroupRecord) (s : SessionView) (a b : WorkspaceId)
    (hHealthy : w.catalog.broken = false)
    (hLook : lookupSession w sid = some s)
    (hAlive : s.existsOnDisk = true) (hNotTut : s.tutorial = false)
    (hNotBroken : s.broken = false) (hUnbound : s.workspace = none)
    (hMem : memberGroup w.catalog sid = some gid)
    (hGroup : findGroup w.catalog.groups gid = some g)
    (hAnchor : g.anchoredWorkspace = some a)
    (hDiff : a ≠ b) :
    let res := step w (.linkProject sid b)
    res.2 = .ok ∧
    lookupSession res.1 sid = some { s with workspace := some b } ∧
    memberGroup res.1.catalog sid = none ∧
    tagsOf res.1.catalog sid = tagsOf w.catalog sid := by
  have hCan : ∀ br, canAddWorkspace (some a) br (some b) = .crossProject := by
    intro br
    simp only [canAddWorkspace]
    have : (a == b) = false := beq_false_of_ne hDiff
    simp [this]
  have hEraseNone : assocGet (assocErase w.catalog.memberships sid) sid = none := by
    suffices ∀ (xs : List (SessionId × GroupId)), assocGet (assocErase xs sid) sid = none from this _
    intro xs
    induction xs with
    | nil => rfl
    | cons kv rest ih =>
      rcases kv with ⟨k, v⟩
      simp only [assocErase, List.filter_cons]
      by_cases hEq : k == sid
      · simp [hEq]; exact ih
      · simp only [hEq, Bool.not_false, ↓reduceIte, assocGet, Bool.false_eq_true]
        exact ih
  have hCond : (!s.existsOnDisk || s.tutorial || s.broken || s.workspace.isSome) = false := by
    simp [hAlive, hNotTut, hNotBroken, hUnbound]
  dsimp only
  simp only [step, hLook, hCond, Bool.false_eq_true, ↓reduceIte, setSessionView,
    hHealthy, hMem, hGroup, hAnchor, hCan]
  refine ⟨trivial, ?_, ?_, ?_⟩
  · simp [lookupSession, assocSet, assocGet]
  · unfold memberGroup
    rw [refreshGroupAnchor_memberships]
    exact hEraseNone
  · unfold tagsOf
    rw [refreshGroupAnchor_sessionTags]

/-- P-5a / R-57 §3: 首选标签解析总返回组内非损坏成员；当存在任何可见或活跃非损坏成员时必有结果。 -/
theorem preferred_target_in_group (pref : Option TagId) (members : List PreferredCandidate) :
    (∀ sid, resolvePreferred pref members = some sid →
      ∃ m ∈ members, m.id = sid ∧ m.broken = false) ∧
    ((∃ m ∈ members, (!m.archived || m.visible) = true ∧ m.broken = false) →
      ∃ sid, resolvePreferred pref members = some sid) := by
  constructor
  · intro sid hres
    let active := members.filter fun c => !c.archived && !c.broken
    let preferred := if pref.isSome then active.filter fun c => c.hasPreferredTag else []
    let vis := members.filter fun c => c.visible && !c.broken
    let pool := if !preferred.isEmpty then preferred else if !active.isEmpty then active else vis
    have hRes : resolvePreferred pref members = (pickBest pool).map (·.id) := rfl
    rw [hRes] at hres
    rcases Option.map_eq_some_iff.mp hres with ⟨m, hpick, rfl⟩
    have hm := pickBest_mem hpick
    dsimp only [pool] at hm
    split at hm
    · dsimp only [preferred] at hm
      split at hm
      · have h1 := List.mem_filter.mp hm
        have h2 := List.mem_filter.mp h1.1
        have hbr : m.broken = false := by simpa using ((Bool.and_eq_true _ _).mp h2.2).2
        exact ⟨m, h2.1, rfl, hbr⟩
      · cases hm
    · split at hm
      · have h2 := List.mem_filter.mp hm
        have hbr : m.broken = false := by simpa using ((Bool.and_eq_true _ _).mp h2.2).2
        exact ⟨m, h2.1, rfl, hbr⟩
      · have h3 := List.mem_filter.mp hm
        have hbr : m.broken = false := by simpa using ((Bool.and_eq_true _ _).mp h3.2).2
        exact ⟨m, h3.1, rfl, hbr⟩
  · rintro ⟨m, hm, hor, hbr⟩
    let active := members.filter fun c => !c.archived && !c.broken
    let preferred := if pref.isSome then active.filter fun c => c.hasPreferredTag else []
    let vis := members.filter fun c => c.visible && !c.broken
    let pool := if !preferred.isEmpty then preferred else if !active.isEmpty then active else vis
    have hRes : resolvePreferred pref members = (pickBest pool).map (·.id) := rfl
    rw [hRes]
    by_cases hp : preferred.isEmpty = true
    · by_cases ha : active.isEmpty = true
      · have hnotarch : m.archived = true := by
          cases hma : m.archived
          · have hin : m ∈ active := List.mem_filter.mpr ⟨hm, by simp [hma, hbr]⟩
            cases hact : active with
            | nil => rw [hact] at hin; cases hin
            | cons _ _ => rw [hact] at ha; simp at ha
          · rfl
        have hvis : m.visible = true := by simpa [hnotarch] using hor
        have hminv : m ∈ vis := List.mem_filter.mpr ⟨hm, by simp [hvis, hbr]⟩
        have hvne : vis ≠ [] := fun h => by rw [h] at hminv; cases hminv
        have hpool : pool = vis := by simp [pool, hp, ha]
        rw [hpool]
        rcases pickBest_isSome_of_nonempty hvne with ⟨best, hbest⟩
        exact ⟨best.id, by simp [hbest]⟩
      · have hane : active ≠ [] := fun h => ha (by simp [h])
        have hpool : pool = active := by simp [pool, hp, ha]
        rw [hpool]
        rcases pickBest_isSome_of_nonempty hane with ⟨best, hbest⟩
        exact ⟨best.id, by simp [hbest]⟩
    · have hpne : preferred ≠ [] := fun h => hp (by simp [h])
      have hpool : pool = preferred := by simp [pool, hp]
      rw [hpool]
      rcases pickBest_isSome_of_nonempty hpne with ⟨best, hbest⟩
      exact ⟨best.id, by simp [hbest]⟩

/-- P-5b / R-57 §3: 存在带首选标签的未归档非损坏成员时，解析结果必带该首选标签且活跃。 -/
theorem preferred_tag_honored (tid : TagId) (members : List PreferredCandidate)
    (hex : ∃ m ∈ members, m.archived = false ∧ m.broken = false ∧ m.hasPreferredTag = true) :
    ∃ sid, resolvePreferred (some tid) members = some sid ∧
      ∃ m ∈ members, m.id = sid ∧ m.archived = false ∧ m.broken = false ∧ m.hasPreferredTag = true := by
  rcases hex with ⟨w, hw, hwa, hwb, hwp⟩
  let active := members.filter fun c => !c.archived && !c.broken
  let preferred := active.filter fun c => c.hasPreferredTag
  have hwin : w ∈ preferred :=
    List.mem_filter.mpr ⟨List.mem_filter.mpr ⟨hw, by simp [hwa, hwb]⟩, hwp⟩
  have hpne : preferred ≠ [] := fun h => by rw [h] at hwin; cases hwin
  have hpi : preferred.isEmpty = false := by
    cases hpf : preferred with
    | nil => exact absurd hpf hpne
    | cons _ _ => rfl
  have hRes : resolvePreferred (some tid) members = (pickBest preferred).map (·.id) := by
    unfold resolvePreferred
    simp only [Option.isSome_some, ↓reduceIte]
    change (pickBest (if !preferred.isEmpty then preferred else _)).map (·.id) = _
    simp [hpi]
  rcases pickBest_isSome_of_nonempty hpne with ⟨best, hbest⟩
  have hbm := pickBest_mem hbest
  have hb1 := List.mem_filter.mp hbm
  have hb2 := List.mem_filter.mp hb1.1
  have hba : best.archived = false := by simpa using ((Bool.and_eq_true _ _).mp hb2.2).1
  have hbb : best.broken = false := by simpa using ((Bool.and_eq_true _ _).mp hb2.2).2
  refine ⟨best.id, ?_, best, hb2.1, rfl, hba, hbb, hb1.2⟩
  rw [hRes, hbest]; rfl

theorem foldl_reconcile_pref_valid (w : World) (validTags : List TagId)
    (gs : List GroupRecord) (acc : List GroupRecord × List (SessionId × GroupId))
    (hAcc : ∀ g ∈ acc.1, ∀ t, g.preferredTagId = some t → t ∈ validTags)
    (hGs : ∀ g ∈ gs, ∀ t, g.preferredTagId = some t → t ∈ validTags) :
    ∀ g ∈ (gs.foldl (reconcileGroupStep w) acc).1, ∀ t, g.preferredTagId = some t → t ∈ validTags := by
  induction gs generalizing acc with
  | nil => exact hAcc
  | cons g0 rest ih =>
    dsimp only [List.foldl_cons]
    apply ih
    · rcases acc with ⟨gsAcc, msAcc⟩
      unfold reconcileGroupStep
      dsimp only
      split
      · exact hAcc
      · intro g hg t hpt
        cases List.mem_append.mp hg with
        | inl h1 => exact hAcc g h1 t hpt
        | inr h2 =>
          simp only [List.mem_singleton] at h2
          subst h2
          exact hGs g0 List.mem_cons_self t hpt
    · intro g hg t hpt
      exact hGs g (List.mem_cons_of_mem g0 hg) t hpt

/-- P-6 / R-56、R-57、R-58: 删除标签、拆散分组与对账均保持无悬空引用不变量。 -/
theorem no_dangling_refs (w : World) (hHealthy : w.catalog.broken = false)
    (hInv : NoDanglingInv w.catalog) :
    (∀ tid, NoDanglingInv (step w (.deleteTag tid)).1.catalog) ∧
    (∀ gid, NoDanglingInv (step w (.disbandGroup gid)).1.catalog) ∧
    NoDanglingInv (reconcileWorld w).catalog := by
  rcases hInv with ⟨hMem, hTag, hPref, hPend⟩
  refine ⟨?_, ?_, ?_⟩
  · -- deleteTag
    intro tid
    simp only [step, hHealthy, Bool.false_eq_true, ↓reduceIte]
    split
    · exact ⟨hMem, hTag, hPref, hPend⟩
    · refine ⟨?_, ?_, ?_, ?_⟩
      · intro sid gid hm
        have hg := hMem sid gid hm
        simp only [hasGroup, List.any_eq_true] at hg ⊢
        rcases hg with ⟨g, hgin, hgeq⟩
        refine ⟨if g.preferredTagId == some tid then { g with preferredTagId := none } else g,
          List.mem_map.mpr ⟨g, hgin, rfl⟩, ?_⟩
        split <;> exact hgeq
      · intro sid ts t hst ht
        rcases List.mem_map.mp hst with ⟨⟨sid0, ts0⟩, h0, heq⟩
        cases heq
        have htf := List.mem_filter.mp ht
        exact List.mem_filter.mpr ⟨hTag sid0 ts0 t h0 htf.1, htf.2⟩
      · intro g t hg hpt
        rcases List.mem_map.mp hg with ⟨g0, hg0, rfl⟩
        by_cases hEq : g0.preferredTagId == some tid
        · simp [hEq] at hpt
        · simp only [hEq, Bool.false_eq_true, ↓reduceIte] at hpt
          have hne : (!(t == tid)) = true := by
            cases htq : (t == tid) with
            | false => rfl
            | true =>
              have : t = tid := beq_iff_eq.mp htq
              subst this
              rw [hpt] at hEq
              simp at hEq
          exact List.mem_filter.mpr ⟨hPref g0 t hg0 hpt, hne⟩
      · intro sid intent hpi
        rcases List.mem_map.mp hpi with ⟨⟨sid0, i0⟩, h0, heq⟩
        cases heq
        have ⟨hig, hit⟩ := hPend sid0 i0 h0
        refine ⟨?_, ?_⟩
        · simp only [hasGroup, List.any_eq_true] at hig ⊢
          rcases hig with ⟨g, hgin, hgeq⟩
          refine ⟨if g.preferredTagId == some tid then { g with preferredTagId := none } else g,
            List.mem_map.mpr ⟨g, hgin, rfl⟩, ?_⟩
          split <;> exact hgeq
        · intro t ht
          have htf := List.mem_filter.mp ht
          exact List.mem_filter.mpr ⟨hit t htf.1, htf.2⟩
  · -- disbandGroup
    intro gid
    simp only [step, hHealthy, Bool.false_eq_true, ↓reduceIte]
    split
    · exact ⟨hMem, hTag, hPref, hPend⟩
    · refine ⟨?_, hTag, ?_, ?_⟩
      · intro sid gid' hm
        have hf := List.mem_filter.mp hm
        have hg := hMem sid gid' hf.1
        simp only [hasGroup, eraseGroup, List.any_eq_true] at hg ⊢
        rcases hg with ⟨g, hgin, hgeq⟩
        have hEq : g.id = gid' := beq_iff_eq.mp hgeq
        refine ⟨g, List.mem_filter.mpr ⟨hgin, by rw [hEq]; exact hf.2⟩, hgeq⟩
      · intro g t hg hpt
        exact hPref g t (List.mem_filter.mp hg).1 hpt
      · intro sid intent hpi
        have hf := List.mem_filter.mp hpi
        have ⟨hig, hit⟩ := hPend sid intent hf.1
        refine ⟨?_, hit⟩
        simp only [hasGroup, eraseGroup, List.any_eq_true] at hig ⊢
        rcases hig with ⟨g, hgin, hgeq⟩
        have hEq : g.id = intent.groupId := beq_iff_eq.mp hgeq
        exact ⟨g, List.mem_filter.mpr ⟨hgin, by rw [hEq]; exact hf.2⟩, hgeq⟩
  · -- reconcileWorld
    unfold reconcileWorld
    simp only [hHealthy, Bool.false_eq_true, ↓reduceIte]
    refine ⟨?_, ?_, ?_, ?_⟩
    · intro sid gid hm
      exact (List.mem_filter.mp hm).2
    · intro sid ts t hst ht
      rcases List.mem_map.mp hst with ⟨⟨sid0, ts0⟩, _, heq⟩
      cases heq
      exact List.contains_iff_mem.mp (List.mem_filter.mp ht).2
    · intro g t hg hpt
      apply foldl_reconcile_pref_valid w (dedupNat w.catalog.tags) _ _ (fun _ h => by cases h) _ g hg t hpt
      intro g' hg' t' hpt'
      rcases List.mem_map.mp hg' with ⟨g0, _, rfl⟩
      dsimp only at hpt'
      cases hg0p : g0.preferredTagId with
      | none => rw [hg0p] at hpt'; cases hpt'
      | some t0 =>
        rw [hg0p] at hpt'
        simp only [Option.filter] at hpt'
        split at hpt'
        · cases hpt'; exact List.contains_iff_mem.mp ‹_›
        · cases hpt'
    · intro sid intent hpi
      rcases List.mem_map.mp hpi with ⟨⟨sid0, i0⟩, h0, heq⟩
      cases heq
      have h0f := (Bool.and_eq_true _ _).mp (List.mem_filter.mp h0).2
      refine ⟨h0f.2, ?_⟩
      intro t ht
      exact List.contains_iff_mem.mp (List.mem_filter.mp ht).2

/-- 纯组织操作谓词（涵盖所有 `organization` 动词）。 -/
def isPureOrgEvent : OrgEvent → Bool
  | .createTag _ | .deleteTag _ | .setSessionTags _ _ | .setPendingIntent _ _ _
  | .createGroup _ _ _ | .addToGroup _ _ | .removeFromGroup _ | .disbandGroup _
  | .setPreferredTag _ _ => true
  | _ => false

/-- P-7a / R-56 §5: 任意纯组织操作绝不改写任何会话的工作区、历史印记或授权状态。 -/
theorem organization_preserves_isolation (w : World) (e : OrgEvent)
    (hpure : isPureOrgEvent e = true) :
    (step w e).1.sessions = w.sessions := by
  cases e <;> simp [isPureOrgEvent] at hpure
  all_goals simp only [step]
  all_goals repeat (first | rfl | split |
    (cases isEligibleForGroup w _ <;> dsimp only) |
    (cases lookupSession w _ <;> dsimp only) |
    (cases findGroup w.catalog.groups _ <;> dsimp only) |
    (cases memberGroup w.catalog _ <;> dsimp only) |
    (cases canAddWorkspace _ _ _ <;> dsimp only) |
    (cases checkCandidates _ _ _ _ <;> dsimp only) |
    (cases ‹Option GroupId› <;> dsimp only))

/-- P-7b / R-56 §5 (D-106): `@` 引用放行当且仅当满足既有状态约束且工作区相同或目录健康时同组跨未绑定/绑定。 -/
theorem reference_scope (srcTut curTut srcArch srcRO curArch curRO : Bool)
    (srcWs curWs : Option WorkspaceId) (sameGroup orgBroken : Bool) :
    canReference srcTut curTut srcArch srcRO curArch curRO srcWs curWs sameGroup orgBroken = true ↔
      (srcTut = curTut ∧ srcArch = false ∧ srcRO = false ∧ curArch = false ∧ curRO = false ∧
        (srcWs = curWs ∨ (orgBroken = false ∧ sameGroup = true ∧
          ((srcWs = none ∧ curWs.isSome = true) ∨ (srcWs.isSome = true ∧ curWs = none))))) := by
  unfold canReference
  cases srcTut <;> cases curTut <;> cases srcArch <;> cases srcRO <;> cases curArch <;> cases curRO <;>
    cases sameGroup <;> cases orgBroken <;> cases srcWs <;> cases curWs <;> simp

/-- P-7c 推论：两个不同非空项目之间永远拒绝 `@` 引用，即便同组或目录健康。 -/
theorem reference_cross_project_denied (srcTut curTut srcArch srcRO curArch curRO : Bool)
    (a b : WorkspaceId) (sameGroup orgBroken : Bool) (hne : a ≠ b) :
    canReference srcTut curTut srcArch srcRO curArch curRO (some a) (some b) sameGroup orgBroken = false := by
  unfold canReference
  have hneq : (some a == some b) = false := beq_false_of_ne (by intro h; cases h; exact hne rfl)
  simp [hneq]

/-- P-7d 推论：组织目录损坏降级时，`@` 引用立即收紧回仅允许同一工作区。 -/
theorem reference_broken_catalog_tightens (srcTut curTut srcArch srcRO curArch curRO : Bool)
    (srcWs curWs : Option WorkspaceId) (sameGroup : Bool)
    (h : canReference srcTut curTut srcArch srcRO curArch curRO srcWs curWs sameGroup true = true) :
    srcWs = curWs := by
  have hiff := (reference_scope srcTut curTut srcArch srcRO curArch curRO srcWs curWs sameGroup true).mp h
  rcases hiff with ⟨_, _, _, _, _, hws | ⟨hfalse, _⟩⟩
  · exact hws
  · cases hfalse

end Formal.SessionOrganization
