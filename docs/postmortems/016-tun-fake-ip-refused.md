# 016 - 本机启用 TUN Fake-IP 透明代理时，直连 HTTPS 登录与代发请求误报 NETWORK_ADDRESS_REFUSED

日期：2027-01-02 | 来源：GitHub 账户登录实测 | 模块：Host / 应用管理 | 相关规则：R-80、A-124

## 现象

在启用透明 TUN 代理（如 Clash Verge / Mihomo、Surge、sing-box 的 Fake-IP 模式，且未开启系统 HTTP/HTTPS 代理）的桌面环境下，点击「设置 → 账户」中的 GitHub「登录并授权」或发起声明式 HTTPS 应用代发请求时，界面立即报错 `NETWORK_ADDRESS_REFUSED`（`目标域名直连解析命中了回环、内网、链路本地或保留地址，已拒绝。`），无法连接 `github.com` 或 `api.github.com`。

## 原因

1. 透明 TUN 代理工作在三层虚拟网卡（macOS `utun*`、Linux `IFF_TUN`、Windows Wintun），不配置系统 HTTP/HTTPS 代理，`AppEgressPolicy.SystemDefault()` 因此判定为 `direct`。
2. TUN 的 Fake-IP DNS 为外部域名返回标准 Fake-IP 保留段地址（IPv4 `198.18.0.0/15`、IPv6 `2001:2::/48` 或 `fc00::/18`），经虚拟 TUN 接口透明转发并与真实上游完成端到端 TLS 握手。
3. `AppNetworkEgress` 的 `CreateDirectHandlerAsync` 仅按静态 `AppPublicAddress.IsPublic` 放行，未识别当前由本机活跃虚拟 TUN 接口路由的 Fake-IP；既有测试夹具仅用 `DirectOnly()` + 回环假服务或显式 HTTP `CONNECT` 假代理，未覆盖三层 TUN Fake-IP 路径。

## 修法

- 同步更新语义规则 [R-80](../../semantics/host/03-rules.md)、验收 [A-124](../../semantics/host/06-acceptance.md) 与 Lean 模型 `formal/Formal/AppNetwork.lean`：在 `IpClass` 新增 `tunFakeIp`，仅在非回环 HTTPS 直连下与 `publicIp` 同等准入，补证 `loopback_rejects_tun_fake_ip` 并维持非公网混入拒绝与无效证书绝不发送定理。
- 在 `host/Longe.Core/AppNetworkPolicy.cs` 与 `host/Longe.Core/AppNetworkEgress.cs` 新增 `AppPublicAddress.IsTunFakeIpCandidate`、`TunFakeIpPolicy` 与 `AppEgressNetwork.IsActiveTunFakeIp`：保持 `AppPublicAddress.IsPublic` 严格不变，仅对非回环、非 IP 字面量的 HTTPS 域名，在解析地址属于 `198.18.0.0/15` / `2001:2::/48` / `fc00::/18`（排除网络/广播/全零主机位与所有本机接口自身地址）且经无发包内核 UDP 路由查询确认出站至活跃虚拟三层隧道接口（兼容 macOS `utun`、Linux `operstate=unknown` 及 Windows Wintun `IfType=53`）时准入；TCP 固定对端、零重定向与端到端 TLS 证书及域名校验全程不变。

## 防再犯

- 形式化与回放：`formal/Formal/AppNetwork.lean`、`formal/Formal/AppNetworkVectors.lean` 与 `formal/dotnet/Formal.Replay.Tests/AppNetworkFormalVectorTests.cs` 锁定 `tunFakeIp` 准入、混入私网/保留地址拒绝、坏证书拒绝与回环目的地拒绝。
- 单元测试与集成测试：`tests/Longe.Host.Tests/AppNetworkTests.cs` 中的 `A124_TunFakeIpPolicy_AdmitsActiveVirtualTunAndRejectsPhysicalLocalAndNonFakeRanges`、`A124_TunFakeIpDirectHttps_ValidCertPassesAndInvalidCertMixedPrivateLoopbackRefused` 与 `A125_DirectDnsPrivateLoopbackLinkLocalRefused_ZeroConnections` 覆盖跨平台虚拟 TUN 判定、物理网卡/本机接口自身 IP/非 Fake-IP 段拒绝、双栈 Fake-IP 端到端 TLS 及 Issuer 登录路径。
