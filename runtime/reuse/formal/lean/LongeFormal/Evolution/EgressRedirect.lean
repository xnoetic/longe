/-
# 能力门面出站：跨源重定向的头集合与「不跟随」形态（#1099）

## 生产成员锚点
源文件：src/Longe.Http/HttpEgressClientFactory.cs。
- `ScopedEgressHandler.CrossOriginHeaderAllowList`：跨源跳转保留的请求头放行名单
  （`Accept`、`Accept-Charset`、`Accept-Encoding`、`Accept-Language`、`User-Agent`、
  `Cache-Control`、`Pragma`）；不在名单里的请求头在跨源跳转时一律不复制。
- `ScopedEgressHandler.SendAsync`：每跳先 `allow(uri)`，未放行抛
  `HttpEgressDeniedException`；`followRedirects = false` 时 3xx 原样返回、绝不发第二跳。
- `ScopedEgressHandler.CloneForRedirect`：`sameOrigin = IsSameOrigin(previous, next)`
  （scheme/host/port 三者全等）决定是否按放行名单过滤；跨源时 `Host` 头照旧不复制。
- `HttpEgressClientFactory.CreateScopedClient(HttpEgressChannel, Func<Uri,bool>, bool)`：
  `followRedirects` 为 false 时构造上面那种不跟随的 handler。
- `HttpEgressPolicy.cs` 的 `IHttpEgressClientFactory.CreateScopedClient(..., bool)`：默认接口
  方法在 `followRedirects = false` 时抛 `NotSupportedException`（fail-closed）。
- src/Longe.Evolution/CapabilityTypes.cs 的 `IPluginCapabilityScope.Http(bool)`：默认接口方法
  `false` 抛 `NotSupportedException`；`Http()` 等价于 `Http(true)`。
- src/Longe.Evolution.Local/PluginCapabilitiesFacade.cs 的 `Scope.Http(bool)`：包产物走
  `CreateScopedClient(..., followRedirects)`，`builtin:` 产物走
  `CreateClient(HttpEgressChannel.Plugin, allowAutoRedirect: followRedirects)`。

## 修复前的规则（反例来源）
`ScopedEgressHandler` 曾按**拒绝名单**剥离：`Authorization`、`Proxy-Authorization`、`Cookie`、
`X-Api-Key`。名单外的自定义凭据头（如 `X-Agent-Key`）跨源时被原样复制到下一跳，而
`PluginCapabilitiesFacade` 的 allow 谓词按 **host** 授权（`http:<host>`），不区分端口与
scheme——于是「同 host 换端口」与「https→http 降级」的 302 都会带着凭据头放行。
#1100 起 allow 按精确源授权，见 `EgressOriginGrant.lean`。

## 假设
- 头集合建模为 `Header → Bool`（某头是否出现在这一跳），不建模取值、大小写归一、
  多值合并与 HTTP/1.1 线格式；`Host` 头恒不复制，因此不进模型。
- 「是同一个源」由调用方判定为 `sameOrigin`；模型不重建 `Uri` 解析（默认端口归一、
  大小写、IDN 等），只当作已给定的布尔。
- `granted` 是 allow 谓词对**该跳目标**的判定结果，由调用方在发出前算好；
  模型不重建 allow 谓词、不建模 `CapabilityDeniedException` 的抛出路径。
- 不建模正文与 content headers（307/308 重放、4 MiB 缓冲上限），也不建模 3xx 状态码分类。

## 边界
- 证明的是「跨源下一跳的头集合是放行名单的子集」「同源跳转保留原头集合」
  「不跟随形态至多发出一跳」「未放行的跳绝不发出」。不证明 TLS、DNS、代理、
  对端行为，也不证明多次重定向上限（8 跳）的活性。
-/

namespace LongeFormal.Evolution.EgressRedirect

/-- 请求头名字。取值与大小写归一不在模型内。 -/
abbrev Header := String

/-- 请求头集合：某个头是否出现在这一跳。 -/
abbrev HeaderSet := Header → Bool

/-! ## 1. 修复前的拒绝名单 -/

/-- 修复前按拒绝名单剥离的四个头（`ScopedEgressHandler.CredentialHeaders`）。 -/
def credentialDenyList : List Header :=
  ["Authorization", "Proxy-Authorization", "Cookie", "X-Api-Key"]

/-- 修复前的剥离谓词：命中拒绝名单即为「凭据头」。 -/
def credentialDenied (h : Header) : Bool := credentialDenyList.contains h

/-! ## 2. 修复后的跨源放行名单 -/

/-- 修复后的跨源放行名单（`ScopedEgressHandler.CrossOriginHeaderAllowList`）。 -/
def crossOriginAllowList : List Header :=
  ["Accept", "Accept-Charset", "Accept-Encoding", "Accept-Language",
   "User-Agent", "Cache-Control", "Pragma"]

/-- 放行名单判定。 -/
def crossOriginAllows (h : Header) : Bool := crossOriginAllowList.contains h

/-- 成圣客户端将来会用自定义凭据头：不在旧拒绝名单里。 -/
def agentKeyHeader : Header := "X-Agent-Key"

/-- 任意插件自定义头：同样不在旧拒绝名单里。 -/
def customTokenHeader : Header := "X-Custom-Token"

/-! ## 3. 两条规则：拒绝名单 vs 放行名单 -/

/-- 修复前的跨源下一跳头集合：只剥离拒绝名单里的头。 -/
def oldNextHeaders (denied : Header → Bool) (sameOrigin : Bool)
    (original : HeaderSet) : HeaderSet :=
  fun h => (sameOrigin || !denied h) && original h

/-- 修复后的跨源下一跳头集合：跨源只保留放行名单里的头。 -/
def nextHeaders (allowed : Header → Bool) (sameOrigin : Bool)
    (original : HeaderSet) : HeaderSet :=
  fun h => (sameOrigin || allowed h) && original h

/-- **修复后核心不变式**：跨源下一跳出现的任何头都必须在放行名单里。 -/
theorem cross_origin_header_is_allow_listed
    (allowed : Header → Bool) (original : HeaderSet) (h : Header)
    (hpresent : nextHeaders allowed false original h = true) :
    allowed h = true := by
  simp only [nextHeaders, Bool.false_or, Bool.and_eq_true] at hpresent
  exact hpresent.1

/-- 放行名单外的头在跨源跳转后必定不出现（含全部自定义凭据头）。 -/
theorem non_allow_listed_header_is_dropped_on_cross_origin
    (allowed : Header → Bool) (original : HeaderSet) (h : Header)
    (hnotallowed : allowed h = false) :
    nextHeaders allowed false original h = false := by
  simp [nextHeaders, hnotallowed]

/-- 同源跳转保持原头集合不变（只要求该头原本就存在）。 -/
theorem same_origin_keeps_every_present_header
    (allowed : Header → Bool) (original : HeaderSet) (h : Header)
    (hpresent : original h = true) :
    nextHeaders allowed true original h = true := by
  simp [nextHeaders, hpresent]

/-- **修复前缺陷**：拒绝名单外的头在跨源跳转后仍被保留。 -/
theorem old_rule_keeps_non_denied_header_on_cross_origin
    (denied : Header → Bool) (original : HeaderSet) (h : Header)
    (hnotdenied : denied h = false) (hpresent : original h = true) :
    oldNextHeaders denied false original h = true := by
  simp [oldNextHeaders, hnotdenied, hpresent]

/-- 两条规则恰好在「允许名单外 ∧ 拒绝名单外 ∧ 原本存在」的头上分歧：
    这正是自定义凭据头的确切位置。 -/
theorem rules_diverge_on_headers_outside_both_lists
    (allowed denied : Header → Bool) (original : HeaderSet) (h : Header)
    (hnotallowed : allowed h = false)
    (hnotdenied : denied h = false)
    (hpresent : original h = true) :
    nextHeaders allowed false original h = false ∧
    oldNextHeaders denied false original h = true :=
  ⟨non_allow_listed_header_is_dropped_on_cross_origin allowed original h hnotallowed,
   old_rule_keeps_non_denied_header_on_cross_origin denied original h hnotdenied hpresent⟩

/-! ### 具体反例：修复前规则把 `X-Agent-Key` 带到换端口的下一跳 -/

/-- 请求头集合的具体取值：只包含给定的这几个头。 -/
def presents (headers : List Header) : HeaderSet :=
  fun h => headers.contains h

/-- 第一个源实际发出的头：三个自定义/凭据头加一个放行名单内的 `Accept`。 -/
def demoOriginal : HeaderSet :=
  presents [agentKeyHeader, customTokenHeader, "Authorization", "Accept"]

-- 修复前：跨源（换端口 / 降 scheme）重定向后，`X-Agent-Key` 仍在下一跳。
#eval oldNextHeaders credentialDenied false demoOriginal agentKeyHeader
-- 修复前：自定义头同样被带走。
#eval oldNextHeaders credentialDenied false demoOriginal customTokenHeader
-- 修复前：拒绝名单内的 `Authorization` 被剥离（旧规则唯一真正守住的那一部分）。
#eval oldNextHeaders credentialDenied false demoOriginal "Authorization"

-- 修复后：`X-Agent-Key` 不再出现。
#eval nextHeaders crossOriginAllows false demoOriginal agentKeyHeader
-- 修复后：自定义头不再出现。
#eval nextHeaders crossOriginAllows false demoOriginal customTokenHeader
-- 修复后：`Authorization` 也不再出现。
#eval nextHeaders crossOriginAllows false demoOriginal "Authorization"
-- 修复后：放行名单内的 `Accept` 保留。
#eval nextHeaders crossOriginAllows false demoOriginal "Accept"
-- 修复后：同源跳转原样保留全部四个头。
#eval (["X-Agent-Key", "X-Custom-Token", "Authorization", "Accept"]).map
  (fun h => (h, nextHeaders crossOriginAllows true demoOriginal h))

/-! ## 4. 重定向链：每一跳先过 allow，不跟随形态至多一跳 -/

/-- 是否跟随重定向。 -/
inductive Mode where
  | follow
  | noFollow
  deriving DecidableEq, Repr

/-- 链上的一跳：目标是否被 allow 放行、是否跨源、这一跳携带的头集合。 -/
structure Hop where
  /-- allow 谓词对该跳目标的判定结果。 -/
  granted : Bool
  /-- 该跳是否跨源（scheme/host/port 任一变化）。 -/
  crossOrigin : Bool
  /-- 该跳实际携带的头集合。 -/
  headers : HeaderSet

/-- 按修复后规则构造一跳：头集合已经被跨源放行名单过滤过。 -/
def mkHop (allowed : Header → Bool) (granted : Bool) (sameOrigin : Bool)
    (original : HeaderSet) : Hop :=
  { granted := granted,
    crossOrigin := !sameOrigin,
    headers := nextHeaders allowed sameOrigin original }

/-- 构造出来的跳在跨源时携带的头一定在放行名单内。 -/
theorem mkHop_cross_origin_headers_are_allow_listed
    (allowed : Header → Bool) (original : HeaderSet) (h : Header)
    (hpresent : (mkHop allowed true false original).headers h = true) :
    allowed h = true :=
  cross_origin_header_is_allow_listed allowed original h hpresent

/-- 构造出来的跳会把 `sameOrigin = false` 标记成跨源。 -/
theorem mkHop_marks_cross_origin (allowed : Header → Bool) (original : HeaderSet) :
    (mkHop allowed true false original).crossOrigin = true := by
  simp [mkHop]

/-- 已发出的跳数。 -/
structure Chain where
  sent : Nat

/-- 空链。 -/
def emptyChain : Chain := { sent := 0 }

/-- 发出一跳：未过 allow 的跳不发送；`noFollow` 只在还没发过时发第一跳。 -/
def emit (mode : Mode) (hop : Hop) (c : Chain) : Chain :=
  if hop.granted = false then c
  else
    match mode with
    | .follow => { c with sent := c.sent + 1 }
    | .noFollow => if c.sent = 0 then { c with sent := 1 } else c

/-- **「每一跳在发出前都经过 allow」**：未放行的跳在两种形态下都不推进已发出跳数。 -/
theorem ungranted_hop_never_advances_either_mode
    (hop : Hop) (c : Chain) (hgrant : hop.granted = false) :
    (emit .follow hop c).sent = c.sent ∧ (emit .noFollow hop c).sent = c.sent := by
  simp [emit, hgrant]

/-- 不跟随形态：第一跳放行后可发出。 -/
theorem noFollow_emits_first_granted_hop (hop : Hop) (hgrant : hop.granted = true) :
    (emit .noFollow hop emptyChain).sent = 1 := by
  simp [emit, emptyChain, hgrant]

/-- **不跟随形态只发一跳**：无论第二跳是否放行，已发出跳数都不超过 1。 -/
theorem noFollow_sends_at_most_one_hop (first second : Hop) :
    (emit .noFollow second (emit .noFollow first emptyChain)).sent ≤ 1 := by
  cases hfirst : first.granted <;> cases hsecond : second.granted <;>
    simp [emit, emptyChain, hfirst, hsecond]

/-- 跟随形态下放行的跳会推进计数，这是它与不跟随形态的唯一差别。 -/
theorem follow_emits_granted_hop (hop : Hop) (c : Chain) (hgrant : hop.granted = true) :
    (emit .follow hop c).sent = c.sent + 1 := by
  simp [emit, hgrant]

/-- 不跟随形态放出第一跳之后，后续任何跳（无论是否放行）都不再推进。 -/
theorem noFollow_sends_no_second_hop (first second : Hop) (hgrant : first.granted = true) :
    (emit .noFollow second (emit .noFollow first emptyChain)).sent = 1 := by
  cases hsecond : second.granted <;>
    simp [emit, emptyChain, hgrant, hsecond]

end LongeFormal.Evolution.EgressRedirect
