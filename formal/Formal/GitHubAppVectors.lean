import Formal.GitHubApp
import Formal.VectorKit

/-!
M19 白瓷 GitHub 应用、设备流账户、只读 GraphQL、动作通道与生态接线的确定性回放向量。
所有期望值全部由 `Formal.GitHubApp` 计算产出，绝不手写期望值。
-/
namespace Formal.GitHubApp

open Formal.Admission
open Formal.References
open Formal.WorkerTaint

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def signerName : Signer → String
  | .bundled => "bundled"
  | .localKey => "localKey"
  | .unknown => "unknown"

def providerVerdictText : ProviderAdmitVerdict → String
  | .allowBuiltInGitHub => "allowBuiltInGitHub"
  | .allowDevLoopback orig => "allowDevLoopback:" ++ orig
  | .allowStandardOidc => "allowStandardOidc"
  | .reject code => "reject:" ++ code

def discoveryVerdictText : DiscoveryVerdict → String
  | .valid => "valid"
  | .invalid code => "invalid:" ++ code

def devicePhaseText : DeviceFlowPhase → String
  | .polling => "polling"
  | .completed sub => "completed:" ++ sub
  | .cancelled => "cancelled"
  | .timedOut => "timedOut"
  | .failed code => "failed:" ++ code

def graphQlKindName : GraphQlOpKind → String
  | .singleQuery => "singleQuery"
  | .mutation => "mutation"
  | .subscription => "subscription"
  | .multiOp => "multiOp"
  | .parseError => "parseError"

def condVerdictText : ConditionalVerdict → String
  | .deliver s => s!"deliver:{s}"
  | .reject c => "reject:" ++ c

def visName : RepoVisibility → String
  | .pubRepo => "public"
  | .privRepo => "private"
  | .internalRepo => "internal"
  | .unknownRepo => "unknown"

def sensName : SensLevel → String
  | .l0Public => "public"
  | .l1Internal => "internal"
  | .l2Confidential => "confidential"
  | .l3Secret => "secret"

def actionName : GitHubActionKind → String
  | .comment => "comment"
  | .reviewComment => "reviewComment"
  | .createIssue => "createIssue"
  | .setIssueState => "setIssueState"
  | .addLabels => "addLabels"
  | .removeLabel => "removeLabel"
  | .submitReview => "submitReview"

def callerName : ActionCaller → String
  | .githubAppPage => "githubAppPage"
  | .agentPropose => "agentPropose"
  | .ordinaryRequestBridge => "ordinaryRequestBridge"

def ticketStateName : ActionTicketState → String
  | .pending => "pending"
  | .confirmed => "confirmed"
  | .consumed => "consumed"
  | .invalidated => "invalidated"
  | .unknownOutcome => "unknownOutcome"
  | .settled => "settled"
  | .notFoundUncertain => "notFoundUncertain"

def actionVerdictText : ActionVerdict → String
  | .allow => "allow"
  | .deny c => "deny:" ++ c

def vibeSourceName : VibeSource → String
  | .ghCli => "ghCli"
  | .githubAppCache => "githubAppCache"
  | .unavailable => "unavailable"

def providerVectors : List String :=
  let officialFp := "fp-official-longe"
  let officialCid := "Iv23liLongeOfficial"
  let base : ProviderBindRequest :=
    { issuer := officialGitHubIssuer, packageId := officialGitHubPackageId,
      publisherFingerprint := officialFp, clientId := officialCid,
      officialFingerprint := officialFp, officialClientId := officialCid,
      devMode := false, signer := .bundled, allowedLoopback := [], loopbackOrigin := none }
  let cases : List (String × ProviderBindRequest) :=
    [ ("official-github-ok", base),
      ("unconfigured-clientId", { base with officialClientId := "" }),
      ("spoofed-package-id", { base with packageId := "com.evil.clone" }),
      ("spoofed-fingerprint", { base with publisherFingerprint := "fp-evil" }),
      ("wrong-clientId", { base with clientId := "Iv23liOther" }),
      ("standard-oidc-issuer", { base with issuer := "https://id.xnoetic.com" }),
      ("dev-loopback-ok", { base with devMode := true, signer := .localKey, allowedLoopback := ["http://127.0.0.1:18765"], loopbackOrigin := some "http://127.0.0.1:18765" }),
      ("dev-loopback-dev-off", { base with devMode := false, signer := .localKey, allowedLoopback := ["http://127.0.0.1:18765"], loopbackOrigin := some "http://127.0.0.1:18765" }),
      ("dev-loopback-bundled-denied", { base with devMode := true, signer := .bundled, allowedLoopback := ["http://127.0.0.1:18765"], loopbackOrigin := some "http://127.0.0.1:18765" }),
      ("dev-loopback-unlisted", { base with devMode := true, signer := .localKey, allowedLoopback := [], loopbackOrigin := some "http://127.0.0.1:18765" }) ]
  cases.map fun (name, r) =>
    vec "providerBind" name
      [ ("issuer", strJson r.issuer),
        ("packageId", strJson r.packageId),
        ("publisherFingerprint", strJson r.publisherFingerprint),
        ("clientId", strJson r.clientId),
        ("officialFingerprint", strJson r.officialFingerprint),
        ("officialClientId", strJson r.officialClientId),
        ("devMode", boolJson r.devMode),
        ("signer", strJson (signerName r.signer)),
        ("allowedLoopback", listJson strJson r.allowedLoopback),
        ("loopbackOrigin", optJson strJson r.loopbackOrigin) ]
      (strJson (providerVerdictText (admitBuiltInProvider r)))

def discoveryVectors : List String :=
  let pinned : DiscoveryCheck :=
    { issuer := officialGitHubIssuer,
      deviceAuthEndpoint := officialDeviceAuthEndpoint,
      verificationUri := officialVerificationUri,
      tokenEndpoint := officialTokenEndpoint,
      userInfoEndpoint := officialUserInfoEndpoint,
      allEndpointsSameOriginAsIssuer := false }
  let cases : List (String × DiscoveryCheck) :=
    [ ("github-pinned-ok", pinned),
      ("github-phishing-verify-uri", { pinned with verificationUri := "https://evil.example/login/device" }),
      ("github-wrong-token-endpoint", { pinned with tokenEndpoint := "https://evil.example/token" }),
      ("oidc-same-origin-ok", { pinned with issuer := "https://id.example.com", allEndpointsSameOriginAsIssuer := true }),
      ("oidc-cross-origin-denied", { pinned with issuer := "https://id.example.com", allEndpointsSameOriginAsIssuer := false }) ]
  cases.map fun (name, d) =>
    vec "discovery" name
      [ ("issuer", strJson d.issuer),
        ("deviceAuthEndpoint", strJson d.deviceAuthEndpoint),
        ("verificationUri", strJson d.verificationUri),
        ("tokenEndpoint", strJson d.tokenEndpoint),
        ("userInfoEndpoint", strJson d.userInfoEndpoint),
        ("allEndpointsSameOriginAsIssuer", boolJson d.allEndpointsSameOriginAsIssuer) ]
      (strJson (discoveryVerdictText (validateProviderEndpoints d)))

def deviceFlowVectors : List String :=
  let init : DeviceFlowState := ⟨.polling, "dc-secret-123", "ABCD-1234", 5, 900, []⟩
  let cases : List (String × String × DevicePollEvent) :=
    [ ("pending", "authorization_pending", .authorizationPending),
      ("slow-down-default", "slow_down", .slowDown none),
      ("slow-down-server-15", "slow_down", .slowDown (some 15)),
      ("slow-down-server-small", "slow_down", .slowDown (some 6)),
      ("access-denied", "access_denied", .accessDenied),
      ("expired-token", "expired_token", .expiredToken),
      ("unverified-email", "unverified_user_email", .unverifiedUserEmail),
      ("other-error", "bad_verification_code", .otherError),
      ("user-cancel", "user_cancel", .userCancel),
      ("timeout", "timeout", .timeout),
      ("authorized-missing-subject", "authorized", .authorized none true true),
      ("authorized-non-numeric-subject", "authorized", .authorized (some "octocat") true true),
      ("authorized-missing-refresh", "authorized", .authorized (some "42") false true),
      ("authorized-missing-expires", "authorized", .authorized (some "42") true false),
      ("authorized-ok", "authorized", .authorized (some "17485381") true true) ]
  cases.map fun (name, evName, ev) =>
    let next := stepDeviceFlow init ev
    let snap := deviceUiSnapshot next
    vec "deviceFlow" name
      [ ("event", strJson evName),
        ("initialInterval", natJson init.intervalSec),
        ("serverInterval", match ev with | .slowDown srv => optJson natJson srv | _ => "null"),
        ("subject", match ev with | .authorized sub _ _ => optJson strJson sub | _ => "null"),
        ("hasRefreshToken", match ev with | .authorized _ hr _ => boolJson hr | _ => "false"),
        ("hasExpiresIn", match ev with | .authorized _ _ he => boolJson he | _ => "false") ]
      (objJson
        [ ("phase", strJson (devicePhaseText next.phase)),
          ("intervalSec", natJson next.intervalSec),
          ("persistedCount", natJson next.persistedMasters.length),
          ("snapshotHasDeviceCode", boolJson snap.hasDeviceCode) ])

def rotationVectors : List String :=
  let init : RotationState := ⟨["acct-a", "acct-b"], [⟨"acct-a", "ghu_old_a"⟩, ⟨"acct-b", "ghu_b"⟩], ["acct-a"]⟩
  let cases : List (String × String × RefreshOutcome) :=
    [ ("rotated-ok", "rotated", .rotated "ghu_new_a"),
      ("bad-refresh-token", "bad_refresh_token", .badRefreshToken),
      ("invalid-grant", "invalid_grant", .invalidGrant),
      ("network-error", "network_error", .networkError),
      ("incorrect-client-creds", "incorrect_client_credentials", .incorrectClientCredentials),
      ("keychain-write-failed", "keychain_write_failed", .keychainWriteFailed "ghu_mem_only") ]
  cases.map fun (name, outName, out) =>
    let (next, code) := applyRefreshOutcome init "acct-a" out
    vec "tokenRotation" name
      [ ("outcome", strJson outName), ("account", strJson "acct-a") ]
      (objJson
        [ ("code", strJson code),
          ("masterRetainedA", boolJson (next.masters.contains "acct-a")),
          ("masterRetainedB", boolJson (next.masters.contains "acct-b")),
          ("accessCountA", natJson ((next.sharedAccess.filter fun e => e.accountKey == "acct-a").length)) ])

def partitionVectors : List String :=
  let init : List PartitionEntry := [⟨"part-a", .active⟩, ⟨"part-b", .active⟩]
  let afterBegin := beginPartitionErase init "part-a"
  let afterRestart := restartHostPartitions afterBegin
  let afterFinish := finishPartitionErase afterRestart "part-a"
  let verdictStr : CacheReadVerdict → String | .allow => "allow" | .refused c => "refused:" ++ c
  [ vec "partitionErase" "active-read-ok" [("stage", strJson "active"), ("partition", strJson "part-a")]
      (strJson (verdictStr (readPartitionCache init "part-a"))),
    vec "partitionErase" "pending-erase-blocks-a" [("stage", strJson "pendingErase"), ("partition", strJson "part-a")]
      (strJson (verdictStr (readPartitionCache afterBegin "part-a"))),
    vec "partitionErase" "pending-erase-keeps-b" [("stage", strJson "pendingErase"), ("partition", strJson "part-b")]
      (strJson (verdictStr (readPartitionCache afterBegin "part-b"))),
    vec "partitionErase" "restart-still-blocks-a" [("stage", strJson "afterRestart"), ("partition", strJson "part-a")]
      (strJson (verdictStr (readPartitionCache afterRestart "part-a"))),
    vec "partitionErase" "finished-erase-blocks-a" [("stage", strJson "erased"), ("partition", strJson "part-a")]
      (strJson (verdictStr (readPartitionCache afterFinish "part-a"))),
    vec "partitionErase" "finished-erase-keeps-b" [("stage", strJson "erased"), ("partition", strJson "part-b")]
      (strJson (verdictStr (readPartitionCache afterFinish "part-b"))) ]

def graphQlVectors : List String :=
  let decls : List ManifestGraphQlQuery := [⟨"inbox", .singleQuery⟩, ⟨"badMut", .mutation⟩]
  let manifestCases : List (String × List ManifestGraphQlQuery) :=
    [ ("manifest-single-query-ok", [⟨"inbox", .singleQuery⟩, ⟨"prDetail", .singleQuery⟩]),
      ("manifest-mutation-rejected", [⟨"inbox", .singleQuery⟩, ⟨"mut", .mutation⟩]),
      ("manifest-subscription-rejected", [⟨"sub", .subscription⟩]),
      ("manifest-multiop-rejected", [⟨"multi", .multiOp⟩]),
      ("manifest-parse-error-rejected", [⟨"broken", .parseError⟩]) ]
  let runtimeCases : List (String × RuntimeGraphQlRequest) :=
    [ ("runtime-declared-query-ok", ⟨decls, "inbox", false, false⟩),
      ("runtime-raw-query-text-rejected", ⟨decls, "inbox", true, false⟩),
      ("runtime-raw-post-body-rejected", ⟨decls, "inbox", false, true⟩),
      ("runtime-undeclared-id-rejected", ⟨decls, "unknown", false, false⟩),
      ("runtime-mutation-id-rejected", ⟨decls, "badMut", false, false⟩) ]
  (manifestCases.map fun (name, qs) =>
    vec "graphqlManifest" name
      [("kinds", listJson (fun q => strJson (graphQlKindName q.opKind)) qs)]
      (boolJson (admitManifestGraphQl qs))) ++
  (runtimeCases.map fun (name, r) =>
    vec "graphqlRuntime" name
      [ ("queryId", strJson r.queryId),
        ("hasRawQueryText", boolJson r.hasRawQueryText),
        ("hasRawPostBody", boolJson r.hasRawPostBody) ]
      (boolJson (admitRuntimeGraphQl r)))

def conditionalVectors : List String :=
  let etagCases : List (String × String × Option String) :=
    [ ("get-none-ok", "GET", none),
      ("get-strong-etag-ok", "GET", some "\"abc-123\""),
      ("get-weak-etag-ok", "GET", some "W/\"abc-123\""),
      ("head-etag-ok", "HEAD", some "\"v1\""),
      ("post-etag-denied", "POST", some "\"abc-123\""),
      ("empty-etag-denied", "GET", some ""),
      ("unquoted-etag-denied", "GET", some "abc"),
      ("crlf-etag-denied", "GET", some "\"abc\"\r\nX-Evil: 1"),
      ("lf-etag-denied", "GET", some "\"abc\n1\""),
      ("space-etag-denied", "GET", some "\"abc def\""),
      ("backslash-etag-denied", "GET", some "\"abc\\def\"") ]
  let respCases : List (String × Bool × Bool × Bool × Nat × Nat × String × Bool × Bool) :=
    [ ("304-conditional-empty-ok", true, true, true, 304, 0, "", false, false),
      ("304-without-ifNoneMatch-denied", true, true, false, 304, 0, "", false, false),
      ("304-nonempty-body-denied", true, true, true, 304, 12, "application/json", false, false),
      ("304-echo-access-denied", true, true, true, 304, 0, "", true, false),
      ("304-echo-refresh-denied", true, true, true, 304, 0, "", false, true),
      ("304-stale-gen-denied", true, false, true, 304, 0, "", false, false),
      ("304-inactive-app-denied", false, true, true, 304, 0, "", false, false),
      ("200-json-ok", true, true, true, 200, 128, "application/json", false, false) ]
  (etagCases.map fun (name, method, inm) =>
    vec "ifNoneMatch" name
      [("method", strJson method), ("ifNoneMatch", optJson strJson inm)]
      (boolJson (admitIfNoneMatch method inm))) ++
  (respCases.map fun (name, act, gm, inm, st, bytes, mt, ea, er) =>
    vec "conditionalResponse" name
      [ ("appActive", boolJson act), ("genMatch", boolJson gm), ("hadIfNoneMatch", boolJson inm),
        ("status", natJson st), ("bodyBytes", natJson bytes), ("mediaType", strJson mt),
        ("echoAccess", boolJson ea), ("echoRefresh", boolJson er) ]
      (strJson (condVerdictText (evaluateConditionalResponse act gm inm st bytes mt ea er))))

def pointerAndSensitivityVectors : List String :=
  let ptrCases : List (String × String) :=
    [ ("pull-ok", "longe://github/xnoetic/longe/pull/433"),
      ("issues-ok", "longe://github/xnoetic/longe/issues/435"),
      ("zero-number-denied", "longe://github/xnoetic/longe/pull/0"),
      ("non-numeric-denied", "longe://github/xnoetic/longe/pull/abc"),
      ("wrong-kind-denied", "longe://github/xnoetic/longe/commits/1"),
      ("traversal-denied", "longe://github/../longe/pull/1"),
      ("query-denied", "longe://github/xnoetic/longe/pull/1?x=1") ]
  let sensCases : List (String × RepoVisibility × SensLevel × SensLevel) :=
    [ ("public-on-public-ok", .pubRepo, .l0Public, .l0Public),
      ("public-raised-to-secret-blocked", .pubRepo, .l3Secret, .l0Public),
      ("private-spoofed-public-blocked", .privRepo, .l0Public, .l0Public),
      ("private-on-confidential-ok", .privRepo, .l0Public, .l2Confidential),
      ("internal-spoofed-public-blocked", .internalRepo, .l0Public, .l0Public),
      ("unknown-spoofed-public-blocked", .unknownRepo, .l0Public, .l2Confidential),
      ("unknown-on-secret-ok", .unknownRepo, .l0Public, .l3Secret) ]
  (ptrCases.map fun (name, raw) =>
    vec "githubPointer" name [("raw", strJson raw)]
      (match parseGitHubPointer raw with
       | none => "null"
       | some p => objJson [("owner", strJson p.owner), ("repo", strJson p.repo),
                            ("kind", strJson p.kind), ("number", natJson p.number)])) ++
  (sensCases.map fun (name, vis, claim, maxS) =>
    vec "repoSensitivity" name
      [ ("visibility", strJson (visName vis)),
        ("pageClaimed", strJson (sensName claim)),
        ("modelMaxSens", strJson (sensName maxS)) ]
      (objJson
        [ ("effective", strJson (sensName (effectiveSensitivity vis claim))),
          ("canEgress", boolJson (canEgressGitHubMaterial vis claim maxS)),
          ("canPersistBody", boolJson (canPersistBodyToDisk vis false)),
          ("canPersistDraft", boolJson (canPersistBodyToDisk vis true)) ]))

def actionAndVibeVectors : List String :=
  let goodTicket : ActionTicket :=
    ⟨.confirmed, "17485381", "xnoetic/longe#433", .submitReview, 1001, some "abc1234"⟩
  let baseReq : ActionRequest :=
    { caller := .githubAppPage, appActive := true, activeAccountSubject := "17485381",
      requestAccountSubject := "17485381", targetId := "xnoetic/longe#433",
      action := .comment, isSelfAuthoredIssue := true, isPullRequest := false,
      digest := 1001, liveHeadSha := some "abc1234", ticket := none }
  let actionCases : List (String × ActionRequest) :=
    [ ("app-comment-direct-ok", baseReq),
      ("app-close-own-issue-ok", { baseReq with action := .setIssueState, isSelfAuthoredIssue := true, isPullRequest := false }),
      ("app-close-other-issue-needs-confirm", { baseReq with action := .setIssueState, isSelfAuthoredIssue := false, isPullRequest := false }),
      ("app-close-pr-needs-confirm", { baseReq with action := .setIssueState, isSelfAuthoredIssue := true, isPullRequest := true }),
      ("app-review-needs-confirm", { baseReq with action := .submitReview }),
      ("app-review-confirmed-ok", { baseReq with action := .submitReview, ticket := some goodTicket }),
      ("app-review-head-drifted", { baseReq with action := .submitReview, liveHeadSha := some "def9999", ticket := some goodTicket }),
      ("app-review-digest-drifted", { baseReq with action := .submitReview, digest := 2002, ticket := some goodTicket }),
      ("app-review-consumed", { baseReq with action := .submitReview, ticket := some { goodTicket with state := .consumed } }),
      ("app-review-unknown-outcome", { baseReq with action := .submitReview, ticket := some { goodTicket with state := .unknownOutcome } }),
      ("agent-comment-needs-confirm", { baseReq with caller := .agentPropose }),
      ("agent-comment-confirmed-ok", { baseReq with caller := .agentPropose, ticket := some { goodTicket with action := .comment } }),
      ("ordinary-request-bridge-denied", { baseReq with caller := .ordinaryRequestBridge }),
      ("wrong-account-denied", { baseReq with requestAccountSubject := "999999" }) ]
  let vibeCases : List (String × Bool × Bool) :=
    [ ("gh-and-app-prefers-gh", true, true),
      ("gh-only", true, false),
      ("app-fallback-when-no-gh", false, true),
      ("neither-unavailable", false, false) ]
  (actionCases.map fun (name, req) =>
    vec "githubAction" name
      [ ("caller", strJson (callerName req.caller)),
        ("action", strJson (actionName req.action)),
        ("isSelfAuthoredIssue", boolJson req.isSelfAuthoredIssue),
        ("isPullRequest", boolJson req.isPullRequest),
        ("sameAccount", boolJson (req.requestAccountSubject == req.activeAccountSubject)),
        ("ticketState", optJson (fun t => strJson (ticketStateName t.state)) req.ticket) ]
      (strJson (actionVerdictText (admitGitHubAction req)))) ++
  (vibeCases.map fun (name, gh, app) =>
    vec "vibeSource" name
      [("ghAvailable", boolJson gh), ("githubAppAvailable", boolJson app)]
      (strJson (vibeSourceName (selectVibeSource gh app))))

def vectorFile : VectorFile :=
  { fileName := "github-app-vectors.json",
    vectors := providerVectors ++ discoveryVectors ++ deviceFlowVectors ++
               rotationVectors ++ partitionVectors ++ graphQlVectors ++
               conditionalVectors ++ pointerAndSensitivityVectors ++ actionAndVibeVectors }

end Formal.GitHubApp
