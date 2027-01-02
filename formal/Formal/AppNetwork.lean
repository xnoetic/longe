import Formal.Admission

/-!
Longe Host · M15-3 应用联网与宿主代发（R-79～R-81，#330）。先于实现写成，照语义包写。

核心待证性质：
1. 不在白名单里的来源、路径前缀、方法永远发不出去（含工作进程、试运行、路径穿越及编码变体、超限与限流）；
2. 重定向永远不跟（300/301/302/303/305/307/308 或带 Location 的 3xx 一律拒绝）；
3. 单次路由与传输边界（回环永不经代理；代理失败绝不降级直连；直连非公网永不建连；无效证书永不交付；响应头永不含 Set-Cookie）；
4. 应用没在运行、或代次变了，没有请求发出、没有响应交付（停用/修复/卸载/待决/换代次立即取消全部在途请求，迟到响应一律丢弃）。

实现到模型的映射表（实现名在 `host/Longe.Core/AppNetworkPolicy.cs`）：
  NetLimits         → AppNetworkLimits（默认请求/响应各 1 MiB、每分钟 60 次）
  admitRequest      → AppNetworkPolicy.AdmitRequest
  selectRoute       → AppNetworkPolicy.SelectRoute
  checkTransport    → AppNetworkPolicy.CheckTransport
  evaluateResponse  → AppNetworkPolicy.EvaluateResponse
  filterResponseHeaders → AppNetworkPolicy.FilterResponseHeaders
  step / run        → AppNetworkMachine.Step（及 ApplicationCenter 生命周期取消与交付复核）
-/
namespace Formal.AppNetwork

open Formal.Admission

/-- 应用当前运行态（与 R-7 / R-81 对齐）。 -/
inductive AppRunState where
  | active | disabled | repair | removed | pending
  deriving DecidableEq, Repr

/-- 单次请求的路由决策：直连或系统代理（R-80）。 -/
inductive RouteKind where
  | direct | proxy
  deriving DecidableEq, Repr

/-- DNS 解析出的单个 IP 类别（R-80）。`tunFakeIp` 仅指经本机活跃虚拟 TUN 隧道路由的透明代理 Fake-IP。 -/
inductive IpClass where
  | publicIp | tunFakeIp | loopbackIp | privateIp | linkLocalIp | reservedIp
  deriving DecidableEq, Repr

/-- R-80：非回环 HTTPS 直连允许的解析地址类别（公网地址，或经本机活跃虚拟 TUN 路由的透明代理 Fake-IP）。 -/
def isDirectHttpsAdmittedIp : IpClass → Bool
  | .publicIp => true
  | .tunFakeIp => true
  | _ => false

/-- 稳定拒绝代码（与 `contracts/errors.json` 对应）。 -/
inductive NetError where
  | denied
  | destinationUndeclared
  | pathRefused
  | methodRefused
  | confirmationRequired
  | requestTooLarge
  | rateLimited
  | addressRefused
  | proxyFailed
  | certInvalid
  | redirectRefused
  | responseTooLarge
  | contentTypeRefused
  | timeout
  | cancelled
  deriving DecidableEq, Repr

def NetError.code : NetError → String
  | .denied => "DENIED"
  | .destinationUndeclared => "NETWORK_DESTINATION_UNDECLARED"
  | .pathRefused => "NETWORK_PATH_REFUSED"
  | .methodRefused => "NETWORK_METHOD_REFUSED"
  | .confirmationRequired => "NETWORK_CONFIRMATION_REQUIRED"
  | .requestTooLarge => "NETWORK_REQUEST_TOO_LARGE"
  | .rateLimited => "NETWORK_RATE_LIMITED"
  | .addressRefused => "NETWORK_ADDRESS_REFUSED"
  | .proxyFailed => "NETWORK_PROXY_FAILED"
  | .certInvalid => "NETWORK_CERT_INVALID"
  | .redirectRefused => "NETWORK_REDIRECT_REFUSED"
  | .responseTooLarge => "NETWORK_RESPONSE_TOO_LARGE"
  | .contentTypeRefused => "NETWORK_CONTENT_TYPE_REFUSED"
  | .timeout => "NETWORK_TIMEOUT"
  | .cancelled => "NETWORK_CANCELLED"

/-- 上限参数化，默认按 #329 实测维持各 1 MiB、每分钟 60 次。 -/
structure NetLimits where
  maxRequestBytes : Nat := 1048576
  maxResponseBytes : Nat := 1048576
  maxRequestsPerMinute : Nat := 60
  deriving DecidableEq, Repr

/-- 发起请求前的纯白名单与边界校验输入。 -/
structure RequestCheck where
  appState : AppRunState
  appGen : Nat
  callerGen : Nat
  isWorker : Bool
  isTrial : Bool
  signer : Signer
  allowedLoopback : List String
  manifest : List NetworkDest
  recentCount : Nat
  destId : String
  rawPath : String
  method : String
  bodyBytes : Nat
  deriving DecidableEq, Repr

inductive AdmitVerdict where
  | allow (dest : NetworkDest)
  | reject (err : NetError)
  deriving DecidableEq, Repr

/-- R-79、R-81：请求准入判定。只有页面、运行中且代次相符、命中清单目的地/路径/方法与上限时放行。 -/
def admitRequest (limits : NetLimits) (req : RequestCheck) : AdmitVerdict :=
  if req.isWorker || req.isTrial then .reject .denied
  else if req.appState != .active || req.callerGen != req.appGen then .reject .cancelled
  else match req.manifest.find? (fun d => d.id == req.destId) with
    | none => .reject .destinationUndeclared
    | some dest =>
      if isLoopbackOrigin dest.origin && !(req.signer == .localKey && req.allowedLoopback.contains dest.origin) then
        .reject .addressRefused
      else if !(validPath 2048 req.rawPath && dest.paths.any (fun pref => pathCovers pref req.rawPath)) then
        .reject .pathRefused
      else if !(dest.methods.contains req.method) then
        .reject .methodRefused
      else if destRequiresConfirmation dest req.rawPath req.method then
        .reject .confirmationRequired
      else if req.bodyBytes > limits.maxRequestBytes then
        .reject .requestTooLarge
      else if req.recentCount ≥ limits.maxRequestsPerMinute then
        .reject .rateLimited
      else .allow dest

/-- R-80：每次请求只做一次直连或代理决策；回环目的地永不经代理。 -/
def selectRoute (dest : NetworkDest) (systemProxyConfigured : Bool) : RouteKind :=
  if isLoopbackOrigin dest.origin then .direct
  else if systemProxyConfigured then .proxy
  else .direct

inductive TransportVerdict where
  | sendDirect
  | sendViaProxy
  | reject (err : NetError)
  deriving DecidableEq, Repr

/-- R-80：按单次路由决策核对直连解析地址/证书或代理可用性/证书，代理不通绝不降级直连。 -/
def checkTransport (dest : NetworkDest) (route : RouteKind) (resolvedIps : List IpClass)
    (proxyAvailable : Bool) (certValid : Bool) : TransportVerdict :=
  let needsTls := dest.origin.startsWith "https://"
  match route with
  | .direct =>
    if isLoopbackOrigin dest.origin then
      if resolvedIps.isEmpty || !(resolvedIps.all (· == .loopbackIp)) then .reject .addressRefused
      else if needsTls && !certValid then .reject .certInvalid
      else .sendDirect
    else
      if !needsTls then .reject .addressRefused
      else if resolvedIps.isEmpty || !(resolvedIps.all isDirectHttpsAdmittedIp) then .reject .addressRefused
      else if !certValid then .reject .certInvalid
      else .sendDirect
  | .proxy =>
    if isLoopbackOrigin dest.origin || !needsTls then .reject .addressRefused
    else if !proxyAvailable then .reject .proxyFailed
    else if !certValid then .reject .certInvalid
    else .sendViaProxy

/-- R-80：重定向状态码判定（含任意带 `Location` 的 3xx）。 -/
def isRedirectStatus (status : Nat) (hasLocation : Bool) : Bool :=
  status == 300 || status == 301 || status == 302 || status == 303 ||
  status == 305 || status == 307 || status == 308 ||
  (decide (300 ≤ status && status < 400) && hasLocation)

/-- R-80：允许的响应媒体类型封闭集合（仅 JSON 与文本，以及 204 空响应）。 -/
def allowedContentType (status : Nat) (bodyBytes : Nat) (mediaType : String) : Bool :=
  (status == 204 && bodyBytes == 0) ||
  mediaType == "application/json" ||
  (mediaType.startsWith "application/" && mediaType.endsWith "+json") ||
  mediaType == "text/plain" || mediaType == "text/html" || mediaType == "text/css" ||
  mediaType == "text/csv" || mediaType == "text/markdown" || mediaType == "text/xml"

/-- R-80：封闭响应头白名单（不含 `set-cookie`、`set-cookie2`、`location` 等）。 -/
def allowedResponseHeaders : List String :=
  ["content-type", "content-length", "etag", "last-modified", "cache-control", "retry-after", "date", "x-request-id"]

def filterResponseHeaders (headers : List (String × String)) : List (String × String) :=
  headers.filter fun p => allowedResponseHeaders.contains p.1

inductive ResponseVerdict where
  | deliver (status : Nat)
  | reject (err : NetError)
  deriving DecidableEq, Repr

/-- R-80：单跳响应核验；绝不跟随重定向、严守响应体上限与媒体类型。 -/
def evaluateResponse (limits : NetLimits) (status : Nat) (hasLocation : Bool)
    (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) : ResponseVerdict :=
  if timedOut then .reject .timeout
  else if isRedirectStatus status hasLocation then .reject .redirectRefused
  else if !allowedContentType status bodyBytes mediaType then .reject .contentTypeRefused
  else if bodyBytes > limits.maxResponseBytes then .reject .responseTooLarge
  else .deliver status

/-! ## 生命周期与在途取消状态机（R-81） -/

structure InFlightReq where
  reqId : Nat
  gen : Nat
  destId : String
  deriving DecidableEq, Repr

structure NetState where
  appState : AppRunState
  currentGen : Nat
  inFlight : List InFlightReq
  deriving DecidableEq, Repr

inductive NetEvent where
  | start (reqId : Nat) (callerGen : Nat) (isWorker : Bool) (isTrial : Bool) (policyOk : Bool) (destId : String)
  | disable
  | enterRepair
  | uninstall
  | beginPending
  | changeGeneration
  | closePage (reqId : Nat)
  | complete (reqId : Nat) (status : Nat) (hasLocation : Bool) (mediaType : String) (bodyBytes : Nat) (timedOut : Bool)
  deriving DecidableEq, Repr

inductive StepOutcome where
  | started (reqId : Nat)
  | rejected (err : NetError)
  | cancelledAll
  | closedOne (reqId : Nat)
  | delivered (reqId : Nat) (status : Nat)
  | dropped (reqId : Nat) (err : NetError)
  deriving DecidableEq, Repr

def step (limits : NetLimits) (s : NetState) (ev : NetEvent) : NetState × StepOutcome :=
  match ev with
  | .start reqId callerGen isWorker isTrial policyOk destId =>
    if isWorker || isTrial then (s, .rejected .denied)
    else if s.appState != .active || callerGen != s.currentGen then (s, .rejected .cancelled)
    else if !policyOk then (s, .rejected .destinationUndeclared)
    else if s.inFlight.any (fun r => r.reqId == reqId) then (s, .rejected .denied)
    else ({ s with inFlight := s.inFlight ++ [⟨reqId, callerGen, destId⟩] }, .started reqId)
  | .disable => ({ s with appState := .disabled, inFlight := [] }, .cancelledAll)
  | .enterRepair => ({ s with appState := .repair, inFlight := [] }, .cancelledAll)
  | .uninstall => ({ s with appState := .removed, inFlight := [] }, .cancelledAll)
  | .beginPending => ({ s with appState := .pending, inFlight := [] }, .cancelledAll)
  | .changeGeneration => ({ s with appState := .active, currentGen := s.currentGen + 1, inFlight := [] }, .cancelledAll)
  | .closePage reqId => ({ s with inFlight := s.inFlight.filter (fun r => r.reqId != reqId) }, .closedOne reqId)
  | .complete reqId status hasLocation mediaType bodyBytes timedOut =>
    let rest := s.inFlight.filter (fun r => r.reqId != reqId)
    if s.appState != .active then ({ s with inFlight := rest }, .dropped reqId .cancelled)
    else match s.inFlight.find? (fun r => r.reqId == reqId) with
      | none => (s, .dropped reqId .cancelled)
      | some req =>
        if req.gen != s.currentGen then ({ s with inFlight := rest }, .dropped reqId .cancelled)
        else match evaluateResponse limits status hasLocation mediaType bodyBytes timedOut with
          | .deliver code => ({ s with inFlight := rest }, .delivered reqId code)
          | .reject err => ({ s with inFlight := rest }, .dropped reqId err)

def run (limits : NetLimits) (s : NetState) (evs : List NetEvent) : NetState × List StepOutcome :=
  evs.foldl (fun (acc, outs) ev =>
    let (next, out) := step limits acc ev
    (next, outs ++ [out])) (s, [])

/-- 不变量：每条在途请求都属于运行中的应用且绑定当前代次。 -/
def wellFormed (s : NetState) : Prop :=
  ∀ r ∈ s.inFlight, s.appState = .active ∧ r.gen = s.currentGen

/-! ## 性质证明 -/

-- R-39、R-41、R-79：工作进程永远不能发出联网请求。
theorem worker_never_admitted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (hw : req.isWorker = true) : admitRequest limits req ≠ .allow d := by
  simp [admitRequest, hw]

-- R-2、R-79：试运行页面永远不能发出联网请求。
theorem trial_never_admitted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (ht : req.isTrial = true) : admitRequest limits req ≠ .allow d := by
  simp [admitRequest, ht]

-- 一次核对请求匹配哪条清单声明，并保留本机地址的逐项授权条件。
theorem admitted_destination (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (h : admitRequest limits req = .allow d) :
    (d ∈ req.manifest ∧ d.id = req.destId) ∧
    (isLoopbackOrigin d.origin = true → req.signer = .localKey ∧ d.origin ∈ req.allowedLoopback) := by
  unfold admitRequest at h
  cases hw : (req.isWorker || req.isTrial)
  · cases ha : (req.appState != .active || req.callerGen != req.appGen)
    · cases hf : req.manifest.find? (fun x => x.id == req.destId) with
      | none => simp [hw, ha, hf] at h
      | some dest =>
        simp only [hw, ha, hf, Bool.false_eq_true, ↓reduceIte] at h
        have hmem := List.mem_of_find?_eq_some hf
        have hid : dest.id = req.destId := by
          have := List.find?_some hf
          simpa using this
        split at h
        · simp at h
        · rename_i hguard
          split at h
          · simp at h
          · split at h
            · simp at h
            · split at h
              · simp at h
              · split at h
                · simp at h
                · split at h
                  · simp at h
                  · cases h
                    refine ⟨⟨hmem, hid⟩, ?_⟩
                    intro hlb
                    simpa [hlb] using hguard
    · simp [hw, ha] at h
  · simp [hw] at h

-- R-79：放行的请求必指向清单里确切声明的目的地（来源必在清单白名单内）。
theorem admitted_origin_in_manifest (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (h : admitRequest limits req = .allow d) : d ∈ req.manifest ∧ d.id = req.destId :=
  (admitted_destination limits req d h).1

-- R-77、R-79、D-131。每次发出请求前复核本机地址，安装时获准不能代替当前允许。
theorem admitted_loopback_requires_local_allowlist (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (h : admitRequest limits req = .allow d) (hlb : isLoopbackOrigin d.origin = true) :
    req.signer = .localKey ∧ d.origin ∈ req.allowedLoopback :=
  (admitted_destination limits req d h).2 hlb

-- R-79：不在清单白名单里的目的地永远发不出去。
theorem undeclared_dest_never_admitted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (hnone : ∀ x ∈ req.manifest, x.id ≠ req.destId) : admitRequest limits req ≠ .allow d := by
  intro h
  obtain ⟨hmem, hid⟩ := admitted_origin_in_manifest limits req d h
  exact hnone d hmem hid

-- R-79：放行的请求路径必经规范化校验且命中清单前缀白名单，且方法必在白名单内。
theorem admitted_path_and_method_whitelisted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (h : admitRequest limits req = .allow d) :
    validPath 2048 req.rawPath = true ∧
    (∃ pref ∈ d.paths, pathCovers pref req.rawPath = true) ∧
    req.method ∈ d.methods := by
  unfold admitRequest at h
  cases hw : (req.isWorker || req.isTrial)
  · cases ha : (req.appState != .active || req.callerGen != req.appGen)
    · cases hf : req.manifest.find? (fun x => x.id == req.destId) with
      | none => simp [hw, ha, hf] at h
      | some dest =>
        simp only [hw, ha, hf, Bool.false_eq_true, ↓reduceIte] at h
        split at h
        · simp at h
        · split at h
          · simp at h
          · split at h
            · simp at h
            · split at h
              · simp at h
              · split at h
                · simp at h
                · split at h
                  · simp at h
                  · cases h
                    simp_all [List.contains_eq_mem]
    · simp [hw, ha] at h
  · simp [hw] at h

-- R-79：路径未通过规范化校验（如 `..`、`%2f`、`\` 等）或不在前缀白名单内时，永远发不出去。
theorem invalid_path_never_admitted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (hbad : validPath 2048 req.rawPath = false) : admitRequest limits req ≠ .allow d := by
  intro h
  have ⟨hv, _, _⟩ := admitted_path_and_method_whitelisted limits req d h
  simp [hbad] at hv

-- R-79：方法不在目的地方法白名单内时，永远发不出去。
theorem unlisted_method_never_admitted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (hm : req.method ∉ d.methods) : admitRequest limits req ≠ .allow d := by
  intro h
  have ⟨_, _, hmem⟩ := admitted_path_and_method_whitelisted limits req d h
  exact hm hmem

-- R-79：请求体超限永远发不出去。
theorem over_request_limit_never_admitted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (hover : req.bodyBytes > limits.maxRequestBytes) : admitRequest limits req ≠ .allow d := by
  unfold admitRequest
  cases hw : (req.isWorker || req.isTrial)
  · cases ha : (req.appState != .active || req.callerGen != req.appGen)
    · cases hf : req.manifest.find? (fun x => x.id == req.destId) with
      | none => simp
      | some dest =>
        simp only [Bool.false_eq_true, ↓reduceIte]
        split
        · simp
        · split
          · simp
          · split
            · simp
            · split
              · simp
              · simp
    · simp
  · simp

-- R-79：超出每分钟限流永远发不出去。
theorem rate_limited_never_admitted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (hr : req.recentCount ≥ limits.maxRequestsPerMinute) : admitRequest limits req ≠ .allow d := by
  unfold admitRequest
  cases hw : (req.isWorker || req.isTrial)
  · cases ha : (req.appState != .active || req.callerGen != req.appGen)
    · cases hf : req.manifest.find? (fun x => x.id == req.destId) with
      | none => simp
      | some dest =>
        simp only [Bool.false_eq_true, ↓reduceIte]
        split
        · simp
        · split
          · simp
          · split
            · simp
            · split
              · simp
              · split
                · simp
                · simp
    · simp
  · simp

-- R-95：清单标为「要确认」的路径与方法永远不能经普通 `window.Longe.request` 发出。
theorem confirmation_required_never_admitted (limits : NetLimits) (req : RequestCheck) (d : NetworkDest)
    (hconf : ∀ x ∈ req.manifest, x.id = req.destId → destRequiresConfirmation x req.rawPath req.method = true) :
    admitRequest limits req ≠ .allow d := by
  unfold admitRequest
  cases hw : (req.isWorker || req.isTrial)
  · cases ha : (req.appState != .active || req.callerGen != req.appGen)
    · cases hf : req.manifest.find? (fun x => x.id == req.destId) with
      | none => simp
      | some dest =>
        have hmem := List.mem_of_find?_eq_some hf
        have hid : dest.id = req.destId := by
          have := List.find?_some hf
          simpa using this
        have hc := hconf dest hmem hid
        simp only [Bool.false_eq_true, ↓reduceIte]
        split
        · simp
        · split
          · simp
          · split
            · simp
            · simp
    · simp
  · simp

-- R-80：回环目的地永不经代理。
theorem loopback_never_uses_proxy (dest : NetworkDest) (sysProxy : Bool)
    (hlb : isLoopbackOrigin dest.origin = true) : selectRoute dest sysProxy = .direct := by
  simp [selectRoute, hlb]

-- R-80：代理路由不可达时绝不降级直连，也不发往代理。
theorem proxy_failure_never_downgrades (dest : NetworkDest) (ips : List IpClass) (certValid : Bool) :
    checkTransport dest .proxy ips false certValid ≠ .sendDirect ∧
    checkTransport dest .proxy ips false certValid ≠ .sendViaProxy := by
  unfold checkTransport
  cases isLoopbackOrigin dest.origin <;> cases dest.origin.startsWith "https://" <;> simp

-- R-80：非回环直连只要解析出任一未准入非公网地址（回环/私网/链路本地/未走活跃 TUN 的保留地址），一律拒绝建连。
theorem direct_nonpublic_never_sends (dest : NetworkDest) (ips : List IpClass) (proxyOk certValid : Bool)
    (hnlb : isLoopbackOrigin dest.origin = false)
    (hbad : ∃ ip ∈ ips, isDirectHttpsAdmittedIp ip = false) :
    checkTransport dest .direct ips proxyOk certValid = .reject .addressRefused := by
  unfold checkTransport
  obtain ⟨ip, hip, hbadIp⟩ := hbad
  have hall : ips.all isDirectHttpsAdmittedIp = false := by
    simp only [List.all_eq_false]
    exact ⟨ip, hip, by simp [hbadIp]⟩
  cases htls : dest.origin.startsWith "https://" <;> simp [hnlb, hall]

-- R-80：回环目的地绝不接受 TUN Fake-IP（只接受纯回环地址）。
theorem loopback_rejects_tun_fake_ip (dest : NetworkDest) (ips : List IpClass) (proxyOk certValid : Bool)
    (hlb : isLoopbackOrigin dest.origin = true)
    (htun : .tunFakeIp ∈ ips) :
    checkTransport dest .direct ips proxyOk certValid = .reject .addressRefused := by
  unfold checkTransport
  have hall : ips.all (· == .loopbackIp) = false := by
    simp only [List.all_eq_false, beq_iff_eq]
    exact ⟨.tunFakeIp, htun, by decide⟩
  simp [hlb, hall]

-- R-80：HTTPS 目的地证书校验不通过时，直连（含 TUN Fake-IP）与代理均绝不发送。
theorem invalid_cert_never_sends_https (dest : NetworkDest) (route : RouteKind)
    (ips : List IpClass) (proxyOk : Bool)
    (htls : dest.origin.startsWith "https://" = true) :
    checkTransport dest route ips proxyOk false ≠ .sendDirect ∧
    checkTransport dest route ips proxyOk false ≠ .sendViaProxy := by
  unfold checkTransport
  cases route
  · cases isLoopbackOrigin dest.origin <;> cases ips.isEmpty <;>
      cases ips.all (· == .loopbackIp) <;> cases ips.all isDirectHttpsAdmittedIp <;> simp [htls]
  · cases isLoopbackOrigin dest.origin <;> cases proxyOk <;> simp [htls]

-- R-80：重定向永远不跟、永远不交付（不产生第二跳）。
theorem redirect_never_followed (limits : NetLimits) (status : Nat) (hasLocation : Bool)
    (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) (outStatus : Nat)
    (hred : isRedirectStatus status hasLocation = true) :
    evaluateResponse limits status hasLocation mediaType bodyBytes timedOut ≠ .deliver outStatus := by
  unfold evaluateResponse
  cases timedOut <;> simp [hred]

theorem redirect_rejects_with_code (limits : NetLimits) (status : Nat) (hasLocation : Bool)
    (mediaType : String) (bodyBytes : Nat)
    (hred : isRedirectStatus status hasLocation = true) :
    evaluateResponse limits status hasLocation mediaType bodyBytes false = .reject .redirectRefused := by
  simp [evaluateResponse, hred]

-- R-80：响应正文超限永远不交付。
theorem over_response_limit_never_delivered (limits : NetLimits) (status : Nat) (hasLocation : Bool)
    (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) (outStatus : Nat)
    (hover : bodyBytes > limits.maxResponseBytes) :
    evaluateResponse limits status hasLocation mediaType bodyBytes timedOut ≠ .deliver outStatus := by
  unfold evaluateResponse
  by_cases ht : timedOut = true
  · simp [ht]
  · by_cases hred : isRedirectStatus status hasLocation = true
    · simp [ht, hred]
    · by_cases hct : allowedContentType status bodyBytes mediaType = true
      · simp [ht, hred, hct, hover]
      · simp [ht, hred, hct]

-- R-80：封闭响应头表永不包含 `set-cookie` 或 `set-cookie2`。
theorem set_cookie_never_delivered (headers : List (String × String)) (p : String × String)
    (hp : p ∈ filterResponseHeaders headers) :
    p.1 ≠ "set-cookie" ∧ p.1 ≠ "set-cookie2" := by
  simp only [filterResponseHeaders, List.mem_filter, allowedResponseHeaders, List.contains_iff_mem,
    List.mem_cons, List.not_mem_nil, or_false] at hp
  rcases hp.2 with h | h | h | h | h | h | h | h <;> simp [h]

-- R-81：应用没在运行（停用/修复/卸载/待决）时，永远没有请求发出。
theorem not_active_never_starts (limits : NetLimits) (s : NetState) (reqId callerGen : Nat)
    (isWorker isTrial policyOk : Bool) (destId : String)
    (hdown : s.appState ≠ .active) :
    (step limits s (.start reqId callerGen isWorker isTrial policyOk destId)).2 ≠ .started reqId := by
  unfold step
  cases isWorker <;> cases isTrial <;> simp [hdown]

-- R-81：代次不符时，永远没有请求发出。
theorem stale_gen_never_starts (limits : NetLimits) (s : NetState) (reqId callerGen : Nat)
    (isWorker isTrial policyOk : Bool) (destId : String)
    (hgen : callerGen ≠ s.currentGen) :
    (step limits s (.start reqId callerGen isWorker isTrial policyOk destId)).2 ≠ .started reqId := by
  unfold step
  cases isWorker <;> cases isTrial <;> simp [hgen]

-- R-81：应用没在运行时，任何迟到响应永远不交付。
theorem not_active_never_delivers (limits : NetLimits) (s : NetState) (reqId status : Nat)
    (hasLocation : Bool) (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) (outStatus : Nat)
    (hdown : s.appState ≠ .active) :
    (step limits s (.complete reqId status hasLocation mediaType bodyBytes timedOut)).2 ≠ .delivered reqId outStatus := by
  simp [step, hdown]

-- R-81：不变量保持——每一步都保证所有在途请求属于运行态且等于当前代次。
theorem step_preserves_wellFormed (limits : NetLimits) (s : NetState) (ev : NetEvent)
    (hwf : wellFormed s) : wellFormed (step limits s ev).1 := by
  cases ev with
  | start reqId callerGen isWorker isTrial policyOk destId =>
    unfold step
    cases hwt : (isWorker || isTrial)
    · cases hact : (s.appState != .active || callerGen != s.currentGen)
      · cases hpol : policyOk
        · simpa [hwt, hact] using hwf
        · cases hdup : s.inFlight.any (fun r => r.reqId == reqId)
          · simp only [hwt, hact, hdup, Bool.false_eq_true, Bool.not_true, ↓reduceIte]
            intro r hr
            simp only [List.mem_append, List.mem_singleton] at hr
            cases hr with
            | inl old => exact hwf r old
            | inr eq =>
              subst eq
              simp only [Bool.or_eq_false_iff, bne_eq_false_iff_eq] at hact
              exact hact
          · simpa [hwt, hact, hpol, hdup] using hwf
      · simpa [hwt, hact] using hwf
    · simpa [hwt] using hwf
  | disable => intro r hr; simp [step] at hr
  | enterRepair => intro r hr; simp [step] at hr
  | uninstall => intro r hr; simp [step] at hr
  | beginPending => intro r hr; simp [step] at hr
  | changeGeneration => intro r hr; simp [step] at hr
  | closePage reqId =>
    intro r hr
    simp only [step, List.mem_filter] at hr
    exact hwf r hr.1
  | complete reqId status hasLocation mediaType bodyBytes timedOut =>
    unfold step
    cases ha : (s.appState != .active)
    · cases hf : s.inFlight.find? (fun r => r.reqId == reqId) with
      | none => simpa [ha, hf] using hwf
      | some req =>
        cases hg : (req.gen != s.currentGen)
        · cases hev : evaluateResponse limits status hasLocation mediaType bodyBytes timedOut <;>
          · simp only [hf, hg, hev, Bool.false_eq_true, ↓reduceIte]
            intro r hr
            simp only [List.mem_filter] at hr
            exact hwf r hr.1
        · simp only [hf, hg, Bool.false_eq_true, ↓reduceIte]
          intro r hr
          simp only [List.mem_filter] at hr
          exact hwf r hr.1
    · simp only [↓reduceIte]
      intro r hr
      simp only [List.mem_filter] at hr
      exact hwf r hr.1

theorem run_preserves_wellFormed (limits : NetLimits) (s : NetState) (evs : List NetEvent)
    (hwf : wellFormed s) : wellFormed (run limits s evs).1 := by
  unfold run
  suffices h : ∀ (acc : NetState) (outs : List StepOutcome), wellFormed acc →
      wellFormed (evs.foldl (fun (a, os) ev => let (n, o) := step limits a ev; (n, os ++ [o])) (acc, outs)).1 from
    h s [] hwf
  induction evs with
  | nil => intro acc _ ha; exact ha
  | cons ev rest ih =>
    intro acc outs ha
    exact ih (step limits acc ev).1 (outs ++ [(step limits acc ev).2]) (step_preserves_wellFormed limits acc ev ha)

-- R-81：停用、进入修复、卸载或换代次后，立刻清空全部在途请求，任何迟到响应永远丢弃不交付。
theorem disable_cancels_all_inflight (limits : NetLimits) (s : NetState) (reqId status : Nat)
    (hasLocation : Bool) (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) :
    let s1 := (step limits s .disable).1
    s1.inFlight = [] ∧
    (step limits s1 (.complete reqId status hasLocation mediaType bodyBytes timedOut)).2 = .dropped reqId .cancelled := by
  simp [step]

theorem repair_cancels_all_inflight (limits : NetLimits) (s : NetState) (reqId status : Nat)
    (hasLocation : Bool) (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) :
    let s1 := (step limits s .enterRepair).1
    s1.inFlight = [] ∧
    (step limits s1 (.complete reqId status hasLocation mediaType bodyBytes timedOut)).2 = .dropped reqId .cancelled := by
  simp [step]

theorem uninstall_cancels_all_inflight (limits : NetLimits) (s : NetState) (reqId status : Nat)
    (hasLocation : Bool) (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) :
    let s1 := (step limits s .uninstall).1
    s1.inFlight = [] ∧
    (step limits s1 (.complete reqId status hasLocation mediaType bodyBytes timedOut)).2 = .dropped reqId .cancelled := by
  simp [step]

theorem generation_change_cancels_all_inflight (limits : NetLimits) (s : NetState) (reqId status : Nat)
    (hasLocation : Bool) (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) :
    let s1 := (step limits s .changeGeneration).1
    s1.inFlight = [] ∧ s1.currentGen = s.currentGen + 1 ∧
    (step limits s1 (.complete reqId status hasLocation mediaType bodyBytes timedOut)).2 = .dropped reqId .cancelled := by
  simp [step]

-- R-81：即使状态被人为放入旧代次在途条目，交付前复核代次仍一律丢弃不交付。
theorem stale_inflight_never_delivers (limits : NetLimits) (s : NetState) (reqId status : Nat)
    (hasLocation : Bool) (mediaType : String) (bodyBytes : Nat) (timedOut : Bool) (outStatus : Nat)
    (hstale : ∀ r ∈ s.inFlight, r.reqId = reqId → r.gen ≠ s.currentGen) :
    (step limits s (.complete reqId status hasLocation mediaType bodyBytes timedOut)).2 ≠ .delivered reqId outStatus := by
  unfold step
  cases ha : (s.appState != .active)
  · cases hf : s.inFlight.find? (fun r => r.reqId == reqId) with
    | none => simp [hf]
    | some req =>
      have hmem := List.mem_of_find?_eq_some hf
      have hid : req.reqId = reqId := by
        have := List.find?_some hf
        simpa using this
      have hne : req.gen ≠ s.currentGen := hstale req hmem hid
      simp [hf, hne]
  · simp

end Formal.AppNetwork
