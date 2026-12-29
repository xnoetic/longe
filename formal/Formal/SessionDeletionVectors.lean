import Formal.SessionDeletion
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.SessionDeletion

instance : FiniteDomain Life where
  all := [.absent, .present, .reserved, .committing]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain ConcurrentOp where
  all := [.create, .append, .fork, .organize, .read]
  complete := by intro x; cases x <;> simp

instance : FiniteDomain CommitStep where
  all := [.removeSidecar, .removeHead, .removeEvents, .removeMarker]
  complete := by intro x; cases x <;> simp

def lifeName : Life → String
  | .absent => "absent"
  | .present => "present"
  | .reserved => "reserved"
  | .committing => "committing"

def reserveOutcomeName : ReserveOutcome → String
  | .allow => "allow"
  | .denyUntrusted => "denyUntrusted"
  | .denyStoragePaused => "denyStoragePaused"
  | .denyMissing => "denyMissing"
  | .denyAlreadyDeleting => "denyAlreadyDeleting"
  | .denyNotArchived => "denyNotArchived"
  | .denyBusy => "denyBusy"
  | .denyUnresolvedOp => "denyUnresolvedOp"
  | .denyPendingDecision => "denyPendingDecision"

def opName : ConcurrentOp → String
  | .create => "create"
  | .append => "append"
  | .fork => "fork"
  | .organize => "organize"
  | .read => "read"

def opVerdictName : OpVerdict → String
  | .allow => "allow"
  | .rejectDeleting => "rejectDeleting"
  | .rejectAbsent => "rejectAbsent"

def commitStepName : CommitStep → String
  | .removeSidecar => "removeSidecar"
  | .removeHead => "removeHead"
  | .removeEvents => "removeEvents"
  | .removeMarker => "removeMarker"

def observerViewName : ObserverView → String
  | .absent => "absent"
  | .present => "present"
  | .broken => "broken"

def attachmentActionName : AttachmentAction → String
  | .deleteExclusive => "deleteExclusive"
  | .keepShared => "keepShared"

def stateText (st : SessionState) : String :=
  String.intercalate "/" [
    lifeName st.life,
    boolJson st.disk.hasEvents,
    boolJson st.disk.hasHead,
    boolJson st.disk.hasSidecar,
    boolJson st.disk.hasDeletingMarker
  ]

def b01 (b : Bool) : String := if b then "1" else "0"

/-- 穷尽 4 × 2⁶ = 256 组删除占位准入判定向量。 -/
def reserveVectors : List String :=
  exhaustiveVectors (α := Life × Bool × Bool × Bool × Bool × Bool × Bool) fun
      (life, trusted, archived, paused, busy, unres, pend) =>
    let req : ReserveRequest :=
      { trustedEntry := trusted, archived := archived, storagePaused := paused,
        busy := busy, hasUnresolvedOp := unres, hasPendingDecision := pend }
    let name := lifeName life ++ "-" ++ b01 trusted ++ b01 archived ++ b01 paused ++
      b01 busy ++ b01 unres ++ b01 pend
    vec "decideReserve" name
      [("life", strJson (lifeName life)),
       ("trustedEntry", boolJson trusted),
       ("archived", boolJson archived),
       ("storagePaused", boolJson paused),
       ("busy", boolJson busy),
       ("hasUnresolvedOp", boolJson unres),
       ("hasPendingDecision", boolJson pend)]
      (strJson (reserveOutcomeName (decideReserve life req)))

example : reserveVectors.length = exhaustiveCard (Life × Bool × Bool × Bool × Bool × Bool × Bool) :=
  exhaustiveVectors_length _

/-- 穷尽 4 × 5 = 20 组占位并发操作门禁向量。 -/
def checkOpVectors : List String :=
  exhaustiveVectors (α := Life × ConcurrentOp) fun (life, op) =>
    vec "checkOp" (lifeName life ++ "-" ++ opName op)
      [("life", strJson (lifeName life)), ("concurrentOp", strJson (opName op))]
      (strJson (opVerdictName (checkOp life op)))

example : checkOpVectors.length = exhaustiveCard (Life × ConcurrentOp) :=
  exhaustiveVectors_length _

/-- 穷尽 2⁴ = 16 组崩溃重启磁盘收敛向量。 -/
def recoverVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool × Bool) fun (evs, hd, sc, mk) =>
    let d : DiskState := { hasEvents := evs, hasHead := hd, hasSidecar := sc, hasDeletingMarker := mk }
    vec "recoverFromDisk" (b01 evs ++ b01 hd ++ b01 sc ++ b01 mk)
      [("hasEvents", boolJson evs), ("hasHead", boolJson hd),
       ("hasSidecar", boolJson sc), ("hasDeletingMarker", boolJson mk)]
      (strJson (stateText (recoverFromDisk d)))

example : recoverVectors.length = exhaustiveCard (Bool × Bool × Bool × Bool) :=
  exhaustiveVectors_length _

/-- 穷尽 2⁴ = 16 组只读观察者磁盘视图向量。 -/
def observeVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool × Bool) fun (evs, hd, sc, mk) =>
    let d : DiskState := { hasEvents := evs, hasHead := hd, hasSidecar := sc, hasDeletingMarker := mk }
    vec "observeDisk" (b01 evs ++ b01 hd ++ b01 sc ++ b01 mk)
      [("hasEvents", boolJson evs), ("hasHead", boolJson hd),
       ("hasSidecar", boolJson sc), ("hasDeletingMarker", boolJson mk)]
      (strJson (observerViewName (observeDisk d)))

example : observeVectors.length = exhaustiveCard (Bool × Bool × Bool × Bool) :=
  exhaustiveVectors_length _

/-- 穷尽 4 × 2⁴ = 64 组宿主退出排空向量。 -/
def shutdownVectors : List String :=
  exhaustiveVectors (α := Life × Bool × Bool × Bool × Bool) fun (life, evs, hd, sc, mk) =>
    let st : SessionState :=
      { life := life, disk := { hasEvents := evs, hasHead := hd, hasSidecar := sc, hasDeletingMarker := mk } }
    vec "drainOnShutdown" (lifeName life ++ "-" ++ b01 evs ++ b01 hd ++ b01 sc ++ b01 mk)
      [("life", strJson (lifeName life)),
       ("hasEvents", boolJson evs), ("hasHead", boolJson hd),
       ("hasSidecar", boolJson sc), ("hasDeletingMarker", boolJson mk)]
      (strJson (stateText (drainOnShutdown st)))

example : shutdownVectors.length = exhaustiveCard (Life × Bool × Bool × Bool × Bool) :=
  exhaustiveVectors_length _

/-- 穷尽 4 × 2⁴ × 4 = 256 组分步提交向量 + 8 组 release/beginCommit 向量。 -/
def commitStepVectors : List String :=
  exhaustiveVectors (α := Life × (Bool × Bool × Bool × Bool) × CommitStep) fun
      (life, (evs, hd, sc, mk), cs) =>
    let st : SessionState :=
      { life := life, disk := { hasEvents := evs, hasHead := hd, hasSidecar := sc, hasDeletingMarker := mk } }
    vec "step" (lifeName life ++ "-" ++ b01 evs ++ b01 hd ++ b01 sc ++ b01 mk ++ "-" ++ commitStepName cs)
      [("life", strJson (lifeName life)),
       ("hasEvents", boolJson evs), ("hasHead", boolJson hd),
       ("hasSidecar", boolJson sc), ("hasDeletingMarker", boolJson mk),
       ("event", strJson (commitStepName cs))]
      (strJson (stateText (step st (.commitStep cs))))

example : commitStepVectors.length = exhaustiveCard (Life × (Bool × Bool × Bool × Bool) × CommitStep) :=
  exhaustiveVectors_length _

def lifecycleStepVectors : List String :=
  let releaseVecs := exhaustiveVectors (α := Life × Bool) fun (life, mk) =>
    let st : SessionState := { life := life, disk := { hasEvents := true, hasHead := true, hasSidecar := true, hasDeletingMarker := mk } }
    vec "step" (lifeName life ++ "-" ++ b01 mk ++ "-release")
      [("life", strJson (lifeName life)),
       ("hasEvents", boolJson true), ("hasHead", boolJson true),
       ("hasSidecar", boolJson true), ("hasDeletingMarker", boolJson mk),
       ("event", strJson "release")]
      (strJson (stateText (step st .release)))
  let beginVecs := exhaustiveVectors (α := Life × Bool) fun (life, mk) =>
    let st : SessionState := { life := life, disk := { hasEvents := true, hasHead := true, hasSidecar := true, hasDeletingMarker := mk } }
    vec "step" (lifeName life ++ "-" ++ b01 mk ++ "-beginCommit")
      [("life", strJson (lifeName life)),
       ("hasEvents", boolJson true), ("hasHead", boolJson true),
       ("hasSidecar", boolJson true), ("hasDeletingMarker", boolJson mk),
       ("event", strJson "beginCommit")]
      (strJson (stateText (step st .beginCommit)))
  let reserveAllowVecs := exhaustiveVectors (α := Life) fun life =>
    let st : SessionState := { life := life, disk := { hasEvents := life != .absent, hasHead := life != .absent, hasSidecar := false, hasDeletingMarker := life == .reserved || life == .committing } }
    let req : ReserveRequest := { trustedEntry := true, archived := true, storagePaused := false, busy := false, hasUnresolvedOp := false, hasPendingDecision := false }
    vec "step" (lifeName life ++ "-reserveAllow")
      [("life", strJson (lifeName life)),
       ("hasEvents", boolJson st.disk.hasEvents), ("hasHead", boolJson st.disk.hasHead),
       ("hasSidecar", boolJson st.disk.hasSidecar), ("hasDeletingMarker", boolJson st.disk.hasDeletingMarker),
       ("event", strJson "reserveAllow")]
      (strJson (stateText (step st (.reserve req))))
  releaseVecs ++ beginVecs ++ reserveAllowVecs

/-- 穷尽 2 × 2 = 4 组附件共享引用清理判定向量。 -/
def attachmentVectors : List String :=
  exhaustiveVectors (α := Bool × Bool) fun (refDel, sharedOther) =>
    vec "decideAttachmentCleanup" (b01 refDel ++ "-" ++ b01 sharedOther)
      [("referencedByDeletedSession", boolJson refDel),
       ("sharedByOtherSession", boolJson sharedOther)]
      (strJson (attachmentActionName (decideAttachmentCleanup refDel sharedOther)))

example : attachmentVectors.length = exhaustiveCard (Bool × Bool) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "session-deletion-vectors.json"
    vectors := reserveVectors ++ checkOpVectors ++ recoverVectors ++ observeVectors ++
      shutdownVectors ++ commitStepVectors ++ lifecycleStepVectors ++ attachmentVectors }

end Formal.SessionDeletion
