状态：fixed（测试 `Scoped_client_redirect_drops_every_header_outside_the_allow_list_on_cross_port_hop`、`Scoped_client_redirect_scheme_downgrade_drops_credential_headers`、`Scoped_client_without_redirect_following_returns_the_3xx_and_never_sends_a_second_hop`，Lean 定理 `old_rule_keeps_non_denied_header_on_cross_origin`、`cross_origin_header_is_allow_listed`、`non_allow_listed_header_is_dropped_on_cross_origin`、`same_origin_keeps_every_present_header`、`noFollow_sends_no_second_hop`，关联 #1099）

# EVO-005 — 能力门面出站按拒绝名单剥离重定向请求头，自定义凭据头跨源外泄且插件无法要求「不跟随」

## Severity

High —— 凭据外泄与授权粒度失真，且插件侧无可用的规避手段：

1. `ScopedEgressHandler` 跨源跳转时只剥离 `Authorization`、`Proxy-Authorization`、`Cookie`、`X-Api-Key` 四个头（`CredentialHeaders`）。任何**不在**这个名单里的凭据头（戍圣插件即将使用的 `X-Agent-Key`、以及任何插件自定义的 `X-*-Token`）会被原样复制到下一跳的请求上。
2. 插件 allow 谓词是**主机级**的：`PluginCapabilitiesFacade` 用 `$"http:{uri.Host.ToLowerInvariant()}"` 拼能力名，不比较端口与 scheme。于是「同 host 换端口」与「https 302 到 http」这两种跨源跳转**既被允许发出，又被拒绝名单漏过**——这正是 #677 验收项 2（「不把旧密钥发往其他目的地」「probe 与两次正式请求都不发生重定向」）被突破的位置。
3. 插件无法要求「不要跟随重定向」：`IPluginCapabilityScope` 只有 `Http()` 一种形态，`IHttpEgressClientFactory.CreateScopedClient` 也只有两参数重载，handler 内固定跟随最多 8 跳。带凭据的插件即使自己校验 302 也拦不住门面已经发出的第二跳。

## C# location

- `src/Longe.Http/HttpEgressClientFactory.cs` — `ScopedEgressHandler.CredentialHeaders`（已删除）、`ScopedEgressHandler.CloneForRedirect`、`ScopedEgressHandler.SendAsync`、`ScopedEgressHandler.IsSameOrigin`
- `src/Longe.Http/HttpEgressPolicy.cs` — `IHttpEgressClientFactory.CreateScopedClient`
- `src/Longe.Evolution/CapabilityTypes.cs` — `IPluginCapabilityScope.Http`
- `src/Longe.Evolution.Local/PluginCapabilitiesFacade.cs` — `Scope.Http`、`Scope.Http(bool)`、allow 谓词

## Defect

修复前 `CloneForRedirect` 的头部循环等价于：

```csharp
var sameOrigin = IsSameOrigin(previous, next);   // scheme + host + port 全等
foreach (var header in request.Headers)
{
    if (header.Key == "Host") continue;
    if (!sameOrigin && CredentialHeaders.Contains(header.Key)) continue;  // 4 名拒绝名单
    clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
}
```

即 `nextHeaders h = (sameOrigin ∨ ¬denied h) ∧ present h`。反例（`EgressRedirect.lean` 里 `#eval` 实测，见下）：

- `X-Agent-Key`：`denied = false`，`sameOrigin = false`，`present = true` ⇒ 下一跳仍为 `true`；
- `X-Custom-Token`：同上；
- `Authorization`：`denied = true` ⇒ `false`（旧规则唯一真正守住的那一部分）。

## Lean model / counterexample

`LongeFormal/Evolution/EgressRedirect.lean`（领域 `Evolution`，模块 `EgressRedirect`）：

- 头集合建模为 `Header → Bool`（某头是否出现在这一跳），两条规则分别是
  `oldNextHeaders denied sameOrigin original = (sameOrigin || !denied h) && original h` 与
  `nextHeaders allowed sameOrigin original = (sameOrigin || allowed h) && original h`。
- **RED**：`old_rule_keeps_non_denied_header_on_cross_origin` 证明修复前规则在「不在拒绝名单」的头上一律保留；
  `rules_diverge_on_headers_outside_both_lists` 证明两条规则恰好在「两张名单都未覆盖 ∧ 原本存在」的头处分歧，
  这正是一个自定义凭据头的位置。`demoOriginal` 上的 `#eval` 输出：修复前 `X-Agent-Key = true`、
  `X-Custom-Token = true`、`Authorization = false`。
- **GREEN**：`cross_origin_header_is_allow_listed`（跨源下一跳出现的头必须在放行名单里）、
  `non_allow_listed_header_is_dropped_on_cross_origin`、`same_origin_keeps_every_present_header`（同源保持原集合）。
  同一 `#eval` 上修复后 `X-Agent-Key = false`、`X-Custom-Token = false`、`Authorization = false`、`Accept = true`。
- 重定向链：`Hop { granted, crossOrigin, headers }` + `Chain { sent }` + `emit`（`Mode.follow` / `Mode.noFollow`）。
  `ungranted_hop_never_advances_either_mode`（未放行的跳两种形态都不发出）、
  `noFollow_emits_first_granted_hop`、`noFollow_sends_at_most_one_hop`、`noFollow_sends_no_second_hop`、
  `follow_emits_granted_hop`、`mkHop_cross_origin_headers_are_allow_listed`、`mkHop_marks_cross_origin`。

## Fix

1. 拒绝名单换成放行名单：`ScopedEgressHandler.CrossOriginHeaderAllowList` 只保留 `Accept`、`Accept-Charset`、
   `Accept-Encoding`、`Accept-Language`、`User-Agent`、`Cache-Control`、`Pragma`。跨源跳转时名单外的头
   **一律不复制**（含全部自定义头）；同源跳转保持原集合；`Host` 永不复制；307/308 的正文与 content headers 处理不变。
2. 新增「不跟随」形态：`IHttpEgressClientFactory.CreateScopedClient(channel, allow, followRedirects)`
   与 `IPluginCapabilityScope.Http(bool followRedirects)` 都以**默认接口方法**给出 fail-closed 实现
   （`false` 时抛 `NotSupportedException`，绝不静默退化成跟随），`ScopedEgressHandler` 在
   `followRedirects = false` 时把 3xx 原样返回、绝不发第二跳；首个请求仍先过 allow。
3. 真实实现 `PluginCapabilitiesFacade.Scope.Http(bool)`：包产物走带 flag 的 scoped client，
   `builtin:` 产物走 `CreateClient(HttpEgressChannel.Plugin, allowAutoRedirect: followRedirects)`。

默认行为（`Http()`）仍然是跟随，但跨源已按放行名单剥离——旧调用点签名与语义不变。戍圣插件切到 `Http(false)`
是 #676 的范围，本单未改。

## 未建模 / 假设

- 头集合只建模「是否出现」，不建模取值、大小写归一、多值合并与 HTTP/1.1 线格式；`Host` 恒不复制故不进模型。
- 「是否同源」由调用方给定为布尔，模型不重建 `Uri` 的默认端口归一、大小写归一与 IDN 处理。
- `granted` 由调用方在发出前算好，模型不重建 allow 谓词、不建模 `CapabilityDeniedException` 的抛出路径。
- 不建模 8 跳上限的活性、不建模 3xx 状态码分类、不建模 307/308 正文重放与缓冲上限。
- 不证明 TLS、DNS、代理或对端行为；「名单外头被剥离」是本地请求构造的属性，与网络链路无关。

## 未覆盖的剩余面（本单范围外）

- allow 谓词在 #1099 时仍是主机级（`http:<host>`）：跨源剥离只保证「凭据不带过去」，不保证「同 host
  换端口的目的地本身可信」。已由 #1100 收紧到 origin 级（`http:<scheme>://<host>:<port>`，旧
  `http:<host>` 授权不迁移、等于失效），见 EVO-006 / `EgressOriginGrant.lean`。
- `Scope.Http(bool)` 之前的默认接口方法让**既有** fake 与实现者零改动编译，代价是第三方实现在 `false` 时
  只会得到 `NotSupportedException` 而不是真实能力——这是有意的 fail-closed 取舍。
