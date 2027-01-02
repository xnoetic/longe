import Formal.AppAccounts
import Formal.VectorKit

/-!
远端账户槽位与受信登录模型（R-83～R-86，D-118、D-119）的确定性回放向量。
期望值全部由 `Formal.AppAccounts` 算出。

* `canSend`：令牌接收方守卫（主刷新令牌仅发给绑定 `(issuer, clientId)`，受众令牌仅发给匹配 `audience`，四类非受信接收方永拒）；
* `echo`：响应正文与响应头令牌回显丢弃；
* `status`：最小状态暴露与未同意/未登录不可区分；
* `inject`：盲注入路径/方法/受众/同意/代次/运行态边界与不发主刷新令牌；
* `exchange`：换票主刷新令牌与 `clientId` 绑定；
* `lifecycle`：单应用撤权、卸载与最后一款卸载清理、换钥、同 `issuer` 不同 `clientId` 退出隔离，以及 `invalid_target`/`invalid_scope`/`invalid_grant`/`networkError` 错误分流序列。
-/
namespace Formal.AppAccounts

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def strs (xs : List String) : String := listJson strJson xs

def tripleJson (t : AccountTriple) : String :=
  objJson [("profile", strJson t.profile), ("issuer", strJson t.issuer), ("clientId", strJson t.clientId)]

def masterJson (m : MasterCred) : String :=
  objJson [("triple", tripleJson m.triple), ("refreshToken", strJson m.refreshToken),
           ("displayName", strJson m.displayName),
           ("approvedAudiences", strs m.approvedAudiences),
           ("approvedScopes", strs m.approvedScopes)]

def accessJson (a : ScopedAccessToken) : String :=
  objJson [("triple", tripleJson a.triple), ("appId", strJson a.appId), ("slotId", strJson a.slotId),
           ("audience", strJson a.audience), ("scopes", strs a.scopes), ("value", strJson a.value)]

def consentJson (c : AppConsent) : String :=
  objJson [("appId", strJson c.appId), ("keyFp", strJson c.keyFp), ("slotId", strJson c.slotId),
           ("triple", tripleJson c.triple), ("destinationId", strJson c.destinationId),
           ("audience", strJson c.audience), ("scopes", strs c.scopes),
           ("paths", strs c.paths), ("methods", strs c.methods)]

def recipientJson : Recipient → String
  | .appPage => objJson [("kind", strJson "appPage")]
  | .appWorker => objJson [("kind", strJson "appWorker")]
  | .agent => objJson [("kind", strJson "agent")]
  | .logOrExport => objJson [("kind", strJson "logOrExport")]
  | .issuerEndpoint iss cid => objJson [("kind", strJson "issuer"), ("issuer", strJson iss), ("clientId", strJson cid)]
  | .businessDestination orig => objJson [("kind", strJson "business"), ("origin", strJson orig)]

def outboundJson : OutboundToken → String
  | .none => objJson [("kind", strJson "none")]
  | .refresh t v => objJson [("kind", strJson "refresh"), ("triple", tripleJson t), ("value", strJson v)]
  | .access a => objJson [("kind", strJson "access"), ("token", accessJson a)]

def outboundText : OutboundToken → String
  | .none => "none"
  | .refresh t v => "refresh:" ++ t.clientId ++ ":" ++ v
  | .access a => "access:" ++ a.audience ++ ":" ++ a.value

def echoText : EchoVerdict → String
  | .deliver s => s!"deliver:{s}"
  | .refused c => c

def statusJson (m : MinStatus) : String :=
  objJson [("available", boolJson m.available),
           ("displayName", match m.displayName with | some n => strJson n | none => "null"),
           ("scopes", strs m.scopes)]

def errName : ExchangeError → String
  | .invalidTarget => "invalid_target"
  | .invalidScope => "invalid_scope"
  | .invalidGrant => "invalid_grant"
  | .networkError => "network_error"

def tripleA : AccountTriple := ⟨"prof-1", "https://id.example.com", "client-a"⟩
def tripleB : AccountTriple := ⟨"prof-1", "https://id.example.com", "client-b"⟩

def masterA : MasterCred :=
  ⟨tripleA, "rt-secret-a", "Reader One", ["https://svc-a.example", "https://svc-b.example"], ["profile", "books:read", "books:write"]⟩
def masterB : MasterCred :=
  ⟨tripleB, "rt-secret-b", "Reader Two", ["https://svc-a.example"], ["books:read"]⟩

def consentApp1A : AppConsent :=
  ⟨"app.one", "fp1", "main", tripleA, "svcA", "https://svc-a.example", ["profile", "books:read"], ["/open/v1/books/"], ["GET"]⟩
def consentApp2B : AppConsent :=
  ⟨"app.two", "fp2", "main", tripleA, "svcB", "https://svc-b.example", ["books:write"], ["/open/v1/works/"], ["POST"]⟩
def consentApp3ClientB : AppConsent :=
  ⟨"app.three", "fp3", "main", tripleB, "svcA", "https://svc-a.example", ["books:read"], ["/open/v1/books/"], ["GET"]⟩

def tokApp1A : ScopedAccessToken :=
  ⟨tripleA, "app.one", "main", "https://svc-a.example", ["profile", "books:read"], "at-app1-a"⟩
def tokApp2B : ScopedAccessToken :=
  ⟨tripleA, "app.two", "main", "https://svc-b.example", ["books:write"], "at-app2-b"⟩
def tokApp3ClientB : ScopedAccessToken :=
  ⟨tripleB, "app.three", "main", "https://svc-a.example", ["books:read"], "at-app3-b"⟩

def fullState : AccountState :=
  ⟨[masterA, masterB], [consentApp1A, consentApp2B, consentApp3ClientB], [tokApp1A, tokApp2B, tokApp3ClientB]⟩

def canSendVectors : List String :=
  let cases : List (String × Recipient × OutboundToken) :=
    [ ("none-to-page", .appPage, .none),
      ("refresh-to-page-denied", .appPage, .refresh tripleA "rt-secret-a"),
      ("refresh-to-worker-denied", .appWorker, .refresh tripleA "rt-secret-a"),
      ("refresh-to-agent-denied", .agent, .refresh tripleA "rt-secret-a"),
      ("refresh-to-log-denied", .logOrExport, .refresh tripleA "rt-secret-a"),
      ("refresh-to-business-denied", .businessDestination "https://svc-a.example", .refresh tripleA "rt-secret-a"),
      ("refresh-to-wrong-issuer-denied", .issuerEndpoint "https://evil.example" "client-a", .refresh tripleA "rt-secret-a"),
      ("refresh-to-wrong-client-denied", .issuerEndpoint "https://id.example.com" "client-b", .refresh tripleA "rt-secret-a"),
      ("refresh-to-bound-issuer-ok", .issuerEndpoint "https://id.example.com" "client-a", .refresh tripleA "rt-secret-a"),
      ("access-to-page-denied", .appPage, .access tokApp1A),
      ("access-to-worker-denied", .appWorker, .access tokApp1A),
      ("access-to-agent-denied", .agent, .access tokApp1A),
      ("access-to-log-denied", .logOrExport, .access tokApp1A),
      ("access-to-issuer-denied", .issuerEndpoint "https://id.example.com" "client-a", .access tokApp1A),
      ("access-to-wrong-aud-denied", .businessDestination "https://svc-b.example", .access tokApp1A),
      ("access-to-matching-aud-ok", .businessDestination "https://svc-a.example", .access tokApp1A) ]
  cases.map fun (name, r, tok) =>
    vec "canSend" name [("recipient", recipientJson r), ("token", outboundJson tok)]
      (boolJson (canSendToken r tok))

def echoVectors : List String :=
  let cases : List (String × Nat × Bool × Bool) :=
    [ ("clean-200", 200, false, false),
      ("leaked-access", 200, true, false),
      ("leaked-refresh", 200, false, true),
      ("leaked-both", 200, true, true) ]
  cases.map fun (name, st, hasA, hasR) =>
    vec "echo" name [("status", natJson st), ("containsAccess", boolJson hasA), ("containsRefresh", boolJson hasR)]
      (strJson (echoText (deliverCheckedResponse st hasA hasR)))

def statusVectors : List String :=
  let noMasterState : AccountState := ⟨[], [consentApp1A], []⟩
  let cases : List (String × AccountState × String × String × String) :=
    [ ("consented-with-profile", fullState, "app.one", "fp1", "main"),
      ("consented-without-profile", fullState, "app.two", "fp2", "main"),
      ("unconsented-while-logged-in", fullState, "app.spoof", "fp9", "main"),
      ("unconsented-while-logged-out", noMasterState, "app.spoof", "fp9", "main"),
      ("consented-wrong-keyfp", fullState, "app.one", "fp-rotated", "main"),
      ("consented-but-signed-out", noMasterState, "app.one", "fp1", "main") ]
  cases.map fun (name, st, appId, fp, slot) =>
    vec "status" name
      [("masters", listJson masterJson st.masters),
       ("consents", listJson consentJson st.consents),
       ("appId", strJson appId), ("keyFp", strJson fp), ("slotId", strJson slot)]
      (statusJson (statusForApp st appId fp slot))

def injectVectors : List String :=
  let cases : List (String × String × String × Bool × Bool × String × String × String × String × String) :=
    [ ("ok-app1-svcA", "app.one", "fp1", true, true, "main", "svcA", "https://svc-a.example", "/open/v1/books/1", "GET"),
      ("ok-app2-svcB", "app.two", "fp2", true, true, "main", "svcB", "https://svc-b.example", "/open/v1/works/pub", "POST"),
      ("readonly-app-write-method-denied", "app.one", "fp1", true, true, "main", "svcA", "https://svc-a.example", "/open/v1/books/1", "POST"),
      ("readonly-app-write-path-denied", "app.one", "fp1", true, true, "main", "svcA", "https://svc-a.example", "/open/v1/works/1", "GET"),
      ("path-traversal-denied", "app.one", "fp1", true, true, "main", "svcA", "https://svc-a.example", "/open/v1/books/../admin", "GET"),
      ("wrong-dest-origin-aud-denied", "app.one", "fp1", true, true, "main", "svcA", "https://svc-b.example", "/open/v1/books/1", "GET"),
      ("wrong-dest-id-denied", "app.one", "fp1", true, true, "main", "svcB", "https://svc-a.example", "/open/v1/books/1", "GET"),
      ("unconsented-spoof-denied", "app.spoof", "fp9", true, true, "main", "svcA", "https://svc-a.example", "/open/v1/books/1", "GET"),
      ("rotated-keyfp-denied", "app.one", "fp-new", true, true, "main", "svcA", "https://svc-a.example", "/open/v1/books/1", "GET"),
      ("inactive-app-denied", "app.one", "fp1", false, true, "main", "svcA", "https://svc-a.example", "/open/v1/books/1", "GET"),
      ("stale-gen-denied", "app.one", "fp1", true, false, "main", "svcA", "https://svc-a.example", "/open/v1/books/1", "GET") ]
  cases.map fun (name, appId, fp, active, genOk, slot, destId, orig, path, meth) =>
    vec "inject" name
      [("masters", listJson masterJson fullState.masters),
       ("consents", listJson consentJson fullState.consents),
       ("accessCache", listJson accessJson fullState.accessCache),
       ("appId", strJson appId), ("keyFp", strJson fp),
       ("appActive", boolJson active), ("genMatch", boolJson genOk),
       ("slotId", strJson slot), ("destId", strJson destId), ("destOrigin", strJson orig),
       ("rawPath", strJson path), ("method", strJson meth)]
      (strJson (outboundText (selectInjection fullState appId fp active genOk slot destId orig path meth)))

def exchangeVectors : List String :=
  let cases : List (String × AccountTriple × String × String) :=
    [ ("ok-client-a", tripleA, "https://id.example.com", "client-a"),
      ("ok-client-b", tripleB, "https://id.example.com", "client-b"),
      ("wrong-client-id-refused", tripleA, "https://id.example.com", "client-b"),
      ("wrong-issuer-refused", tripleA, "https://evil.example", "client-a"),
      ("missing-triple-refused", ⟨"prof-1", "https://id.example.com", "client-c"⟩, "https://id.example.com", "client-c") ]
  cases.map fun (name, t, iss, cid) =>
    vec "exchange" name
      [("masters", listJson masterJson fullState.masters),
       ("triple", tripleJson t), ("targetIssuer", strJson iss), ("requestedClientId", strJson cid)]
      (strJson (outboundText (selectExchange fullState t iss cid)))

def eventJson : AccountEvent → String
  | .signIn m => objJson [("event", strJson "signIn"), ("master", masterJson m)]
  | .grantConsent c => objJson [("event", strJson "grantConsent"), ("consent", consentJson c)]
  | .cacheAccess a => objJson [("event", strJson "cacheAccess"), ("token", accessJson a)]
  | .revokeApp a s => objJson [("event", strJson "revokeApp"), ("appId", strJson a), ("slotId", strJson s)]
  | .uninstallApp a rem => objJson [("event", strJson "uninstallApp"), ("appId", strJson a), ("remainingTriples", listJson tripleJson rem)]
  | .rotateAppKey a => objJson [("event", strJson "rotateAppKey"), ("appId", strJson a)]
  | .signOutTriple t => objJson [("event", strJson "signOutTriple"), ("triple", tripleJson t)]
  | .exchangeFailed t e => objJson [("event", strJson "exchangeFailed"), ("triple", tripleJson t), ("error", strJson (errName e))]

def lifecycleVectors : List String :=
  let seqs : List (String × List AccountEvent) :=
    [ ("revoke-one-keeps-sibling", [.revokeApp "app.one" "main"]),
      ("rotate-one-keeps-sibling", [.rotateAppKey "app.one"]),
      ("uninstall-one-keeps-master-and-sibling", [.uninstallApp "app.one" [tripleA, tripleB]]),
      ("uninstall-last-clears-master", [.uninstallApp "app.one" [tripleB], .uninstallApp "app.two" [tripleB]]),
      ("signout-client-a-keeps-client-b", [.signOutTriple tripleA]),
      ("invalid-target-keeps-master", [.exchangeFailed tripleA .invalidTarget]),
      ("invalid-scope-keeps-master", [.exchangeFailed tripleA .invalidScope]),
      ("network-error-keeps-master", [.exchangeFailed tripleA .networkError]),
      ("invalid-grant-signs-out-triple-a-keeps-b", [.exchangeFailed tripleA .invalidGrant]) ]
  seqs.map fun (name, evs) =>
    let (finalSt, outs) := run fullState evs
    let probe1 := outboundText (selectInjection finalSt "app.one" "fp1" true true "main" "svcA" "https://svc-a.example" "/open/v1/books/1" "GET")
    let probe2 := outboundText (selectInjection finalSt "app.two" "fp2" true true "main" "svcB" "https://svc-b.example" "/open/v1/works/pub" "POST")
    let probe3 := outboundText (selectInjection finalSt "app.three" "fp3" true true "main" "svcA" "https://svc-a.example" "/open/v1/books/1" "GET")
    let expected := objJson
      [("outcomes", strs outs),
       ("masterA", boolJson (hasMaster finalSt tripleA)),
       ("masterB", boolJson (hasMaster finalSt tripleB)),
       ("app1Inject", strJson probe1),
       ("app2Inject", strJson probe2),
       ("app3Inject", strJson probe3)]
    vec "lifecycle" name
      [("masters", listJson masterJson fullState.masters),
       ("consents", listJson consentJson fullState.consents),
       ("accessCache", listJson accessJson fullState.accessCache),
       ("events", listJson eventJson evs)]
      expected

def accountSelectionVectors : List String :=
  let cases : List (String × String × String × Bool) :=
    [ ("switch", "a", "b", true), ("stay", "a", "a", true),
      ("rejected", "a", "b", false), ("removed", "a", "c", true),
      ("signed-out", "", "b", false), ("resume", "", "b", true) ]
  let saved := ["a", "b"]
  cases.map fun (name, active, target, verified) =>
    vec "selectAccount" name
      [("active", strJson active), ("target", strJson target), ("saved", strs saved), ("verified", boolJson verified)]
      (strJson (selectedAccount active target saved verified))

def vectorFile : VectorFile :=
  { fileName := "app-accounts-vectors.json"
    vectors := canSendVectors ++ echoVectors ++ statusVectors ++ injectVectors ++ exchangeVectors ++ lifecycleVectors ++ accountSelectionVectors }

end Formal.AppAccounts
