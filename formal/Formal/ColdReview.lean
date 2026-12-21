/-
Workbench R-22 · D-85 · D-89 · #159 · #176 · #180. Independent Cold Review admission,
three-tier origin diversity classification, and protocol-level read-only tool isolation.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/ColdReview.cs`、`ProjectTools.cs`） | 模型 |
| --- | --- |
| `ProjectTools.Evaluate(mode, tool, coldReview: true) == ToolPolicy.AllowInProject` | `toolAllowed` |
| `ColdReviewDecisions.ClassifyOrigin` | `classifyOrigin` |
| `ColdReviewDecisions.Gate` | `gate` |

方向前提

* 模型假定 `sameFamily` 与 `sameEndpoint` 由运行时在候选解析时计算（含代理/聚合网关去前缀后的模型家族归并）；具体家族归一化规则由单测覆盖。
* 模型假定宿主仅从 `ColdReviewStart` 受信入口调用 `admit`，签名页调用在路由层已被 `trusted == false` 拒绝。
* 零历史包组装不读主会话正文、私有思考与聊天历史，以及取消/撤权中止与引用逐字校验，由集成与红队探针单测覆盖。
-/
namespace Formal.ColdReview

inductive AccessMode where
  | plan | ask | acceptEdits | full
  deriving DecidableEq

inductive ToolKind where
  | findFiles
  | searchText
  | readFile
  | readToolOutput
  | writeFile
  | editFile
  | runCommand
  | proposePlan
  | amendPlan
  | proposeDocument
  | askUser
  | updateTodos
  deriving DecidableEq

/-- D-85, R-22. Protocol-level hard gate for Independent Cold Review:
ONLY project-local `find_files`, `search_text`, and `read_file` are allowed, regardless of main session mode. -/
def toolAllowed (_ : AccessMode) : ToolKind → Bool
  | .findFiles | .searchText | .readFile => true
  | _ => false

inductive OriginKind where
  | crossVendorCrossFamily
  | sameEndpointCrossFamily
  | sameOrigin
  deriving DecidableEq

/-- D-89 (#176). True diversity check: same model family (even through a different proxy endpoint)
is always classified as `sameOrigin`. -/
def classifyOrigin (sameEndpoint sameFamily : Bool) : OriginKind :=
  if sameFamily then .sameOrigin
  else if sameEndpoint then .sameEndpointCrossFamily
  else .crossVendorCrossFamily

inductive AdmitVerdict where
  | allow
  | denyGroup
  | denyBlocked
  | denyDegraded
  | denyOutbound
  | denySameOrigin
  deriving DecidableEq

/-- D-85, D-89 (#159, #176). Fail-closed cold review admission decision gate. -/
def gate
    (isGroup blocked degraded confirmDegraded
     reqOutbound confirmOutbound sameOrigin confirmSameOrigin : Bool) : AdmitVerdict :=
  if isGroup then .denyGroup
  else if blocked then .denyBlocked
  else if degraded && !confirmDegraded then .denyDegraded
  else if reqOutbound && !confirmOutbound then .denyOutbound
  else if sameOrigin && !confirmSameOrigin then .denySameOrigin
  else .allow

theorem toolAllowed_independent_of_mode (m1 m2 : AccessMode) (t : ToolKind) :
    toolAllowed m1 t = toolAllowed m2 t := by
  cases t <;> rfl

theorem toolAllowed_only_three_probes (m : AccessMode) (t : ToolKind) :
    toolAllowed m t = true ↔ t = .findFiles ∨ t = .searchText ∨ t = .readFile := by
  cases t <;> simp [toolAllowed]

theorem full_mode_still_denies_write_run_and_toolOutput :
    toolAllowed .full .writeFile = false ∧
    toolAllowed .full .editFile = false ∧
    toolAllowed .full .runCommand = false ∧
    toolAllowed .full .readToolOutput = false ∧
    toolAllowed .full .proposePlan = false ∧
    toolAllowed .full .amendPlan = false ∧
    toolAllowed .full .proposeDocument = false ∧
    toolAllowed .full .askUser = false ∧
    toolAllowed .full .updateTodos = false := by
  simp [toolAllowed]

theorem sameFamily_always_sameOrigin (sameEndpoint : Bool) :
    classifyOrigin sameEndpoint true = .sameOrigin := by
  simp [classifyOrigin]

theorem crossVendor_requires_both_distinct (sameEndpoint sameFamily : Bool) :
    classifyOrigin sameEndpoint sameFamily = .crossVendorCrossFamily ↔
      sameEndpoint = false ∧ sameFamily = false := by
  cases sameEndpoint <;> cases sameFamily <;> simp [classifyOrigin]

theorem groupModel_always_denied
    (blocked deg cdeg reqO cO sameO cSame : Bool) :
    gate true blocked deg cdeg reqO cO sameO cSame = .denyGroup := by
  simp [gate]

theorem blocked_always_denied
    (isGroup deg cdeg reqO cO sameO cSame : Bool) :
    gate isGroup true deg cdeg reqO cO sameO cSame ≠ .allow := by
  cases isGroup <;> simp [gate]

theorem unconfirmed_degraded_denied
    (isGroup blocked reqO cO sameO cSame : Bool) :
    gate isGroup blocked true false reqO cO sameO cSame ≠ .allow := by
  cases isGroup <;> cases blocked <;> simp [gate]

theorem unconfirmed_outbound_denied
    (isGroup blocked deg cdeg sameO cSame : Bool) :
    gate isGroup blocked deg cdeg true false sameO cSame ≠ .allow := by
  cases isGroup <;> cases blocked <;> cases deg <;> cases cdeg <;> simp [gate]

theorem unconfirmed_sameOrigin_denied
    (isGroup blocked deg cdeg reqO cO : Bool) :
    gate isGroup blocked deg cdeg reqO cO true false ≠ .allow := by
  cases isGroup <;> cases blocked <;> cases deg <;> cases cdeg <;> cases reqO <;> cases cO <;>
    simp [gate]

theorem gate_allow_iff
    (isGroup blocked deg cdeg reqO cO sameO cSame : Bool) :
    gate isGroup blocked deg cdeg reqO cO sameO cSame = .allow ↔
      isGroup = false ∧
      blocked = false ∧
      (deg = false ∨ cdeg = true) ∧
      (reqO = false ∨ cO = true) ∧
      (sameO = false ∨ cSame = true) := by
  cases isGroup <;> cases blocked <;> cases deg <;> cases cdeg <;>
    cases reqO <;> cases cO <;> cases sameO <;> cases cSame <;> simp [gate]

end Formal.ColdReview
