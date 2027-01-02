# M19 · 白瓷 GitHub 应用、设备流账户与生态接线

[里程碑 M19](https://github.com/xnoetic/longe/milestone/18) · [任务索引 #433](https://github.com/xnoetic/longe/issues/433) · [全局规划](global-plan.md) · [应用架构 v2](app-architecture.md) · [灯下联动规划](dengxia-linkage.md) · [日历设计](calendar-app.md) · [宿主规则](../semantics/host/03-rules.md) · [工作台规则](../semantics/workbench/03-rules.md) · [裁定记录](../semantics/decisions.md)

**在 Longe 内用一次纯本机设备流连接官方 Longe GitHub App，既能在低噪音的柔雕白瓷界面里跨仓审 PR、看 Issue、盘点每日产出，也能让日历与 Agent 工作台在宿主门禁下复用 GitHub 能力。** 全程零 `client_secret`、零中心化中转服务器，应用前端与工作进程永远拿不到任何令牌原文。

> **文档性质**　本文源自 [#432](https://github.com/xnoetic/longe/issues/432) 的深入可行性论证，是基于主干 `0ae780df` 编写的完整技术方案（实施提案）。涉及一期读写范围、授权流选型、官方 GitHub App 注册权限集、与日历 `gh` CLI 双源关系、自建实例范围、缓存与多账号合并策略、分发形态与私有仓出域密级的取舍列于第 7 节，负责人已于 2027-01-02 全部裁定，由实施首票写入 [`semantics/decisions.md`](../semantics/decisions.md)（`D-xx`）后，再改写语义包、Lean 4 模型与主干代码。裁定没有选的备选能力一律不做。2027-01-02 对照主干 `3384052b` 与 GitHub 现行文档复核过一轮，改正了写操作通路、令牌轮换、密级判定、缓存擦除和日历前置等处。本文不授予线上注册官方账号、公开发行或放宽现有生产守卫的权限。

---

## 1. 可行性总结论与核查结果

对照 GitHub 官方协议规范（2027-01 现行文档）与 Longe 主干真实源码（[`AppAccountPolicy.cs`](../host/Longe.Core/AppAccountPolicy.cs)、[`AppAccountExchange.cs`](../host/Longe.Core/AppAccountExchange.cs)、[`AppNetworkPolicy.cs`](../host/Longe.Core/AppNetworkPolicy.cs)、[`AppNetworkEgress.cs`](../host/Longe.Core/AppNetworkEgress.cs)、[`WiringCenter.cs`](../host/Longe.Core/WiringCenter.cs)、[`ExternalPublishPolicy.cs`](../host/Longe.Core/ExternalPublishPolicy.cs)），结论为：**技术可行，账户、联网和接线的底座可以复用；下表十五处会卡住实现或破坏安全承诺，须在本里程碑内对齐。其中 GitHub 写操作的确认与代发（第 11、13 项）没有现成入口，要新做。**

### 1.1 官方协议核实：GitHub App + Device Flow 零密钥闭环成立

1. **顺应 GitHub 2027-01-05 强制过期新规**：GitHub 官方文档明确规定自 2027-01-05 起，新注册的 GitHub App 与 OAuth App 仅支持会过期的用户访问令牌（`ghu_` 有效期固定 8 小时 / `28800` 秒，`ghr_` 刷新令牌有效期固定 6 个月 / `15897600` 秒，单次轮换）。
2. **Device Flow 刷新官方豁免 `client_secret`**：经核对 GitHub 官方《Refreshing user access tokens》参数表，调用 `POST https://github.com/login/oauth/access_token`（`grant_type=refresh_token`）时，**凡通过 Device Flow 签发的用户令牌均无需传 `client_secret`**。桌面公客户端无需内置任何客户端密钥，也无需额外部署云端 OAuth 换票中转服务器。
3. **仓库与权限双重收窄**：传统 OAuth App 的 `repo` scope 一旦授权即可读写用户全部私有仓；GitHub App 的有效权限取「App 注册权限 ∩ 用户在安装页勾选的组织/仓库 ∩ 用户自身对该仓权限」三者交集。
4. **合并 PR 的隐藏权限边界（关键核实）**：经核对 GitHub 官方《Permissions required for GitHub Apps》（`apiVersion=2026-03-10`），发评论（`POST /issues/{n}/comments`）与提交 PR 评审（`POST /pulls/{n}/reviews`，含 `APPROVE` / `REQUEST_CHANGES`）仅需 `Issues: write` 与 `Pull requests: write`（`Contents: read` 即可读文件与 Diff）；但 **合并 PR（`PUT /repos/{owner}/{repo}/pulls/{n}/merge` 及其异步形式）要求 `Contents: write`**。这直接决定了第 7 节 Q1/Q3 的裁定。
5. **刷新会让旧令牌一起失效**：按 [GitHub 的刷新说明](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/refreshing-user-access-tokens)，换到新令牌后，旧 `ghr_` 和旧 `ghu_` 都不能再用。同一账户因此只能有一份当前 `ghu_`，见 3.2。
6. **通知接口用不了**：[`/notifications`](https://docs.github.com/en/rest/activity/notifications) 只接受 classic PAT，GitHub App 的用户令牌调不通。「提及与参与」改用搜索查询。
7. **`ETag` 省配额只在同一枚令牌内可靠**：[条件请求返回 `304` 不扣主限额](https://docs.github.com/en/rest/using-the-rest-api/best-practices-for-using-the-rest-api)，但[换了短效令牌后旧 `ETag` 会重新得到 `200`](https://github.com/orgs/community/discussions/75228)，即至少每 8 小时失效一次。「秒开」靠本地缓存，`304` 只省同一令牌内的配额；GraphQL 没有 `ETag`。

### 1.2 对照主干源码的适配点与防线

| # | 发现位置 | 现状与冲突原因 | M19 解决路径 |
| --- | --- | --- | --- |
| 1 | `AppAccountExchange.FetchDiscoveryAsync` 与 `AppAccountPolicy.ValidateDiscoveryDocument`（宿主 R-83） | 强依赖 `issuer/.well-known/openid-configuration` 且强制所有端点与 `issuer` **严格同源**；而 GitHub 无 OIDC 发现端点，且授权换票在 `https://github.com`、用户身份（`/user`）与业务 API 在 `https://api.github.com`，直接被 `SameOriginEndpoint` 拒绝。 | **不放宽通用 OIDC 同源防线**（防恶意 `issuer` 跨域 SSRF）；新增宿主内置封闭提供方目录 `WellKnownAccountProviders`（首项 `https://github.com`，开发者模式仅允许绑定已显式放行的本机回环假服务），静态钉死设备码、换票、校验地址与 `api.github.com/user`。 |
| 2 | `AppAccountExchange` 登录与换票解析 | ① GitHub 换票端点不带 `Accept: application/json` 时默认回 `x-www-form-urlencoded`；② Device Flow 轮询期间未授权、限速、过期、拒绝均返回 **HTTP `200 OK`** + JSON `error`（`authorization_pending`、`slow_down`、`expired_token`、`access_denied`），现有代码仅在 `Status >= 300` 时解析错误；③ GitHub 刷新令牌单次轮换失效时返回 HTTP `200` + `error: "bad_refresh_token"`（非 HTTP 400 `invalid_grant`），现有分支会误报 `ACCOUNT_LOGIN_FAILED` 而不清失效主凭据。 | 换票请求固定 `Accept: application/json`。申请设备码时只带 `scope=offline_access`（GitHub App 唯一认的 scope），换票和刷新都不带 `resource` 与自造权限名；成功响应缺 `refresh_token` 或 `expires_in` 时按登录失败处理；在 2xx 分支优先检查 JSON `error`；遇 `slow_down` 按返回 `interval`（或原间隔 `+5s`）单调退避；将 `bad_refresh_token` 归入 `InvalidGrant` 自动清主凭据回退 `ACCOUNT_SIGNIN_REQUIRED`，纯网络错误仍绝不退登（守 R-86）。 |
| 3 | 用户唯一标识 `Subject` 与无 `client_secret` 退登（R-84、R-86） | GitHub 用户名 `login` 可随时改名（原名可被他人抢注）；且 GitHub 远端吊销接口 `DELETE /applications/{client_id}/token` 要求 `client_secret` Basic Auth，零密钥桌面端不可调用。另有[无需登录的凭据吊销接口](https://docs.github.com/en/rest/credentials/revoke)，但它是给泄露凭据用的，只回 `202`，不说明是否真的吊销，还可能给用户发通知，本方案不用。 | 强制以 `/user` 返回的不可变数字 `id`（十进制字符串）作为 `Subject`，`@login` 仅作展示名；退出登录时先清本机钥匙串 `ghr_` 与全部内存 `ghu_`，诚实返回 `RemoteRevoked: false` 并提供一键在系统浏览器打开 `https://github.com/settings/apps/authorizations` 撤销说明。 |
| 4 | GitHub App `scope: ""` 空串与「认人 ≠ 已安装到仓库」 | GitHub App 换票响应 `scope` 恒为空字符串；用户在 `github.com/login/device` 输完 8 位码仅完成认人（Authentication），若尚未将 App 安装到任何个人或组织仓库，`/user/installations` 为空，私有仓与安装级接口全空。 | 清单 `accounts.scopes` 采用规范化权限名（如 `profile`、`metadata:read`、`pull_requests:write`、`issues:write`、`contents:read`、`checks:read`），维持 R-82 变宽重确认与 R-89 预检展示。**这些名字只表示 Longe 内的许可，不发给 GitHub，界面也不写成「GitHub 已批准」**；真正能做什么看 `/user/installations` 返回的 `permissions` 与仓库选择。0 安装时引导前往官方 App 安装选仓页；组织用 SAML SSO 时，提示先在浏览器登录组织再重新授权。 |
| 5 | `AppNetworkEgress` 请求头清空与 `304` 空响应拦截（宿主 R-79、R-80） | ① `outbound.Headers.Clear()` 清空一切头，但 GitHub REST API **无 `User-Agent` 直接回 `403`**；② 应用不能传任意 `headers`，发不出 `If-None-Match`；③ R-80 仅豁免 `204` 空响应，上游 `304 Not Modified` 无 `Content-Type` 空体会被误判 `NETWORK_CONTENT_TYPE_REFUSED`；④ `AllowedResponseHeaders` 剥掉了分页 `link` 与限流 `x-ratelimit-*`。 | **仍禁止应用传任意自定义请求头**；在 `AppNetworkRequest` 增加强类型只读字段 `ifNoneMatch`（校验 RFC 9110 `ETag` 词法，禁控制字符）；放行 `304` 零字节空响应（`AppNetworkEgress` 的预检和 `AllowedContentType` 两处都要改）；出站固定无指纹 `User-Agent: Longe-AppProxy/1.0`，GitHub 的 `Accept` 与版本头只加给内置提供方来源；`AllowedResponseHeaders` 增补 `link` 与 `x-ratelimit-*`（永不含 `set-cookie`）。 |
| 6 | 宿主单应用 `60 rpm` 限速（R-79）与多仓轮询冲突 | 开发者常参与 10–30 个仓库，若收件箱按仓库逐个发 REST 请求，一次刷新即撞死宿主 `NETWORK_RATE_LIMITED`（60 次/分钟）。 | 跨仓收件箱与 PR 检查状态聚合优先走 `POST https://api.github.com/graphql`（只发随包固定的查询，见第 11 项），变更文件走 REST + `If-None-Match`。遵守 `retry-after`；搜索每分钟最多 30 次；GraphQL 返回 `200` 但带 `errors` 时按部分结果标明，不当作空列表。 |
| 7 | 页面关闭时的跨应用接线可用性（D-69 vs R-39/R-79） | 纯页面应用关窗后接线调用回 `PROVIDER_STOPPED`；而应用工作进程（`AppWorker`）按 R-39/R-79 **严禁发起任何网络请求**。 | `ai.longe.github` 作为第一方签名应用随带**零网络权限**的 `Longe.GitHub.Worker`（严守 R-39/R-79），仅负责持久化与向日历/工作台只读提供最近同步的缓存快照（带 `fetchedAt`）；页面没打开时只给旧快照并标明时间，附「打开 GitHub 应用刷新」，不承诺后台唤醒联网。 |
| 8 | 多账号保存与单当前激活账号约束（R-84） | 宿主同一 `(issuer, clientId)` 支持保存多账号（如工作号 + 个人号），但任一时刻仅有一个当前激活账号可注入令牌。 | **因势利导防串号**：收件箱与一切写操作严格绑定当前唯一激活账户（提交按钮显式标明 `以 @login 身份发送`）；多账号 Vibe 活动流仅在本地合并各已登录账号已同步的只读活动摘要，退登某账号由宿主擦除其本地分区，见第 14 项。 |
| 9 | 外部不可信 Markdown/HTML/Diff 的沙箱桥劫持（M15 §10.1 实测教训） | 应用页 `sandbox="allow-scripts"` 下，未清洗的 `<img onerror>`、`<svg>`、`<details ontoggle>` 可直接调用 `window.Longe` 页面桥窃取数据或代发写请求，外链图片还会向第三方服务器泄露阅读者 IP。 | 沿用 `web/fragment-sanitizer.js` 从零重建 DOM 的做法，但**给 GitHub 单开一份白名单**：现有名单没有链接、代码块、列表、引用和 `h4` 以下标题，直接复用会把正文剥坏；灯下那份不放宽。脚本、事件、内联样式与自动外联资源仍全部剥离。链接和图片都变成带域名的文字按钮，点了才由宿主用系统浏览器打开。 |
| 10 | 私有仓代码交 Agent 的出域泄密与提示词注入代发（工作台 R-5、D-107、宿主 R-95..R-97） | 若把私有仓未公开 PR/安全 Issue 当作 `Public` 材料送入工作台，会绕过 D-107 模型信任门禁；若恶意 Issue 正文含提示词注入且 Agent 可静默写 GitHub，可诱导自动刷评论或批 PR。 | 公开仓标 `Public`，私有与 `internal` 仓标 `Confidential`，接入 `DesktopEgressTrustMapper` 水位门。**可见性由宿主自己向 GitHub 查，不信页面自报**；查不到按 `Secret`；所有传入模型文本包裹 `<referenced_objects authoritative="false">`；**Agent 发起的任何 GitHub 写操作 100% 必须经宿主受信确认卡**绑定摘要单次消费，断网 `unknownOutcome` 严禁自动重发。 |
| 11 | `POST /graphql` 与确认规则（R-79、R-95） | GraphQL 的查询和修改走同一个地址。只要放行 `/graphql`，页面就能用 mutation 发评论、批准 PR，按路径写的 `requiresConfirmation` 完全拦不到。 | **GraphQL 只读**：查询原文写在签名清单里，准入时解析，每份只能含一个 `query`；页面只交查询编号和变量，由宿主拼请求体。自带文本、mutation、subscription 一律拒绝，不发请求。 |
| 12 | 短效令牌缓存按应用、槽位分开存（`AppAccountExchange`） | 两处各自刷新时，后刷新的会让先拿到的 `ghu_` 失效，互相踢掉；保存账户切换时的强制刷新也一样。 | 内置 GitHub 提供方按账户只存一份 `ghu_`，单飞刷新；是否允许使用仍按应用和槽位分别检查。通用 OIDC 的存法不变。 |
| 13 | `ExternalPublishCenter`（R-96、R-97） | 它只处理书稿发布、分组和上架，没有「确认后代发一个 GitHub 动作」的入口；R-95 的路径前缀也表达不了「只关自己的 Issue」。 | 新增宿主 GitHub 动作通道：封闭动作表、宿主拼路径与正文、按动作决定要不要确认。复用票据绑定和结果不明的做法，不复用书稿接口。页面的通用联网桥只能读。 |
| 14 | 退登擦缓存（R-42、R-85） | 页面和工作进程看不到账户标识，也收不到退登通知；窗口关着时更没人去擦。 | 宿主给每个账户算一个不透明分区名，缓存只写进该分区目录。退登、撤权时宿主先记待擦除，停掉工作进程，删掉目录，再允许拉起；没擦完前读取一律拒绝。 |
| 15 | 官方 `clientId` 可被别的应用写进清单（R-83） | 同一 `clientId` 的应用可共用登录，第三方包能借 Longe 官方 App 的名义请求用户同意。 | 一期内置 GitHub 提供方只给包 ID 为 `ai.longe.github` 且发布者指纹相符的应用用，其他应用准入时拒绝。 |

---

## 2. 产品形态与视觉定位：柔雕白瓷极简工作面

不做照搬 `github.com` 顶栏、左侧树和右侧十几个元信息框的套壳浏览器，严格沿用 [`DESIGN.md`](../DESIGN.md) 与 [`xnoetic/longe-ui`](https://github.com/xnoetic/longe-ui) 的**柔雕白瓷**语言（对齐日历 [D-129](../semantics/decisions.md)「一页只浮起一块主瓷面，其余放在台面上靠留白分组，低频控件点到才展开」）：

| 视图 | 解决什么高频痛点 | 瓷面呈现与克制边界 |
| --- | --- | --- |
| **收件箱** | 十几个活跃仓库来回切标签页找「谁等我审、我的 PR 挂没挂、哪条 Issue 提到我」 | 单页聚合三栏切换：**待我审阅**、**我发起的**（直显 CI 绿/红/跑中汇总与评审结论）、**提及与参与**。顶部仅留当前激活账号 `@login` 切换器、仓库/状态轻筛选与同步时间戳；0 已安装仓库时直接给出清晰的「前往 GitHub 选择授权仓库」引导卡。 |
| **审阅面** | 网页版单条 PR 右侧堆满 Assignees / Projects / Milestone / Notifications / Participants 挤压正文与代码 | 主浮起瓷面只呈现标题、分支流向、清洗后的核心讨论时间线与变更文件折叠 Diff（按文件分页，单次响应 ≤ 1 MiB，超限就减小每页数量；GitHub 不给 `patch` 的超大或二进制文件显示「在 GitHub 打开」）；标签、评审人与 CI 检查明细收进侧边轻抽屉；底部留抗刷新草稿框，写按钮显式标出 `以 @login 评论 / 提交评审`。 |
| **活动流** | 盘点自己跨仓、跨工作号与个人号的自然日 Vibe Coding 产出 | 按自然日、仓库汇总提交数、开合 PR、开合 Issue 与时段分布（口径见 5.1；增删行数只按 PR 显示，不逐个提交去查）；支持勾选已登录在本机的多个个人 GitHub 账号做**只读本地汇总对比**，一键带入当日日历足迹或交给 Agent 总结周报。 |

**明确不做的事**：不做仓库 Settings / Branch Protection / Webhook / Organization 后台管理；不做 Actions 完整实时日志终端流（显示失败的检查名和 `Checks: read` 能读到的批注，并可在系统浏览器打开对应 Run；不申请 `Actions` 权限，看不到日志）；不在应用内直接编辑源码树或在线解决 Git 合并冲突（写代码归工作台本地项目）。

---

## 3. 宿主账户与代发网络层设计

### 3.1 内置封闭 GitHub 提供方描述（扩展 R-83，零弱化同源防线）

通用 OIDC 提供方继续强制走 `issuer/.well-known/openid-configuration` 严格同源校验（R-83 原文不动）。宿主在 `AppAccountPolicy` 中新增封闭表 `WellKnownAccountProviders`：

- **生产唯一登记项 `https://github.com`**：
  - `Flow = AccountAuthFlow.GitHubDeviceCode`
  - `DeviceAuthorizationEndpoint = https://github.com/login/device/code`
  - `VerificationUriOrigin = https://github.com`（固定路径 `/login/device`；若远端返回非同源 `verification_uri` 立即以 `ACCOUNT_DISCOVERY_INVALID` 拒绝，绝不调用 `ISystemBrowserLauncher`）
  - `TokenEndpoint = https://github.com/login/oauth/access_token`
  - `UserInfoEndpoint = https://api.github.com/user`
  - `ExpectedApiAudience = https://api.github.com`
  - `RevocationEndpoint = null`（无 `client_secret` 公客户端不可调，走诚实本地清除 + 网页撤权引导）
- **开发者模式本机回环验收映射**：仅当开发者模式开启、包由 `Signer.Local` 签名，且回环来源已在 `LoopbackOrigins` 逐个允许时，允许本机测试包指向回环假 GitHub 服务做无外网验收；非 `Signer.Local` 或关闭开发者模式时，准入与账户连接拒 `NETWORK_LOOPBACK_NOT_ALLOWED`，运行期请求拒 `NETWORK_ADDRESS_REFUSED`。
- **只给官方应用用**：生产登记项绑定 `ai.longe.github` 的包 ID、发布者指纹与官方 `clientId`，任一不符在准入时拒绝。官方 GitHub App 尚未注册，`clientId` 由负责人注册后给出；给出之前只用回环假服务，正式包里的 GitHub 登录保持关闭。

### 3.2 RFC 8628 设备流状态机与单次轮换刷新（扩展 R-83、R-84、R-86）

1. **发起授权（仅限 `X-Longe-Client: ui` 受信界面）**：
   - 宿主向 `DeviceAuthorizationEndpoint` 发送 `POST`（`client_id`、`scope=offline_access`、`Accept: application/json`），获取 `device_code`、`user_code`（8 位码）、`verification_uri`、`expires_in`（默认 900s，宿主取 `min(expires_in, 900s)` 硬上限；R-83 网页回环登录的 5 分钟时限不变，设备流单列一条）与轮询下限 `interval`（夹紧 `>= 5s`）。
   - `device_code` 仅留宿主进程内存，**绝不下发前端（包括受信 UI 状态快照也不含 `device_code`）**；受信弹窗仅展示 `user_code`（一键复制）、倒计时、取消按钮与「打开 GitHub 输入验证码」按钮。
2. **后台受控退避轮询**：
   - 按当前 `interval` 轮询 `TokenEndpoint`（`grant_type=urn:ietf:params:oauth:grant-type:device_code`、`client_id`、`device_code`、`Accept: application/json`）。
   - 严格处理 HTTP `200 OK` JSON 错误体：
     - `authorization_pending`：保持 `interval` 等待下一轮；
     - `slow_down`：将轮询间隔更新为 `max(response.interval ?? 0, currentInterval + 5)` 秒，严格单调递增；
     - `access_denied` → 终止并记 `ACCOUNT_LOGIN_CANCELLED`；
     - `expired_token` → 终止并记 `ACCOUNT_LOGIN_TIMEOUT`；
     - `incorrect_client_credentials` / `incorrect_device_code` / `bad_verification_code` / `unsupported_grant_type` / `device_flow_disabled` → 终止并记 `ACCOUNT_LOGIN_FAILED`；
     - `unverified_user_email` → 终止，提示先在 GitHub 验证邮箱；
     - 未列出的错误码一律按失败终止，不继续轮询。
   - 用户关闭弹窗、点取消或宿主退出时立即取消 `CancellationToken`，零残留后台轮询任务，未完成校验前**零凭据写入钥匙串**。
3. **不可变身份核验与单飞单次轮换**：
   - 拿到 `ghu_` 与 `ghr_` 后，立即调用 `GET https://api.github.com/user` 读取数字 `id`（必填，缺失则判 `ACCOUNT_LOGIN_FAILED`）作为不可变 `Subject`，组合 `@login`（与可选显示名）作为 `DisplayName`，在 `GateFor(triple)` 单飞互斥锁内按 `(profile, issuer, clientId, credentialId)` 分区写入系统安全存储。
   - 业务请求遇 `401` 或内存 `ghu_` 临近 8 小时过期（提前 60 秒裕量）时，在 `GateFor(triple)` 单飞锁内发送 `grant_type=refresh_token`（仅传 `client_id` + `refresh_token`，**零 `client_secret`、不传 `resource`**）：
     - 成功返回新 `ghu_` 与轮换后的新 `ghr_` 时，**先持久化新 `ghr_` 到安全存储，再更新内存 `ghu_` 缓存**。写钥匙串失败时，旧 `ghr_` 已经作废，须告诉用户重启后要重新登录，不能继续显示成一切正常；
     - GitHub 已经换了令牌但响应在路上丢了，本机无从知道。此时保留凭据，下次刷新得到 `bad_refresh_token` 才要求重新登录。这种情况无法避免，只能如实提示；
     - 刷新时还在路上的旧令牌请求可能得到 `401`，用新令牌只重试一次。`401` 表示 GitHub 没有执行，写请求也可以这样重试；其他失败不重试；
     - 返回 `bad_refresh_token`（或 `invalid_grant`）时，判定刷新令牌已过期、已在 GitHub 网页撤销或发生轮换失效，立即清空该账户主凭据与内存令牌，回退 `ACCOUNT_SIGNIN_REQUIRED`；
     - 断网、超时、DNS/代理失败或远端 `5xx` 归为 `NetworkError`，保留主凭据不误退登。
     - `incorrect_client_credentials` 说明应用配置有问题，不是用户登录失效，报错但保留凭据。

### 3.3 受控条件请求与分页/限流响应头（扩展 R-79、R-80）

清单示例（`apps/github/longe-plugin.json`）：

```json
{
  "network": [
    {
      "id": "github_api",
      "origin": "https://api.github.com",
      "paths": ["/graphql", "/user/installations", "/repos/", "/search/issues", "/search/commits"],
      "methods": ["GET", "POST"],
      "queries": [
        { "id": "inbox", "document": "query Inbox($q: String!, $after: String) { ... }" }
      ]
    }
  ],
  "accounts": [
    {
      "id": "github",
      "issuer": "https://github.com",
      "clientId": "<official-longe-github-app-client-id>",
      "destination": "github_api",
      "audience": "https://api.github.com",
      "scopes": [
        "profile",
        "metadata:read",
        "pull_requests:read",
        "pull_requests:write",
        "issues:read",
        "issues:write",
        "contents:read",
        "checks:read",
        "statuses:read"
      ],
      "paths": ["/graphql", "/user/installations", "/repos/", "/search/issues", "/search/commits"],
      "methods": ["GET", "POST"]
    }
  ]
}
```

- **页面只能读**：`POST` 只对带 `queries` 的 `/graphql` 有效，且只能写成 `{ path: "/graphql", queryId, variables }` 这一种形状；其余路径只放行 `GET`。`/user` 由宿主登录时自己读，不开给页面。写操作走第 4 节的宿主动作通道，清单里不出现 `PATCH`、`PUT`、`DELETE`。
- **请求桥窄扩展**：`window.Longe.request(destinationId, { path, query, method, body, account, ifNoneMatch })` 仅新增可选 `ifNoneMatch`：
  - 仅在 `method` 为 `GET` 或 `HEAD` 时允许非空；
  - 长度 `1..256`，必须符合 RFC 9110 `ETag` 语法（可选 `W/` 前缀加双引号包裹的 `0x21..0x7E` 不含双引号与反斜杠字符，严禁任何 CR/LF/空白注入），否则拒 `BAD_INPUT`。
- **响应桥窄扩展**：
  - 出站固定注入 `User-Agent: Longe-AppProxy/1.0`；对 `https://api.github.com` 固定注入 `Accept: application/vnd.github+json` 与 `X-GitHub-Api-Version: 2026-03-10`；
  - 状态码为 `304` 且响应体为 0 字节时与 `204` 一样直接放行（仍执行响应头令牌回显检查 R-85）；
  - `AllowedResponseHeaders` 封闭表新增：`link`、`x-ratelimit-limit`、`x-ratelimit-remaining`、`x-ratelimit-reset`、`x-ratelimit-used`、`x-ratelimit-resource`、`retry-after`。
- **仓库改名或转移**：GitHub 会回 `301`，宿主照旧不跟随。应用用 GraphQL 节点 ID 重新查一次当前名称，查不到就提示仓库已移动或无权访问。

---

## 4. 写操作分级确认、幂等防重与不可信内容清洗

1. **不可信内容零信任渲染（沿用宿主 R-88）**：
   - Issue/PR 标题、Markdown 正文、评论、Review 行评、Commit 说明与 Diff 代码片段全部按外部恶意输入设防；
   - 正文取 GraphQL 的 `bodyHTML`，由 GitHub 把 Markdown 转成 HTML，应用不自带 Markdown 解析器；Diff 与代码一律按纯文本放入；
   - 渲染统一经过 `web/fragment-sanitizer.js` 的 GitHub 白名单从零构建安全 DOM 子树，允许段落、各级标题、列表、引用、代码块、表格和删除线，不保留 `href`、`src`、`style`、`class`；禁止 `innerHTML` 直插未清洗片段；外链图片（包括私有或第三方跟踪像素 `https://evil.example/pixel.png`）默认不自动发起请求、仅渲染为可识别域名的外部链接占位，防止打开一条 Issue 即向攻击者暴露用户在线时间与公网 IP。
   - 打开外链由宿主统一核对：只收 `https`，禁用户信息与自定义端口，先显示完整域名，须用户点击。PR [#446](https://github.com/xnoetic/longe/pull/446) 的 `calendarOpenGithubUrl` 是同类做法，合入后可以扩展它，不另造一套。
2. **写操作只走宿主动作通道**：
   - 新增 `window.Longe.githubAction(action, input)`，只对 `ai.longe.github` 开放。一期动作：`comment`、`reviewComment`、`createIssue`、`setIssueState`、`addLabels`、`removeLabel`、`submitReview`。表外动作和多余字段拒 `BAD_INPUT`；宿主自己拼路径与正文，页面给不了 URL；
   - 宿主执行前再核对当前账户、目标仓库和动作。`setIssueState` 会先查作者数字 ID，目标是自己发起的 Issue 才算轻量，别人的 Issue 或任何 PR 都要确认；
   - 写请求逐个发，间隔至少 1 秒，遇 `retry-after` 就等；
   - **Agent 工作台跨应用写提议**：无论轻重（发评论、建/关 Issue、改标签、提交 PR 评审），Agent 只能调用 `propose` 生成待确认草稿卡，**100% 由人在宿主受信界面逐次确认**后才由宿主执行；确认票据绑定 `(应用身份, 账户 Subject/@login, 目标 owner/repo#number, 动作, 正文/参数 SHA-256 摘要, [可选 headSha])` 单次消费。
   - **白瓷应用内用户亲手操作**（Q1 已裁定选 A）：
     - 高频日常轻量写（发评论、行评、新建 Issue、开关自己发起的 Issue、增删标签）：应用内明确标示当前生效账号 `以 @login 发送`，点提交直接经宿主代发；
     - 高影响动作（提交正式 PR Review `APPROVE` / `REQUEST_CHANGES`）：动作通道先答复需要确认，宿主弹出受信确认框，显示账户、仓库与编号、动作、正文全文和审阅时的 `headSha`，批准一次只发一次。发评审时带 `commit_id`；确认前发现分支有新提交，原确认作废。
     - 只写评论的评审（`COMMENT`）也按正式评审处理；不创建草稿评审。
     - 轻量写没有宿主确认框，页面若被攻破就可能替用户发评论。挡住它的是内容清洗和动作表，这是选 A 要承担的剩余风险。
3. **断网结果不明（`unknownOutcome`）禁静默重发**：
   - 写请求发出前由宿主落盘在途记录（不靠页面）；断网、超时、远端 `5xx` 或宿主重启时标记 `GITHUB_WRITE_OUTCOME_UNKNOWN`，**不自动重发**，草稿全文保留。恢复后用当时的账户只读查一次：按作者数字 ID、正文摘要和发出时间找到对应内容，就收尾并清草稿。**没查到不等于没发出**，它可能稍后才出现；界面照实写「没有查到，可能仍会出现」，由用户决定再发一次还是先等，不提供自动判断。

---

## 5. 生态协同：日历双源共存与工作台密级联动

### 5.1 日历 Vibe Coding 痕迹：GitHub App 与本机 `gh` CLI 共存

本机 `gh` 采集在 PR [#446](https://github.com/xnoetic/longe/pull/446)，**截至 2027-01-02 尚未合入，前端页面也还没有接**。日历这一段以它合入为前提；没合入时 M19 只交付下面的接口，不去改日历。`ai.longe.github` 开放只读接口 `ai.longe.github.activity@1`（操作：`status`、`queryDailyActivity`，均为 `effect: "read"`）：

- **零网络工作进程保障关窗可用**：`ai.longe.github` 同步到的自然日提交、PR、Issue 汇总按 `(issuer, subject, date, tzOffset)` 写入自身 `Longe.GitHub.Worker` 私有存储（严守 R-39/R-79，工作进程不联网）。即使白瓷 GitHub 窗口已关闭，日历打开时也能经接线从 `Longe.GitHub.Worker` 读到最近缓存的活动足迹（附 `fetchedAt`）。要更新就点「打开 GitHub 应用刷新」。
- **双源自动路由与去重**：
  1. 某个账号在本机 `gh` 可用时，用 `gh`。它能看到该账号有权访问的全部仓库，也能查别人的账号；GitHub App 只看得到装过 App 的仓库，优先用它会让足迹变少；
  2. `gh` 没装、没登录或该账号不可用，而 GitHub 应用里有这个账号时，用 GitHub App，并标明「只含已授权仓库」；
  3. 两个来源同时出现时，提交按 `(host, 仓库, sha)`、PR 与 Issue 按 `(host, 仓库, 编号)` 去重，同日多个动作合成一条。
- **统计口径与 #446 一致**：本机自然日；新建与关闭的 Issue、新建与合并的 PR、默认分支提交加活跃 PR 分支提交；不含评审与评论。Issue/PR 每类最多 300 条、提交最多 1000 条，超出标 `truncated`；失败或限流照实标出，不当作 0 条。
- **私有仓会露名字**：活动里有私有仓名和标题，接线授权界面要写明「日历能看到私有仓的名称和标题」。

### 5.2 Agent 工作台：按公私仓密级交材料与受控审 PR

1. **登记 `github` 扩展指针（宿主 R-87）**：
   - 在 `ReferenceProtocol` 与 `web/references.js` 登记 `longe://github/<owner>/<repo>/pull/<number>` 与 `longe://github/<owner>/<repo>/issues/<number>`（可选评论锚点），归属强绑定 `ai.longe.github` 包 ID 与官方发布者公钥指纹；冒名包解析恒坍缩为不可区分 `(MISSING)`。
2. **一键「交给 Agent」材料卡与公私仓出域水位（工作台 R-5、D-107）**：
   - 在白瓷审阅面点「交给 Agent 审阅 / 起草回复」，经 `ai.longe.workbench.ask@1`（`offer`）将 PR/Issue 摘要及选定 Diff 片段送入工作台输入区材料卡队列（不覆盖草稿、不自动发送）。沿用现有上限：每张原文 1,500 码点、指引 500 码点、每会话 5 张，放不下整份 Diff，须由用户选片段；
   - **密级由宿主定**：页面传来的 `sensitivity` 只能往上调。宿主按材料指针的仓库，用当前账户现查可见性，一张卡只对应一个仓库；查不到、字段缺失或没见过的取值按 `Secret`。`repository.private == false` 的公开仓材料标 `Public`；`repository.private == true`或 `visibility` 为 `internal` 的标 **`Confidential`**（用户也可在设置中将指定私有仓上调为 `Secret` 仅本机模型可读）。提交给模型前自动走 `DesktopEgressTrustMapper` 出域水位核查，未获准接收 `Confidential` 材料的公网模型一律硬拒 `WATERMARK_EXCEEDED`。宿主核对的是指针指向的仓库，无法证明那段文字真来自该仓库，应用测试须覆盖不串仓；
3. **工作台按需只读检索与写提议**：
   - 经用户为当前会话显式授权特定已安装仓库（如 `xnoetic/longe`）后，Agent 可分页读取该仓 PR 讨论与变更文件块（单次输入、答复各 ≤ 64 KiB；GitHub 窗口关着时只有缓存，缺的内容提示打开应用；装入 `<referenced_objects authoritative="false">` 防注入围栏），并在起草完评审意见或回复后发起宿主受信写确认卡。
4. **合并交给 Agent 的低调提示（Q3 裁定）**：
   - 应用不提供合并动作。未合并的 PR 在审阅面底部用一行次要文字写「合并前建议先让 Agent 审一遍」，后接两个文字链接「交给 Agent」和「在 GitHub 打开」。不弹窗、不用横幅或警示色、不占主按钮位置；用户可以收起，收起后不再出现；
   - 点「交给 Agent」经 `ai.longe.workbench.ask@1` 把提示词放进工作台输入区，**不自动发送**。提示词要求 Agent 先审这个 PR，把结论告诉用户，用户同意后再用 `gh pr merge <编号> -R <仓库> --match-head-commit <审阅时的 headSha>` 合并；合并方式由用户定，不加 `--admin`，不替用户跳过检查；
   - 点击时宿主才检查本机有没有 `gh`、有没有登录，不在后台轮询。没有时，同一位置换成一段可复制的提示词，告诉用户可以新开一个会话，让 Agent 帮忙装好；登录这一步由用户自己在浏览器里完成，不把令牌贴进对话；
   - 这条路用的是本机 `gh` 的账号和权限，不是 GitHub App 的令牌，所以不经过第 4 节的动作通道，按工作台当前会话的命令权限决定问不问。`gh` 账号与应用当前账号不同时，提示词里写明两个 `@login`，让用户先核对。

---

## 6. 现有模块复用与代码落点

| 模块 / 文件路径 | 现状（`0ae780df`） | M19 复用与扩展方式 |
| --- | --- | --- |
| [`host/Longe.Core/AppAccountPolicy.cs`](../host/Longe.Core/AppAccountPolicy.cs) | 已有 `AccountSlot`、升级变宽摘要、OIDC 同源发现校验、回显守卫与多账户选择模型 | 新增 `AccountAuthFlow`、`WellKnownAccountProviders`（`https://github.com` + 开发者模式允许回环映射）与规范 GitHub 权限词表校验，通用 OIDC 同源校验保持零放宽 |
| [`host/Longe.Core/AppAccountExchange.cs`](../host/Longe.Core/AppAccountExchange.cs) & [`AppAccountCenter.cs`](../host/Longe.Core/AppAccountCenter.cs) | 已有单飞锁 `GateFor(triple)`、分块钥匙串存储 `ChunkedAccountSecretStore`、Kestrel 回环登录 | 新增 RFC 8628 设备流请求与单调退避轮询状态机、HTTP `200` JSON `error` 解析、`bad_refresh_token` 失效清理、`/user` 数字 `id` 绑定与无 `client_secret` 退登诚实说明 |
| [`host/Longe.Core/AppNetworkPolicy.cs`](../host/Longe.Core/AppNetworkPolicy.cs) & [`AppNetworkEgress.cs`](../host/Longe.Core/AppNetworkEgress.cs) | 已有 1 MiB 有界流、禁重定向、公网 IP 钉扎、系统代理单次决策与 `R-95` `requiresConfirmation` | 新增清单 `queries` 与只读 GraphQL 准入、`IfNoneMatch` 强类型 `ETag` 校验、`304` 空响应放行、固定无指纹 `User-Agent` / GitHub API 版本头，以及 `link` / `x-ratelimit-*` 封闭响应头白名单 |
| [`formal/Formal/AppAccounts.lean`](../formal/Formal/AppAccounts.lean) & [`AppNetwork.lean`](../formal/Formal/AppNetwork.lean) & [`References.lean`](../formal/Formal/References.lean) | 已证明主凭据零越界、防回显、路径白名单、`R-95` 确认门禁与扩展指针归属 | 扩展证明设备流轮询退避与未完成零落盘、`bad_refresh_token` 清理与断网保留、`If-None-Match` 只读约束与 `304` 回显守卫、`github` 指针指纹归属、GraphQL 只读、动作分级与分区擦除，生成新回放向量 |
| `web/fragment-sanitizer.js`（M15 `#334` 落地） | 已有从零重建 DOM 的清洗器与 12 类恶意载荷测试，白名单按灯下片段定，不含链接、代码块和列表 | 增加独立的 GitHub 白名单档，原名单不动；12 类载荷对新档重跑，并补代码块、列表、表格能保留的正例 |
| [`host/Longe.Core/ExternalPublishPolicy.cs`](../host/Longe.Core/ExternalPublishPolicy.cs) | 已有一次性确认票据、草稿改动即作废与结果不明禁自动重发，但执行入口只管书稿 | 复用票据与状态机做法，新增独立的 GitHub 动作通道：封闭动作表、宿主拼请求、宿主落盘在途记录 |
| `apps/github/` & `runtime/app-worker/Longe.GitHub.Worker/`（新增） | 尚无此应用（可参照 `apps/calendar/` 柔雕白瓷控件与 `Longe.Calendar.Worker` 结构） | 构建第一方签名白瓷应用与零网络本地分区缓存工作进程，开放 `ai.longe.github.activity@1` 与 `ai.longe.github.pr@1` 接口 |

---

## 7. 八项取舍（2027-01-02 已全部裁定）

**负责人 2027-01-02 裁定**：Q1 至 Q8 都选 A，Q3 另外补充了合并提示（见 5.2 第 4 点）。[#435](https://github.com/xnoetic/longe/issues/435) 把它们记入 [`decisions.md`](../semantics/decisions.md)，编号取合入时最新的，不再重问。下表保留当时比较过的备选和反例。

这八项已覆盖 [#432](https://github.com/xnoetic/longe/issues/432) 末尾的全部开放问题。语义包写好之前，不改模型与代码。

| 编号 | 问题 | 裁定与代价 | 备选方案与反例 |
| --- | --- | --- | --- |
| **Q1** | **一期功能边界与写操作确认门槛**（#432 问题 1） | **A（已裁定）**：一期交付「跨仓收件箱 + 专注审阅 + Vibe 活动流 + **高频轻量写操作**」闭环。确认分两层：① **Agent 跨应用发起的任何写操作** 100% 走宿主受信确认卡（绑摘要、单次消费、`unknownOutcome` 禁自动重发）；② **用户在白瓷应用内亲手点击**时，发评论、行评、建/关自己的 Issue、改标签显式点提交即发，提交正式评审（`Approve` / `Request Changes`）走宿主受信二次确认。<br/>*代价*：要新做宿主动作通道、草稿防丢和结果不明处理；轻量写没有宿主确认框，页面若被攻破可能替用户发评论。 | **B**：一期纯只读，写评论和批 PR 全部跳回系统浏览器 `github.com`。<br/>*反例*：用户在白瓷界面读完整个 Diff 后写一句 `LGTM` 仍要跳回繁杂网页重新定位，核心减噪闭环在最后一步断裂。<br/>**C**：应用内一切写操作不弹确认，且 Agent 获会话授权后可直接代发评论。<br/>*反例*：外部恶意 Issue 正文里的提示词注入可诱导 Agent 静默在公私仓刷出评论或错误批准 PR。 |
| **Q2** | **桌面授权流选型**（#432 问题 2） | **A（已裁定）**：纯本机 **GitHub App + Device Flow（RFC 8628）** 配合 `User-to-server token expiration`（8h `ghu_` + 6 个月单次轮换 `ghr_`），**零 `client_secret`、零云端换票中转服务**。<br/>*代价*：首次登录需在宿主受信弹窗一键复制 8 位验证码并粘贴到自动打开的 `github.com/login/device`（此后自动续期；连续 6 个月没用、在 GitHub 撤销或轮换响应丢失时要重新登录）。 | **B**：额外部署云端无状态 OAuth 换票中转服务代持 `client_secret`，走浏览器回环一键回调。<br/>*反例*：引入中心化云服务单点依赖与长期运维负担；中转服务故障即全员无法登录与刷新，且云端一旦泄露 `client_secret` 波及所有用户。 |
| **Q3** | **官方 GitHub App 注册权限集与合并 PR 取舍**（#432 问题 3，结合 1.1 第 4 点官方权限表核实） | **A（已裁定，远端令牌零代码写权限）**：官方 Longe GitHub App 一次性注册最小推荐集：`Metadata: Read`、`Pull requests: Read & write`、`Issues: Read & write`、`Contents: Read-only`、`Checks: Read-only`、`Commit statuses: Read-only`（**不勾 `Contents: write`、不勾 `Workflows`、不勾 `Administration`**）。白瓷应用内原生支持发评论、行评、`Approve` / `Request Changes`、建/关 Issue、改标签；**合并 PR 不在应用里做：可以在 GitHub 网页合并，也可以让 Agent 用本机 `gh` 合并**。具体开放哪些仓库由用户在 GitHub 安装页按仓勾选。<br/>*代价*：合并要去网页点，或交给工作台里的 Agent（因为 GitHub 官方对 `PUT /pulls/{n}/merge` 强制要求 `Contents: write`）。 | **B（应用内直接合并 PR，靠宿主路径白名单封住改文件）**：在 A 基础上为 GitHub App 额外勾选 `Contents: Read & write`，动作表增加 `mergePullRequest`，必经宿主确认框并绑定 `head_sha`；表里没有任何改文件的动作。<br/>*反例/代价*：虽然 Longe 宿主发不出改文件请求，但钥匙串里的 `ghu_` 在 GitHub 服务端具备对已安装仓的 `Contents: write` 权限，组织管理员审批门槛更高。<br/>**C**：拆成「只读」和「读写」两个官方 GitHub App。<br/>*反例*：用户与组织管理员需对两个 App 重复勾选两遍仓库，本机维护两套主凭据。 |
| **Q4** | **与日历现有本机 `gh` CLI 方案的关系**（#432 问题 4） | **A（已裁定）**：两个来源都留。账号在本机 `gh` 可用时用 `gh`（看到的仓库更全），没有 `gh` 时用 GitHub 应用，同时出现就去重。以 PR #446 合入为前提。<br/>*代价*：日历要维护来源选择与去重规则；只用 GitHub 应用时，没装过 App 的仓库不计入。 | **B**：接入 GitHub App 后移除日历的 `gh` CLI 数据源。<br/>*反例*：已在终端配好 `gh`（含企业自建 GHES 或未安装该 GitHub App 的外部仓库）的开发者升级后日历足迹断流。<br/>**C**：日历只认 `gh` CLI，不接 `ai.longe.github`。<br/>*反例*：未安装命令行工具的用户即便在 Longe 登录了 GitHub，日历中依旧无法查看 Vibe Coding 痕迹。 |
| **Q5** | **企业/自建实例（GitHub Enterprise Server）范围**（#432 问题 5） | **A（已裁定）**：**一期仅支持官方 `github.com`**（对应单一官方 `clientId`）；代码层将内置提供方描述做成结构化表驱动（分离 `webOrigin` 与 `apiOrigin`），但一期**不开放用户手填自定义 GHES 域名与自定义 `clientId`**。<br/>*代价*：私有化 GHES 实例一期不能登入白瓷 GitHub 应用（#446 也没有验证过 GHES）。 | **B**：一期直接开放任意自填 GHES 域名与自建 GitHub App `clientId`。<br/>*反例*：每家 GHES 均需企业管理员自行注册 GitHub App，且放开任意跨域双域名输入会显著扩大 R-83 发现与钓鱼攻击面。 |
| **Q6** | **本地缓存与多账号**（#432 问题 6） | **A（已裁定）**：① 跨仓收件箱走单次 GraphQL 聚合查询（避开宿主 `60 rpm` 限速）；② 变更文件走 REST `If-None-Match`，同一令牌内命中 `304` 不扣配额；③ 随带零网络权限的 `Longe.GitHub.Worker` 按账户分区存缓存，断网或关窗能看旧快照并标明同步时刻，退登或撤权由宿主擦除（私有仓只存列表，见 Q8）；④ 多账号仅允许合并本地只读 Vibe 活动流，**收件箱与一切写操作严格锁定当前唯一激活账户**。<br/>*代价*：需实现按账户分区的缓存容量上限（LRU 淘汰）与退登擦除测试；退登会连同未发草稿一起删，退出前要提示份数。 | **B**：纯前端内存态、无本地分区缓存，每次切换与打开均现拉 REST。<br/>*反例*：多仓刷新瞬间触发宿主 `60 rpm` 限流，离线白屏，且关闭 GitHub 应用窗口后日历无法读取活动快照。<br/>**C**：允许应用页面同时向多个已保存账号并行注入令牌发请求。<br/>*反例*：打破宿主 R-84「每组同时最多一个当前账户」的形式化隔离边界，极易引发个人号与公司号写操作串号事故。 |
| **Q7** | **分发形态与私有仓内容交 Agent 的默认密级** | **A（已裁定）**：`ai.longe.github` 作为 Longe 第一方签名随附应用（与日历、思维白板一致，工作台就绪后安静预装一次，停用/卸载后不自动复活，宿主 R-44）；向工作台交材料或只读检索时，**公开仓标 `Public`，私有与 `internal` 仓标 `Confidential`，查不到标 `Secret`**（由宿主现查；受 D-107 模型外发信任门禁约束），外链图片默认折为链接不自动加载。<br/>*代价*：把私有仓 PR 交给未获 `Confidential` 信任的第三方公网模型时，需用户先按 D-107 确认模型信任档位。 | **B**：不区分仓库公私属性，交工作台材料一律标 `Public`。<br/>*反例*：私有仓库未公开源码与安全漏洞讨论在用户无感知下越过 D-107 水位门发往低信任外部模型。 |
| **Q8** | **私有仓的正文与 Diff 要不要存盘**（复核时新增） | **A（已裁定）**：私有仓只把标题、状态、编号和活动汇总存盘，正文、评论与 Diff 只放内存，关掉窗口就没了；`internal` 与可见性未知的仓同样处理；公开仓全部可存。用户自己写的草稿不受此限，仍存盘防丢。公开仓转为私有后，宿主得知时删掉已存的正文与 Diff。<br/>*代价*：断网或重开窗口后，私有仓只看得到列表，正文要重新联网取。 | **B**：私有仓正文与 Diff 也存盘，仅本人可读，有容量上限，退登即删。<br/>*反例*：私有代码片段以明文留在本机，「导出数据」的压缩包里也会带上它（R-43）。 |

---

## 8. 实施顺序、拆票与总体验收红线

按 `AGENTS.md` 第 5 节「先语义包与裁定 → 先 Lean 4 形式化证明与向量 → 宿主账户与网络窄扩展（可并行） → 白瓷只读核心与缓存 → 受控轻量写 → 日历/工作台生态接线 → 本机回环假服务全链路终验」拆为八批，挂于里程碑 [**M19 · 白瓷 GitHub 应用、设备流账户与生态接线**](https://github.com/xnoetic/longe/milestone/18)（[任务索引 #433](https://github.com/xnoetic/longe/issues/433)）：

| 顺序 | 实施任务 | 前置 | 过关证据与硬指标 |
| --- | --- | --- | --- |
| **01** | [记入八项裁定，补齐设备流账户、条件请求与白瓷 GitHub 应用语义包 #435](https://github.com/xnoetic/longe/issues/435) | 可立即开始 | Q1 至 Q8 记入 `decisions.md`（`D-xx`）；`semantics/host/`、`semantics/github/`、`semantics/calendar/`、`semantics/workbench/` 与 `contracts/errors.json` 补齐词表、场景、规则与正反例，`python3 board/board.py check` 通过 |
| **02** | [Lean 4 证明设备流状态机、单次轮换失效、条件请求边界与写确认门禁并生成向量 #436](https://github.com/xnoetic/longe/issues/436) | [#435](https://github.com/xnoetic/longe/issues/435) | `formal/Formal/` 相关模型零 `sorry`、过公理审计；覆盖 `slow_down` 单调退避、未完成零落盘、`bad_refresh_token` 清理、`If-None-Match` 只读约束、`304` 回显守卫、`github` 指针指纹归属、GraphQL 只读、动作分级确认与分区擦除的回放向量生成完毕 |
| **03** | [宿主内置 GitHub 提供方、RFC 8628 设备流登录与零密钥单次轮换刷新 #437](https://github.com/xnoetic/longe/issues/437) | [#435](https://github.com/xnoetic/longe/issues/435)、[#436](https://github.com/xnoetic/longe/issues/436) | 通用 OIDC 同源回归 100% 不变；`device_code` 零前端暴露；HTTP `200` 错误体、`slow_down`、`/user` 数字 `id` 不可变绑定、`ghr_` 单飞轮换与 `bad_refresh_token` 自动清凭据、同账户共用一份 `ghu_`、非官方包被拒、无 `client_secret` 退登提示及 0 安装检测全部跑通并对拍向量 |
| **04** | [宿主只读 GraphQL、受控条件请求（`If-None-Match` / `304`）与分页限流响应头白名单 #438](https://github.com/xnoetic/longe/issues/438) | [#435](https://github.com/xnoetic/longe/issues/435)、[#436](https://github.com/xnoetic/longe/issues/436)（可与 [#437](https://github.com/xnoetic/longe/issues/437) 并行） | GraphQL 自带文本、mutation 与 subscription 零出站；任意自定义 `headers` 仍拒 `BAD_INPUT`；非法 `ETag` 语法/换行注入拒 `BAD_INPUT`；`304` 空体正常交付且回显令牌仍被 R-85 拦截；`link` 与 `x-ratelimit-*` 可读、`set-cookie` 永不透出 |
| **05** | [白瓷 GitHub 应用只读核心与零网络工作进程缓存：跨仓收件箱、专注审阅与清洗 #439](https://github.com/xnoetic/longe/issues/439) | [#437](https://github.com/xnoetic/longe/issues/437)、[#438](https://github.com/xnoetic/longe/issues/438) | `ai.longe.github` 柔雕白瓷三视图（收件箱、审阅面、活动流）双主题双视口零溢出；GraphQL 单次聚合收件箱不触碰 `60 rpm`；同一令牌内 REST `304` 生效；12 类恶意片段零执行零外联，代码块与列表能正常显示；私有仓正文与 Diff 不落盘；退登（含窗口关闭、擦除中途崩溃）后该账户缓存不可读 |
| **06** | [白瓷应用受控轻量写操作、草稿防丢与幂等结果不明恢复 #440](https://github.com/xnoetic/longe/issues/440) | [#439](https://github.com/xnoetic/longe/issues/439) | 写按钮显式标出当前 `@login`；刷新/切帖不丢草稿；写请求只能走宿主动作通道，高影响动作须宿主确认；断网或超时不自动重发，没查到时不说成没发出 |
| **07** | [生态接线：日历 Vibe Coding 双源共存与工作台审 PR 交材料及受控提议 #441](https://github.com/xnoetic/longe/issues/441) | [#439](https://github.com/xnoetic/longe/issues/439)、[#440](https://github.com/xnoetic/longe/issues/440) | GitHub 窗口关闭时日历仍能经 `Longe.GitHub.Worker` 读到缓存足迹，#446 合入后与 `gh` CLI 按 Q4 选源并去重；`longe://github/...` 指针防冒名应用劫持；密级由宿主现查，私有仓材料受 D-107 水位拦截；合并提示只填入不发送，没装 `gh` 时给安装提示词；Agent 写提议必经宿主受信确认卡单次发出 |
| **08** | [本机回环假 GitHub 端到端验收、恶意载荷注入、流转页与门禁收口 #443](https://github.com/xnoetic/longe/issues/443) | [#440](https://github.com/xnoetic/longe/issues/440)、[#441](https://github.com/xnoetic/longe/issues/441) | 本机确定性假 GitHub 服务覆盖设备流、轮换、限流、`304`、恶意载荷、断网恢复与日历/工作台全链路 Chromium 验收；补 `./lg data seed` 与 `docs-site/` 流转页；`bash build/verify.sh` 全绿并诚实单列线上真账号 `outsideScope` |

### 里程碑总体验收红线（零容忍计数）

终验报告中除正向场景跑通外，以下七项反例实测计数**必须全部等于 `0`**：

1. 应用页面、工作进程、Agent、日志、诊断或导出包中出现的 `device_code`、`ghu_`、`ghr_` 原文或编码变体泄露数 `= 0`；
2. 通用 OIDC 提供方（非内置白名单）借发现文档跳离 `issuer` 同源成功的请求数 `= 0`；
3. 应用通过 `window.Longe.request` 注入自定义请求头、CRLF 畸形 `If-None-Match`、GraphQL mutation 或从 `Longe.GitHub.Worker` 直接发起出站网络请求放行数 `= 0`；
4. 恶意 Issue/PR Markdown、SVG、内联事件或样式载荷在隔离页内执行的脚本数、页面桥调用数与自动外链图片请求数 `= 0`；
5. 非当前激活账号发出的写请求数、GitHub 应用绕过宿主动作通道的写请求数，以及 Agent 经 GitHub 应用发出、却未获宿主确认卡单次批准的写请求数（Agent 用本机 `gh` 的操作按工作台命令权限管，不计在内） `= 0`；
6. 写请求断网/超时处于 `unknownOutcome` 期间，自动重发的写请求数 `= 0`；
7. 私有、`internal` 或可见性未知仓库PR/Issue/Diff 材料在低信任模型（不允许 `Confidential` 出域）会话中越过 D-107 水位门发出的模型请求数 `= 0`。
