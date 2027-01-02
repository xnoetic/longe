# 020 - 升级 Longe 轮换随附应用开发签名后，GitHub 登录授权状态丢失

日期：2027-01-03 | 来源：主干直推修复 | 模块：Host / 远端账户与随附应用生命周期 | 相关规则：R-44、R-45、R-82、R-85、R-86、D-8

## 现象

用户在「设置 → 账户」登录 GitHub 并在随附 GitHub 应用（`ai.longe.github`）正常使用后，只要 `longe update` 升级到包含重签随附 GitHub 包的新提交，打开 GitHub 应用就会退回「未登录 / 连接 GitHub 账户」，看似升级把登录丢掉了，不得不每次升级后重新授权；同时 `app-accounts.json` 里会越积越多旧签名的僵尸同意记录。

## 原因

- 开发版每次修改并重签随附包时都会轮换开发签名密钥，并将旧身份写入 `apps/retired-github-identities.json`，新包的 `AppKey` 与 `AppKeyFingerprint` 随之改变。
- 主凭据（`app-accounts.json` 中的 `Masters` 与系统钥匙串中的刷新令牌）其实完好无损；R-45 也早已让随附工作进程沿用固定私有目录（`BuiltinServices.Place`）、让 `WiringCenter.GiveDefaults()` 沿用默认接线，但 `host/Longe.Core/AppAccountCenter.cs` 遗漏了 R-45 随附应用开发换签时的账户槽位授权沿用逻辑。
- 新版随附 `ai.longe.github` 经 R-44 自动安装后，`FindValidConsentLocked` 按新 `AppKey` 与 `AppKeyFingerprint` 匹配不到旧同意；受 R-85 最小暴露约束，`QueryAppAccountStatus` 返回 `Available = false`，页面只能显示未登录。

## 修法

- `semantics/host/03-rules.md`（R-45）与 `semantics/host/06-acceptance.md`（A-94）：明确随附应用开发换签时，仅当旧签名处于启用状态且新版槽位标识、`issuer`、`clientId`、`destination`、`audience` 不变且权限未变宽时，由新版自动沿用全部已保存账户（含休眠账户）的槽位同意，并原子清除旧签名的过期同意；权限变宽、旧签名曾撤权/停用/卸载或非随附包一律不沿用。
- `host/Longe.Core/AppAccountCenter.cs`：新增 `CarryOverBundledAccountConsents()`，复用 `AppAccountPolicy.AccountCoveredBy` 严格执行零变宽与仅限随附目录身份核验，沿用当前及休眠账户授权、原子清理过期旧同意并在锁外触发 `OnAccountStateChanged`；保留 `RevokeAppConsentsForKeyRotation` 对非随附应用的换钥撤权不变。
- `host/Longe.Core/ApplicationCenter.cs`：在 `StartAsync`、`ResumeAsync` 与 `ApplyAsync`（`install` / `restore` 生效后）调用 `CarryOverBundledAccountConsents()`，既覆盖 R-44 自动安装新随附包，也能在重启时自愈修复前升级遗留的未迁移或冗余旧同意记录。

## 防再犯

- 宿主集成测试：`tests/Longe.Host.Tests/GitHubDeviceFlowAndNetworkTests.cs` 新增 `A94_BundledGitHubKeyRotation_CarriesOverActiveAndDormantConsentsAndPrunesStale`、`A94_BundledGitHubKeyRotation_ZeroWideningGuard`、`A94_BundledGitHubKeyRotation_StoppedOrRevokedPredecessorNeverCarriesOver` 与 `A94_BundledGitHubKeyRotation_FileInstalledSamePackageNeverCarriesOver_AndStartupHealsPreExistingUpgrade`，覆盖活跃/休眠双账户沿用、收窄放行、变宽/换 `clientId` 拒绝、撤权/停用/卸载拒绝、本地打包同包名隔离、撤销后重启不复活及旧升级档案启动自愈。
