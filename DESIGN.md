# Longe 宿主与工作台的视觉系统

Longe 桌面外壳（应用横栏、项目与会话栏、二十四节气画景、应用管理与运行状态、全屏设置页、模型配置中心、用量与额度、确认与受信决定弹窗）、内置帮助以及随附 Agent 工作台按办事类界面组织。本文是设计令牌与视觉口径的唯一出处；修改界面先核对本文。实现位于 [web/shell.css](web/shell.css)、[web/settings.css](web/settings.css)、[web/controls.css](web/controls.css)、[web/authority.css](web/authority.css)、[web/models.css](web/models.css)、[web/usage.css](web/usage.css)、[web/help.css](web/help.css)、[web/help-cover.css](web/help-cover.css)、[web/index.html](web/index.html)（`#workbenchAppearance`）、[apps/workbench/](apps/workbench/) 与 [web/landscape.js](web/landscape.js)。

2026-12-15（D-32）在 D-29（中国风二十四节气 + 毛玻璃 + 跨窗应用横栏）的基础上给出三版实渲染方向（A 宣纸清琉、B 墨玉窗棂、C 素绢无界），所有者选定 **方向 A「宣纸清琉」**，并采用 **方向 C 的一体无框窗口结构** 与 **方向 A 的输入框上下文条**，同时将应用管理页、运行状态页与确认/受信决定弹窗统一对齐至本套令牌（深色模式同步覆盖宿主弹窗，帮助阅读器保持独立封面主题）。

## 定下来的前提

| 项 | 定的 | 谁定的 |
| --- | --- | --- |
| 使用环境 | 桌面优先（1024×768 及宽屏主工作台，702×587 紧凑窗），兼顾窄屏单列抽屉 | [宿主界面](semantics/host/05-ui.md)、[工作台界面](semantics/workbench/05-ui.md) |
| 语言 | 中文为主，品牌名 `Longe` 与等宽标识符除外 | 语义包 |
| 主题 | 日、夜双主题；色温分别统一，不混暖棕与冷青 | D-29、2026-12-15 |
| 标志与品牌色 | 沿用 Longe 朱砂印记（`#i-longe` 与 `web/brand/`），不自造新标 | [品牌资源](web/brand/README.md) |
| 字体 | 系统字体栈，中文不加载网络字体；正文、控件、新会话 `Longe` 标题与六辔术语统一无衬线；节气题记与节气转盘按 D-34 使用系统行书（`--font-brush`）；宋体（`--font-serif`）仅限 ≥ 24px 的独立纯中文文化题记 | 语义包、D-29、D-34、2026-12-15 |
| 构建与签名边界 | 静态文件（HTML / CSS / 原生 ES 模块），零外部请求；宿主注入外观由 `web/index.html` 的 `#workbenchAppearance` 提供，改动随附工作台源码须同步更新开发样例签名 | [LocalServer](host/Longe.Host/LocalServer.cs)、[随附应用](apps/README.md) |

## 方向

- **北极星**：清透宣纸天色托起一幅贯通窗口底部的宋画节气山水，全窗一体无外缝，薄玉磨砂外壳只作发丝界格，让工作台和输入框稳立画面中央。
- **性格**：清透、留白、克制、器物感。
- **世界**：熟宣纸、汝窑青釉、薄玉玻璃屏风、朱砂印泥（夜景转为月夜青墨）。
- **放弃什么**：放弃铺满全屏的暗灰模糊底山、放弃三块悬浮玻璃盒的外围留缝与三层厚白塑料高光边、放弃马卡龙多色首字方块、放弃发粉的禁用发送钮与漂浮在输入框外的上下文标签。

## 特色从哪来

- **字体**：全应用（宿主、工作台、弹窗、模型配置中心、帮助）共享同一套无衬线与等宽系统栈，统一 6 档字号、3 档整数灰阶字重、中文零负字距与 3 档行高；新会话 `Longe` 标题与六辔术语全部统一无衬线；节气竖排题记与节气转盘按 D-34 使用系统行书（`--font-brush`，无行书时回退楷体或宋体，均 ≥ 24px 展示级）；宋体（`--font-serif`）仅限 ≥ 24px 的纯中文文化题记；版本号、时长、计数统一 `tabular-nums`。
- **配色**：日间用微暖宣纸中性阶（`H=85`）配正朱砂强调（`H=26`）；夜间统一为月夜青墨中性阶（`H=240`）配亮朱红强调，彻底消除侧栏冷青与输入框暖棕的色温冲突。
- **密度**：跨窗应用横栏 `48px`、侧栏 `280px`（工作台开启时）、侧栏会话行 `34px`、工具图标 `16px / 1.5px` 线宽，间距落 `4px` 刻度。
- **标志性的做法**：
  1. **一体无框薄玉琉璃 + 贯通底缘的二十四节气宋画山水**：上 62% 保持清亮宣纸/墨夜留白，下缘一幅带折面与云气的节气远山从项目栏柔滑过渡到主工作区。
  2. **融合上下文条的居中纸笺输入框**：新会话将项目选择与 `Longe Agent` 身份收进输入框顶沿的微沉上下文条，与输入区共边框、共聚焦态。

## 颜色角色（OKLCH）

所有色值均经 `contrast.mjs` 核对 WCAG 2（正文 ≥ 4.5:1、控件边界 ≥ 3:1）与 sRGB 色域，无超域折返。

### 浅色（宣纸清琉）

| token | 值 | 用在哪 |
| --- | --- | --- |
| `--color-shell` | `oklch(0.972 0.005 85)` | 应用横栏、项目与会话栏的实底回退 |
| `--color-shell-hover` | `oklch(0.942 0.007 85)` | 侧栏与横栏悬停 |
| `--color-shell-active` | `oklch(1 0 0)` | 横栏当前应用芯片、侧栏当前会话浮片 |
| `--color-shell-line` | `oklch(0.898 0.008 85)` | 栏间发丝分隔线 |
| `--color-shell-text` / `-strong` | `oklch(0.45 0.010 85)` / `oklch(0.21 0.010 85)` | 导航项与当前项文字 |
| `--color-canvas` / `-sunken` | `oklch(0.980 0.004 85)` / `oklch(0.944 0.007 85)` | 工作区宣纸底、分段槽 |
| `--color-surface` / `-sunken` | `oklch(1 0 0)` / `oklch(0.972 0.005 85)` | 输入框与白面卡片、输入框顶沿上下文条 |
| `--color-fill` | `oklch(0.942 0.007 85)` | 禁用发送钮、中性徽标 |
| `--color-text` / `-muted` | `oklch(0.21 0.010 85)` / `oklch(0.46 0.010 85)` | 正文、次要文字与占位 |
| `--color-border` / `-control` | `oklch(0.896 0.008 85)` / `oklch(0.64 0.010 85)` | 面板细线、控件边界（≥ 3.1:1） |
| `--color-accent` / `-hover` / `-subtle` | `oklch(0.47 0.16 26)` / `oklch(0.40 0.155 26)` / `oklch(0.955 0.02 26)` | 朱砂主操作、当前位置线、焦点环 |
| `--color-success` / `-warning` / `-danger` | `oklch(0.46 0.105 155)` / `oklch(0.49 0.11 65)` / `oklch(0.49 0.175 27)` | 连接与运行、待核对、错误与卸载 |

### 暗色（月夜青墨）

| token | 值 | 用在哪 |
| --- | --- | --- |
| `--color-shell` / `-hover` / `-active` | `oklch(0.185 0.012 240)` / `oklch(0.24 0.014 240)` / `oklch(0.285 0.016 240)` | 深墨青横栏、侧栏及选中态 |
| `--color-shell-text` / `-strong` | `oklch(0.79 0.012 240)` / `oklch(0.955 0.006 240)` | 深底导航文字 |
| `--color-canvas` / `-surface` / `-sunken` | `oklch(0.165 0.011 240)` / `oklch(0.215 0.013 240)` / `oklch(0.245 0.014 240)` | 夜景工作区、输入框、上下文条 |
| `--color-fill` | `oklch(0.28 0.015 240)` | 禁用发送钮、中性徽标 |
| `--color-text` / `-muted` | `oklch(0.935 0.007 240)` / `oklch(0.77 0.012 240)` | 正文与次要文字 |
| `--color-border` / `-control` | `oklch(0.30 0.014 240)` / `oklch(0.58 0.014 240)` | 面板亮边、控件边界（≥ 3.8:1） |
| `--color-accent` / `-on-accent` | `oklch(0.75 0.125 26)` / `oklch(0.17 0.025 26)` | 亮朱红强调及深字反白 |
| `--color-success` / `-warning` / `-danger` | `oklch(0.78 0.115 155)` / `oklch(0.81 0.115 80)` / `oklch(0.76 0.125 27)` | 夜间语义状态 |

毛玻璃材质：浅色横栏 `rgb(250 249 246 / 0.80)`、侧栏 `rgb(247 246 242 / 0.74)`、主区地平玻璃 `rgb(252 251 248 / 0.34)`；暗色横栏 `rgb(22 26 32 / 0.82)`、侧栏 `rgb(20 24 30 / 0.76)`、主区地平玻璃 `rgb(11 16 21 / 0.32)`；模糊统一 `blur(20px) saturate(1.16)`；减少透明度或强制颜色时退回实色且隐藏画景。

## 字体排版规则（六条硬约束）

本节约束全应用所有界面的字体与排版（含 `web/*.css`、`web/index.html` 的 `#workbenchAppearance` 与 `apps/workbench/*.css`；文档站 `docs-site/` 同步沿用同一套无衬线与等宽字体栈）。任何新增样式必须遵守以下六条，由 `python3 -B build/check-typography.py` 在 `build/verify.sh` 与 `build/check-workspace.sh` 中自动校验。

### 1. 字体家族：两套主栈 + 严格限定的衬线与节气行书边界

```css
--font-sans: -apple-system,BlinkMacSystemFont,"Segoe UI","PingFang SC","Hiragino Sans GB","Microsoft YaHei","Noto Sans CJK SC","Source Han Sans SC",system-ui,sans-serif;
--font-mono: ui-monospace,SFMono-Regular,Menlo,Consolas,"PingFang SC","Microsoft YaHei","Noto Sans CJK SC",monospace;
--font-serif: "Songti SC","STSong","Noto Serif CJK SC","Source Han Serif SC",Georgia,serif;
--font-brush: "Xingkai SC","STXingkai","华文行楷","Kaiti SC","KaiTi","STKaiti","Songti SC","Noto Serif CJK SC",serif;
```

- **UI 与正文唯一默认 `--font-sans`**：macOS 走 SF Pro + 苹方，Windows 由 Segoe UI 优先排拉丁字、微软雅黑排中文，Linux 由 Noto / 思源黑体兜底中文。
- **代码与标识符唯一使用 `--font-mono`**：必须携带无衬线中文回退，防止轨迹、JSON 或路径里混入中文时跳字体。严禁把等宽字体用在普通中文界面标签上。
- **`--font-serif` 与 `--font-brush` 三条禁令**：① `< 24px`（低于 `--text-xl`）禁用宋体与行书；② 英文、品牌名 `Longe`、文件名、路径与常规 UI 控件禁用宋体与行书；③ `--font-brush` 按 D-34 仅用于宿主侧栏竖排节气题记（`#rail #almanac`）与节气转盘（`#termRing text`、`#dialName`），`--font-serif` 仅用于 `≥ 24px`、独立成行的纯中文文化题记。新会话 `Longe` 标题与六辔卡片/术语全部使用 `--font-sans`。
- **组件 CSS 禁止硬编码字体家族**：只允许引用 `var(--font-sans)` / `var(--font-mono)` / `var(--font-serif)` / `var(--font-brush)` 或 `inherit`，禁止使用包含字体族的 `font:` 简写（`font: inherit` 除外）。

### 2. 字号阶梯：16px 统一基准，6 档封顶，12px 封底

宿主外壳与工作台 iframe 统一以 `:root { font-size: 16px }` 为 `rem` 基准（工作台 `body` 默认 `font-size: var(--text-base)`），消除跨框架缩放跳变。组件 CSS 只允许使用以下 6 档语义令牌，禁止手写裸像素或小数 `rem`：

| 令牌 | 尺寸 | 用途与边界 |
| --- | --- | --- |
| `--text-xs` | `0.75rem`（12px） | **可见文字最小底线**。时间戳、徽标、状态、脚注、轨迹轮次与标签（严禁出现任何 `< 12px` 的可见文字；`font-size: 0` 仅限纯图标/圆点控件隐藏视觉文字） |
| `--text-sm` | `0.8125rem`（13px） | 外壳与密集控件：顶栏标签、工具栏按钮、侧栏分组与搜索、轨迹表格、右侧详情面板 |
| `--text-base` | `0.875rem`（14px） | **应用主内容与标准控件**：对话消息、输入框、列表主项、表单、弹窗正文、标准按钮 |
| `--text-md` | `1rem`（16px） | 分节小标题（`h3`）、长文阅读正文（帮助详情页、文档站正文） |
| `--text-lg` | `1.125rem`（18px） | **所有弹窗主标题统一此档**、页面二级标题、对话内 Markdown `h2` |
| `--text-xl` | `1.5rem`（24px） | 展示级标题：新会话品牌问候、空态标题、帮助文章 `h1`、节气浮层大字 |

- 行内 `code` 统一 `font-size: 0.92em`，使等宽拉丁字母的视觉字高与相邻中文齐平。
- 帮助封面 Hero 主标题允许通过 `--text-hero` 使用展示级 `clamp(...)`（下限 ≥ `1.5rem`），D-34 节气题记与转盘大字允许通过 `--text-almanac` / `--text-dial` / `--text-dial-ring` 使用 ≥ `24px` 的展示级字号令牌，其余界面一律落 6 档令牌。

### 3. 字重：只用 `400 / 500 / 600` 三档整百值

```css
--weight-regular: 400;
--weight-medium: 500;
--weight-semibold: 600;
```

- 禁用一切非整百或超范围字重（如 `420–460`、`510–580`、`620–650`、`750`），避免苹方/微软雅黑离散字重暴力吸附导致中英文粗细分裂。
- 分工明确：`400` 用于正文、输入值、次要说明、未选中项与键值对键名；`500` 用于按钮文字、选中态导航/Tab、表单标签与状态词；`600` 仅用于标题、品牌名、正文 `<strong>` 与未读项。单个卡片或列表行内最多一处使用 `600`。

### 4. 字距与行高：中文零负字距，行高锁定 3 档

- **字距**：全站禁用负 `letter-spacing`。中文正文、控件与常规标题一律 `letter-spacing: 0`；仅 `≥ 24px` 的展示题记或短徽标允许 `+0.04em ~ +0.08em`（上限 `0.08em`）。
- **行高只用 3 档**（单行图标/圆点/时间线对齐盒允许 `line-height: 1`）：
  - `--leading-tight: 1.35`（各级标题、单行标签、按钮、徽章）
  - `--leading-ui: 1.55`（列表、表单、弹窗说明、气泡、控件内换行）
  - `--leading-reading: 1.7`（Agent 长答复、帮助长文、文档站正文）
- 长文栏宽不超过 `42em`，并在根元素渐进启用 `text-autospace: normal`。

### 5. 视觉层级、等宽数字与高分屏平滑

- **壳轻内容重**：应用横栏与项目栏默认以 `13px / 400–500 / --muted` 压低视觉重量，把 `14px+ / --ink` 留给主区对话、输入、差异核对与阅读正文。
- **数字等宽**：时间、日期、版本号、字节/token 数、耗时、百分比、轮次与计数统一 `font-variant-numeric: tabular-nums`。
- **高分屏抗锯齿**：`-webkit-font-smoothing: antialiased` 与 `-moz-osx-font-smoothing: grayscale` 仅在 `@media (min-resolution: 2dppx)` 下启用，避免普通屏和深色模式下 `12px` 灰字发虚。

### 6. 单一契约与静态门禁

- 宿主（[web/shell.css](web/shell.css)）、工作台（[apps/workbench/workbench.css](apps/workbench/workbench.css)）与宿主注入外观（[web/index.html](web/index.html) `#workbenchAppearance`）必须定义完全一致的 `--font-*`、`--text-*`、`--weight-*`、`--leading-*` 令牌。
- 运行 `python3 -B build/check-typography.py` 校验所有受控样式文件；门禁同时接入 `build/verify.sh` 与 `build/check-workspace.sh`，并在 `build/tests/test_typography.py` 提供正反例回归测试。

## 间距、圆角、点击区与动效

- **间距刻度**：以 `4px` 为基数（`4 / 8 / 12 / 16 / 24 / 32`）。
- **圆角**：控件 `8px`（`--r`）、浮层与输入框 `12px–14px`（`--radius`）、窗口外框无圆角贴边一体。
- **点击区**：横栏标签、关闭键、新会话、节气题记和栏底入口的可点范围至少 `44px`，视觉色块可以更小；项目列表保持紧凑行高。
- **阴影**：发丝边框表结构；已有 `1px` 边框的按钮和卡片只加 `--shadow-lift`，不叠第二圈描边；阴影用于无边框的浮起芯片（`--shadow-chip`）、浮层（`--pop`）和居中新会话输入框（`--shadow-composer`）。
- **动效**：常规变化 `120–165ms` 用 `cubic-bezier(0.2, 0, 0, 1)`，浮层与换页 `180–220ms` 用 `cubic-bezier(0.16, 1, 0.3, 1)`；`prefers-reduced-motion: reduce` 去掉位移与缩放，只留短淡入与颜色反馈。

## 对比度核对（2026-12-15）

通过 `contrast.mjs --tokens` 校验：浅色 45/45 项全过（正文 14.9–17.7:1、次要文字 6.0–7.1:1、控件边界 3.1–3.4:1、状态色 5.7–6.9:1），暗色 45/45 项全过（正文 12.0–16.4:1、次要文字 7.0–9.6:1、控件边界 3.8–4.5:1、状态色 7.0–10.6:1），无 sRGB 超域项。

## 宿主页面与弹窗对齐规范

- **应用管理页（`#library`）**：采用无框发丝分隔列表（不套卡片叠卡片），版本号与计数启用 `tabular-nums`；应用首字徽标改用六组低彩度宋瓷釉色（汝窑青灰、米黄绢、藕荷烟、天青石、淡赭红、苍苔灰）并配日夜双色与内嵌发丝描边（正文对比度均 ≥ 7.5:1）；次级按钮统一为白面纸笺态（`var(--card)` + `var(--line)` + `--shadow-lift`），主按钮采用墨黑实底与日夜反色悬停。
- **运行状态弹窗（`#runtimeDialog`）**：点击左栏底栏「运行状态」（`#runtime`）居中弹出（桌面宽 `min(560px, calc(100vw - 32px))`，明显小于主页面并保留柔焦背景幕布，支持点击背景或按 `Esc` 关闭，不再切走主区页面）；顶栏提供标题、刷新与关闭按钮，主体采用轻底概览块与发丝分隔服务行，指标与代次编号统一 `tabular-nums`，按 `4px` 网格留白，完整覆盖日夜双主题。
- **节气转盘（`#seasonDial`）**：D-34。不铺幕布、不模糊窗口，让随转盘更换的画景一直可见。盘面用 `var(--card)` 半透玉色与 `--frost`，指针、当前选中的节气名和当天朱点用 `var(--red)`，其余节气名用 `var(--muted)`。项目栏里的题记只有文字，悬停不出底色，键盘焦点在左侧画一道朱线。
- **确认弹窗（`#modal`）、运行状态弹窗（`#runtimeDialog`）与受信决定弹窗（`dialog.ownerSheet`）**：统一使用 `var(--card)` 升起表面、`16px` 圆角（窄屏 `14px`）、`4px` 间距刻度、`400/500/600` 标准字重、`36px` 顶栏/底栏按钮与 `×` 关闭图标按钮，以及柔焦背景幕布（减少透明度时回退纯色幕布）；深色模式通过 `#layout.dark ~ :is(#appsMenu,#pagesMenu,#settingsPage,#modal,#runtimeDialog,#railTooltip,dialog.ownerSheet,dialog.modelCentre,dialog.usageCentre,.uiDialog)` 完整覆盖；所有宿主与工作台弹窗及轻浮层（含运行状态弹窗 `#runtimeDialog`、权限选择浮层 `dialog.accessPicker` 与模型选择浮层 `dialog.modelPicker`）均支持点击背景蒙层自动关闭（防框选拖拽误触）；独立弹出态的大型居中弹窗（独立窗口下的 `dialog.modelCentre`、`.ownerSheet.ownerFile`、`.ownerSheet.ownerReview`）统一收小至明显小于主页面的浮动尺寸（桌面宽 ≤ `860px` / `880px`、高 ≤ `660px` 且四周留白），不遮满整个主窗口（D-44）；文档差异预览（`.before` / `.after`）改用克制的淡青/淡赭纸面底色配低饱和边框，保留语义可辨性同时消除荧光粉绿感；修改已有文件时顶部用无框两行目标条（`.changeMeta`：首行相对路径配 `加 X 行，删 Y 行` 统计徽章，次行全宽目录路径），下方改动卡片（`.ownerChange`，S-41）带独立节头栏、统一左槽（行号 + 「删」「加」圆角标）与右缘竖向发丝分割线，行内改掉的字加 `1.5px` 删除线、新加的字加 `1.5px` 下划线（`text-underline-offset: 4px` 留足字脚间隙），颜色只作重复提示，没改的长段收成低强调实线小按钮（`.changeFold`，边框与文字均达 WCAG 对比度），两份全文收在轻盈纸白折叠卡片里，溢出滚动时顶/底栏自动浮出柔影提示，深色模式统一采用沉稳深玉绿主操作钮与一致的次级按钮表面。
- **工作台输入区与技能推荐（D-40）**：新会话融合顶沿条左端为项目选择、右端为 Agent 选择器（对话中收进底栏）；底栏左侧为 `+` 操作菜单与四档权限选择器，右侧为上下文容量环（点开浮层查看用量与整理上下文）、模型选择器与发送钮；新会话输入框正下方以轻量化无框悬停行展示内置语义设计技能推荐。
- **顶栏右上角、Cindy 风格项目右侧栏与 Otty 风格终端（D-42、D-44、D-67）**：应用横栏右上角仅保留「外观与布局」（`#arrange`，直达全屏设置的「外观与布局」分类）与顶住最右上角的「应用管理」（不留多余空位，移除顶栏「刷新」「新窗口打开」与全局「终端」按钮；「刷新」移入运行状态弹窗及设置的「运行状态与关于」内）。工作台项目右侧栏由宿主受信面承载（`web/rightpanel.css` / `web/rightpanel.js`），采用 Cindy 风格 `44px` 动态贴合标签栏、`+` 新增菜单、空态清单、最大化与拖拽调宽，按项目工作区隔离「终端」「文件」「会话详情」「交付物」。终端（`web/terminal.css` / `web/terminal.js`）采用 Otty 风格命令块架构（OSC 7 实时目录 + OSC 133 命令块）、滚动吸顶 `30px` 命令头、左侧状态标、右键块菜单、行内查找条与 `30px` 底部状态栏，浅色画布沿用宣纸 `#faf8f5`、深色画布对齐月夜青墨 `#0c1116`，所有终端设置控件统一使用 `web/controls.js`。
- **左栏底栏入口、悬停说明与 Cindy 风格全屏「设置」（D-43、D-44、D-67、D-75）**：`#rail` 底栏（`.railBottom`）从左到右排列连接状态、`#openUsage`（用量与额度纯图标，柱状图 `16px / 1.5px`，有耗尽/提醒时角标紧凑状态点，仅工作台开启时显示，点击直达全屏设置「用量与额度」）、`#runtime`（运行状态，点击打开 `#runtimeDialog` 弹窗，点背景可关闭）与 `#openSettings`（设置齿轮图标，打开全屏设置「通用」，亦支持 `⌘ ,` / `Ctrl ,` 全局快捷键）；底栏每个纯图标按钮均配备即时悬停/聚焦说明气泡（`#railTooltip`，固定定位逃出侧栏滚动裁剪，浅色深墨反白、暗色提亮纸面，`--text-xs` 12px 字号，动态反映告警状态与快捷键）。全屏设置页（`#settingsPage`，实现于 `web/settings.css` / `web/settings.js`）覆盖主视口且保持底层 `#layout` 挂载不重载：左栏 `260px`（`var(--rail)`）含返回键、标题、跨分类实时搜索框与分组垂直导航（窄屏折叠为顶栏下拉导航与右侧独立搜索入口），右栏（`var(--paper)` 画布，统一左侧阅读轴线，常规向右收敛至 `860px`，模型提供方与用量向右延展至 `1200px`，「帮助与教程」完整铺满右侧画布作为内置页面并按容器宽度响应三栏/两栏/单栏，主页面右上角永远不出现教程按钮）以纸面卡片（`var(--card)` + `1px solid var(--line)` + `--shadow-lift`，内部分隔采用 `1px` 发丝线，禁套卡片）组织「通用」「外观与布局」「模型提供方」「用量与额度」「终端」「快捷键」「应用管理」「帮助与教程」「运行状态与关于」九个分类；全部交互控件沿用 `web/controls.js`，无浏览器原生表单长相。「用量与额度」分类（D-75）是单屏一页式面板 `.usageCentre.embedded`：设置右栏按填满方式承载（与模型提供方相同），面板顶栏固定、不设多页签，卡片超出可见高度时在面板内容区自动出现细纵向滚轮；按看板类低彩度与渐进披露原则采用双列固定 `88px` 等高紧凑白面纸笺卡片（`var(--card)` + `1px` 发丝全周边框）、素色纸墨平台首字徽标，静息态仅留账号名 + 单条水墨炭灰主进度条配尾随 `20×20px` 微型进度圆环，正常态隐藏冗余胶囊，单卡操作按钮与次要重置倒计时仅在鼠标悬停/聚焦时渐现，点击卡片或圆环弹出完整额度详情浮层 `.ucDetail`（Esc 或点外部只关浮层、不退出设置）；色彩仅收敛于异常状态圆点与阈值突破处，禁用圆角卡片左侧竖色条、`tabular-nums` 等宽数字、结构化骨架屏加载态，以及仅由 `transform` / `opacity` 驱动的进度条平滑展开、清琉流光微动效与巡检呼吸脉搏，支持减少动态效果完整降级。
