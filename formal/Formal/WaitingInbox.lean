/-
Host R-98 · D-122 · #379.
「等你拍板」清单（WaitingInbox）纯派生模型：
- 清单完全由各原始来源现算推出；查看或点击条目绝不改变任何来源状态
- 同一决定在看板卡与会话同时出现时去重，只保留会话那条
- 任意数量的待验收看板卡合并为一条汇总项，写明张数（零张不列）
- 会作废的条目按作废时间升序排在最前，其余按等待起始时间升序，问过未回的排最下
- 任一来源损坏时，其余来源照常列出，且明确列出损坏来源清单
- 沙箱应用页与工作台页永不可读清单；无痕会话条目仅驻内存永不落盘

实现到模型的映射表

| 实现（`host/Longe.Core/WaitingInbox.cs`） | 模型 |
| --- | --- |
| `WaitingInboxDecisions.CanRead` | `canRead` |
| `WaitingInboxDecisions.ShouldPersist` | `shouldPersist` |
| `WaitingInboxDecisions.DeduplicateItem` | `includeRawItem` |
| `WaitingInboxDecisions.RankBefore` | `rankBefore` |
| `WaitingInboxDecisions.SummarizeReviewCards` | `reviewSummaryCount` |
| `WaitingInboxDecisions.Project` | `projectInbox` |
-/
namespace Formal.WaitingInbox

inductive CallerKind where
  | trustedUi
  | desktopQuit
  | sandboxApp
  | workbenchPage
  | remoteTunnel
  deriving DecidableEq, Repr

inductive ItemSourceKind where
  | sessionQuestion
  | sessionApproval
  | resourceWriteDiff
  | sessionExpired
  | boardAnomaly
  | boardReviewGroup
  | boardOverdueAsk
  | appPendingOp
  | wiringReconfirm
  | publishUnknown
  | appProposal
  | proposalLoopAlert
  deriving DecidableEq, Repr

structure RawItem where
  id : Nat
  kind : ItemSourceKind
  sessionId : Option Nat
  hasMatchingSessionWait : Bool
  expiresAt : Option Nat
  waitingSince : Nat
  isUnansweredAsk : Bool
  isIncognito : Bool
  deriving DecidableEq, Repr

structure SourceHealth where
  sourceId : Nat
  readable : Bool
  deriving DecidableEq, Repr

structure WorldState where
  items : List RawItem
  reviewCardCount : Nat
  sources : List SourceHealth
  deriving DecidableEq

structure InboxView where
  visibleIds : List Nat
  reviewSummaryCount : Option Nat
  degradedSourceIds : List Nat
  hasApproveAction : Bool
  deriving DecidableEq

/-- R-98. 仅受信宿主页与桌面退出通道可读；沙箱应用页、工作台页与远端隧道一律拒绝。 -/
def canRead : CallerKind → Bool
  | .trustedUi | .desktopQuit => true
  | .sandboxApp | .workbenchPage | .remoteTunnel => false

/-- R-98. 清单本身永不落盘（特别是无痕会话永不落盘）。 -/
def shouldPersist (_item : RawItem) : Bool := false

/-- R-98. 看板卡与会话等待同一个决定时只保留会话那条，且单独的待验收卡由汇总条承载。 -/
def includeRawItem (item : RawItem) : Bool :=
  match item.kind with
  | .boardReviewGroup => false
  | .boardAnomaly => !item.hasMatchingSessionWait
  | _ => true

/-- R-98. 优先级键：0 = 会作废（按作废时间升序），1 = 普通等待（按等待起始升序），2 = 问过未回（排最下）。 -/
def priorityTier (item : RawItem) : Nat :=
  if item.isUnansweredAsk then 2
  else if item.expiresAt.isSome then 0
  else 1

def sortKey (item : RawItem) : Nat :=
  match item.expiresAt with
  | some exp => if item.isUnansweredAsk then item.waitingSince else exp
  | none => item.waitingSince

/-- R-98. 排序关系：会作废按作废时间先后排最前，普通按等待先后，问过未回排最下。 -/
def rankBefore (a b : RawItem) : Bool :=
  let ta := priorityTier a
  let tb := priorityTier b
  if ta != tb then decide (ta < tb)
  else
    let ka := sortKey a
    let kb := sortKey b
    if ka != kb then decide (ka < kb)
    else decide (a.id < b.id)

def insertSorted (x : RawItem) : List RawItem → List RawItem
  | [] => [x]
  | y :: ys => if rankBefore x y then x :: y :: ys else y :: insertSorted x ys

def sortItems : List RawItem → List RawItem
  | [] => []
  | x :: xs => insertSorted x (sortItems xs)

/-- R-98. 任意张待验收卡合并为一条汇总项（0 张不列）。 -/
def reviewSummaryCount (n : Nat) : Option Nat :=
  if n == 0 then none else some n

/-- R-98. 纯派生投影：不改动 WorldState。 -/
def projectInbox (w : WorldState) : InboxView :=
  let kept := sortItems (w.items.filter includeRawItem)
  let degraded := (w.sources.filter (fun s => !s.readable)).map (·.sourceId)
  { visibleIds := kept.map (·.id)
    reviewSummaryCount := reviewSummaryCount w.reviewCardCount
    degradedSourceIds := degraded
    hasApproveAction := false }

/-- 查看或点击条目对源状态的影响：恒等（纯只读）。 -/
def viewOrClick (w : WorldState) (_clickedId : Option Nat) : WorldState × InboxView :=
  (w, projectInbox w)

-- ===== Proofs =====

theorem view_or_click_preserves_sources (w : WorldState) (clicked : Option Nat) :
    (viewOrClick w clicked).1 = w := rfl

theorem inbox_never_offers_approve_action (w : WorldState) :
    (projectInbox w).hasApproveAction = false := rfl

theorem sandbox_cannot_read_inbox :
    canRead .sandboxApp = false ∧ canRead .workbenchPage = false ∧ canRead .remoteTunnel = false := by
  decide

theorem trusted_can_read_inbox :
    canRead .trustedUi = true ∧ canRead .desktopQuit = true := by
  decide

theorem incognito_never_persisted (item : RawItem) :
    shouldPersist item = false := rfl

theorem board_matching_session_deduplicated (item : RawItem)
    (hk : item.kind = .boardAnomaly) (hm : item.hasMatchingSessionWait = true) :
    includeRawItem item = false := by
  simp [includeRawItem, hk, hm]

theorem review_cards_collapsed_single_summary (n : Nat) (hpos : n > 0) :
    reviewSummaryCount n = some n := by
  have hne : (n == 0) = false := by
    cases n with
    | zero => omega
    | succ m => rfl
  simp [reviewSummaryCount, hne]

theorem review_cards_zero_omitted :
    reviewSummaryCount 0 = none := rfl

theorem expiring_ordered_before_non_expiring (a b : RawItem)
    (haExp : a.expiresAt.isSome = true) (haAsk : a.isUnansweredAsk = false)
    (hbExp : b.expiresAt.isSome = false) (hbAsk : b.isUnansweredAsk = false) :
    rankBefore a b = true := by
  simp [rankBefore, priorityTier, haExp, haAsk, hbExp, hbAsk]

theorem expiring_ordered_before_unanswered_ask (a b : RawItem)
    (haExp : a.expiresAt.isSome = true) (haAsk : a.isUnansweredAsk = false)
    (hbAsk : b.isUnansweredAsk = true) :
    rankBefore a b = true := by
  simp [rankBefore, priorityTier, haExp, haAsk, hbAsk]

theorem normal_ordered_before_unanswered_ask (a b : RawItem)
    (haAsk : a.isUnansweredAsk = false) (hbAsk : b.isUnansweredAsk = true) :
    rankBefore a b = true := by
  cases he : a.expiresAt <;> simp [rankBefore, priorityTier, haAsk, hbAsk, he]

theorem earlier_expiry_ordered_first (a b : RawItem) (ea eb : Nat)
    (haExp : a.expiresAt = some ea) (hbExp : b.expiresAt = some eb)
    (haAsk : a.isUnansweredAsk = false) (hbAsk : b.isUnansweredAsk = false)
    (hlt : ea < eb) :
    rankBefore a b = true := by
  have hne : (ea != eb) = true := by
    simp only [bne_iff_ne, ne_eq]
    omega
  simp [rankBefore, priorityTier, sortKey, haExp, hbExp, haAsk, hbAsk, hne, hlt]

theorem broken_source_recorded_without_hiding_items (w : WorldState) (bad : SourceHealth)
    (hbad : bad.readable = false) :
    let w2 : WorldState := { w with sources := bad :: w.sources }
    (projectInbox w2).visibleIds = (projectInbox w).visibleIds ∧
    bad.sourceId ∈ (projectInbox w2).degradedSourceIds := by
  simp [projectInbox, hbad]

end Formal.WaitingInbox
