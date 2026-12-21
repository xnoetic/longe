import Formal.ColdReview
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.ColdReview

instance : FiniteDomain AccessMode where
  all := [.plan, .ask, .acceptEdits, .full]
  complete := by intro m; cases m <;> simp

instance : FiniteDomain ToolKind where
  all := [.findFiles, .searchText, .readFile, .readToolOutput, .writeFile, .editFile,
          .runCommand, .proposePlan, .amendPlan, .proposeDocument, .askUser, .updateTodos]
  complete := by intro t; cases t <;> simp

def modeName : AccessMode → String
  | .plan => "plan"
  | .ask => "ask"
  | .acceptEdits => "acceptEdits"
  | .full => "full"

def toolName : ToolKind → String
  | .findFiles => "find_files"
  | .searchText => "search_text"
  | .readFile => "read_file"
  | .readToolOutput => "read_tool_output"
  | .writeFile => "write_file"
  | .editFile => "edit_file"
  | .runCommand => "run_command"
  | .proposePlan => "propose_plan"
  | .amendPlan => "amend_plan"
  | .proposeDocument => "propose_document"
  | .askUser => "ask_user"
  | .updateTodos => "update_todos"

def originName : OriginKind → String
  | .crossVendorCrossFamily => "cross_vendor_cross_family"
  | .sameEndpointCrossFamily => "same_endpoint_cross_family"
  | .sameOrigin => "same_origin"

def verdictName : AdmitVerdict → String
  | .allow => "allow"
  | .denyGroup => "deny_group"
  | .denyBlocked => "deny_blocked"
  | .denyDegraded => "deny_degraded"
  | .denyOutbound => "deny_outbound"
  | .denySameOrigin => "deny_same_origin"

def toolVectors : List String :=
  exhaustiveVectors (α := AccessMode × ToolKind) fun (m, t) =>
    vec "toolAllowed" (modeName m ++ "-" ++ toolName t)
      [("mode", strJson (modeName m)), ("tool", strJson (toolName t))]
      (boolJson (toolAllowed m t))

example : toolVectors.length = exhaustiveCard (AccessMode × ToolKind) :=
  exhaustiveVectors_length _

def originVectors : List String :=
  exhaustiveVectors (α := Bool × Bool) fun (sameEp, sameFam) =>
    vec "classifyOrigin" (boolJson sameEp ++ "-" ++ boolJson sameFam)
      [("sameEndpoint", boolJson sameEp), ("sameFamily", boolJson sameFam)]
      (strJson (originName (classifyOrigin sameEp sameFam)))

example : originVectors.length = exhaustiveCard (Bool × Bool) :=
  exhaustiveVectors_length _

def gateVectors : List String :=
  exhaustiveVectors (α := ((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) fun
    (((g, blk), (deg, cdeg)), ((ro, co), (so, cso))) =>
      vec "gate"
        (String.intercalate "-" ([g, blk, deg, cdeg, ro, co, so, cso].map boolJson))
        [("isGroup", boolJson g), ("blocked", boolJson blk),
         ("degraded", boolJson deg), ("confirmDegraded", boolJson cdeg),
         ("reqOutbound", boolJson ro), ("confirmOutbound", boolJson co),
         ("sameOrigin", boolJson so), ("confirmSameOrigin", boolJson cso)]
        (strJson (verdictName (gate g blk deg cdeg ro co so cso)))

example : gateVectors.length = exhaustiveCard (((Bool × Bool) × (Bool × Bool)) × ((Bool × Bool) × (Bool × Bool))) :=
  exhaustiveVectors_length _

def vectorFile : VectorFile :=
  { fileName := "cold-review-vectors.json"
    vectors := toolVectors ++ originVectors ++ gateVectors }

end Formal.ColdReview
