# 017 - 账户页设备流抢先弹浏览器遮挡验证码，且页面布局挤压错乱

日期：2027-01-02 | 来源：主干直推修复 | 模块：Host 账户与设置页 | 相关规则：R-112、R-83、D-144

## 现象

在「设置 → 账户」发起 GitHub 设备流登录时，系统会立即切走前台窗口并打开浏览器到 GitHub 输码页，用户还没看到 Longe 刚拿到的 8 位验证码就被浏览器盖住，误以为没收到验证码。切回账户页后，应用信息与整段技术权限清单被右侧的验证码和操作按钮挤成窄竖条（路径单词在中间断行），页面头部、复制提示灰条与账户卡片之间无间距贴死，分割线缺失，且轮询期间每 350ms 整块重建 DOM。

## 原因

- `AppAccountCenter.StartGitHubDeviceFlowAsync` 在把 `userCode` 返回给前端之前就调用 `AccountBrowserLauncher.LaunchAsync` 自动拉起浏览器，直接抢走窗口焦点。
- `web/settings.js` 的 `renderAccounts()` 把所有块套进裸 `<div>` 抵消了 `.spContent` 的纵向 `gap`，把设备码、倒计时和三个按钮硬塞进右侧 `.spAppActions` 挤压左列，复制验证码又走顶部全宽提示条导致页面跳动；轮询循环对 `github_device_code` 每次都置 `anyUpdated = true` 并整页 `replaceChildren`。
- `web/settings.css` 的账户区引用了未定义的 `--hair`、`--radius-sm`、`--surface-subtle` 令牌，导致分割线与外框全部失效。
- 此前的浏览器测试 `tests/browser/github.test.mjs` 直接调 `/api/accounts/connect` 跳过设置页 UI，没有检查界面交互、焦点抢占或排版几何。

## 修法

- `host/Longe.Core/AppAccountCenter.cs`：`StartGitHubDeviceFlowAsync` 仅返回 `userCode` 与 `BrowserOpened: false`，不再抢先自动拉起浏览器；保留校验过的 `POST /api/accounts/login/{loginId}/open-browser` 供用户显式点击打开。
- `web/settings.js` 与 `web/settings.css`：改用 `arrange(contentEl, blocks)` 恢复 `.spContent` 间距，全部改用 `DESIGN.md` 标准令牌；应用行展示图标、简洁摘要与按需展开的「权限明细」芯片栅格；设备流验证码独占应用行下方的全宽面板（大号等宽码、行内「复制」就地反馈、主按钮「复制验证码并打开 GitHub」一步完成复制并跳转）；轮询仅在状态指纹变化时重绘，倒计时按秒就地更新文本。
- `semantics/github/05-ui.md` 同步更新受信「账户」页设备流面板交互说明。

## 防再犯

- 宿主单测：`tests/Longe.Host.Tests/GitHubDeviceFlowAndNetworkTests.cs` 的 `DeviceFlowHandlesSlowDownSuccessRenameHonestSignOutAndZeroSecretLeakage` 断言发起设备流返回 `BrowserOpened == false` 且零浏览器拉起，显式调 `OpenAccountLoginBrowserAsync` 后才打开钉死的验证地址。
- 真实浏览器端到端验收：`tests/browser/github.test.mjs` 改为从真实「设置 → 账户」页驱动设备流，断言不抢弹浏览器、头部与卡片间距、左列不被挤压、全宽面板无重叠且零横向溢出、轮询不重建 DOM 不折回权限明细、行内复制不弹顶部提示条，以及主按钮显式打开钉死验证页。
- 样式静态门禁：`build/check-typography.py` 校验 `web/settings.css` 令牌合规。
