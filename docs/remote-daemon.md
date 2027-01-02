# M18 · 个人远程守护进程与直连工作台

[里程碑 M18](https://github.com/xnoetic/longe/milestone/17) · [任务索引 #422](https://github.com/xnoetic/longe/issues/422) · [全局规划](global-plan.md) · [桌面客户端规划](desktop-app-plan.md) · [Longe Worker](longe-worker.md) · [宿主规则](../semantics/host/03-rules.md) · [中继语义包](../semantics/relay/01-glossary.md) · [工作台规则](../semantics/workbench/03-rules.md) · [裁定记录](../semantics/decisions.md)

**把 Longe 部署在你自己的另一台机器上，配对一次，只要网络能访问对应端口，就能随时连上去使用那台机器上的完整工作台。** 不需要注册云账号，不依赖中心化中继服务器，也不改变本机 `127.0.0.1:17310` 的回环隔离基线。

> **文档性质**　本文是基于主干 `9eb57a83` 编写的完整技术方案。涉及远端能力、密钥保管、配对、主机 CLI、远端可见内容和改档语义的八项取舍列于第 9 节，已于 2027-01-02 全部裁定并由 [#423](https://github.com/xnoetic/longe/issues/423) 记入 [D-141](../semantics/decisions.md) 与宿主/工作台语义包（宿主 R-105 至 R-110、工作台 R-73 至 R-76）。本文不授予公网部署、发行或放宽现有生产守卫的权限。

---

## 1. 定位、典型场景与四层边界

### 1.1 用户工作流

假设用户拥有一台随身携带的 `MacBook`、一台固定开发机 `DevPC` 和一台无图形界面的 `Linux Server`：

1. **远端部署与开启守护端口**：在 `DevPC` 或 `Linux Server` 上安装 Longe 常驻服务（[D-120](../semantics/decisions.md)），用主机 CLI 授权项目目录、录入模型提供方密钥，显式启用独立远程端口（默认 `17311`）并生成一次性配对信息。CLI 以独立的管理身份执行这些动作（Q6 已放开）。
2. **首次配对**：在随身 `MacBook` 的 Longe 中点击「添加远程主机」（或运行 `longe connect`），粘贴配对链接。客户端核验远程主机身份指纹，生成专属于该主机的长期设备密钥并完成登记。拥有受浏览器信任的 HTTPS 证书时，也可在手机或平板浏览器中零安装直接打开或扫码配对。
3. **日常跨设备接续**：切换到 `DevPC` 后，看到并操作的就是 `DevPC` 上的项目、会话、文件差异、后台任务与记忆；模型调用、文件读写和沙箱命令均在 `DevPC` 上执行。`MacBook` 合盖断网后任务继续运行，换手机连接同一主机即可接着查看流式输出或批准待审操作。
4. **单设备即时吊销**：某台随身设备遗失时，在主机受信界面一键吊销（或运行 `longe daemon revoke <device-id>`），立即切断该设备的活跃连接、作废其未消费审批并递增代次，其余已配对设备不受影响。

### 1.2 四类运行入口的职责与边界

仓库现有 `LocalServer`（本机回环）、M13 `RemoteTunnelService`（外连零知识中继）和 M10 `Longe.Worker`（企业多账户服务端）。M18 新增**单主人远程直连守护入口（`RemoteDaemonServer`）**，四者职责严格正交：

| 入口 / 模块 | 面向谁 | 网络形态 | 权限与能力边界 | 不做什么 |
| --- | --- | --- | --- | --- |
| **`LocalServer`**（`127.0.0.1:17310`） | 坐在主机前的本机主人（`LocalUi` / `LocalLg`） | 仅绑定 `127.0.0.1`，硬拒非回环 `Host` / `RemoteIp` / `Origin`（宿主 R-73） | 完整宿主权限：目录授权、模型密钥、应用安装打包、交互终端（`TerminalHub`）、设备管理 | 绝不监听局域网或公网网卡，绝不把 `owner.key` 或本地 UI 会话转发给远程连接 |
| **`RemoteDaemonServer`**（默认 `17311`，M18） | 主人自己的已配对远端设备（`RemoteDirect`） | 默认关闭；显式开启后监听指定网卡与单端口（HTTPS + WSS 共端口），经局域网、VPN、端口转发或自有域名直连 | 按设备绑定 `viewer` / `operator` 两档角色；`operator` 可切换权限档位直至「完全访问」，主人可在本机为单台设备调低上限；远端永不开放终端、密钥修改、目录新增与设备管理 | 不做多租户账号体系，不暴露 `LocalServer` 管理路由，不弹主机系统文件框或系统浏览器 |
| **`RemoteTunnelService`**（`relayE2E/v1`，M13） | 无可达入站端口、需经不可信中继穿透的个人主机（`RemoteTunnel`） | 主机零入站监听，主动外连中继服务器建立端到端加密通道（D-104、`#244`、`#247`） | 现阶段仅提供受限状态摘要与本机确认回执（`applied=false`）；M18 的派发层与传输无关，但隧道在另行裁定前仍按 R-74、R-75 执行，不因共用代码自动放开 | 不要求直连用户架设或经过任何中继服务器 |
| **`Longe.Worker`**（M10） | 企业私有化部署下的多租户、多员工客户端 | 独立服务端进程，对接组织身份换票、SQLite/PostgreSQL 与企业 MCP | 强租户/账户分区隔离、策略与冷复核治理，无宿主机本地文件系统项目工具与 Shell | 不替代个人开发者跨电脑直连操作自己机器上代码仓的需求 |

### 1.3 第一版明确不做（Non-Goals）

- **不做云账号、中心目录或官方公网中继服务**：连接地址由用户自己的网络（局域网 IP、Tailscale / WireGuard、SSH 端口转发、反向代理或公网端口）决定。
- **不开放远程交互式 Shell（`TerminalHub`）**：远程操作设备只通过 Agent 执行命令，沙箱规则随当前档位（D-115），不提供任意交互伪终端。
- **不开放远程新增宿主机目录授权、修改模型密钥、安装/卸载/打包应用或管理其他配对设备**：此类宿主根权限锁定在主机本地受信界面；主机 CLI 以独立管理身份执行其中 7.2 列出的动作（Q6）。
- **第一版不远程投射第三方已装应用沙箱 iframe**：首批聚焦 **Agent 工作台**（项目、会话、对话流、附件、记忆回查、计划与差异/命令逐次审批）；第三方签名应用页面的远程桥接留待后续独立评估。

---

## 2. 总体架构与网络接入

### 2.1 一台主机、两个隔离监听管道、同一套工作台内核

```mermaid
flowchart TD
  C1["本机 Longe 客户端 / longe connect CLI<br/>（纯 IP:Port · SPKI 公钥钉扎 TLS）"] -->|"HTTPS + WSS :17311"| RDS
  C2["桌面 / 手机浏览器<br/>（公信 HTTPS，或手动接受自签证书 · WebCrypto）"] -->|"HTTPS + WSS :17311"| RDS
  C3["主机本机界面 / lg<br/>（127.0.0.1:17310）"] -->|"回环 HTTP + WS"| LS

  subgraph HOST["远程机器 · Longe Host (Daemon 模式)"]
    RDS["RemoteDaemonServer (:17311)<br/>独立 Kestrel 管道与封闭路由表 /remote/v1/*"]
    LS["LocalServer (127.0.0.1:17310)<br/>宿主管理、终端、打包、密钥录入"]
    GATE["RemoteAuth & Role Gate<br/>P-256 挑战认证 · 代次复核 · 角色与有效权限钳制"]
    DISP["RemoteWorkbenchDispatcher<br/>传输无关的远程工作台派发与事件多路复用"]
    DESK["AgentDesk & Journal<br/>会话账本 · 模型路由 · 项目沙箱工具 · 统一记忆"]
    VAULT["IDeviceSecret 安全金库<br/>macOS Keychain / Linux SecretService / 无头信封金库"]

    RDS --> GATE
    GATE --> DISP
    DISP --> DESK
    LS --> DESK
    DESK --> VAULT
    GATE --> VAULT
  end
```

**管道硬隔离原则：**

1. `LocalServer`（`127.0.0.1:17310`）的回环绑定、`Host` / `Origin` 拒收和票据规则不变。只新增两组路由：本机守护管理、客户端桥。两组都要求受信界面身份（`X-Longe-Client: ui`）；守护管理另接受 7.2 的 CLI 管理身份，且只限该节列出的动词。应用页、工作进程、Agent 和普通 `lg` 身份一律拒绝。
2. `RemoteDaemonServer`（默认 `17311`）使用独立的 Kestrel 监听实例（或按连接本地端点严格隔离的独立分支管道）与独立的 `EndpointDataSource` 路由表，**仅挂载 `/remote/v1/*` 封闭契约路由**（及供浏览器使用的最小远程工作台静态壳）。`LocalServer` 上的 `/api/ticket`、`/api/shutdown`、`/api/terminal/*`、`/api/developer/*`、`/api/picker`、`/api/accounts/*` 等路由在远程端口上**物理不存在**，从根源杜绝路由漏挂或凭据串用。
3. 远程请求进入业务层前统一封装为强类型身份 `RemoteDirectCaller(HostId, DeviceId, SessionGen, Role, AllowedWorkspaces)`，绝不构造或借用 `LocalAccess` 的 `ui` 会话票据或 `owner.key`。
4. 客户端桥只连接已配对记录中的主机，只转发 `/remote/v1/*` 封闭动词，不接受页面传入任意地址、路径或请求头，不充当通用代理。设备私钥和 `sessionToken` 留在本机宿主进程内，不交给页面。

### 2.2 两种网络接入路径与 TLS 身份核验

针对「只有局域网/VPN 的 `IP:Port`」与「拥有域名及公信证书」两类真实环境，提供三条路径。没有证书时优先用客户端；只想用浏览器时，允许用户自行跳过证书警告（Q4）：

| 接入路径 | 适用场景 | TLS 证书来源 | 主机身份核验方式 | 客户端私钥存放 |
| --- | --- | --- | --- | --- |
| **路径 A：Longe 客户端桥 / CLI 直连** | 只有 `IP:Port`（如 `192.168.1.20:17311`、`100.69.x.x:17311`），零域名、零证书配置 | Daemon 启动时用主机身份密钥自动签发自签证书（`ECDSA P-256`） | 客户端本机 `Longe.Host` 后端或 `longe connect` 在 TLS 握手中严格钉扎配对所得 `hfp = SHA-256(SPKI)`，并在应用层校验主机挑战签名，签名转录含 `tlsBinding`（见下） | 客户端 OS 安全存储（macOS 钥匙串 / Linux Secret Service / 信封金库），`ai.longe.client.devices` |
| **路径 B：公信 HTTPS（浏览器零安装，桌面桥也可用）** | 自备公信 HTTPS 证书（`--tls-cert/--tls-key --public-url`，如 Tailscale HTTPS、ACME 证书，或本机 `127.0.0.1:17311` 前置反向代理配 `--behind-tls-proxy --public-url`） | 受系统与浏览器根证书库信任的 HTTPS 证书（满足浏览器 `SecureContext`） | 客户端校验公信证书链与域名；浏览器请求必须带 `Origin`，且等于 `publicUrl` 的源；桌面桥不带 `Origin`，带了就拒。配对与每次重连仍由 `hostIdentityKey` 对转录签名，客户端用已存主机公钥验签 | 桌面桥同路径 A；浏览器用 WebCrypto 生成 `extractable: false` 的 `ECDSA P-256` `CryptoKey`，句柄存入 IndexedDB，JS 无法导出裸私钥 |
| **路径 C：浏览器接受自签证书**（Q4） | 只有 `IP:Port`，手边设备没装客户端 | 与路径 A 同一张自签证书；须含连接地址的 SAN、`serverAuth` 用途，有效期不超过 825 天，续期不换主机密钥 | 浏览器不校验主机身份。配对页提示把浏览器所显示的证书指纹与主机给出的核对；页面脚本仍验 `hostSig`，但挡不住连页面一起替换的中间人。`Origin` 须在主机公布的地址之内 | 同路径 B 的浏览器做法；密钥按源保存，换 IP 或端口须重新配对 |

- **本机客户端桥的工作方式（路径 A 桌面体验）**：用户在随身 `MacBook` 打开本地 Longe（`127.0.0.1:17310`），顶栏或左栏主机切换器选择远端 `DevPC`。本地 `Longe.Host` 作为原生钉扎 TLS 客户端与 `DevPC:17311` 建立加密连接并管理重连，前端页面无需面对自签证书拦截或混合内容（Mixed Content）限制。
- **TLS 模式写进配对信息**（`tls=pinned`、`tls=public` 或 `tls=untrusted`，缺失或未知值即拒；主机按配对票据记下模式，不信客户端自报）。公信证书的公钥不是主机身份公钥，不能拿 `hfp` 去比对，否则桌面桥会一直误报主机掉包。各模式的 `tlsBinding`：
  - `pinned`：`"spki:" || SHA-256(TLS 叶证书 SPKI)`，其值必须等于 `hfp`；
  - `public`：`"origin:" || publicUrl 的规范化源`，客户端填实际连接的源，主机填自己配置的源，不一致即失败。浏览器读不到证书，反向代理后主机也看不到客户端所见的证书，所以这种模式没有证书级通道绑定，终止 TLS 的代理能看到明文，须由用户信任。
  - `untrusted`：`"origin:" || 实际连接的源`，必须是主机公布的地址之一。没有证书级绑定，只用于路径 C。
  - 模式变化不能由网络响应触发，须由用户在客户端重新粘贴主机给出的连接信息。
- **TLS 版本**：最低 TLS 1.2，只允许 ECDHE + AEAD 套件；系统支持时协商 TLS 1.3。不能强制 1.3：.NET 10 在 macOS 上只有[客户端可选启用 TLS 1.3](https://learn.microsoft.com/dotnet/core/whats-new/dotnet-10/libraries)，macOS 主机上的 Kestrel 仍是 1.2。也不采用 RFC 9266 `tls-exporter`，.NET 尚无[公开接口](https://github.com/dotnet/runtime/issues/112529)。
- **监听地址不等于连接地址**：`--listen 0.0.0.0:17311` 不能写进配对链接。用 `--advertise <host:port>` 指定；未指定时列出本机网卡候选地址让主人选。主机换了 IP，客户端可改地址后按原 `hostId` 与公钥核验，无需重新配对。
- **路径 C 的限制与补救**：
  - **风险**：首次打开时若有人劫持网络，可以冒充主机、替换页面并取走配对码；以后再次跳过警告也有同样风险，登录后还能代你操作。应用层签名补不上这个缺口，配对页与主机端须直说，并建议经 VPN 使用。
  - **控制影响**：经路径 C 配对的设备，档位上限默认 `ask`，主人可在本机放宽到 `acceptEdits` 或 `full`，放宽时再次说明上述风险。主机用 `--browser-untrusted off` 可整体关闭此路径。不发送 HSTS，否则浏览器不再允许跳过警告。
  - **兼容性**：iOS 上的 Safari 可能在接受页面证书后仍[拒绝自签证书的 WebSocket](https://developer.apple.com/forums/thread/792842)，[Cockpit 也记录了同类问题](https://cockpit-project.org/running/safari)。因此浏览器连不上 WebSocket 时，改用同源 HTTPS 流式读取（6.1 的 `events`），游标与复核规则相同。各浏览器能否跳过警告、`isSecureContext` 与 `crypto.subtle` 是否可用须逐一实测；缺任一条件就说明原因并引导改用客户端，不降级为明文或可导出的密钥。
- **反反向代理误配护栏**：未显式传入 `--behind-tls-proxy --public-url https://...` 时，`RemoteDaemonServer` 强制启用自身 TLS，拒收明文 HTTP；开启 `--behind-tls-proxy` 时，强制要求监听地址仅限回环（`127.0.0.1` 或 `::1`），拒绝在非回环网卡上裸奔明文代理后端。代理后的来源地址都是回环，主机不信任 `X-Forwarded-For` 等转发头，限流不能只看 IP。

---

## 3. 四层凭据体系与密码学协议

全链路统一采用 **NIST P-256（`secp256r1`：`ECDSA-P256-SHA256`、`ECDH-P256`）+ `HKDF-SHA256` + `AES-256-GCM`**。该组合在 `.NET`、`Node.js`、macOS 钥匙串、Linux OpenSSL 与所有主流桌面/移动浏览器的 `WebCrypto` 中均具备零外部依赖的原生支持，且与现有 [`Longe.Relay`](../host/Longe.Relay/RelayProtocol.cs) 密码学原语完全对齐。

```mermaid
sequenceDiagram
  participant Owner as 主机所有者 (CLI / 本机 UI)
  participant Daemon as 远程主机 Daemon (:17311)
  participant Client as 客户端 (Longe 桥 / 浏览器)

  Note over Owner,Daemon: 一、首次配对（10 分钟单次有效）
  Owner->>Daemon: longe daemon pair --role operator
  Daemon-->>Owner: 输出配对链接（含 tls 模式、hfp 与 #pair=256-bit）
  Client->>Daemon: TLS 连接（路径 A 钉扎 hfp / 路径 B 公信 HTTPS / 路径 C 接受自签证书）
  Client->>Daemon: POST /remote/v1/pair/hello {epk_c, n_c, helloMac}
  Note over Daemon: 先验 helloMac，不合格只限流，不占槽、不计次
  Daemon-->>Client: {hostId, hostPub, epk_h, n_h, confirm_h, hostSig}
  Note over Client: 核验 SHA256(hostPub)==hfp、hostSig 与 HKDF confirm_h<br/>按 (clientProfile, hostId) 生成独立 P-256 设备密钥对
  Client->>Daemon: POST /remote/v1/pair/finish {confirm_c, enc(deviceName, devicePub, popSig)}
  Note over Daemon: 验 confirm_c 与 popSig → 设备记录落盘 (gen=1) → 槽位 Completed<br/>清零内存配对码；同一 finish 重发返回同一结果
  Daemon-->>Client: {status, deviceId, sessionGen: 1, role, hostSig}（不发会话令牌）

  Note over Daemon,Client: 二、日常无感重连（15 分钟短期会话）
  Client->>Daemon: POST /remote/v1/auth/challenge {deviceId}
  Daemon-->>Client: {hostId, challengeId, challengeNonce, sessionGen, hostSig}
  Note over Client: 用已钉扎 hostPub 验 hostSig（防 IP 漂移/主机掉包）
  Client->>Daemon: POST /remote/v1/auth/verify {challengeId, deviceId, sessionGen, clientNonce, deviceSig}
  Note over Daemon: 原子单次核销 challengeId，核验 Active & gen==sessionGen & deviceSig
  Daemon-->>Client: {sessionToken (15m), sessionGen, role, expiresAt}
```

### 3.1 第 0 层：主机长期身份（`hostId` + `hostIdentityKey`）

- 首次初始化守护功能时生成 `hostId`（`host-` + 32 位小写十六进制随机数）与 `ECDSA P-256` 长期身份密钥对。
- 公钥 SPKI、指纹 `hfp = SHA-256(SPKI)`（64 位小写十六进制）与展示名称存入档案目录 `host-identity-v1.json`（权限 `0600`）；私钥存入主机 `IDeviceSecret` 安全金库（命名空间 `ai.longe.host.daemon`）。
- **防主机掉包（`HOST_IDENTITY_MISMATCH`）**：客户端配对成功后本地持久化 `(hostId, hostPublicKeySpki, hfp)`。后续任何连接中若 TLS 证书公钥（仅 `pinned` 模式）或挑战响应 `hostSig`（路径 A + B）与已记录的 `hostPublicKeySpki` 不符，客户端**立即硬阻断连接**，醒目提示主机身份已变更，绝不发送设备签名或业务请求，也绝不静默覆盖旧指纹；仅在用户明确执行「忘记旧主机并重新配对」后才允许更新。

### 3.2 第 1 层：一次性配对码（256-bit CSPRNG，10 分钟有效）

- **生成与编码**：复用 `RelayProtocol.GeneratePairingCode(32)` 生成 32 字节（256-bit）密码学安全随机秘密，编码为 43 字符无填充 `base64url`（终端同时展示分组 Crockford Base32 便于核对）。绝不允许 6–8 位弱短码直接派生密钥（遵守中继 R-1 / D-104）。
- **配对链接格式与防泄漏**：
  - 客户端直连 URI：`longe://pair?addr=<host:port>&tls=<pinned|public>&hfp=<64hex>#pair=<pairingCode>`
  - 公信 HTTPS 浏览器链接：`https://<domain:port>/#pair=<pairingCode>&hfp=<64hex>`（必为 `public`）
  - 自签证书浏览器链接：`https://<host:port>/#pair=<pairingCode>&hfp=<64hex>&tls=untrusted`（路径 C，与上一种一样附二维码；第一版没有能打开 `longe://` 的手机客户端）
  - `pairingCode` 严格置于 `#` URL 片段中，按 RFC 3986 永不进入 HTTP 请求行、反向代理访问日志或 `Referer`。`RemoteDaemonServer` 若检测到任意请求的 Query String 中误带 `pair=`，立即返回 `400 PAIR_QUERY_FORBIDDEN`。
- **角色预绑定与可选终端二次确认**：
  - 创建配对票据时由主机所有者指定权限上限：`longe daemon pair --role viewer`（默认）或 `--role operator`，可选 `--workspace <id>` 限定可访问项目子集，`operator` 可选 `--max-mode ask|acceptEdits|full`（默认 `full`；路径 C 默认 `ask`）。角色上限保存在主机内存槽位中，不由客户端自报决定。
  - 默认采用「预授权单次票据」模式（适配 SSH 生成配对码后离开终端的无头场景）；附加 `--confirm` 时，握手完成后在主机前台终端或本机受信界面展示客户端设备名与公钥短指纹，经主人确认后才落盘激活。等待期间客户端重发同一 `finish` 查询结果；主人拒绝或超时后得到确定的拒绝码。
- **单槽位、防爆破与零明文落盘**：
  - 同一时刻至多保留 **1 个**待配对槽位；新建配对自动作废前一个未完成槽位（延续宿主 R-76）。
  - `hello` 必须带 `helloMac`：以 `HKDF-SHA256(pairingCode, "longe-daemon/v1/pair-hello")` 为密钥，对 `epk_c || n_c || hfp || tlsBinding` 算 HMAC。验不过只限流并返回统一的 `PAIR_UNAVAILABLE`，不占槽位、不计失败次数，也不透露有没有待配对名额。否则网络上任何人不知道配对码也能耗掉名额。
  - 配对握手基于临时 `ECDH-P256` 与 `pairingCode` 经 `HKDF-SHA256("longe-daemon/v1/pair-handshake")` 派生双向确认标签与临时 `AES-256-GCM` 信封密钥；客户端在加密信封内提交 `devicePublicKey` 及对握手转录摘要的私钥持有证明签名 `popSig`。握手中断后，持有配对码的客户端可重新 `hello`，旧握手随之作废。
  - **`finish` 幂等**：设备记录落盘成功后槽位才转 `Completed`。在原 10 分钟内重发同一 `finish` 字节，返回 `AwaitingConfirm` 或同一 `deviceId`，不新建设备；不同字节一律拒绝。响应带 `hostSig`，不含会话令牌，客户端随后走挑战登录。为此只保留 `finish` 摘要与结果，不保留配对码。进程若恰在落盘后退出，客户端须重新配对，多出的设备条目由主人吊销。
  - 同一活跃槽位在 `helloMac` 通过后累计 **3 次**确认标签或签名校验失败、超过 10 分钟有效期、或触发紧急断开时，立即作废槽位并用 `CryptographicOperations.ZeroMemory` 清零内存中的 `pairingCode`。明文配对码永不写入磁盘。

### 3.3 第 2 层：长期设备身份与设备账本（`remote-devices-v2.json`）

- **每主机独立设备密钥**：客户端按 `(本机档案, hostId)` 独立生成一把 `ECDSA P-256` 密钥对，不同远程主机之间绝不复用同一把设备私钥。
- **主机账本结构与向前兼容**：
  - 在档案目录以 `0600` 原子写入 `remote-devices-v2.json`（保留现有 `remote-access-v1.json` 不破坏 D-16 / D-103 旧版回退兼容，首次启动可只读导入 v1 已吊销墓碑与代次）。
  - 每条 `RemoteDaemonDeviceRecord` 记录：`deviceId`（`dev-` + 32 位十六进制）、`deviceName`、`publicKeySpkiBase64`、`publicKeyFingerprint`、`role`（`viewer` | `operator`）、`allowedWorkspaces`（`null` 表示跟随主机已授权项目，或显式列表）、`maxMode`（`ask` | `acceptEdits` | `full`，仅 `operator` 有意义，缺失按 `ask`）、`tlsMode`（配对时的连接方式）、`generation`（从 `1` 单调递增）、`pairedAtUtc`、`lastActiveUtc`、`state`（`Active` | `Revoked`）、`revokedAtUtc`、`revokeReason`（封闭枚举：`OwnerRevoked` | `EmergencyDisconnect`）。改角色后设备仍是 `Active`；存储故障是内存熔断，当时写不进账本，两者都不是吊销原因。
  - **墓碑保留不物理抹除**：吊销设备时将 `state` 置为 `Revoked`、`generation := generation + 1` 并记录时间与原因，不删除记录，使被吊销设备重连时确定性收到 `403 REMOTE_DEVICE_REVOKED` 而非模糊的未注册错误；禁止将已吊销记录改回 `Active`（重新配对必须生成新 `deviceId` 与新密钥对）。

### 3.4 第 3 层：15 分钟短期连接会话与无 Cookie 防 CSRF

- **挑战—响应登录**：
  1. `POST /remote/v1/auth/challenge`：输入 `{ deviceId }`。主机核验设备处于 `Active` 后，签发 60 秒有效、一次性 32 字节随机挑战 `challengeNonce`（内存挑战池设容量上限，按设备与全局限速，直连时另按 IP），并用 `hostIdentityKey` 对 `("longe-daemon-host-auth/v1" || hostId || deviceId || sessionGen || challengeId || challengeNonce || tlsBinding)` 签名返回。`sessionGen` 是设备当前代次：主机改了角色后客户端从这里得知新代次，不必重新配对。签名转录与 MAC 输入一律用带长度前缀的规范编码，不直接拼接。
  2. `POST /remote/v1/auth/verify`：客户端先验 `hostSig`，再用设备私钥对 `("longe-daemon-device-auth/v1" || hostId || deviceId || sessionGen || challengeId || challengeNonce || clientNonce || tlsBinding)` 签名提交。主机在同一临界区内原子核销 `challengeId`（不存在或已消费立即拒绝防重放）、复核 `device.State == Active && device.Generation == sessionGen` 并验签。
  3. 验证通过后在内存中签发 **15 分钟有效**的 `RemoteSession`（256-bit 随机 `sessionToken`，绑定 `deviceId`、`sessionGen`、`role`、`allowedWorkspaces`、`expiresAtUtc`）。
- **零 Cookie、纯 Bearer + WebSocket 首帧鉴权**：
  - 所有 HTTP 请求均通过 `Authorization: Bearer <sessionToken>` 携带内存令牌，**绝不设置浏览器 Cookie**，从机制上彻底消除跨站请求伪造（CSRF）与跨站 WebSocket 劫持（CSWSH）；浏览器模式（路径 B、C）下额外强制校验 `Origin`。
  - `/remote/v1/stream` WebSocket 建立后 5 秒内须发送首帧 `{ "op": "hello", "sessionToken": "..." }`（对齐 [`WiringRoutes.cs`](../host/Longe.Host/WiringRoutes.cs) 模式），并在到达 80% 有效期（12 分钟）时由客户端静默完成挑战续期并发送 `{ "op": "reauth", "sessionToken": "..." }` 无缝续租，不断流。
  - **O(1) 即时吊销**：主机每次收发 HTTP 请求或写出 WebSocket 帧前均在内存复核 `IsDeviceLive(deviceId, sessionGen)`；一旦执行 `revoke`、`disconnect-all` 或修改设备角色、档位上限或项目范围（触发 `generation + 1`），从主机提交变更起 100ms 内（在服务端测量）停发业务帧并断开旧代次 WebSocket。被吊销返回 `403 REMOTE_DEVICE_REVOKED`；只是改了角色则返回 `401 REMOTE_SESSION_STALE`，客户端自动重新挑战。
  - **`disconnect-all` 等于吊销全部设备**（沿用 R-76 与现有代码），之后每台都要重新配对，执行前须明确确认。只想暂时关端口用 `daemon disable`，它不吊销设备；现有 `SetEnabled(false)` 会吊销全部设备，不能直接拿来实现 `disable`。

---

## 4. 显式状态机规格

遵循仓库显式状态机规范（单一枚举真相源、带前态原子 CAS 转换、显式结果未知态、单一门函数、固定关闭顺序），本模块禁止用多个散落布尔或可空时间戳拼凑阶段。四组核心状态机定义如下：

### 4.1 四组生命周期与合法转换

| 状态机 | 单一状态枚举（终态加粗） | 合法转换（带前态条件，其余一律拒绝） | 并发仲裁与失败出口 |
| --- | --- | --- | --- |
| **1. 远程监听生命周期**<br/>`DaemonListenerState` | `Disabled`、`Starting`、`Listening`、`Draining`、`Faulted(code)` | `Disabled → Starting → Listening`<br/>`Starting → Faulted(code) → Disabled / Starting`<br/>`Listening → Draining → Disabled` | 关闭顺序固定：先转 `Draining` 封死新连接与新挑战 → 向活跃流发关闭通知 → 有界等待在途 HTTP 返回（**不终止** `AgentDesk` 正在运行的后台任务）→ 释放端口转 `Disabled` |
| **2. 配对名额状态机**<br/>`PairingSlotState` | `Pending`、`Handshaking`、`AwaitingConfirm`、**`Completed`**、**`Cancelled`**、**`Expired`**、**`FailedClosed(reason)`** | `Pending → Handshaking`（`helloMac` 通过后原子占位）<br/>`Handshaking → Handshaking`（持码客户端重新握手，失败计数不清零）<br/>`Handshaking → AwaitingConfirm`（仅 `--confirm`）或 **`Completed`**<br/>`AwaitingConfirm →` **`Completed`** / **`Cancelled`**<br/>任意非终态 `→` **`Cancelled`** / **`Expired`** / **`FailedClosed`** | 同一时刻至多 1 个非终态槽位；进入任一终态时在同一把锁内清零 `pairingCode` 字节，终态永不重开；时钟到期仅触发状态检查与原子结案 |
| **3. 设备账本状态机**<br/>`DeviceLedgerState` | `Active`、**`Revoked(reason, atUtc)`** | 创建即 `Active(gen=1)`<br/>`Active(gen) →` **`Revoked(reason, atUtc)`**（同时 `gen := gen + 1`）<br/>`Active(gen) → Active(gen + 1)`（仅主机本地改角色、档位上限或项目范围，旧代次会话即刻失效，客户端按挑战返回的新代次重新认证） | 磁盘写失败（`STORAGE_PAUSED`）时内存立刻降级切断全部活跃远端会话且拒绝新请求（对齐 `RemoteAccessStore.PersistLocked`）；已 `Revoked` 记录永不转回 `Active` |
| **4. 远端提交与审批**<br/>`RemoteCommandState` / `RemoteDecisionState` | 客户端提交：`Idle`、`Submitting(reqId)`、`OutcomeUnknown(reqId)`、**`Accepted(seq)`**、**`Rejected(code)`**<br/>服务端待审卡：`Pending`、**`Approved(byDevice, gen)`**、**`Rejected(byDevice, gen)`**、**`Superseded(reason)`** | 提交断网/超时：`Submitting(reqId) → OutcomeUnknown(reqId)`（先按原 `reqId` 调只读 `lookup`；同内容重发沿用原号，改内容须先作废原号）<br/>审批卡：`Pending →` **`Approved`** / **`Rejected`** / **`Superseded`**（任务停止、本地改档，或来源设备被吊销） | 幂等键 `= (sessionId, requestId)`，尚无会话的 `create` 用 `(deviceId, requestId)`；载荷摘要和设备是比对项，不进键：都相同则回放原结果，任一不同报 `409 CONFLICT`；多设备同时点批准/拒绝以 `Pending` 为前态原子 CAS，首写者赢，其余收到已决议状态 |

### 4.2 单一授权门函数与「读不落账」

- **单一门函数 `RemoteDaemonPolicy.Authorize`**：在 `Longe.Core` 纯函数中集中判定 `(daemonEnabled, deviceRecord, sessionIdentity, capability, sessionStoredMode, requestedAction, confirmationBinding)`，同时产出：
  1. 命令守卫裁决：`Allow` / `AllowWithClampedMode` / `AllowConfirmed` / 具体拒绝码；
  2. 读面能力投影：`GET /remote/v1/host` 与会话快照直接带出当前设备对当前会话「能做什么、不能做的结构化原因码（如 `REMOTE_ROLE_FORBIDDEN`、`REMOTE_FULL_ACCESS_CLAMPED`、`REMOTE_EXECUTOR_RESTRICTED`）」，前端与 CLI 直接消费该投影，不另写第二套权限判断。
- **读不落账（Pure-Read Invariant）**：`GET /remote/v1/host`、`GET /remote/v1/projects`、`POST /remote/v1/workbench/query`（动词以 6.1 的白名单为准）严格零副作用——不写日志事件、不消费确认卡、不推进审批状态、不触发钥匙串弹窗或外网调用。

---

## 5. 双档设备权限、有效权限钳制与远程审批

### 5.1 权限矩阵（本机主人 vs 远程操作设备 vs 远程查看设备）

| 能力项 | 本机主人 (`127.0.0.1:17310` / 主机 CLI) | 远程操作设备 (`operator`) | 远程查看设备 (`viewer`) | 远程拒绝错误码 |
| --- | :---: | :---: | :---: | --- |
| 查看已授权项目、会话列表、全文与搜索（Q7） | ✓ | ✓（限设备允许的项目） | ✓（限设备允许的项目） | 越出设备项目范围返 `403 REMOTE_WORKSPACE_FORBIDDEN` |
| 查看仅本机记忆、无痕会话、未绑定项目的会话（Q7：默认排除） | ✓ | — | — | `403 REMOTE_CONTENT_FORBIDDEN`，列表中不出现 |
| 订阅实时流式输出、思考过程、工具轨迹与差异预览 | ✓ | ✓ | ✓ | — |
| 新建/分叉/归档会话、保存草稿、上传/移除附件、写入/删除记忆（Q7） | ✓ | ✓ | — | `403 REMOTE_ROLE_FORBIDDEN` |
| 发送消息（`submit`）、运行中插话（`steer`）、停止任务（`stop`） | ✓ | ✓ | — | `403 REMOTE_ROLE_FORBIDDEN` |
| 回答 Agent 选择题访谈（`answer` / `ask_user`） | ✓ | ✓ | — | `403 REMOTE_ROLE_FORBIDDEN` |
| 在主机已配好的模型提供方之间切换会话模型（`route`） | ✓ | ✓（仍受 R-10 / D-107 出域水位约束） | — | `403 REMOTE_ROLE_FORBIDDEN` |
| 切换会话权限为「计划模式」（`plan`）或「逐次询问」（`ask`） | ✓ | ✓ | — | `403 REMOTE_ROLE_FORBIDDEN` |
| 切换会话权限为「允许编辑」 | ✓ | 设备上限允许时可以，须再确认一次 | — | `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 切换会话权限为「完全访问」（Q1） | ✓ | 设备上限为 `full` 时可以，须再确认一次 | — | `403 REMOTE_CAPABILITY_FORBIDDEN` |
| **批准项目内文件修改（`decide`: `fileWrite` / `fileCreate`）** | ✓ | **逐次结构化确认**；有效档位为 `acceptEdits` 或 `full` 时免确认 | — | `viewer` 返 `REMOTE_ROLE_FORBIDDEN`；缺绑定摘要返 `REMOTE_CONFIRMATION_REQUIRED` |
| **批准命令（`decide`: `command`）** | ✓ | **逐次结构化确认**；有效档位为 `full` 时免确认 | — | 同上 |
| 批准单次沙箱放宽、命令转后台 | ✓ | 设备上限为 `full` 时可以 | — | 沙箱放宽返 `403 REMOTE_SANDBOX_RELAX_FORBIDDEN`，转后台返 `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 批准计划契约与计划修订（`projectPlan` / `projectPlanAmend`） | ✓ | ✓，随后执行的档位不超过设备上限 | — | 超过上限返 `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 批准联网，仅限本次（`AskOnce`） | ✓ | ✓ | — | 整段会话的联网授权返 `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 批准其余种类：资源写入、六辔、任务板 | ✓ | —（硬拒） | — | `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 拒绝任意待审项（含上一行各类） | ✓ | ✓ | — | `403 REMOTE_ROLE_FORBIDDEN`；允许拒绝，任务才不会卡死 |
| 审批弹窗「允许编辑并批准 / 完全访问并批准」快捷升档（D-45 ④） | ✓ | 不超过设备上限时可以 | — | `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 打开或操控交互式终端（`TerminalHub`） | ✓ | —（硬拒） | — | `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 读取/录入/修改模型提供方 API Key 或远端账户主凭据（R-8） | ✓ | —（硬拒） | — | `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 新增本机项目目录授权、安装/卸载/停用应用、开发者打包 | ✓ | —（硬拒） | — | `403 REMOTE_CAPABILITY_FORBIDDEN` |
| 开启/关闭远程端口、生成配对码、查看/吊销其他配对设备 | ✓ | —（硬拒） | — | `403 REMOTE_CAPABILITY_FORBIDDEN` |

### 5.2 远端回合的有效档位与设备上限

会话的档位（`Plan` / `Ask` / `AcceptEdits` / `Full`）存在会话状态里。远端与本机共用这一档位，远端介入过的回合再受该设备的上限约束：有效档位取两者中较严的一个，直到主人在本机明确放开。

设备上限默认 `full`，与 Cindy 一样跟随会话：会话已是「完全访问」时，手机发来的指令也直接执行。新会话仍默认 `ask`（D-40），远端切到 `full` 要确认一次。不想让某台设备这样做，就在本机把它的上限调低；路径 C 的设备默认就是 `ask`。

| 回合状态 `RemoteTurnState` | 有效档位 | 怎样进入 |
| --- | --- | --- |
| `LocalOnly` | 会话存储档位 | 本机发起，远端没有发过指令 |
| `Clamped(deviceId, gen, cap, seq)` | `min(StoredMode, cap)`，严格顺序 `plan < ask < acceptEdits < full` | 受理远端的 `submit`、`steer`、`answer` 或计划批准 |
| `Released(accessSeq)` | 会话存储档位 | 主人在本机受信界面选 `acceptEdits` 或 `full` |

  1. **何时钳制**：状态写入日志，由派生子任务和重启后的续跑一并继承。多台设备先后介入时，`cap` 取其中最严的。查看、停止、拒绝，以及批准单个文件、命令或联网项，都不带来新指令，不触发钳制。插话受理前已启动的命令按原授权跑完。
  2. **本机改档立即放行（Q8，维持 D-45）**：主人在本机选 `acceptEdits` 或 `full`，回合转为 `Released`，新档位覆盖的待审项马上执行，其余继续等待。选 `plan` 照常立刻收紧，选 `ask` 只改档位、不放开。代价是手机刚发来的命令也会随之执行，界面须在切换前列出将被放行的项和发来它的设备。
  3. **上限低于会话档位时，只认远端介入之后的动作**：例如设备上限为 `ask`、会话原本就是 `full`，不自动放行，否则上限形同虚设。现有 `ChangeAccess` 遇到同档会直接返回，须改为：`Clamped` 状态下再选一次同档也算明确放开，并写日志。本机界面给出「恢复完全访问并继续」按钮；审批弹窗里的「完全访问并批准」（D-45 ④）效果相同。放开请求带主人所见的 `seq`，其后又有新的远端指令就报 `STALE`，请主人看过再选。
  4. **放开只到下一条远端指令为止**：远端再次 `submit`、`steer`、`answer` 或批准计划时，重新进入 `Clamped`。远端设备自己改档不算本机放开。
  5. **远端改档**：可选不超过设备上限的任一档，改动写入会话档位。升到 `acceptEdits` 或 `full` 须带 `confirmed: true` 与 `expectedSeq`，由主机校验，不能只靠客户端弹窗。升档后按 D-45 放行新档位覆盖的待审项，确认界面先列出这些项。
  6. **沙箱**：有效档位低于 `full` 时，命令按 D-115 在沙箱内运行；`full` 不进沙箱，与本机相同。只有上限为 `full` 的设备可批准单次放宽。
  7. **显示**：不改主人落盘的档位。快照带 `effectiveAccessMode`、`clampReason` 与来源设备名，横幅写明当前为何须确认；处于 `full` 时用警示色标明。
  8. **吊销时收尾**：吊销设备时，作废它尚未执行的排队消息，停止最近一条指令来自它的回合，其待审项转 `Superseded(DeviceRevoked)`，之后本机改档不会把它们放行。已启动的命令不强杀，界面列出并可手动停止。改角色或上限不停任务，只按更严的上限重新计算。
  9. **执行者门禁**：内置 `Longe Agent`（及同样走宿主逐次差异确认的桌面受控路径）支持上述规则；宿主拦不住写入的外部本机 CLI Agent（M7 R-51）在远端仅允许只读，写请求返 `403 REMOTE_EXECUTOR_RESTRICTED`。

**远端可用 `full` 的代价（Q1 已接受）**：手机失窃且未吊销时，持有者可运行不进沙箱的命令，读到主密钥、管理凭据和主机身份私钥，也能再配一台设备。只吊销手机，可能赶不走攻击者。补救如下：

- 任何新设备完成配对、设备上限被放宽，都立即提示本机和其他在线的 `operator` 设备，并写入不可由远端接口删除的记录。同一用户的不受限命令仍可能改动本地文件，所以这份记录不是防篡改证据。
- 吊销上限曾为 `full` 的设备时，列出在它之后配对的所有设备供一并吊销，并提供「按失窃处理」：吊销全部设备、作废 CLI 管理凭据、更换主机身份，提示重新录入模型密钥并到提供方处作废旧密钥。CLI 用 `longe daemon revoke <device-id> --compromised`。
- 这些步骤无法清除攻击者已植入系统的程序；界面须说明，不得显示为「已恢复安全」。

### 5.3 远程结构化审批绑定与可追溯审计

远程 `operator` 设备提交批准请求 `POST /remote/v1/workbench/approve` 时，载荷必须完整绑定：

```json
{
  "requestId": "req-7f9a...",
  "sessionId": "32-char-hex",
  "taskId": "task-...",
  "decisionId": "dec-...",
  "expectedKind": "fileWrite",
  "expectedSeq": 42,
  "payloadSha256": "64-char-hex-of-canonical-diff-or-command-spec",
  "approve": true
}
```

- **字节级核对**：服务端重算当前待审项（目标文件路径 + 基准文件哈希 + 拟写入内容摘要，或命令 argv + 工作目录 + 沙箱策略）的规范化 `SHA-256`，与 `payloadSha256`、`expectedKind`、`expectedSeq` 恒定时间比对；任一字节失配或设备代次已变更即拒绝执行。
- **确定的拒绝码**：序号、摘要、种类或待审项已变，返 `409 STALE_DECISION`；缺绑定字段返 `400 REMOTE_CONFIRMATION_REQUIRED`；角色、能力不够返 `403`。
- **拒绝夹带升档**：远程入口用独立的输入类型，不直接反序列化成本机的 `ReviewInput`。`mode` 在批准 `projectPlan` 时必填，在批准文件或命令时可选（对应 D-45 ④，升档须带 `confirmed: true`），均不得超过设备上限；超限、其他种类带 `mode`，或任何请求带 `revise`，即返 `403 REMOTE_CAPABILITY_FORBIDDEN`。批准的种类是封闭表：`fileWrite`、`fileCreate`、`command`、`projectPlan`、`projectPlanAmend` 和仅限本次的联网。摘要相应覆盖计划内容或联网请求。带 `EscalationReason` 或 `ContinueInBackground` 的命令，只有上限为 `full` 的设备可批准，其余设备只能拒绝。
- **双账本留痕**：批准或拒绝落入会话 `Journal` 事件与宿主 `RearviewLedger`，显式记录 `(actor: "remote", deviceId, deviceName, sessionGen, decisionId, payloadSha256)`，事后在主机 `./lg` 与界面均可查明「哪一次改动是由哪台远端设备批准的」。

### 5.4 参照 Cindy：权限怎样做得顺手

Cindy 把主人自己的桌面、手机和远程控制视为平等入口，[只遵循任务自身的档位](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/docs/dev-rules/execution-policy-controller.md)；访客才另加限制。手机可以切档、批准计划和处理待审项。本方案照此办理。差别在于 Cindy 靠账号识别设备，Longe 靠配对密钥识别，主机上的命令又可能碰到这些密钥，所以另加设备上限和失窃处理。

| Cindy 的做法 | M18 怎样处理 |
| --- | --- |
| 授权判断[收口到一个控制器](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/docs/dev-rules/execution-policy-controller.md)，入口不得各加确认 | **采用**。`RemoteDaemonPolicy.Authorize` 是唯一判断处，路由、界面和 CLI 不另写权限判断 |
| 远端可[切换权限档位、处理待审项](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/packages/device-link/src/allowlist.ts) | **采用**，含 `full`（Q1）。另加按设备的上限，主人可在本机调低 |
| 切到完全访问[须先确认](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/packages/maker-shared/src/permissionMode.ts) | **采用并加严**。远端升到「允许编辑」或「完全访问」都要确认，且由主机校验 |
| 改到完全访问时[放行待审项](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/packages/maker-core/src/agents/pi/index.ts) | **采用**，即 Q8。补上「只认新动作」和 `seq` 核对 |
| 有设备连入时[本机提示，并可当场撤销](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/apps/desktop/help-knowledge/remote.md) | **采用**。新设备完成配对、设备连入时，本机界面提示设备名与上限，附「吊销」；无头主机在 `longe daemon devices` 与诊断中可查。提示不阻塞连接 |
| 撤销时[断开连接并清理该设备的状态](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/apps/desktop/src/main/device-link/index.ts) | **采用并扩大**，连同它发起的任务一起收尾，见 5.2 第 8 条。Cindy 可恢复设备，Longe 的吊销不可恢复，须重新配对 |
| [自动审查档](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/docs/dev-rules/execution-policy-controller.md)：低中风险自动继续，高风险先退回重想，多次后再问人 | **暂不采用**。D-40 已定等 AI 审批器实现后再加。届时作为独立一档，审查不可用时退回问人，不把模型判断当作安全边界 |
| 同账号设备自动出现；可开[远程终端](https://github.com/makecindy/cindy/blob/a39754e0e6c2ccad79e4be2fa5798487b5f3cef5/packages/device-link/src/remoteTerminal.ts) | **不采用**。Longe 没有云账号，仍须配对；终端绕开会话档位与审批记录 |

---

## 6. 传输无关的远程工作台协议与断线恢复

### 6.1 封闭路由契约（`/remote/v1/*`）

`RemoteDaemonServer` 全部端点均纳入 `EndpointDataSource` 契约门禁（`contracts/ROUTES.md` 的远程套件扩展）：

| 方法与路径 | 鉴权要求 | 读写属性 | 用途 |
| --- | --- | --- | --- |
| `GET /remote/v1/ping` | 无（公开最小探针，限速） | 纯读 | 仅返回协议版本 `remoteDaemon/v1`、`hostId`、`hfp`，只作提示，不作身份依据（不暴露主机名、项目数或应用列表） |
| `POST /remote/v1/pair/hello` | 有效配对槽位 | 状态转换 | 验 `helloMac`；临时 P-256 ECDH 握手第一步，返回主机身份签名与 `confirm_h` |
| `POST /remote/v1/pair/finish` | 握手上下文 + `confirm_c` | 状态转换 | 验证 `pairingCode` 与设备公钥 `popSig`，落盘设备并返回登记结果；同一请求可重发查询，不签发会话 |
| `POST /remote/v1/auth/challenge` | 已注册 `Active` `deviceId` | 受限挑战池 | 签发 60s 单次随机挑战与 `hostSig` |
| `POST /remote/v1/auth/verify` | 单次 `challengeId` + `deviceSig` | 内存建会话 | 核销挑战，签发 15 分钟内存 `sessionToken`（支持活跃期无感续期） |
| `POST /remote/v1/auth/logout` | `Bearer sessionToken` | 内存清会话 | 主动销毁当前短期连接会话 |
| `GET /remote/v1/host` | `Bearer sessionToken` | 纯读 | 返回主机展示名、当前设备角色、能力投影表、可用模型列表（无密钥）与运行中任务概览 |
| `GET /remote/v1/projects` | `Bearer sessionToken` | 纯读 | 返回该设备可见的主机已授权项目列表（`workspaceId`、展示名、状态 `Present`/`Moved`） |
| `POST /remote/v1/workbench/query` | `Bearer sessionToken`（`viewer`+） | 纯读 | 封闭只读动词白名单：`list`、`snapshot`、`lookup`、`search`、`files`、`attachment`、`materialCard`、`memoryList`、`output` |
| `POST /remote/v1/workbench/command` | `Bearer sessionToken`（仅 `operator`） | 幂等写 | 封闭操作动词白名单：`create`、`fork`、`organize`、`draft`、`attach`、`detach`、`erase`、`submit`、`void`、`steer`、`stop`、`answer`、`route`、`access`（不超过设备上限）、`compress`、`memorySave`、`memoryDelete` |
| `POST /remote/v1/workbench/approve` | `Bearer sessionToken`（仅 `operator`） | 幂等单次写 | 对 5.3 封闭表内的待审项作绑定摘要的批准；对任意待审项作拒绝 |
| `GET /remote/v1/stream` | WebSocket 首帧 `hello`（`viewer`+） | 双向事件流 | 按会话订阅增量日志事件、实时模型流分片（`turn.delta`）、待审卡通知、多设备审批决议广播与吊销实时断流 |
| `POST /remote/v1/events` | `Bearer sessionToken`（`viewer`+） | 纯读流 | WebSocket 不可用时的替代：请求体带订阅与三游标，响应为 HTTPS 分块事件流；内容、上限、逐帧活性复核与 `stream` 相同，令牌到期前用新令牌重连 |

`turn.delta` 是新增工作：现有界面靠快照取进度，宿主没有现成的实时分片推送。#426 须在 `AgentDesk` 增加有界分片缓冲，并定下单帧、单附件、单连接待发队列的上限。慢客户端超限时断开该连接，由它按游标重连，不得阻塞模型流或其他订阅者。上限取值由实现实测后写进契约。

### 6.2 断线恢复、三游标对齐与防重复扣费

Daemon 进程独立持有 `AgentDesk` 任务生命周期，网络连接仅作为观察与提交管道：

1. **客户端断连绝不取消任务**：多台设备订阅同一会话时采用显式引用计数；客户端合盖、切网或关闭页面只移除该 WebSocket 订阅者，运行中的模型流与沙箱命令继续执行，停在待审批的任务保持 `Pending`。
2. **三游标严格分离（防漏字、防重复气泡）**：
   - `committedSeq`（持久水位）：`Journal` 已落盘的连续事件序号，只越过已结算的连续前缀；
   - `(streamEpoch, deltaSeq)`（实时流分片序号）：当前未结算回合在内存中的流式增量块序号；
   - `displaySeq`（客户端展示位置）。
   - 重连后客户端先发 `{ op: "subscribe", sessionId, afterCommittedSeq, lastStreamEpoch, lastDeltaSeq }`：服务端先补齐 `(afterCommittedSeq, currentCommittedSeq]` 的已落盘事件；若该回合仍在流式输出且 `streamEpoch` 连续则接着补发缺失分片，若分片缓冲已滑出窗口则直接下发当前回合的已累积快照文本并标明对齐位置，客户端幂等替换在途气泡，绝不把全文再次拼到旧增量末尾。
3. **提交结果未知时的唯一恢复动作**：
   - 客户端发出 `submit` / `steer` / `answer` / `approve` 前先在本机保存 `(hostId, sessionId, requestId, payloadSha256)`；
   - 超时或断网后界面显示「连接中断，正在核对原请求…」（`OutcomeUnknown`），重连后先调纯读 `lookup(sessionId, requestId)`：已受理则直接接回该运行流。查无记录不等于永远不会受理，旧请求可能仍在路上。用户重发同一内容必须沿用原 `requestId`；改了内容则先用 `void` 作废原号，得到确定结果后再用新号提交。**绝不后台自动换新 `requestId` 重发**。
4. **Daemon 进程重启恢复**：沿用 `Journal.Recover`，重启前未走完的模型请求与外部工具诚实落为 `interrupt` / 待核对状态，绝不在启动时静默重放未完成的写盘或付费模型调用。

---

## 7. 无桌面（Headless Linux）部署、密钥金库与 CLI 体系

现有 `Longe.Host` 在 Linux 上存在两处桌面环境强假设：① [`LinuxSecretService.cs`](../runtime/workbench/Longe.Agent/LinuxSecretService.cs) 依赖 `/usr/bin/secret-tool` 与 `/run/user/<uid>/bus` D-Bus 会话总线；② [`ProjectPicker.cs`](../host/Longe.Host/ProjectPicker.cs) 依赖 `/usr/bin/zenity` 图形选目录弹窗。无图形界面的 Linux 服务器（如 Ubuntu Server SSH 部署）必须补齐以下三块原生能力：

### 7.1 无头信封加密盲金库（`HeadlessEnvelopeSecretStore`）

- **只提取加密原语**：[`EnvelopeSecretVault`](../runtime/worker/Longe.Worker/Secrets/EnvelopeSecretVault.cs) 绑定了 `IWorkerStore`、调用登记与租户范围，不能整体下沉。只把 `AES-256-GCM` 信封加解密提取为共享组件，Worker 行为与既有密文格式不变，另写 `IDeviceSecret` 实现：
  - 每条密钥生成独立随机 `AES-256-GCM` 数据密钥（DEK），密文绑定 `AAD = (profileFingerprint || serviceName || partition)`；
  - DEK 由 32 字节主密钥（KEK）二次 `AES-256-GCM` 包裹后存于档案 `vault-v1/`（目录 `0700`、文件 `0600`）。
- **主密钥（KEK）来源与安全校验**：
  - 支持两种无头 KEK 提供方式：① `systemd` 原生加密凭据（`LoadCredentialEncrypted=` 注入 `$CREDENTIALS_DIRECTORY/longe-master.key`）。常驻服务是 `systemd --user`，用户级加密凭据要 [systemd 256 起](https://man7.org/linux/man-pages/man1/systemd-creds.1.html)才有，须实测可用才提供，不可用时明确报错，不悄悄降级；② 默认方式，显式初始化的本机所有者只读主密钥文件（如 `~/.config/longe/master.key`，强制经 `LocalPathProbe` 校验：常规文件、非符号链接、属主 `== geteuid()`、组与其他用户读写执行权限全零 `0400`/`0600`、不在工作区或临时目录内）。Worker 现有的 `MountedKeyFileKekProvider` 没有这些检查，不能直接复用。
  - **平台选择优先级**：macOS 固定使用 `DeviceKeychain`；Linux 桌面存在可用 Secret Service 时默认沿用 `LinuxSecretService`；无头 Linux 须经 `longe daemon init --secret-backend keyfile`（或 `systemd-credential`）显式启用，不静默弱化桌面端策略。
  - **统一入口**：现有代码在多处各自创建密钥存储（`PlatformAccountSecret`、`TeamMemberCredentialStore`、`UsageService`、`ProviderHub`、`WebService`、`GoClient`），须改由同一工厂选后端，否则部分密钥仍会去找 `secret-tool`。切换后端不自动搬迁旧密钥，命令须列出需要重新录入的项。
  - **挡住 Agent 命令**：D-115 沙箱只限制写，不限制读和联网。项目命令能读到同一用户的 `owner.key`、主密钥文件、`vault-v1/` 和 `$CREDENTIALS_DIRECTORY`，也能自己运行 `longe daemon pair`。无头金库与 CLI 管理开放前，命令沙箱须对这些路径拒读，子进程环境须去掉 `CREDENTIALS_DIRECTORY`，并有从沙箱内读取和配对都失败的反例。Linux 的 Landlock 只能放行、不能在已放行目录下单独排除，读规则须按允许集设计；内核或系统做不到时，对应能力保持关闭。拒读只覆盖沙箱内的命令：主人在本机选「完全访问」、逐条放宽沙箱，或运行不受宿主沙箱约束的外部 Agent（M7）时，这些文件仍可被读到，属于剩余风险，已随 Q1、Q3、Q6 的裁定接受。远端切到「完全访问」时也一样。另有两项 Linux 限制：沙箱内仍能列出受保护目录里的文件名，只是读不到内容；完全访问或单次放宽的命令不装 Landlock 规则，可以读到这些文件，而 macOS 上仍拒读。
  - **严守工作台 R-8 红线**：金库只做落盘加密存储；**严禁从环境变量、`.env` 或命令行参数直读模型提供方 API Key**；所有密钥写入后只写不回显，读取缓冲用毕立即 `ZeroMemory`。

### 7.2 主机与客户端 CLI 命令设计（扩展 `tools/longe`）

所有远程守护管理与无头主机配置命令仅在主机本地执行，由运行中的宿主单写：CLI 调本机接口，不旁路改档案文件（项目目录映射按 D-87 归宿主持有）。宿主未运行时报错并提示先启动。R-73 现在只准本机受信界面改远程开关，而 CLI 以 `lg` 身份连接。Q6 已放开，#423 据此修订 R-73，新增独立的 CLI 管理身份：仅限本机、交互终端和下列动词；`enable`、`pair --role operator`、放宽设备上限、`disconnect-all` 须在终端输入确认。「挡住 Agent 命令」的反例通过前，该身份不启用。

```bash
# 1. 在远程主机（DevPC / Linux Server）初始化并开启守护端口
longe project add ~/Code/my-service             # 无 zenity 环境下授权项目目录（做符号链接与敏感路径校验）
longe project list                              # 查看已授权项目与 workspaceId
longe model set-key anthropic                   # 从关闭回显的 TTY stdin 读入 API Key 封入安全金库（禁命令行明文参数）

longe daemon enable --name "DevPC" --listen 0.0.0.0:17311 --advertise 192.168.1.20:17311
longe daemon pair --role operator               # 生成 10 分钟一次性配对链接（浏览器链接附二维码；默认 viewer，主力设备选 operator）
longe daemon pair --role operator --browser     # 没有公信证书时生成浏览器链接（会有证书警告，上限默认 ask）
longe daemon set-device dev-8a3f... --max-mode ask   # 改设备档位上限（放宽须确认；也可改 --role、--workspace）
longe daemon confirm <pairingId>                # 允许等待确认的设备接入（须核对指纹并确认；--reject 为拒绝）
longe daemon devices                            # 查看已配对设备、角色、档位上限、代次、在线状态与最近活跃时间
longe daemon revoke dev-8a3f...                 # 单设备即时吊销并切断活跃流
longe daemon revoke dev-8a3f... --compromised   # 按失窃处理：吊销全部设备、更换管理凭据与主机身份（须确认）
longe daemon commands                           # 列出吊销后仍在运行的命令
longe daemon stop-command <commandId>           # 停止其中一条
longe daemon disconnect-all                     # 紧急吊销全部设备，之后都要重新配对（须确认）
longe daemon disable                            # 优雅排空并关闭 17311 远程监听（保留已配对设备，不影响本机 17310 与后台任务）

# 2. 在随身设备（MacBook / 另一台工作站）配对与连接
longe connect                                   # 首次交互粘贴配对链接，钉扎主机公钥并存入本机钥匙串
longe connect DevPC                             # 日常一键打开（通过本机 Longe 客户端桥接直达 DevPC 工作台）
longe hosts                                     # 列出已保存的远程主机、指纹短码与在线状态
longe host remove DevPC                         # 移除本地保存的远程主机记录并清理本机对应设备私钥
```

### 7.3 常驻自启动与平滑更新（衔接 D-120）

- **Linux `systemd` 会话驻留自检**：在 Linux 上启用 `systemd --user` 常驻时，`longe daemon enable` 与 `./lg doctor` 自动检查 `loginctl show-user $USER -p Linger`；若 `Linger=no`（退出 SSH 后系统会回收用户服务），明确输出原因与提示 `sudo loginctl enable-linger $USER`（不擅自静默提权执行 `sudo`）。
- **`longe update` 保留配对**：`host-identity-v1.json`、`remote-devices-v2.json` 与 `vault-v1/` 均位于 `profileHome`（受 `StorageCleanup` 第 4 层与 `compat.mjs` 备份策略保护）。执行 `longe update` 切换新版本时，旧进程按 `Draining` 顺序通知远端客户端暂离，新进程拉起后远端已配对设备凭原有设备密钥自动重连，无需重新配对。升级会重启进程，在途任务不会跨进程继续：升级前列出运行中的任务并要求确认，重启后按 6.2 第 4 条记为中断或待核对。

---

## 8. 现有模块复用与代码落点

| 现有模块 / 文件 | 现状（`9eb57a83`） | M18 复用与扩展方式 |
| --- | --- | --- |
| [`host/Longe.Relay/`](../host/Longe.Relay/RelayProtocol.cs) | 已实现 `≥ 128-bit` CSPRNG 配对码、base64url / Crockford Base32 严格编解码、`#pair=` 片段解析、临时 P-256 ECDH + HKDF 确认标签 | 直接复用配对码生成解码、`#pair=` 片段校验与 P-256 ECDH 握手派生原语 |
| [`host/Longe.Core/RemoteAccess.cs`](../host/Longe.Core/RemoteAccess.cs) | 已有 `RemoteDeviceRecord`、`RemoteAccessPolicy`、单调代次吊销、紧急断开与 `STORAGE_PAUSED` 熔断 | 扩展为 `RemoteDaemonPolicy`（加入 `viewer`/`operator` 双档角色、远端有效档位不超过设备上限、按设备项目范围过滤）与 `remote-devices-v2.json` 账本 |
| [`formal/Formal/RemoteAccess.lean`](../formal/Formal/RemoteAccess.lean) | 已证明 R-73..R-76 开关禁行、高危能力禁行、`effectiveMode ≠ fullAccess`、确认卡绑定与吊销代次失效 | 新增 `Formal/RemoteDaemon.lean`（保留旧定理不退化），补充双角色隔离、远端回合钳制与本机放开、配对槽位与挑战单次消费、双端并发审批至多一次生效定理及回放向量 |
| [`host/Longe.Host/RemoteTunnelService.cs`](../host/Longe.Host/RemoteTunnelService.cs) | M13 外连隧道服务，内部 `Dispatch` 仅返回状态摘要与 `applied=false` 授权回执 | 抽离传输无关的 `RemoteWorkbenchDispatcher`；`RemoteDaemonServer`（`:17311`）先行接入真实 `AgentDesk`，M13 隧道保持现有受限回执，另行裁定后才可接入 |
| [`runtime/workbench/Longe.Agent/AgentDesk.cs`](../runtime/workbench/Longe.Agent/AgentDesk.cs) & [`DesktopOperationPolicy`](../runtime/workbench/Longe.Agent/Ports/DesktopPortAdapters.cs) | 已按 `OperationActorKind` + `AgentOperationKind` 默认拒绝白名单鉴权，支持日志序号快照、幂等去重与逐次审批 | 把 `void` 列入远程白名单；新增实时分片缓冲；新增 `OperationActorKind.RemoteViewer` / `RemoteOperator` 映射、`RemoteTurnState` 钳制与放开（含同档重选）、审批回执中的远端设备溯源字段 |
| [`runtime/worker/Longe.Worker/Secrets/EnvelopeSecretVault.cs`](../runtime/worker/Longe.Worker/Secrets/EnvelopeSecretVault.cs) | 已实现符合 R-8 的 `AES-256-GCM` 信封加密盲金库与 `MountedKeyFileKekProvider` | 只提取信封加解密原语，供无头 Linux `HeadlessEnvelopeSecretStore : IDeviceSecret` 复用 |
| [`tools/longe/`](../tools/longe/cli.mjs) | 已实现 `launchd` / `systemd --user` 常驻管理、`longe update` 原子发布与档案兼容保护（D-120） | 扩展 `longe daemon ...`、`longe project ...`、`longe model set-key` 与客户端 `longe connect` / `longe hosts` 命令集 |
| [`web/remote.js`](../web/remote.js) & 宿主顶栏/左栏 | 已有受限远端开关、配对弹窗、设备吊销面板与「远端连接 · 受限能力」横幅 | 升级为远程守护与已配对设备角色管理面板，并在客户端侧新增遵循 [`DESIGN.md`](../DESIGN.md) 的「选择运行主机 / 添加远程主机」切换器与远端状态横幅 |

---

## 9. 八项取舍（已全部裁定）

下表均由负责人在 2027-01-02 裁定。实施首票（[#423](https://github.com/xnoetic/longe/issues/423)）直接记入 [`semantics/decisions.md`](../semantics/decisions.md)，再落地对应规则与代码：

| 编号 | 问题 | 采纳的方案与代价 | 未采纳的方案与反例 |
| --- | --- | --- | --- |
| **Q1**（**已裁定：C**） | **远程操作设备最多能放开到什么程度**（修订 D-104 第三项 / 宿主 R-75） | **C（已采纳）**：与 Cindy 一样，`operator` 可在远端切到 `full`，也可批准文件、命令、计划和单次联网。切换须确认，主人可在本机为单台设备调低上限。终端、密钥、目录授权和设备管理仍不开放远端接口。<br/>*代价*：手机失窃后，不进沙箱的命令能再配一台设备，只吊销手机可能赶不走攻击者；补救见 5.2。 | **A（原推荐）**：上限止于 `acceptEdits`。<br/>*反例*：命令仍要逐次点。<br/>**B**：始终逐次确认。<br/>*反例*：一次重构改二十个文件，要点二十次。<br/>**D**：维持 D-104，只在主机前确认。<br/>*反例*：人不在主机旁，任务一直卡住。 |
| **Q2**（**已裁定：A**） | **首次配对的确认门槛**（无头 SSH 友好 vs 每次物理二次确认） | **A（已采纳）**：主机端执行 `longe daemon pair --role viewer\|operator`（或本机界面生成配对码）时预先选定该单次票据的角色与项目范围，10 分钟内首个完成 256-bit 握手的设备按该角色入账；另配 `--confirm` 可选开关供当面二次确认设备名。<br/>*代价*：配对链接若在 10 分钟有效期内泄露且被他人抢先连接，会占掉这一个名额（主机可随时吊销）。 | **B**：强制每次握手后都必须在主机前台终端或桌面弹窗再按一次确认。<br/>*反例*：在无头服务器上经短暂 SSH 生成配对码后断开，或无人守在主机旁时，客户端连接会因无人敲确认而永远超时。 |
| **Q3**（**已裁定：A**） | **无桌面 Linux 主机的密钥保管**（扩展工作台 R-8） | **A（已采纳）**：macOS 与有 Secret Service 的 Linux 桌面维持原强制钥匙串不变；仅在无 Secret Service 的无头 Linux 上允许显式初始化 `0400`/`0600` 所有者主密钥文件（或 `systemd` `LoadCredentialEncrypted`）驱动的 `AES-256-GCM` 信封加密盲金库，仍严禁从环境变量或 `.env` 直读 API Key。<br/>*代价*：拥有同一 Linux 用户或 `root` 权限的本机进程可同时读取主密钥文件与密文金库；因此以 7.1「挡住 Agent 命令」的拒读反例通过为开放前提；本机「完全访问」或放宽沙箱的命令仍读得到。 | **B**：无 Secret Service 时一律拒绝保存模型密钥与守护身份私钥。<br/>*反例*：标准 Ubuntu/Debian 无图形界面服务器默认没有桌面钥匙串，部署后无法配置任何模型提供方，也无法持久化主机身份密钥。 |
| **Q4**（**已裁定：B**） | **纯 `IP:Port`、没有公信证书时的客户端入口** | **B（已采纳）**：允许用户在浏览器跳过证书警告，直接打开自签 `https://IP:17311` 配对和使用。客户端钉扎直连与公信 HTTPS 照常提供，并优先推荐。<br/>*代价*：网络被劫持时，浏览器可能连到冒充的主机，配对码和会话都可能被取走；iOS 上的 Safari 可能拒绝自签证书的 WebSocket，须有替代通道。限制见 2.2 路径 C。 | **A（原推荐）**：没有公信证书就只能用客户端或命令行。<br/>*反例*：手机没装客户端时，同一局域网内也打不开。 |
| **Q5**（**已裁定：A**） | **与 M13 零知识中继（`relayE2E/v1`）的演进关系** | **A（已采纳）**：M18 优先交付单端口直连（`17311`）与传输无关的 `RemoteWorkbenchDispatcher`；设备账本、双角色与工作台派发层均与底层传输解耦，M13 `relayE2E` 隧道在另行裁定前不接入，R-74、R-75 对它不变。<br/>*代价*：M18 首阶段要求客户端网络可达主机端口（局域网、VPN、端口映射或自有域名）。 | **B**：不做直连监听端口，所有远程连接强制经过中继服务器转发。<br/>*反例*：违背「只要网络能访问对应端口即可直连使用、零外部依赖」的核心诉求，增加中继部署成本与流式延迟。 |
| **Q6**（**已裁定：A**） | **主机 CLI 能否作为守护管理入口**（修订宿主 R-73；它现在只准本机受信界面改远程开关，`lg` 无权） | **A（已采纳）**：新增独立的 CLI 管理身份，仅限交互终端、仅限本机、只开放 7.2 列出的动词，`enable`、`pair --role operator`、放宽设备上限、`disconnect-all` 须在终端输入确认；Agent 子进程读不到它的凭据。<br/>*代价*：同一 Linux 用户下的任何非沙箱进程都能冒充主人开端口、发配对码。现有 `owner.key` 只在开发档案与常驻服务中存在，生产模式仍只能用界面。 | **B**：维持只准界面管理，无头主机经 SSH 端口转发打开 `17310` 的本机界面来配置。<br/>*反例*：客户端须先会配端口转发，首次部署步骤变多；但不新增可被同用户进程滥用的管理身份。**反例（A 不可省的前提）**：沙箱内命令能读 `owner.key` 时，一次提示词注入就能给攻击者发一份 `operator` 配对码。 |
| **Q7**（**已裁定：A**） | **远端能看到和改动哪些工作台内容**（修订宿主 R-75；它现在禁止向远端披露名称、路径和业务内容，D-104 也没有放开） | **A（已采纳）**：`viewer` 可看允许项目内的会话、文件和轨迹，`operator` 另可发消息、管理附件与记忆；仅本机记忆、无痕会话、未绑定项目的会话默认不出现在远端。<br/>*代价*：设备失窃后，吊销前持有者能读到允许项目的全部历史与源码，`operator` 还能删附件和记忆。 | **B**：远端只看状态摘要，维持 R-75。<br/>*反例*：看不到对话和差异，用户无从判断该批准什么，Q1 也就失去意义。<br/>**C**：可看会话，不可浏览项目文件与记忆。<br/>*反例*：差异卡里的上下文不足时，仍要回到主机前核对。 |
| **Q8**（**已裁定：B**） | **远端介入的回合里，本机改档是否立即放行**（维持 D-45） | **B（已采纳）**：立即放行。主人在本机改到 `acceptEdits` / `full`，新档位覆盖的待审项马上执行，钳制解除，直到下一条远端指令。原本就是 `full` 时须再选一次才算放开。<br/>*代价*：手机刚发来的指令正等批准，主人为另一件事切到完全访问，这条指令也会执行。切换前列出将放行的项和来源设备，见 5.2。 | **A（未采纳）**：整个回合保持逐次确认。<br/>*反例*：主人已回到主机前并明确选了完全访问，仍要逐项点。 |

---

## 10. 实施顺序、任务拆分与验收判据

按「语义裁定 → Lean 形式化先行 → 独立端口与身份 → 远程工作台与断线续流 → 远程逐次审批 → 无头 Linux 部署 → 多主机客户端与浏览器体验 → 双实例全链路验收」拆为八批，挂于里程碑 [**M18 · 个人远程守护进程与直连工作台**](https://github.com/xnoetic/longe/milestone/17)（[任务索引 #422](https://github.com/xnoetic/longe/issues/422)）：

| 顺序 | 实施任务 | 前置 | 过关证据与硬指标 |
| --- | --- | --- | --- |
| **01** | [记入八项裁定，修订宿主与工作台语义包及协议错误码表 #423](https://github.com/xnoetic/longe/issues/423) | 可立即开始 | `decisions.md` 记入 `D-xx`；`semantics/host/` 与 `semantics/workbench/` 补齐词表、场景、规则与正反验收例；八项裁定逐条有据 |
| **02** | [Lean 4 证明双档角色、设备档位上限与放开、单次配对/挑战消费与代次吊销并生成向量 #424](https://github.com/xnoetic/longe/issues/424) | [#423](https://github.com/xnoetic/longe/issues/423) | `formal/Formal/RemoteDaemon.lean` 零 `sorry`、过公理审计；生成覆盖并发、重放、越权、钳制与本机放开、旧代次断流的 JSON 向量 |
| **03** | [主机长期身份、独立远程端口（`17311`）与 P-256 配对及挑战重连认证 #425](https://github.com/xnoetic/longe/issues/425) | [#423](https://github.com/xnoetic/longe/issues/423)、[#424](https://github.com/xnoetic/longe/issues/424) | `LocalServer`（`17310`）非回环拒收回归 100% 通过；远程端口路由表物理隔离；向量在 `Longe.Core` 100% 对拍；无配对码的请求耗不掉配对名额；`finish` 响应丢失可查回；改角色后无需重配；单设备吊销 <100ms（服务端测量）切断活跃连接 |
| **04** | [传输无关的远程工作台派发层：项目、会话、幂等提交与三游标断线续流 #426](https://github.com/xnoetic/longe/issues/426) | [#425](https://github.com/xnoetic/longe/issues/425) | 远程看项目、建会话、流式问答、插话、停止与访谈续答跑通；客户端断网任务不停，重连补齐零漏字、零重复气泡、零重复模型扣费；`viewer` 写调用生效数为 0；`RemoteTurnState` 与按设备上限的钳制随首次开放 `submit` 一起落地，不留到 05 |
| **05** | [远程 `operator` 审批：设备档位上限、本机放开、绑定摘要单次生效与双账本审计 #427](https://github.com/xnoetic/longe/issues/427) | [#426](https://github.com/xnoetic/longe/issues/426) | 本地处于 `Full` 的会话由远端发消息时不超过设备上限；篡改载荷哈希、夹带超限 `mode`、越界沙箱放宽或审批中途吊销设备均按 5.3 的确定码拒执行；本机改档立即放行待审项，原本已是 `Full` 时不自动放行；远端确认后可切到 `Full`，上限较低的设备被拒；不可批准的种类仍可远端拒绝；双设备并发点批准至多执行 1 次并广播决议 |
| **06** | [无桌面 Linux 守护支持：信封加密盲金库、CLI 目录/模型/守护管理与常驻自检 #428](https://github.com/xnoetic/longe/issues/428) | [#425](https://github.com/xnoetic/longe/issues/425) | 无 `zenity`、无 `secret-tool` / D-Bus 环境下完成目录授权、stdin 录密钥、开启守护、配对与重启恢复；非 `0400`/`0600` 密钥文件与环境变量传 API Key 确定性拒绝；沙箱内命令读不到主密钥、金库与管理凭据 |
| **07** | [客户端多主机桥接与浏览器直连（公信或自签证书）：主机切换器、钥匙串/WebCrypto 与防主机掉包 #429](https://github.com/xnoetic/longe/issues/429) | [#426](https://github.com/xnoetic/longe/issues/426)、[#427](https://github.com/xnoetic/longe/issues/427) | 本机 Longe 添加/切换远程主机无自签证书警告；主机密钥变更立即触发 `HOST_IDENTITY_MISMATCH` 硬阻断；公信 HTTPS 与手动接受自签证书两种情形下，浏览器都用 `extractable: false` WebCrypto 密钥完成配对与重连 |
| **08** | [双实例端到端验收、故障注入、`longe update` 保留配对升级、流转页与门禁收口 #430](https://github.com/xnoetic/longe/issues/430) | [#427](https://github.com/xnoetic/longe/issues/427)、[#428](https://github.com/xnoetic/longe/issues/428)、[#429](https://github.com/xnoetic/longe/issues/429) | 同机双隔离档案实例模拟「随身客户端 ↔ 远程无头主机」及独立浏览器客户端跑通全链路；更新 `docs-site/` 流转页与 `./lg data seed`；`bash build/verify.sh` 全绿 |

### 里程碑总体验收红线（零容忍计数）

在 [#430](https://github.com/xnoetic/longe/issues/430) 终验报告中，除正向功能跑通外，必须实测并记录以下六项反例计数，**全部必须等于 `0`**：

1. 开启远程守护前后，`LocalServer`（`127.0.0.1:17310`）放行的非回环请求数 `= 0`；
2. 远程端口（`17311`）暴露的 `TerminalHub`、密钥读取/修改、应用安装/打包、目录新增、设备管理成功调用数 `= 0`；
3. `viewer` 设备成功的会话创建、草稿写入、消息提交、停止或审批操作数 `= 0`；
4. 远端介入的回合中，超出设备上限且未经逐次确认、也未经主人在本机放开就执行的文件修改或命令数 `= 0`；
5. 设备吊销或全局紧急断开提交成功后，旧代次连接继续获准的命令、审批或业务流事件帧数 `= 0`（告知吊销的那一帧控制消息不计）；
6. 断网重连与 `OutcomeUnknown` 对账过程中，同一次 `requestId` 触发的额外模型请求数或重复命令执行数 `= 0`。

### 实施落地记录（2027-01-02）

八批任务（`#423` 至 `#430`）已在堆叠分支链路实现完毕，macOS arm64 本机专项实测覆盖：
- Lean 4 `RemoteDaemon.lean` 19 条定理（0 `sorry`、公理审计全通）与 333 条回放向量在 `Longe.Core` 100% 对拍；
- 双端口物理隔离、256-bit P-256 配对与挑战重连、远程工作台派发与 WSS/HTTPS NDJSON 三游标续流、回合钳制与绑定摘要双设备并发审批、无桌面信封密库与 Seatbelt 沙箱双模式拒读、路径 A 直连桥与 `HOST_IDENTITY_MISMATCH` 防掉包、真实 Google Chrome 零安装浏览器工作台（`extractable: false` IndexedDB 密钥、HTTP/2 `wss://`、零存储令牌、日夜双主题与桌面/窄屏响应）以及 `RemoteDaemonEndToEndTests` 全部六项零容忍计数 `= 0`。
- **尚未验证范围**：完整 28 分钟 `bash build/verify.sh` 全量门禁、物理 Linux 主机（Landlock + `systemd --user` 实机）与真机 iOS Safari / Firefox 浏览器测试未在本机执行。

合并前评审（#444 至 #458）另修正以下问题，经过见[复盘](postmortems/458-remote-daemon-review.md)：
- Linux 沙箱此前放行整个根目录，凭据拒读没有生效；改为按允许集放行，并在启用 Landlock 的真实内核上验证。
- 远端放宽权限、读取仅本机记忆和操作外部 Agent 会话的几处缺口已补上；吊销后不再发出业务帧。
- 客户端桥支持等待主机确认，并在权限变更后自动重新登录；CLI 先核验宿主再发送管理密钥，二维码改为可扫描。
- 远程页面重做为完整工作台，由真实 Chromium 走通流式显示、审批、问答、断线重连与吊销。
