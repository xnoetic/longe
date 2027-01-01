# 008 - 切换案头样式后点击应用页面或调色盘按钮无法关闭样式弹窗

日期：2027-01-01 | 来源：main | 模块：案头 | 相关规则：宿主 R-46 / S-52 / A-97 / D-123

## 现象

从案头右端调色盘按钮（`#deskPlace`）打开「案头的样式」浮层（`#deskStyles`）并切换样式后，点击主区或辅助栏里的应用页面（如工作台、拾页笔记等）无法关闭浮层，再次点击调色盘按钮会关掉后立刻重新打开；从「釉色」切回「临水」时案头增高，浮层还会盖住调色盘按钮，用户只能点击案头条幅（`#deskToggle`）才能关掉。

## 原因

1. `#deskStyles` 依赖浏览器原生 `popover="auto"` 的轻点关闭，只监听宿主同文档内的指针事件；主区和辅助栏的应用跑在沙箱 `<iframe>` 里，iframe 桥接虽然监听了 `pointerdown`，但只通知宿主隐藏侧栏提示，未关闭宿主浮层。
2. `#deskPlace` 未与原生轻点关闭协同：`pointerup` 先触发轻点关闭把 `#deskStyles` 隐藏，紧接着的 `click` 见浮层已关又调用 `showPanel()` 立即重开。
3. 切换「临水」（212px）与「釉色」（136px）改变案头高度时未重新定位 `#deskStyles`，且 `toggle` 关闭分支在焦点落回 `document.body` 时无条件把焦点拉回 `#deskPlace`。原有 S-52 / A-97 浏览器用例只用 `Escape` 关闭浮层，没有覆盖点击 iframe、点击调色盘按钮和切换后定位。

## 修法

- `web/shell.js` 在应用 iframe 桥接的 `window` 捕获阶段转发受信 `pointerdown`（`e.isTrusted`）为 `{ pointer: true, press: true }`，仅对当前可见主区/辅助栏应用生效，并辅以 `window.blur` 落入 `IFRAME` 时的兜底，统一关闭宿主浮层与菜单（不抢回焦点）。
- `web/deskband.js` 协调 `#deskPlace` 再次点击的收起逻辑、区分为指针外部点击时不把焦点拉回 `#deskPlace`（保留 `Escape` 回焦点）、案头隐藏时同步关浮层，并在案头尺寸变化与高度过渡结束时重算 `#deskStyles` 位置；`web/rightpanel.js` 暴露 `closeMenus()` 同步收起右侧栏菜单。

## 防再犯

- 回归测试：`tests/browser/desk.test.mjs` 的 `S-52 / A-97 desk style popover dismisses on outside clicks including app iframes and trigger toggle` 覆盖切样式后浮层贴齐不遮挡、主区空白与输入框点击关闭且不抢焦点、辅助栏 iframe 点击关闭、再次点击 `#deskPlace` 收起不重开、宿主空白点击关闭、手动菜单 `.uiPopup` 点 iframe 关闭、忽略 iframe 内伪造非受信 `pointerdown`，以及 `Escape` 回焦点。
