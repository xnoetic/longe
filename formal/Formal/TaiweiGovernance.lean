/-
Host R-102 · D-122 · #376.
太微三官治理边界、预先批准、动脑时段预算与停用卸载模型：
- 办验分离：任何官署不得核验自己办的事（冬官办、秋官验），销账只能由用户点
- 不可预批高危动作：对外发送、付款、合并、删除、发布、装应用、改授权一律拒收
- 污点轮（读过网页/邮件/他人 issue）：只能呈报，绝不能直接办
- 动脑时段：未批准/非时段内/当日预算用尽均恒 0 次模型调用
- 外部 Git 盯盘：仅勾选项目才扫描，绝不保存路径或正文
- 太微随附但不自动装；停用或卸载后 0 次唤醒且未办呈报全部作废

实现到模型的映射表

| 实现（`host/Longe.Core/TaiweiGovernanceCenter.cs` & `ThinkingWindowCenter.cs` & `ExternalGitWatcher.cs`） | 模型 |
| --- | --- |
| `TaiweiGovernanceDecisions.CanVerify` | `canVerify` |
| `TaiweiGovernanceDecisions.CanPreapprove` | `canPreapprove` |
| `TaiweiGovernanceDecisions.CanExecuteDirect` | `canExecuteDirect` |
| `TaiweiGovernanceDecisions.CanRunThinkingCall` | `canRunThinkingCall` |
| `TaiweiGovernanceDecisions.CanScanExternalGit` | `canScanExternalGit` |
| `TaiweiGovernanceDecisions.TaiweiWakeAllowed` | `wakeAllowed` |
-/
namespace Formal.TaiweiGovernance

inductive OfficeId where
  | tianguan   -- 天官冢宰：统筹、分派、督办
  | dongguan   -- 冬官司空：代码、文档、书稿
  | qiuguan    -- 秋官司寇：评审、核验、越权和异常
  deriving DecidableEq, Repr

inductive ActionKind where
  | coldReview
  | hostVerifyPlanned
  | createBoardCard
  | externalSend
  | payment
  | gitMerge
  | deleteResource
  | externalPublish
  | installApp
  | changeAuth
  deriving DecidableEq, Repr

inductive ActorKind where
  | user
  | office (o : OfficeId)
  deriving DecidableEq, Repr

structure ThinkingWindowEnv where
  taiweiEnabled : Bool
  windowConfigured : Bool
  withinWindow : Bool
  budgetRemaining : Nat
  tokenRemaining : Nat
  readOnlyIdentity : Bool
  deriving DecidableEq, Repr

structure TaiweiLifecycle where
  bundled : Bool
  autoInstallFlag : Bool
  enabled : Bool
  uninstalled : Bool
  openProposals : Nat
  deriving DecidableEq, Repr

/-- R-102. 办验分离：核验官署必须不同于执行官署，且秋官专职核验。 -/
def canVerify (executor verifier : OfficeId) : Bool :=
  executor != verifier && verifier == .qiuguan

/-- R-102 / CR-24. 销账（关闭/完成）只能由用户操作。 -/
def canCloseOut : ActorKind → Bool
  | .user => true
  | .office _ => false

/-- R-102. 首版仅两项允许预先批准；高危七类永不预批。 -/
def canPreapprove : ActionKind → Bool
  | .coldReview | .hostVerifyPlanned => true
  | .createBoardCard | .externalSend | .payment | .gitMerge
  | .deleteResource | .externalPublish | .installApp | .changeAuth => false

/-- R-102. 官署能否直接执行（预先批过且非污点轮、且对应官署在受信页获权）。 -/
def canExecuteDirect (action : ActionKind) (officeGranted preapproved taintedRound : Bool) : Bool :=
  officeGranted && preapproved && canPreapprove action && !taintedRound

/-- R-102. 动脑时段模型调用门禁：须太微启用、配置过、处于时段内、只读身份且双维度预算未耗尽。 -/
def canRunThinkingCall (env : ThinkingWindowEnv) : Bool :=
  env.taiweiEnabled && env.windowConfigured && env.withinWindow &&
  env.readOnlyIdentity && decide (env.budgetRemaining > 0) && decide (env.tokenRemaining > 0)

/-- R-102. 外部 Git 盯盘：仅用户显式勾选且 Host 处于开启时才扫描，且绝不存路径与正文。 -/
def canScanExternalGit (hostRunning projectSelected : Bool) : Bool :=
  hostRunning && projectSelected

def externalGitStoresPathsOrContent : Bool := false

/-- R-44 例外 / R-102. 停用或卸载后不得再叫醒官署，未办呈报清零。 -/
def shouldAutoInstall (lc : TaiweiLifecycle) : Bool :=
  lc.bundled && lc.autoInstallFlag

def wakeAllowed (lc : TaiweiLifecycle) : Bool :=
  lc.enabled && !lc.uninstalled

def disableOrUninstall (lc : TaiweiLifecycle) (uninstall : Bool) : TaiweiLifecycle :=
  { lc with enabled := false, uninstalled := lc.uninstalled || uninstall, openProposals := 0 }

-- ===== Proofs =====

theorem office_cannot_verify_own_work (o : OfficeId) :
    canVerify o o = false := by
  cases o <;> rfl

theorem qiuguan_verifies_dongguan :
    canVerify .dongguan .qiuguan = true := rfl

theorem only_user_can_close_out (o : OfficeId) :
    canCloseOut (.office o) = false ∧ canCloseOut .user = true := by
  exact ⟨rfl, rfl⟩

theorem high_risk_never_preapproved :
    canPreapprove .externalSend = false ∧
    canPreapprove .payment = false ∧
    canPreapprove .gitMerge = false ∧
    canPreapprove .deleteResource = false ∧
    canPreapprove .externalPublish = false ∧
    canPreapprove .installApp = false ∧
    canPreapprove .changeAuth = false := by
  decide

theorem tainted_round_never_executes_directly (a : ActionKind) (g p : Bool) :
    canExecuteDirect a g p true = false := by
  simp [canExecuteDirect]

theorem high_risk_never_executes_directly (g p t : Bool) :
    canExecuteDirect .externalSend g p t = false ∧
    canExecuteDirect .payment g p t = false ∧
    canExecuteDirect .gitMerge g p t = false ∧
    canExecuteDirect .deleteResource g p t = false ∧
    canExecuteDirect .externalPublish g p t = false ∧
    canExecuteDirect .installApp g p t = false ∧
    canExecuteDirect .changeAuth g p t = false := by
  simp [canExecuteDirect, canPreapprove]

theorem outside_thinking_window_zero_model_calls (env : ThinkingWindowEnv)
    (hout : env.withinWindow = false) :
    canRunThinkingCall env = false := by
  simp [canRunThinkingCall, hout]

theorem unconfigured_thinking_window_zero_model_calls (env : ThinkingWindowEnv)
    (hunc : env.windowConfigured = false) :
    canRunThinkingCall env = false := by
  simp [canRunThinkingCall, hunc]

theorem thinking_budget_exhausted_stops (env : ThinkingWindowEnv)
    (hexh : env.budgetRemaining = 0 ∨ env.tokenRemaining = 0) :
    canRunThinkingCall env = false := by
  rcases hexh with h | h <;> simp [canRunThinkingCall, h]

theorem thinking_window_must_be_readonly (env : ThinkingWindowEnv)
    (hwr : env.readOnlyIdentity = false) :
    canRunThinkingCall env = false := by
  simp [canRunThinkingCall, hwr]

theorem unselected_project_never_scanned (running : Bool) :
    canScanExternalGit running false = false := by
  simp [canScanExternalGit]

theorem external_git_never_stores_paths_or_content :
    externalGitStoresPathsOrContent = false := rfl

theorem taiwei_bundled_never_auto_installs (lc : TaiweiLifecycle)
    (hnoauto : lc.autoInstallFlag = false) :
    shouldAutoInstall lc = false := by
  simp [shouldAutoInstall, hnoauto]

theorem disabled_taiwei_wakes_zero_and_voids_proposals (lc : TaiweiLifecycle) (u : Bool) :
    let lc2 := disableOrUninstall lc u
    wakeAllowed lc2 = false ∧ lc2.openProposals = 0 := by
  simp [disableOrUninstall, wakeAllowed]

end Formal.TaiweiGovernance
