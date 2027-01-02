# 018 - GitHub 应用零仓库授权提示缺少可点击的安装链接

日期：2027-01-02 | 来源：主干直推修复 | 模块：随附 GitHub 应用与宿主外链桥 | 相关规则：R-112、R-115、D-144

## 现象

用户在「设置 → 账户」登录 GitHub 后打开随附 GitHub 应用，当 `/user/installations` 返回 `0` 时，页面仅在顶部显示一条静态蓝底提示文字「请前往 GitHub 安装页选择仓库后再点刷新」，既没有给出官方应用安装地址，也没有可点击跳转或复制的按钮，下方还叠着多余的虚线空态框，用户无法直接完成仓库授权。

## 原因

- `apps/github/index.html` 的 `#zeroInstallBanner` 只写了死文字，`host/Longe.Core/AppAccountExchange.cs` 里的 `InstallUrl` 也仍是占位值 `https://github.com/apps`，未填入官方 `XNoetic Longe` 应用的真实安装地址 `https://github.com/apps/xnoetic-longe/installations/new`。
- `web/shell.js` 与 `web/detached.js` 尚未向 `ai.longe.github` 提供带点击手势与域名白名单校验的 `githubOpenUrl` 受信外链桥。
- 此前 `tests/browser/github.test.mjs` 的端到端测试始终让 `/user/installations` 返回 `1`，未覆盖 `0` 安装引导卡及外链跳转。

## 修法

- `host/Longe.Core/GitHubAppPolicy.cs` 与 `AppAccountExchange.cs`：登记官方应用 slug `xnoetic-longe` 及直达安装地址 `https://github.com/apps/xnoetic-longe/installations/new`。
- `web/shell.js` 与 `web/detached.js`：向随附 `ai.longe.github` 开放 `window.Longe.githubOpenUrl(url)`，强校验用户点击手势与 `https://github.com/` 前缀后经宿主 `/api/calendar/vibe/open` 交由系统浏览器打开。
- `apps/github/`：将 `#zeroInstallBanner` 升级为白瓷引导卡，展示 `@login`、官方安装地址及「前往 GitHub 授权仓库」「复制链接」「我已授权，立即刷新」操作按钮，零安装时隐藏重复空态框；同步为外链预览条中的 GitHub 链接提供「在浏览器打开」按钮，并重签随附 GitHub 包。

## 防再犯

- 宿主单测：`tests/Longe.Host.Tests/GitHubDeviceFlowAndNetworkTests.cs` 的 `DeviceFlowHandlesSlowDownSuccessRenameHonestSignOutAndZeroSecretLeakage` 断言 `0` 安装返回的 `InstallUrl` 为 `https://github.com/apps/xnoetic-longe/installations/new`。
- 真实浏览器端到端验收：`tests/browser/github.test.mjs` 在真实 `Longe.Host` 与随附 GitHub 帧内模拟 `total_count: 0`，断言引导卡展示官方安装地址、隐藏多余空态框、点击主按钮经宿主拉起该 URL、拒绝非 `github.com` 地址，以及授权后点击刷新自动收起并拉出收件箱。
- 样式静态门禁：`build/check-typography.py` 校验 `apps/github/github.css` 令牌合规。
