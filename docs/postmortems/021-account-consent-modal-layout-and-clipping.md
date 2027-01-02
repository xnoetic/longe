# 021 - 账户授权弹窗窄栏堆叠双黄框、信息失序且底部说明被裁剪

日期：2027-01-03 | 来源：主干直推修复 | 模块：受信设置页 · 账户授权弹窗 | 相关规则：R-83、R-112、D-119

## 现象

用户点击「授权使用」打开「授权『GitHub』使用账户」弹窗时，界面出现多处严重视觉缺陷：弹窗宽仅 `480px`，上下被两个高饱和警告黄框（顶部的 `.flagNote` 与底部的 `.note`）夹击，中间平铺 8 行未分组的原始键值与 16 枚重边框胶囊（其中「槽位与目的地」换行带前导空格），总高度超出滚动容器，导致底部 `scopesNotice` 提示框下缘与最后一行文字被直接硬裁剪。

## 原因

- `web/settings.js` 的 `openAccountConsentModal()` 直接套用通用警告样式 `.flagNote` 与 `#body .note`，且把应用标识、发布者、连接元信息与全部权限芯片塞进同一张 8 行平铺 `<dl>`。
- `web/settings.css` 未为账户授权弹窗设定专用宽度、分组表面和底部留白，沿用了 `#modal` 的默认窄宽 `480px` 与紧凑滚动区，导致权限项多时底部边框被裁剪。
- 此前 `tests/browser/github.test.mjs` 与 `tests/browser/app-accounts.test.mjs` 只检查了按钮可点和「将使用已登录的账户」文字存在，未对弹窗尺寸、底部是否裁剪或警告框堆叠做几何验收。

## 修法

- `web/settings.js`：将 `openAccountConsentModal()` 重构为三层白瓷结构 `.spConsentModal`——顶部主体卡合并应用图标/包 ID/发布者与青釉态「将使用已登录的账户」账户胶囊（明确写清宿主代注令牌边界），中段以 2×2 发丝网格紧凑呈现身份提供方、受众地址、槽位与目的地、客户端标识，下段以权限矩阵卡片承载无重边框的柔和等宽令牌并把 `scopesNotice` 收为底缘静默脚注。
- `web/settings.css`：为 `#modal:has(.spConsentModal)` 设定 `560px` 宽与 `36px` 底栏按钮，补齐宣纸清琉浅色与月夜青墨暗色双主题令牌以及 `<= 520px` 窄屏单列响应式规则，消除底部裁剪。

## 防再犯

- 真实浏览器端到端验收：`tests/browser/github.test.mjs` 在真实 Chromium 中打开已登录复用态的「授权『GitHub』使用账户」弹窗，断言零 `.flagNote`/`.note` 警告框堆叠、2×2 目标网格对齐、桌面端零纵向/横向溢出、底部脚注完整可见无裁剪，以及 390px 窄屏单列无溢出，并输出亮/暗/窄屏截图；`tests/browser/app-accounts.test.mjs` 继续覆盖多应用共用与跨服增量同意全链路。
- 样式静态门禁：`build/check-typography.py` 校验 `web/settings.css` 全部字号、字重、行高与字体族令牌合规。
