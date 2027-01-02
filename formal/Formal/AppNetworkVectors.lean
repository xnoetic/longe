import Formal.AppNetwork
import Formal.VectorKit

/-!
应用联网与宿主代发模型（R-79～R-81）的确定性回放向量。期望值全部由 `Formal.AppNetwork` 算出。

* `admit`：请求准入白名单、路径规范化与穿越变体、方法、体量上限、限流、工作进程/试运行与代次；
* `transport`：单次路由（回环永不经代理）、直连 IP 核对、代理失败不降级直连、证书校验；
* `response`：重定向永不跟、1 MiB 响应上限、媒体类型、超时与封闭响应头过滤；
* `lifecycle`：停用/修复/卸载/待决/换代次/关页对在途请求的取消与迟到响应丢弃序列。
-/
namespace Formal.AppNetwork

open Formal.Admission

def appStateName : AppRunState → String
  | .active => "active"
  | .disabled => "disabled"
  | .repair => "repair"
  | .removed => "removed"
  | .pending => "pending"

def routeName : RouteKind → String
  | .direct => "direct"
  | .proxy => "proxy"

def ipClassName : IpClass → String
  | .publicIp => "public"
  | .tunFakeIp => "tunFakeIp"
  | .loopbackIp => "loopback"
  | .privateIp => "private"
  | .linkLocalIp => "linkLocal"
  | .reservedIp => "reserved"

def admitText : AdmitVerdict → String
  | .allow d => "allow:" ++ d.id
  | .reject e => e.code

def transportText : TransportVerdict → String
  | .sendDirect => "direct"
  | .sendViaProxy => "proxy"
  | .reject e => e.code

def responseText : ResponseVerdict → String
  | .deliver s => s!"deliver:{s}"
  | .reject e => e.code

def outcomeText : StepOutcome → String
  | .started id => s!"started:{id}"
  | .rejected e => s!"rejected:{e.code}"
  | .cancelledAll => "cancelledAll"
  | .closedOne id => s!"closedOne:{id}"
  | .delivered id s => s!"delivered:{id}:{s}"
  | .dropped id e => s!"dropped:{id}:{e.code}"

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def confirmRuleJson (r : ConfirmRule) : String :=
  objJson [("path", strJson r.path), ("methods", listJson strJson r.methods)]

def destJson (d : NetworkDest) : String :=
  objJson [("id", strJson d.id), ("origin", strJson d.origin),
           ("paths", listJson strJson d.paths), ("methods", listJson strJson d.methods),
           ("requiresConfirmation", listJson confirmRuleJson d.requiresConfirmation),
           ("confirmNotice", listJson strJson d.confirmNotice)]

def defaultLimits : NetLimits := {}

def dengxiaDest : NetworkDest :=
  { id := "dengxia", origin := "https://dengxia.ai", paths := ["/open/v1/", "/health"], methods := ["GET", "POST"] }

def guardedPublishDest : NetworkDest :=
  { id := "publish-dx", origin := "https://dengxia.ai", paths := ["/open/v1/works"], methods := ["GET", "POST", "PUT"],
    requiresConfirmation :=
      [⟨"/open/v1/works", ["POST", "PUT"]⟩,
       ⟨"/open/v1/works/*/versions/*/publish", ["POST"]⟩,
       ⟨"/open/v1/works/*/groups", ["PUT"]⟩,
       ⟨"/open/v1/works/*/withdraw", ["POST"]⟩] }

def loopbackDest : NetworkDest :=
  { id := "mock", origin := "http://127.0.0.1:17399", paths := ["/open/v1/"], methods := ["GET", "POST"] }

def loopbackTlsDest : NetworkDest :=
  { id := "mock-tls", origin := "https://localhost:18443", paths := ["/open/v1/"], methods := ["GET"] }

def baseReq : RequestCheck :=
  { appState := .active, appGen := 3, callerGen := 3, isWorker := false, isTrial := false,
    signer := .localKey, allowedLoopback := ["http://127.0.0.1:17399"],
    manifest := [dengxiaDest, loopbackDest, guardedPublishDest], recentCount := 0,
    destId := "dengxia", rawPath := "/open/v1/books", method := "GET", bodyBytes := 0 }

def admitCases : List (String × RequestCheck) :=
  [ ("ok-get", baseReq),
    ("ok-post-1mib", { baseReq with method := "POST", bodyBytes := 1048576 }),
    ("ok-exact-segment", { baseReq with rawPath := "/health" }),
    ("ok-sub-segment", { baseReq with rawPath := "/health/live" }),
    ("ok-percent-utf8", { baseReq with rawPath := "/open/v1/books/%E7%B4%A0%E9%97%AE" }),
    ("ok-loopback-allowed", { baseReq with destId := "mock", rawPath := "/open/v1/ping" }),
    ("worker-denied", { baseReq with isWorker := true }),
    ("trial-denied", { baseReq with isTrial := true }),
    ("disabled-cancelled", { baseReq with appState := .disabled }),
    ("repair-cancelled", { baseReq with appState := .repair }),
    ("removed-cancelled", { baseReq with appState := .removed }),
    ("pending-cancelled", { baseReq with appState := .pending }),
    ("stale-gen-cancelled", { baseReq with callerGen := 2 }),
    ("empty-manifest", { baseReq with manifest := [] }),
    ("undeclared-dest", { baseReq with destId := "other" }),
    ("loopback-other-port", { baseReq with destId := "mock", allowedLoopback := ["http://127.0.0.1:17398"] }),
    ("loopback-unknown", { baseReq with destId := "mock", signer := .unknown }),
    ("loopback-bundled", { baseReq with destId := "mock", signer := .bundled }),
    ("loopback-unlisted", { baseReq with destId := "mock", allowedLoopback := [] }),
    ("path-outside-prefix", { baseReq with rawPath := "/admin/secret" }),
    ("path-segment-boundary", { baseReq with rawPath := "/healthcheck" }),
    ("path-missing-trailing-slash", { baseReq with rawPath := "/open/v1" }),
    ("path-dotdot", { baseReq with rawPath := "/open/v1/../admin" }),
    ("path-dot", { baseReq with rawPath := "/open/v1/./books" }),
    ("path-double-slash", { baseReq with rawPath := "/open/v1//books" }),
    ("path-encoded-slash-lower", { baseReq with rawPath := "/open/v1/%2fadmin" }),
    ("path-encoded-slash-upper", { baseReq with rawPath := "/open/v1/%2Fadmin" }),
    ("path-backslash", { baseReq with rawPath := "/open/v1\\admin" }),
    ("path-encoded-backslash-lower", { baseReq with rawPath := "/open/v1/%5cadmin" }),
    ("path-encoded-backslash-upper", { baseReq with rawPath := "/open/v1/%5Cadmin" }),
    ("path-encoded-dotdot", { baseReq with rawPath := "/open/v1/%2e%2e/admin" }),
    ("path-encoded-dot-upper", { baseReq with rawPath := "/open/v1/%2E%2E/admin" }),
    ("path-null-escape", { baseReq with rawPath := "/open/v1/books%00.txt" }),
    ("path-incomplete-escape", { baseReq with rawPath := "/open/v1/books%2" }),
    ("path-query-injected", { baseReq with rawPath := "/open/v1/books?a=1" }),
    ("path-fragment-injected", { baseReq with rawPath := "/open/v1/books#top" }),
    ("path-no-leading-slash", { baseReq with rawPath := "open/v1/books" }),
    ("path-space", { baseReq with rawPath := "/open/v1/my book" }),
    ("method-delete-refused", { baseReq with method := "DELETE" }),
    ("method-lowercase-refused", { baseReq with method := "get" }),
    ("body-over-1mib", { baseReq with method := "POST", bodyBytes := 1048577 }),
    ("rate-at-59-ok", { baseReq with recentCount := 59 }),
    ("rate-at-60-limited", { baseReq with recentCount := 60 }),
    ("confirm-get-groups-ok", { baseReq with destId := "publish-dx", rawPath := "/open/v1/works/groups", method := "GET" }),
    ("confirm-submit-refused", { baseReq with destId := "publish-dx", rawPath := "/open/v1/works", method := "POST" }),
    ("confirm-publish-refused", { baseReq with destId := "publish-dx", rawPath := "/open/v1/works/w12345678901/versions/1/publish", method := "POST" }),
    ("confirm-groups-refused", { baseReq with destId := "publish-dx", rawPath := "/open/v1/works/w12345678901/groups", method := "PUT" }),
    ("confirm-withdraw-refused", { baseReq with destId := "publish-dx", rawPath := "/open/v1/works/w12345678901/withdraw", method := "POST" }) ]

def admitVectors : List String :=
  admitCases.map fun (name, r) =>
    vec "admit" name
      [("appState", strJson (appStateName r.appState)),
       ("appGen", natJson r.appGen), ("callerGen", natJson r.callerGen),
       ("isWorker", boolJson r.isWorker), ("isTrial", boolJson r.isTrial),
       ("signer", strJson (match r.signer with | .bundled => "bundled" | .localKey => "local" | .unknown => "unknown")),
       ("allowedLoopback", listJson strJson r.allowedLoopback),
       ("manifest", listJson destJson r.manifest),
       ("recentCount", natJson r.recentCount),
       ("destId", strJson r.destId), ("rawPath", strJson r.rawPath),
       ("method", strJson r.method), ("bodyBytes", natJson r.bodyBytes)]
      (strJson (admitText (admitRequest defaultLimits r)))

def transportCases : List (String × NetworkDest × Bool × List IpClass × Bool × Bool) :=
  [ ("https-direct-public-ok", dengxiaDest, false, [.publicIp], false, true),
    ("https-direct-multi-public-ok", dengxiaDest, false, [.publicIp, .publicIp], false, true),
    ("https-direct-tun-fakeip-ok", dengxiaDest, false, [.tunFakeIp], false, true),
    ("https-direct-dualstack-tun-fakeip-ok", dengxiaDest, false, [.tunFakeIp, .tunFakeIp], false, true),
    ("https-direct-public-and-tun-fakeip-ok", dengxiaDest, false, [.publicIp, .tunFakeIp], false, true),
    ("https-direct-tun-fakeip-mixed-private-refused", dengxiaDest, false, [.tunFakeIp, .privateIp], false, true),
    ("https-direct-tun-fakeip-mixed-reserved-refused", dengxiaDest, false, [.tunFakeIp, .reservedIp], false, true),
    ("https-direct-tun-fakeip-bad-cert", dengxiaDest, false, [.tunFakeIp], false, false),
    ("https-direct-empty-dns", dengxiaDest, false, [], false, true),
    ("https-direct-loopback-refused", dengxiaDest, false, [.loopbackIp], false, true),
    ("https-direct-private-refused", dengxiaDest, false, [.privateIp], false, true),
    ("https-direct-linklocal-refused", dengxiaDest, false, [.linkLocalIp], false, true),
    ("https-direct-reserved-refused", dengxiaDest, false, [.reservedIp], false, true),
    ("https-direct-mixed-private-refused", dengxiaDest, false, [.publicIp, .privateIp], false, true),
    ("https-direct-bad-cert", dengxiaDest, false, [.publicIp], false, false),
    ("https-proxy-ok", dengxiaDest, true, [], true, true),
    ("https-proxy-down-no-downgrade", dengxiaDest, true, [.publicIp], false, true),
    ("https-proxy-bad-cert", dengxiaDest, true, [], true, false),
    ("loopback-http-ignores-proxy", loopbackDest, true, [.loopbackIp], false, false),
    ("loopback-http-nonloopback-ip-refused", loopbackDest, false, [.privateIp], false, false),
    ("loopback-http-tun-fakeip-refused", loopbackDest, false, [.tunFakeIp], false, false),
    ("loopback-tls-valid-cert", loopbackTlsDest, true, [.loopbackIp], false, true),
    ("loopback-tls-bad-cert", loopbackTlsDest, true, [.loopbackIp], false, false),
    ("loopback-tls-tun-fakeip-refused", loopbackTlsDest, false, [.tunFakeIp], false, true) ]

def transportVectors : List String :=
  transportCases.map fun (name, dest, sysProxy, ips, proxyOk, certOk) =>
    let route := selectRoute dest sysProxy
    vec "transport" name
      [("dest", destJson dest), ("systemProxy", boolJson sysProxy),
       ("resolvedIps", listJson (strJson ∘ ipClassName) ips),
       ("proxyAvailable", boolJson proxyOk), ("certValid", boolJson certOk)]
      (strJson (routeName route ++ ":" ++ transportText (checkTransport dest route ips proxyOk certOk)))

def responseCases : List (String × Nat × Bool × String × Nat × Bool) :=
  [ ("ok-json", 200, false, "application/json", 512, false),
    ("ok-problem-json", 400, false, "application/problem+json", 128, false),
    ("ok-text-plain", 200, false, "text/plain", 1048576, false),
    ("ok-text-html", 200, false, "text/html", 4096, false),
    ("ok-204-empty", 204, false, "", 0, false),
    ("redirect-301", 301, true, "text/plain", 0, false),
    ("redirect-302-no-loc", 302, false, "text/plain", 0, false),
    ("redirect-303", 303, true, "text/plain", 0, false),
    ("redirect-307", 307, true, "application/json", 0, false),
    ("redirect-308", 308, true, "application/json", 0, false),
    ("redirect-399-with-loc", 399, true, "text/plain", 0, false),
    ("ok-304-no-loc", 304, false, "application/json", 0, false),
    ("body-over-1mib", 200, false, "application/json", 1048577, false),
    ("binary-refused", 200, false, "application/octet-stream", 100, false),
    ("image-refused", 200, false, "image/png", 100, false),
    ("js-refused", 200, false, "application/javascript", 100, false),
    ("timeout-wins", 200, false, "application/json", 10, true) ]

def responseVectors : List String :=
  responseCases.map fun (name, st, loc, ct, bytes, tout) =>
    vec "response" name
      [("status", natJson st), ("hasLocation", boolJson loc),
       ("mediaType", strJson ct), ("bodyBytes", natJson bytes), ("timedOut", boolJson tout)]
      (strJson (responseText (evaluateResponse defaultLimits st loc ct bytes tout)))

def headerVectors : List String :=
  let cases : List (String × List (String × String)) :=
    [ ("strips-cookies-and-custom",
        [("content-type", "application/json"), ("set-cookie", "sid=secret"), ("set-cookie2", "a=b"),
         ("x-powered-by", "nginx"), ("etag", "\"v1\""), ("location", "https://evil.example"),
         ("x-request-id", "req-1")]),
      ("keeps-all-closed",
        [("content-type", "text/plain"), ("content-length", "42"), ("cache-control", "no-cache"),
         ("last-modified", "Mon"), ("retry-after", "5"), ("date", "Sun")]),
      ("empty", []) ]
  cases.map fun (name, hs) =>
    let pairJson (p : String × String) := objJson [("name", strJson p.1), ("value", strJson p.2)]
    vec "headers" name
      [("headers", listJson pairJson hs)]
      (listJson strJson ((filterResponseHeaders hs).map (·.1)))

def eventJson : NetEvent → String
  | .start id g w t ok d =>
    objJson [("event", strJson "start"), ("reqId", natJson id), ("callerGen", natJson g),
             ("isWorker", boolJson w), ("isTrial", boolJson t), ("policyOk", boolJson ok), ("destId", strJson d)]
  | .disable => objJson [("event", strJson "disable")]
  | .enterRepair => objJson [("event", strJson "enterRepair")]
  | .uninstall => objJson [("event", strJson "uninstall")]
  | .beginPending => objJson [("event", strJson "beginPending")]
  | .changeGeneration => objJson [("event", strJson "changeGeneration")]
  | .closePage id => objJson [("event", strJson "closePage"), ("reqId", natJson id)]
  | .complete id st loc ct b tout =>
    objJson [("event", strJson "complete"), ("reqId", natJson id), ("status", natJson st),
             ("hasLocation", boolJson loc), ("mediaType", strJson ct), ("bodyBytes", natJson b), ("timedOut", boolJson tout)]

def lifecycleSequences : List (String × NetState × List NetEvent) :=
  let active1 : NetState := ⟨.active, 1, []⟩
  [ ("normal-roundtrip", active1,
      [.start 1 1 false false true "dengxia", .complete 1 200 false "application/json" 64 false]),
    ("disable-drops-late-and-blocks-new", active1,
      [.start 1 1 false false true "dengxia", .disable,
       .complete 1 200 false "application/json" 64 false,
       .start 2 1 false false true "dengxia"]),
    ("repair-drops-late", active1,
      [.start 1 1 false false true "dengxia", .enterRepair,
       .complete 1 200 false "application/json" 64 false]),
    ("uninstall-drops-late", active1,
      [.start 1 1 false false true "dengxia", .uninstall,
       .complete 1 200 false "application/json" 64 false]),
    ("pending-drops-late", active1,
      [.start 1 1 false false true "dengxia", .beginPending,
       .complete 1 200 false "application/json" 64 false]),
    ("generation-change-drops-old-allows-new", active1,
      [.start 1 1 false false true "dengxia", .changeGeneration,
       .complete 1 200 false "application/json" 64 false,
       .start 2 1 false false true "dengxia",
       .start 3 2 false false true "dengxia",
       .complete 3 200 false "application/json" 64 false]),
    ("close-page-cancels-only-that-request", active1,
      [.start 1 1 false false true "dengxia", .start 2 1 false false true "dengxia",
       .closePage 1,
       .complete 1 200 false "application/json" 64 false,
       .complete 2 200 false "application/json" 64 false]),
    ("redirect-on-complete-dropped", active1,
      [.start 1 1 false false true "dengxia",
       .complete 1 302 true "text/plain" 0 false]),
    ("worker-rejected-in-sequence", active1,
      [.start 1 1 true false true "dengxia",
       .complete 1 200 false "application/json" 64 false]) ]

def lifecycleVectors : List String :=
  lifecycleSequences.map fun (name, init, evs) =>
    let (_, outs) := run defaultLimits init evs
    vec "lifecycle" name
      [("appState", strJson (appStateName init.appState)),
       ("currentGen", natJson init.currentGen),
       ("events", listJson eventJson evs)]
      (listJson strJson (outs.map outcomeText))

def vectorFile : VectorFile :=
  { fileName := "app-network-vectors.json"
    vectors := admitVectors ++ transportVectors ++ responseVectors ++ headerVectors ++ lifecycleVectors }

end Formal.AppNetwork
