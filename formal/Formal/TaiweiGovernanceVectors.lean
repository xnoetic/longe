import Formal.TaiweiGovernance
import Formal.VectorKit

namespace Formal.TaiweiGovernance

def officeName : OfficeId → String
  | .tianguan => "tianguan"
  | .dongguan => "dongguan"
  | .qiuguan => "qiuguan"

def actionName : ActionKind → String
  | .coldReview => "cold_review"
  | .hostVerifyPlanned => "host_verify_planned"
  | .createBoardCard => "create_board_card"
  | .externalSend => "external_send"
  | .payment => "payment"
  | .gitMerge => "git_merge"
  | .deleteResource => "delete_resource"
  | .externalPublish => "external_publish"
  | .installApp => "install_app"
  | .changeAuth => "change_auth"

def verifyVectors : List String :=
  let offices : List OfficeId := [.tianguan, .dongguan, .qiuguan]
  offices.flatMap fun ex =>
    offices.map fun vf =>
      vec "canVerify" s!"{officeName ex}-by-{officeName vf}"
        [("executor", strJson (officeName ex)), ("verifier", strJson (officeName vf))]
        (boolJson (canVerify ex vf))

def preapproveVectors : List String :=
  let actions : List ActionKind :=
    [.coldReview, .hostVerifyPlanned, .createBoardCard, .externalSend, .payment,
     .gitMerge, .deleteResource, .externalPublish, .installApp, .changeAuth]
  actions.map fun a =>
    vec "canPreapprove" (actionName a)
      [("action", strJson (actionName a))]
      (boolJson (canPreapprove a))

def directExecVectors : List String :=
  let cases : List (String × ActionKind × Bool × Bool × Bool) :=
    [ ("cold-review-ok", .coldReview, true, true, false),
      ("cold-review-tainted-blocked", .coldReview, true, true, true),
      ("cold-review-ungranted-blocked", .coldReview, false, true, false),
      ("host-verify-ok", .hostVerifyPlanned, true, true, false),
      ("external-send-never", .externalSend, true, true, false),
      ("change-auth-never", .changeAuth, true, true, false) ]
  cases.map fun (n, a, g, p, t) =>
    vec "canExecuteDirect" n
      [("action", strJson (actionName a)), ("officeGranted", boolJson g),
       ("preapproved", boolJson p), ("taintedRound", boolJson t)]
      (boolJson (canExecuteDirect a g p t))

def thinkingVectors : List String :=
  let cases : List (String × ThinkingWindowEnv) :=
    [ ("allowed", ⟨true, true, true, 5, 10000, true⟩),
      ("taiwei-disabled", ⟨false, true, true, 5, 10000, true⟩),
      ("unconfigured", ⟨true, false, true, 5, 10000, true⟩),
      ("outside-window", ⟨true, true, false, 5, 10000, true⟩),
      ("requests-exhausted", ⟨true, true, true, 0, 10000, true⟩),
      ("tokens-exhausted", ⟨true, true, true, 5, 0, true⟩),
      ("not-readonly", ⟨true, true, true, 5, 10000, false⟩) ]
  cases.map fun (n, env) =>
    vec "canRunThinkingCall" n
      [("taiweiEnabled", boolJson env.taiweiEnabled), ("windowConfigured", boolJson env.windowConfigured),
       ("withinWindow", boolJson env.withinWindow), ("budgetRemaining", natJson env.budgetRemaining),
       ("tokenRemaining", natJson env.tokenRemaining), ("readOnlyIdentity", boolJson env.readOnlyIdentity)]
      (boolJson (canRunThinkingCall env))

def lifecycleVectors : List String :=
  let cases : List (String × TaiweiLifecycle × Bool) :=
    [ ("disable-clears", ⟨true, false, true, false, 4⟩, false),
      ("uninstall-clears", ⟨true, false, true, false, 7⟩, true) ]
  cases.map fun (n, lc, u) =>
    let lc2 := disableOrUninstall lc u
    vec "disableOrUninstall" n
      [("enabled", boolJson lc.enabled), ("uninstalled", boolJson lc.uninstalled),
       ("openProposals", natJson lc.openProposals), ("uninstall", boolJson u)]
      (strJson s!"{boolJson (wakeAllowed lc2)}/{lc2.openProposals}/{boolJson (shouldAutoInstall lc)}")

def vectorFile : VectorFile :=
  { fileName := "taiwei-governance-vectors.json"
    vectors := verifyVectors ++ preapproveVectors ++ directExecVectors ++ thinkingVectors ++ lifecycleVectors }

end Formal.TaiweiGovernance
