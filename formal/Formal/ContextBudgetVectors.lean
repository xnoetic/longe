import Formal.ContextBudget
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.ContextBudget

instance : FiniteDomain OverflowCode where
  all := [.capacityNoOutput, .truncatedMaxTokens, .other]
  complete := by intro c; cases c <;> simp

def overflowCodeName : OverflowCode → String
  | .capacityNoOutput => "capacity_no_output"
  | .truncatedMaxTokens => "truncated_max_tokens"
  | .other => "other"

def overflowDecisionName : OverflowDecision → String
  | .recoverOnce => "recover_once"
  | .stop => "stop"

def budgetEvalJson (b : BudgetEval) : String :=
  let fields : List (String × String) :=
    [ ("declaredCeiling", natJson b.declaredCeiling)
    , ("outputFloor", natJson b.outputFloor)
    , ("safetyMargin", natJson b.safetyMargin)
    , ("fixedHeadroom", natJson b.fixedHeadroom)
    , ("effectiveMaxInput", natJson b.effectiveMaxInput)
    , ("fits", boolJson b.fits)
    , ("effectiveMaxTokens", natJson b.effectiveMaxTokens)
    , ("wasClamped", boolJson b.wasClamped) ]
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def retainRowJson (r : RetainRow) : String :=
  "{" ++ strJson "tokens" ++ ":" ++ natJson r.tokens ++ "," ++
    strJson "safeSplitBefore" ++ ":" ++ boolJson r.safeSplitBefore ++ "}"

def budgetCases : List (String × Nat × Nat × Nat) :=
  [ ("unknown-cap-zero", 0, 16384, 0)
  , ("unknown-cap-nonzero-in", 0, 64000, 1000)
  , ("tiny-w1-o1-in0", 1, 1, 0)
  , ("tiny-w1-o1-in1", 1, 1, 1)
  , ("tiny-w3-o3-in2", 3, 3, 2)
  , ("tiny-w3-o0-in0", 3, 0, 0)
  , ("tiny-w100-o50-in70", 100, 50, 70)
  , ("tiny-w100-o50-in71", 100, 50, 71)
  , ("small-4k-o4k-in0", 4096, 4096, 0)
  , ("small-4k-o4k-at-max", 4096, 4096, 2868)
  , ("small-4k-o4k-over-max", 4096, 4096, 2869)
  , ("small-8k-o8k-in3000", 8192, 8192, 3000)
  , ("small-8k-o8k-at-max", 8192, 8192, 5735)
  , ("small-8k-o8k-over-max", 8192, 8192, 5736)
  , ("mid-32k-o16k-unclamped", 32768, 16384, 10000)
  , ("mid-32k-o16k-clamped", 32768, 16384, 20000)
  , ("mid-32k-o16k-at-max", 32768, 16384, 24576)
  , ("mid-32k-o16k-over-max", 32768, 16384, 24577)
  , ("mid-64k-o64k-unclamped", 65536, 65536, 0)
  , ("mid-64k-o64k-clamped", 65536, 65536, 40000)
  , ("mid-64k-o64k-at-max", 65536, 65536, 49152)
  , ("mid-64k-o64k-over-max", 65536, 65536, 49153)
  , ("gpt4o-128k-o16k-unclamped", 128000, 16384, 50000)
  , ("gpt4o-128k-o16k-clamped", 128000, 16384, 110000)
  , ("gpt4o-128k-o16k-at-max", 128000, 16384, 111616)
  , ("gpt4o-128k-o16k-over-max", 128000, 16384, 111617)
  , ("std-128k-o64k-unclamped", 128000, 64000, 50000)
  , ("std-128k-o64k-clamp-edge-no", 128000, 64000, 59904)
  , ("std-128k-o64k-clamp-edge-yes", 128000, 64000, 59905)
  , ("std-128k-o64k-at-max", 128000, 64000, 111616)
  , ("std-128k-o64k-over-max", 128000, 64000, 111617)
  , ("claude-200k-o64k-unclamped", 200000, 64000, 100000)
  , ("claude-200k-o64k-clamp-edge-no", 200000, 64000, 131904)
  , ("claude-200k-o64k-clamp-edge-yes", 200000, 64000, 131905)
  , ("claude-200k-o64k-clamped-mid", 200000, 64000, 150000)
  , ("claude-200k-o64k-at-max", 200000, 64000, 180000)
  , ("claude-200k-o64k-over-max", 200000, 64000, 180001)
  , ("o3-200k-o100k-capped-65536", 200000, 100000, 100000)
  , ("o3-200k-o100k-clamped", 200000, 100000, 140000)
  , ("deepseek-1m-o256k-unclamped", 1048576, 256000, 500000)
  , ("deepseek-1m-o256k-clamped-at-max", 1048576, 256000, 943718)
  , ("deepseek-1m-o256k-over-max", 1048576, 256000, 943719)
  , ("small-output-128k-o512-at-max", 128000, 512, 111616)
  ]

def evaluateBudgetVectors : List String :=
  budgetCases.map fun (name, cap, decl, est) =>
    vec "evaluateBudget" name
      [ ("capacity", natJson cap)
      , ("declaredMaxOutput", natJson decl)
      , ("estimatedInput", natJson est) ]
      (budgetEvalJson (evaluateBudget cap decl est))

def overflowEntryVectors : List String :=
  exhaustiveVectors (α := OverflowCode × Bool × Bool) fun (c, clamped, settled) =>
    vec "overflowEntryAllowed"
      s!"{overflowCodeName c}-{boolJson clamped}-{boolJson settled}"
      [ ("code", strJson (overflowCodeName c))
      , ("wasClamped", boolJson clamped)
      , ("settled", boolJson settled) ]
      (boolJson (overflowEntryAllowed c clamped settled))

example : overflowEntryVectors.length = exhaustiveCard (OverflowCode × Bool × Bool) :=
  exhaustiveVectors_length _

structure OverflowCase where
  name : String
  code : OverflowCode
  wasClamped : Bool
  settled : Bool
  alreadyRecovered : Bool
  allowRetry : Bool
  underRetryBudget : Bool
  allowsAutomatic : Bool
  cancelled : Bool
  revoked : Bool
  coldRecovery : Bool
  hasSafeBoundary : Bool
  compactionSaved : Bool
  postCompactionFits : Bool

def baseCapCase (name : String) : OverflowCase :=
  { name := name
    code := .capacityNoOutput
    wasClamped := false
    settled := false
    alreadyRecovered := false
    allowRetry := true
    underRetryBudget := true
    allowsAutomatic := true
    cancelled := false
    revoked := false
    coldRecovery := false
    hasSafeBoundary := true
    compactionSaved := true
    postCompactionFits := true }

def baseTruncCase (name : String) : OverflowCase :=
  { baseCapCase name with
    code := .truncatedMaxTokens
    wasClamped := true
    settled := true }

def overflowRecoveryCases : List OverflowCase :=
  [ baseCapCase "cap-all-ok"
  , { baseCapCase "cap-all-ok-clamped-settled" with wasClamped := true, settled := true }
  , { baseCapCase "cap-second-overflow" with alreadyRecovered := true }
  , { baseCapCase "cap-retry-disabled-w13" with allowRetry := false }
  , { baseCapCase "cap-budget-exhausted" with underRetryBudget := false }
  , { baseCapCase "cap-storage-paused" with allowsAutomatic := false }
  , { baseCapCase "cap-cancelled" with cancelled := true }
  , { baseCapCase "cap-revoked" with revoked := true }
  , { baseCapCase "cap-cold-recovery" with coldRecovery := true }
  , { baseCapCase "cap-unsafe-boundary" with hasSafeBoundary := false }
  , { baseCapCase "cap-no-saving" with compactionSaved := false }
  , { baseCapCase "cap-post-unfit" with postCompactionFits := false }
  , baseTruncCase "trunc-clamped-settled-all-ok"
  , { baseTruncCase "trunc-unclamped-stops" with wasClamped := false }
  , { baseTruncCase "trunc-unsettled-stops" with settled := false }
  , { baseTruncCase "trunc-unclamped-unsettled-stops" with wasClamped := false, settled := false }
  , { baseTruncCase "trunc-second-overflow" with alreadyRecovered := true }
  , { baseTruncCase "trunc-retry-disabled" with allowRetry := false }
  , { baseTruncCase "trunc-budget-exhausted" with underRetryBudget := false }
  , { baseTruncCase "trunc-storage-paused" with allowsAutomatic := false }
  , { baseTruncCase "trunc-cancelled" with cancelled := true }
  , { baseTruncCase "trunc-revoked" with revoked := true }
  , { baseTruncCase "trunc-cold-recovery" with coldRecovery := true }
  , { baseTruncCase "trunc-unsafe-boundary" with hasSafeBoundary := false }
  , { baseTruncCase "trunc-no-saving" with compactionSaved := false }
  , { baseTruncCase "trunc-post-unfit" with postCompactionFits := false }
  , { baseTruncCase "other-code-stops" with code := .other }
  ]

def overflowRecoveryVectors : List String :=
  overflowRecoveryCases.map fun c =>
    let res := decideOverflowRecovery c.code c.wasClamped c.settled c.alreadyRecovered
      c.allowRetry c.underRetryBudget c.allowsAutomatic c.cancelled c.revoked
      c.coldRecovery c.hasSafeBoundary c.compactionSaved c.postCompactionFits
    vec "decideOverflowRecovery" c.name
      [ ("code", strJson (overflowCodeName c.code))
      , ("wasClamped", boolJson c.wasClamped)
      , ("settled", boolJson c.settled)
      , ("alreadyRecovered", boolJson c.alreadyRecovered)
      , ("allowRetry", boolJson c.allowRetry)
      , ("underRetryBudget", boolJson c.underRetryBudget)
      , ("allowsAutomatic", boolJson c.allowsAutomatic)
      , ("cancelled", boolJson c.cancelled)
      , ("revoked", boolJson c.revoked)
      , ("coldRecovery", boolJson c.coldRecovery)
      , ("hasSafeBoundary", boolJson c.hasSafeBoundary)
      , ("compactionSaved", boolJson c.compactionSaved)
      , ("postCompactionFits", boolJson c.postCompactionFits) ]
      (strJson (overflowDecisionName res))

def retainBudgetCases : List Nat :=
  [0, 1, 6, 7, 100, 1000, 8192, 16384, 50000, 111616, 180000, 204800, 204801, 943718, 1000000]

def retainBudgetVectors : List String :=
  retainBudgetCases.map fun m =>
    vec "computeRetainBudgetTokens" (toString m)
      [("effectiveMaxInput", natJson m)]
      (natJson (computeRetainBudgetTokens m))

def mkRow (t : Nat) (safe : Bool) : RetainRow := { tokens := t, safeSplitBefore := safe }

def retainTailCases : List (String × List RetainRow × Nat) :=
  [ ("empty-rows", [], 1000)
  , ("too-few-2-rows", [mkRow 100 true, mkRow 100 true], 1000)
  , ("min-3-rows-safe", [mkRow 100 true, mkRow 100 true, mkRow 100 true], 500)
  , ("zero-budget-fallback-2-safe",
      [mkRow 100 false, mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 true], 0)
  , ("zero-budget-fallback-unsafe-refuses",
      [mkRow 100 false, mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 false, mkRow 100 true], 0)
  , ("budget-keeps-exact-5-rows",
      [mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 true,
       mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 true], 500)
  , ("budget-skips-unbalanced-boundary-idx3",
      [mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 false,
       mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 true], 500)
  , ("budget-keeps-paired-turns-only",
      [mkRow 200 false, mkRow 200 false, mkRow 200 true, mkRow 200 false,
       mkRow 200 true, mkRow 200 false, mkRow 200 true, mkRow 200 false], 1200)
  , ("budget-huge-leaves-first-pair-compressible",
      [mkRow 200 false, mkRow 200 false, mkRow 200 true, mkRow 200 false,
       mkRow 200 true, mkRow 200 false, mkRow 200 true, mkRow 200 false], 32768)
  , ("budget-smaller-than-tail-falls-back-to-2",
      [mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 true,
       mkRow 1000 true, mkRow 200 true], 500)
  , ("budget-smaller-than-tail-unsafe-refuses",
      [mkRow 100 true, mkRow 100 true, mkRow 100 true, mkRow 100 true,
       mkRow 1000 false, mkRow 200 true], 500)
  , ("unsafe-min-boundary-recovers-at-earlier-safe-within-budget",
      [mkRow 100 false, mkRow 100 true, mkRow 100 true, mkRow 100 true,
       mkRow 100 false, mkRow 100 true], 400)
  , ("all-boundaries-unsafe-refuses",
      [mkRow 100 false, mkRow 100 false, mkRow 100 false, mkRow 100 false,
       mkRow 100 false, mkRow 100 false], 5000)
  ]

def retainTailVectors : List String :=
  retainTailCases.map fun (name, rows, budget) =>
    vec "selectRetainedTailCount" name
      [ ("rows", listJson retainRowJson rows)
      , ("budgetTokens", natJson budget) ]
      (natJson (selectRetainedTailCount rows budget))

def vectorFile : VectorFile :=
  { fileName := "context-budget-vectors.json"
    vectors := evaluateBudgetVectors ++ overflowEntryVectors ++ overflowRecoveryVectors ++
      retainBudgetVectors ++ retainTailVectors }

end Formal.ContextBudget
