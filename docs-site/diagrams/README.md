# 文档站图示：结构化规格 → 自带动效的 SVG

本目录存放文档站全部图示的**结构化规格**（JSON）。生成器把规格渲染成自带入场与数据流动效的 SVG（`public/assets/diagrams/<id>.svg`），正文用图片语法引用；文章页把 SVG 内联进 DOM，图滚动进入视口时才播放动效。

为什么不用 ASCII 框线或 AI 生图：ASCII 图在等宽字体外会错位、无法缩放、不能动；AI 生图每张 1–2 MB、长中文标签容易错字、也不能逐元素动起来。规格化 SVG 文字精确可检索、单张 10–40 KB、放大不糊，并且每个节点、连线都能按数据流顺序动起来。

> 本文件是**唯一事实源**：规格字段、视觉令牌、动效时间线、SVG DOM 契约都以此为准。改格式先改本文件。

---

## 1. 目录与命名

规格有两个来源，生成的 SVG 都落在同一个目录：

```
<站点目录>/
├── diagrams/
│   ├── README.md                         # 本文件
│   └── specs/<集合>/<名字>.json           # 站点自己的图
├── scripts/diagrams/                     # 生成器（Node ESM .mjs，无需编译）
└── public/assets/diagrams/<图 ID>.svg    # 由规格生成的 SVG（提交入库）

<语义包目录>/                              # site.config.json 的 semantics.dir
└── <模块>/specs/<名字>.diagram.json       # 语义包里的图：状态机、流程
```

- **放哪里**：状态机、决策流程这类以语义包第 ③ 层为事实源的图，规格放语义包的 `<模块>/specs/`，后缀必须是 `.diagram.json`（`specs/` 里还有决策表、验收数据等别的规格，靠后缀区分）。只跟某篇正文有关的示意图，放站点的 `diagrams/specs/<集合>/`，`<集合>` 是 `site.config.json` 里配置的集合 id。
- `<名字>`、`<集合>`、`<模块>`：kebab-case（`^[a-z0-9]+(-[a-z0-9]+)*$`）。`<名字>` 建议「文章 slug + 图主题」，如 `book-loan-steps`。
- **图 ID** = `<集合>-<名字>` 或 `<模块>-<名字>`（如 `flows-book-loan-steps`、`lending-loan-states`），全站唯一，两个来源撞名时生成器报错；SVG 里所有 `id` 属性都以 `<图 ID>-` 开头，保证多张图内联到同一页面时不冲突。

## 2. 在正文里引用

```markdown
![借阅的状态机：借出后进入在借；过了应还日变为逾期……](assets/diagrams/lending-loan-states.svg)
```

- 图片**独占一个段落**（前后空行）。
- alt 写完整文字描述（直接复制规格的 `alt`）：它是无障碍文本，也是加载失败时的替代文字。
- 需要图注时用 markdown 图片标题：`![alt](assets/diagrams/x.svg "图注文字")`，渲染为 `<figcaption>`。

## 3. 规格通用字段与文本标记

每个规格文件是一个 JSON 对象：

| 字段 | 必填 | 说明 |
|---|---|---|
| `kind` | 是 | `flow` / `steps` / `layers` / `tree` / `matrix` / `sequence`（§5） |
| `alt` | 是 | 完整文字描述，≥ 20 字；写入 SVG `<desc>` |
| `title` | 否 | 图内标题，绘制在画布左上；正文已有小节标题时一般省略 |
| `width` | 否 | 画布目标宽度 px。`flow` 由自动布局决定、忽略此字段；其余 kind 默认 `760`，允许 480–900 |

不认识的字段一律报错（防止拼错字段被静默忽略）。

### 文本标记（所有文本字段通用）

- `` `code` `` → 等宽字体片段：标识符、方法名、表名、错误码、命令、路径。
- `` `sym:Name` `` → 同上，并声明「这是代码里真实存在的名字」：符号核对脚本会到源码里找它，找不到就报错；画图时前缀去掉，只显示 `Name`。前缀可配置，见站点 README「代码符号」。类名、状态、错误码都应该这样写。
- `**粗体**` → 加粗片段。
- `\n` → 强制换行；其余按可用宽度自动折行：中文逐字可断，英文单词与 `` `code` `` 片段整体不断（超长时才硬断），避免行首出现 `，。、；：！？）」』】》`、行尾出现 `（「『【《`。
- **禁止**在文本里画 ASCII 结构：`──►`、`│`、`├─`、`+--+`、`▼` 等一律改用字段表达结构。文字里表达「推导出 / 得到」的 `→` 可以保留。

### 色调 `tone`

| tone | 用途建议 | strong（主色） | soft（浅底） | text（浅底上的字色） |
|---|---|---|---|---|
| `navy`（默认） | 主流程、系统本体 | `#28493F` | `#EDF5F1` | `#183F32` |
| `teal` | 内核 / 基础设施 / 落库产物 | `#1F7A6D` | `#E8F5F2` | `#155E54` |
| `blue` | 外部系统、客户端、输入 | `#2563EB` | `#EBF2FE` | `#1D4ED8` |
| `violet` | 形式化证明、规则、策略 | `#6D4AA8` | `#F2EEFA` | `#553A87` |
| `amber` | 警告、待批、人工介入 | `#B7791F` | `#FDF6E7` | `#8A5A12` |
| `red` | 拒绝、阻断、失败分支 | `#C0392B` | `#FDEEEC` | `#9B2C22` |
| `green` | 放行、成功终态 | `#2F855A` | `#EAF6EF` | `#22643F` |
| `slate` | 次要、旁注、旁路 | `#64748B` | `#F1F5F9` | `#334155` |

同一张图里色调要有含义：主路径一个色、失败分支红、成功终态绿、外部输入蓝；不要把每个节点涂成不同颜色。

---

## 4. 选型指南（ASCII 图 → kind）

| 原图形态 | 用哪个 kind |
|---|---|
| 一条主线自上而下的步骤/管线，步骤下挂子项（`├─`）或成功/失败分支 | `steps` |
| 有分叉、汇聚、回环、多入多出的框线图；模块关系图；状态机；ER 关系 | `flow` |
| 上下叠放的层（架构分层、金字塔、平面/控制面），层间一两条连线 | `layers` |
| 目录树、包结构、分级清单 | `tree` |
| 二维表格（读者类型 × 借阅政策）、字节帧布局、「A ∩ B = C」对照 | `matrix` |
| 多个参与方按时间顺序来回交互（预约取书、请求/回调） | `sequence` |

尺寸约束：文章正文栏约 700–760px 宽，图会按栏宽等比缩放。**画布宽度 ≤ 800 最佳**，`flow` 超过 840 生成器告警、超过 1000 报错。长链（≥ 5 个节点）不要横排，改纵向 `flow`（`direction: "down"`）或 `steps`。

作者守则（改写 ASCII 图或旧图片时）：

- **不丢信息**：原图里每个名词、标识符、数字、条件、错误码都要出现在规格里，可以重组结构，不能删内容；标识符、表名、路径、命令、错误码放进反引号。
- **标题短**（约 18 字以内），细节放 `lines` / `items` / `note`；连线标签用短语。
- `layers` 的 `items` 只放 ≤ 16 字的短标签；整句说明放 `lines`（≥ 2 行自动成项目列表）。
- 一个标签同时作用于扇出 / 扇入的多条线时，插一个 `style: "pill"` 的中间节点承载它，不要在多条线上重复或拆开写。
- 一个代码块里画了两幅互不相连的图，就拆成两个规格、正文写成两段图片引用。
- 一张图节点超过约 14 个就拆图，或把细节下沉到节点 `lines`。
- `alt` 单行、≥ 20 字、不含 `[ ] < > \` 这几个字符，且与正文里的 alt 逐字一致。
- 图片下方若紧跟一个只是用箭头文字复述同一流程的代码块，把它的信息并入图后删掉该代码块；数学定义式、单行公式、真正的代码保持代码块原样。

---

## 5. 各 kind 的规格

### 5.1 `flow`：自动布局的节点-连线图（ELK layered）

```json
{
  "kind": "flow",
  "alt": "借阅的状态机：借出后进入在借；过了应还日变为逾期；在借或逾期都可以归还或报失……",
  "direction": "down",
  "nodes": [
    { "id": "start", "title": "馆员借出", "tone": "blue", "style": "terminal" },
    { "id": "on-loan", "title": "在借 `sym:LoanStatus.OnLoan`", "lines": ["续借只改应还日，状态不变"] },
    { "id": "overdue", "title": "逾期 `sym:LoanStatus.Overdue`", "lines": ["① 不能续借", "② 可以归还", "③ 可以报失"], "tone": "amber", "badge": "!" },
    { "id": "returned", "title": "已还", "tone": "green", "style": "pill" }
  ],
  "groups": [
    { "id": "open", "title": "未结束的借阅", "tone": "slate", "children": ["on-loan", "overdue"] }
  ],
  "edges": [
    { "from": "start", "to": "on-loan", "label": "`sym:LoanService.Borrow`", "tone": "navy" },
    { "from": "on-loan", "to": "overdue", "label": "过了应还日", "tone": "amber", "style": "dashed" },
    { "from": "open", "to": "returned", "label": "归还", "tone": "green" }
  ]
}
```

| 字段 | 说明 |
|---|---|
| `direction` | `down`（默认）或 `right`：主流向 |
| `nodes[]` | 节点，**数组顺序就是布局时的首选顺序**（同层从左到右 / 从上到下） |
| `groups[]` | 分组容器，可嵌套（`children` 里写子分组 id）；一个节点/分组只能属于一个分组 |
| `edges[]` | 连线；端点可以是节点或分组 |

节点字段：

| 字段 | 必填 | 说明 |
|---|---|---|
| `id` | 是 | `^[a-z0-9][a-z0-9-]*$`，本图内唯一（与分组 id 也不能重名） |
| `title` | 是 | 标题 |
| `lines` | 否 | 正文行数组；≥ 2 行时自动加圆点项目符号，1 行时作为副标题 |
| `style` | 否 | `card`（默认：色带标题 + 白底正文）/ `soft`（浅底卡片）/ `pill`（胶囊，单行要点或结果）/ `terminal`（实心胶囊：起点/终点）/ `note`（虚线便签：注释）/ `table`（表结构，见下） |
| `tone` | 否 | 色调，默认 `navy` |
| `badge` | 否 | 标题前的小圆标，≤ 3 个字符（如 `"1"`、`"A"`） |
| `width` | 否 | 期望宽度 px，120–420；默认 card 260、soft 240、table 300、note 220、pill/terminal 按文字自适应 |
| `rows` | `table` 必填 | 行数组：`{ "key": "wrappedDek", "value": "BASE64…", "tone": "red", "tag": "仅此处被 KEK 加密" }`；`value`、`tone`、`tag` 可选；`key` 用等宽字体 |

分组字段：`id`、`title`（必填）、`children`（必填，非空）、`tone`（默认 `slate`）、`lines`（标题下的说明行，可选）、`direction`（组内主流向，默认继承）、`dashed`（虚线边框，默认 false）。

连线字段：

| 字段 | 必填 | 说明 |
|---|---|---|
| `from` / `to` | 是 | 节点或分组 id |
| `label` | 否 | 连线标签（短语；长说明放节点里） |
| `tone` | 否 | 默认 `slate`（灰色细线）；主路径用 `navy` 等强调 |
| `style` | 否 | `solid`（默认）/ `dashed` |
| `arrow` | 否 | `end`（默认）/ `both` / `none` |
| `flow` | 否 | 是否有沿线流动的数据脉冲，`solid` 默认 true、`dashed` 默认 false |

### 5.2 `steps`：编号步骤管线

```json
{
  "kind": "steps",
  "alt": "图书借阅主线：馆员核对借书资格、借出并定下应还日、读者续借、馆员收书归还……",
  "start": { "title": "读者带着书和借书证到服务台", "tone": "blue" },
  "steps": [
    {
      "title": "核对借书资格 `sym:LoanService.Borrow`",
      "lines": ["借书证有效、没有逾期未还、在借少于 5 本"],
      "tag": "规则 R-1"
    },
    {
      "title": "借出并定下应还日",
      "tag": "规则 R-2、R-3",
      "items": [
        { "text": "副本在架才能借" },
        { "text": "应还日 = 借出日 + 30 天" }
      ],
      "branches": [
        { "when": "副本不在架", "then": "拒绝 `sym:LOAN:CopyUnavailable`", "tone": "red" },
        { "when": "通过", "then": "新建借阅，状态为在借", "tone": "green" }
      ],
      "connector": "借期内",
      "aside": "副本同时变为借出"
    }
  ],
  "end": { "title": "借阅结束：已还或遗失", "tone": "green" }
}
```

| 字段 | 说明 |
|---|---|
| `start` / `end` | 可选的起点、终点（`{ title, lines?, tone? }`），画成实心胶囊并接到步骤轨道上 |
| `steps[]` | 必填，≥ 2 步 |
| `numbered` | 默认 true：轨道圆标自动编号 1..N；某步写了 `badge` 就用它 |
| `tone` | 默认色调（各步可覆盖） |

每一步：`title`（必填）、`lines`（正文行）、`items`（子项 `{ text, tone? }`，渲染为卡片内的嵌套列表）、`branches`（结果分支 `{ when, then, tone? }`，渲染为卡片底部的结果胶囊「when → then」）、`tag`（卡片右上角小标签）、`aside`（卡片右侧旁注；任一步有 aside 时整图右侧留出旁注栏）、`connector`（通往下一步的连线标签）、`badge`、`tone`。

### 5.3 `layers`：分层 / 金字塔

```json
{
  "kind": "layers",
  "alt": "借阅模块的分层：界面层只收集输入，应用层编排一次借阅，领域层放规则与状态……",
  "shape": "pyramid",
  "order": "top-down",
  "layers": [
    { "title": "界面层：服务台与读者自助", "lines": ["只收集输入、展示结果"], "note": "不做任何判定", "tone": "violet" },
    { "title": "领域层：规则与状态", "items": ["LoanStatus", "LoanService"], "note": "判定都在这一层", "tone": "teal" }
  ],
  "links": [
    { "from": 0, "to": 1, "label": "提交借出请求", "lines": ["读者 · 副本 · 日期"], "arrow": "end" }
  ]
}
```

| 字段 | 说明 |
|---|---|
| `shape` | `stack`（默认，等宽色带）/ `pyramid`（自上而下逐层变宽） |
| `order` | 入场顺序：`top-down`（默认）/ `bottom-up`（金字塔「从地基往上搭」用它） |
| `layers[]` | 必填，≥ 2 层。每层：`title`（必填）、`lines`、`items`（字符串数组，渲染为胶囊标签）、`note`（右侧说明栏）、`tone`、`columns`（把这一层拆成并排子卡片：`[{ title, lines?, tone? }]`，与 `items` 二选一） |
| `links[]` | 可选，层间连线：`from` / `to` 是层下标；`fromColumn` / `toColumn` 指定从哪个子卡片出发/到达；`label`、`lines`、`arrow`（`end` 默认 / `both` / `none`）、`tone` |

### 5.4 `tree`：目录树 / 分级清单

```json
{
  "kind": "tree",
  "alt": "借阅模块的语义包目录：词表、场景、规则与状态、验收样例，以及机器可读的规格……",
  "root": {
    "name": "semantics/lending/",
    "note": "借阅模块的语义包",
    "icon": "folder",
    "children": [
      { "name": "01-glossary.md", "note": "词表：读者、馆藏副本、借阅、应还日" },
      { "name": "specs/", "children": [ { "name": "loan-states.diagram.json", "note": "借阅状态机的图示规格" } ] }
    ]
  }
}
```

节点字段：`name`（必填）、`note`（右侧说明，自动折行）、`children`、`icon`（`folder` / `file` / `none`；默认：有子节点或以 `/` 结尾为 folder，否则 file）、`tone`（名称着色）、`mono`（名称是否用等宽字体，默认 true；非路径类清单写 false）。

### 5.5 `matrix`：矩阵 / 表格 / 字节帧

```json
{
  "kind": "matrix",
  "alt": "读者类型与借阅政策对照：普通读者和教职工读者在可借数量、借期、续借次数上的差别……",
  "rowHeader": true,
  "columns": [
    { "title": "政策 \\ 读者类型", "weight": 1 },
    { "title": "普通读者", "lines": ["`Standard`"], "weight": 1.6, "tone": "blue" },
    { "title": "教职工读者", "lines": ["`Staff`"], "weight": 1.6, "tone": "teal" }
  ],
  "rows": [
    { "cells": [
      { "title": "可借数量", "lines": ["同时在借的上限"], "tone": "green" },
      { "text": "5 本" },
      { "text": "20 本" }
    ] }
  ]
}
```

| 字段 | 说明 |
|---|---|
| `columns[]` | 必填：列头 `{ title, lines?, tone?, weight? }`；`weight` 是相对宽度（默认 1）；表头底色取该列 tone（默认 `navy`） |
| `rows[]` | 必填：`{ cells: [...] }`；每格 `{ text? , title?, lines?, tone?, span? }`，`span` 横跨多列（字节帧布局用）；每行各格 `span` 之和必须等于列数 |
| `rowHeader` | 首列是否作为行头（浅色底 + 加粗），默认 false |
| `header` | 是否绘制表头行，默认 true（字节帧可设 false，改用首行自绘刻度） |

### 5.6 `sequence`：多参与方时序

```json
{
  "kind": "sequence",
  "alt": "预约取书的三次交互：读者预约、馆员备书并通知、读者到馆取书后预约转成借阅……",
  "actors": [
    { "id": "reader", "title": "读者", "lines": ["自助终端"], "tone": "navy" },
    { "id": "staff", "title": "馆员", "lines": ["服务台"], "tone": "teal" },
    { "id": "hold", "title": "预约状态", "tone": "slate" }
  ],
  "messages": [
    { "from": "reader", "to": "hold", "label": "① 预约 `POST holds`", "lines": ["读者 + 书目"], "state": "Waiting" },
    { "from": "staff", "to": "hold", "label": "② 备书并通知读者", "note": "保留 3 天", "state": "Ready", "tone": "teal" },
    { "from": "reader", "to": "hold", "label": "③ 到馆取书，转成借阅", "state": "Fulfilled", "tone": "green" }
  ]
}
```

`actors[]`（≥ 2）：`id`、`title`、`lines?`、`tone?`。`messages[]`（≥ 1，按时间顺序）：`from`、`to`（可相同 = 自调用）、`label`、`lines?`、`note?`（旁注）、`state?`（到达端的状态胶囊）、`tone?`、`style?`（`solid` / `dashed`，回调/返回用 dashed）。

---

## 6. 视觉规范（生成器实现约定）

- 画布：背景圆角矩形 `rx=16`、填充 `#FBFCFE`，叠一层 20px 点阵（`r=0.9`、`#DCE3EC`、不透明度 0.7）；四周留白 24px。图内标题（若有）15px / 600 / `#0F172A`，左侧 4×16 的 tone 色竖条，正文区从 y=56 开始。
- 字体：无衬线 `"PingFang SC","Hiragino Sans GB","Microsoft YaHei","Noto Sans CJK SC","Source Han Sans SC",system-ui,-apple-system,"Segoe UI",Roboto,sans-serif`；等宽 `"SF Mono","JetBrains Mono",Menlo,Consolas,"Liberation Mono",monospace`。
- 字号：节点标题 14px / 600；正文 12.5px，行高 19px；连线标签 11.5px / 500；圆标 12px / 700；胶囊 12.5px / 600；旁注 12px。
- 文字颜色：标题 `#0F172A`，正文 `#334155`，次要 `#64748B`，`` `code` `` 片段 `#183F32`（等宽）。
- 文字定位：每一行是一个独立 `<text>`，`y` 取行中线并设 `dominant-baseline="central"`；行内 code / 粗体用 `<tspan>`，tspan 上不设基线属性。
- 文字测宽（构建期估算，无浏览器）：CJK 与全角标点 1.0em；ASCII 大写 0.66em、小写 0.55em、数字 0.58em、空格 0.30em、窄字符 `.,:;'|!il1` 0.30em、宽字符 `mwMW@%&` 0.85em、其余标点 0.45em；等宽片段 ASCII 统一 0.62em；粗体 ×1.05；总宽再 ×1.04 作安全余量。
- `card`：`rx=10`，白底，tone.strong 1.4px 描边；顶部 tone.strong 色带放白色标题（上下内边距 8px）；正文区内边距 10×14。没有正文行时整块都是色带样式（标题居中）。带 `badge` 时标题左侧画 22px 白底圆标（tone.strong 字）。
- `soft`：tone.soft 底、tone.strong 描边（不透明度 0.55）；标题 tone.text 左对齐，正文在下。
- `pill`：圆角 = 高/2，tone.soft 底 + tone.strong 1.2px 描边，tone.text 12.5px / 600 居中，内边距 8×16。`terminal`：圆角 = 高/2，tone.strong 实底，白字 13px / 600，内边距 9×18。
- `note`：`rx=8`，tone.soft 底（默认 amber），tone.strong 虚线描边 `4 3`；12px 正文。
- `table`：色带标题 + 行（行高 26px）；`key` 用等宽 12px `#0F172A`，`value` 12px `#475569`；奇数行底色 `#F8FAFC`；带 tone 的行用 tone.soft 底 + 左侧 3px tone.strong 色条，`key` 用 tone.text；`tag` 画在行右端的小胶囊里。
- 卡片阴影：每张图一个 `<filter id="<图ID>-shadow">`（`feDropShadow dx=0 dy=1.5 stdDeviation=2.2 flood-color=#0F172A flood-opacity=0.08`），用于 card / table / terminal / steps 卡片 / sequence 参与方。
- 分组：`rx=14`，tone.soft 底（fill-opacity 0.55），tone.strong 描边（stroke-opacity 0.35，1.2px，`dashed` 时 `6 4`）；标题 13px / 600 tone.text 位于左上（左侧 6px 圆点），说明行 12px `#64748B`。
- 连线：默认 `#94A3B8` 1.6px；带 tone 时用 tone.strong 1.8px；`dashed` 为 `6 5`；正交折线的拐角用半径 8 的圆角。箭头是**独立的实心三角 path**（9×7，按末段方向旋转），不用 `<marker>`。连线标签：白底圆角胶囊（`rx=9`，`#E2E8F0` 描边），11.5px / 500，默认 `#475569`，带 tone 的连线用 tone.text。
- `steps`：左侧轨道（`#CBD5E1` 2px 竖线）串起 28px 圆标（tone.strong 实底白字）；卡片在轨道右侧，白底、左侧 4px tone.strong 色条，标题 14px / 600 tone.text；`tag` 在卡片右上角；`items` 为卡片内缩进的空心圆点列表；`branches` 在卡片底部一行排开（放不下换行）：tone.soft 底胶囊，「when」用次要色、`→`、「then」加粗。卡片间距 18px，有 `connector` 时 44px 并把标签胶囊放在轨道右侧。`start` / `end` 为实心胶囊，与轨道相接。
- `layers`：色带 `rx=12`，tone.soft 底 + tone.strong 描边（不透明度 0.5）+ 左侧 5px tone.strong 色条（金字塔不画色条）；有 `note` 时色带内右侧 36% 宽为说明栏（细分隔线隔开，12px 次要色）；`items` 为白底胶囊（tone.strong 描边 0.35）自动换行；`columns` 为等分的白底子卡片。层间无连线时间距 14px，有连线时 64px，箭头居中（或对准指定子卡片），标签胶囊叠在箭头中段。金字塔顶层宽 55%，逐层线性加宽到 100%。
- `tree`：每级缩进 26px；肘形连线 `#CBD5E1` 1.5px；图标为 14×12 小图形（folder 用 navy、file 用 slate）；名称 12.5px / 600；说明列对齐到同一 x（不超过画布 45% 处），12px `#475569` 自动折行；行底色奇偶交替 `#F8FAFC` / 透明。
- `matrix`：外框 `rx=12`（clipPath 裁圆角）；表头 tone.strong 底白字 13px / 600（说明行白色 0.8 不透明度 11.5px）；行头列 tone.soft 底 + tone.text 加粗；单元格白底，`#E2E8F0` 1px 网格线，内边距 10×12；带 tone 的格 tone.soft 底、tone.text 字。
- 折行（`lib/text.mjs`）：先贪心填满，再按 `Intl.Segmenter('zh-Hans', { granularity: 'word' })` 的词边界回退（回退后该行仍 ≥ 60% 满才退，否则照旧按字断），最后做平衡换行（末行 ≤ 2 个字或不足最宽行 25% 时重排，行数不变）。分隔符「·」不出现在行首：它跟前面的词一起留在行尾，断行发生在它之后。`\`code\`` 片段与 ASCII 标识符整体不断。
  **生成环境**：词边界依赖 Node 自带 ICU，输出可能随 ICU 版本变化；当前基准是 Node 24.21.0 / ICU 78.3（`.node-version` 记着这个版本）。换版本后需重新生成并核对 SVG，否则 `npm run diagrams:check` 会报「生成物与规格不一致」。
- `sequence`：参与方是顶部卡片，均匀分布；生命线 `#CBD5E1` 1.5px 虚线 `4 4`；每条消息一行：箭头（tone 色，返回用虚线）+ 上方标签 12px / 600 + 下方说明 11.5px 次要色；`state` 画在到达端生命线旁的 tone.soft 胶囊；自调用画成生命线右侧的回环。

## 7. 动效设计

所有图都有三层动效，全部只用 SVG 自身（CSS + SMIL），不依赖页面脚本也能播放；页面脚本只负责「进视口才开始」「重播」「悬停聚焦」。

1. **入场**（CSS，一次性）：元素按数据流顺序依次淡入上浮（`dg-in`：opacity 0→1、translateY 8px→0、scale .975→1，560ms，`cubic-bezier(.2,.7,.2,1)`）。
2. **连线绘制**（CSS，一次性）：实线连线沿方向「画出来」（`dg-draw`：`pathLength="1"` + 关键帧里的 `stroke-dasharray:1 1; stroke-dashoffset:1→0`）；虚线连线改用淡入。箭头与标签在线画完时淡入。
3. **数据脉冲**（SMIL，循环）：入场结束后，一个带光晕的小圆点沿每条 `flow` 连线移动；各连线按源节点的先后顺序依次发出，形成「信号从起点一路传到终点、再从头开始」的循环。`steps` 是一颗光点沿轨道下行、经过哪一步就点亮哪张卡片的描边；`sequence` 按消息顺序依次传递。

时间线（生成器计算，写进每个元素的 `--dg-d`）：

- 先按主轴坐标把元素分「波次」：`flow` 为节点在主流向上的起始坐标（相差 < 24px 视为同一波），`steps` / `layers` / `sequence` / `tree` / `matrix` 为各自的书写顺序（行、层、步、消息）。
- 波次间隔 `step = clamp(2400ms / 波次数, 90ms, 180ms)`；第 k 波元素 `--dg-d = k × step`。
- 分组容器比其最早的子元素早 120ms（不小于 0）。
- 连线：`--dg-d = 源元素延迟 + 260ms`，绘制时长 `--dg-t = 480ms`；箭头与标签的 `--dg-d = 连线延迟 + 420ms`。
- 入场总时长 E = 所有元素（延迟 + 时长）的最大值，控制在约 3s 内。
- 脉冲：`begin = E + 0.3s`，循环周期 `C = clamp(波次数 × 0.55s + 1.2s, 3.2s, 9s)`；每条连线的脉冲窗口 `[t0, t1]`：`travel = clamp(连线长度 / 260px, 0.6s, 1.6s)`，`t0 = 源波次 / 波次数 × (C − travel − 0.4s)`，`t1 = t0 + travel`；用 `animateMotion`（`calcMode="linear"`、`keyPoints="0;0;1;1"`、`keyTimes="0;t0;t1;1"`，时间按 C 归一，保证严格递增）+ 同周期的 opacity `animate`（窗口外为 0）。

**减弱动效**：每张 SVG 的样式里都有 `@media (prefers-reduced-motion: reduce)`：取消入场与绘制动画（直接呈现终态），隐藏脉冲层。

## 8. SVG 输出契约（站点与生成器之间的接口）

```xml
<svg xmlns="http://www.w3.org/2000/svg" id="{ID}" class="dg dg--{kind}"
     viewBox="0 0 {W} {H}" width="{W}" height="{H}"
     role="img" aria-labelledby="{ID}-title {ID}-desc" data-dg-version="1">
  <title id="{ID}-title">…</title>
  <desc id="{ID}-desc">{alt}</desc>
  <style>/* 共享样式表：每个文件逐字节相同，全部选择器以 svg.dg 开头 */</style>
  <defs><!-- {ID}-grid 点阵、{ID}-shadow 阴影、{ID}-clip-* 等，id 必须带 {ID}- 前缀 --></defs>
  <rect class="dg-bg" …/>
  <g class="dg-groups">   <g class="dg-group" data-dg-group="{gid}"><g class="dg-in" style="--dg-d:0ms">…</g></g> </g>
  <g class="dg-edges">
    <g class="dg-edge" data-dg-from="{a}" data-dg-to="{b}">
      <path id="{ID}-e{n}" class="dg-line dg-draw" pathLength="1" style="--dg-d:380ms;--dg-t:480ms" d="…"/>
      <path class="dg-arrow dg-in" style="--dg-d:800ms" d="…"/>
      <g class="dg-elabel dg-in" style="--dg-d:800ms">…</g>
    </g>
  </g>
  <g class="dg-nodes">    <g class="dg-node" data-dg-node="{nid}"><g class="dg-in" style="--dg-d:120ms"><rect class="dg-box" …/>…</g></g> </g>
  <g class="dg-pulses">   <g class="dg-pulse"><circle r="7" …/><circle r="3.4" …/><animateMotion …><mpath href="#{ID}-e{n}"/></animateMotion><animate attributeName="opacity" …/></g> </g>
</svg>
```

约束：

- **入场动画只挂在内层 `.dg-in` 上**，外层 `.dg-node` / `.dg-edge` / `.dg-group` 留给页面做悬停聚焦（opacity 过渡），两者不互相覆盖。
- `steps` 的每张卡片、`layers` 的每层与子卡片、`tree` 的每行、`matrix` 的每格、`sequence` 的参与方与消息，都按同样的 `.dg-node` / `.dg-edge` 结构输出（`data-dg-node` 用 `s0`、`l1`、`l1c0`、`r3`、`a`、`m2` 之类的稳定编号），轨道 / 层间连线 / 消息箭头都是 `.dg-edge`。
- 共享样式表（`scripts/diagrams/lib/style.css` 原样嵌入）至少包含：

```css
svg.dg{font-family:…;text-rendering:geometricPrecision}
svg.dg .dg-mono{font-family:…}
svg.dg .dg-in{animation:dg-in .56s cubic-bezier(.2,.7,.2,1) both;animation-delay:var(--dg-d,0ms);transform-box:fill-box;transform-origin:50% 50%}
svg.dg .dg-draw{animation:dg-draw var(--dg-t,.48s) cubic-bezier(.4,0,.2,1) both;animation-delay:var(--dg-d,0ms)}
@keyframes dg-in{from{opacity:0;transform:translateY(8px) scale(.975)}to{opacity:1;transform:none}}
@keyframes dg-draw{from{stroke-dasharray:1 1;stroke-dashoffset:1}to{stroke-dasharray:1 1;stroke-dashoffset:0}}
svg.dg .dg-node,svg.dg .dg-edge,svg.dg .dg-group{transition:opacity .22s ease}
svg.dg.dg-focus .dg-node:not(.dg-hot),svg.dg.dg-focus .dg-edge:not(.dg-hot){opacity:.22}
svg.dg .dg-node.dg-hot .dg-box{filter:drop-shadow(0 6px 14px rgba(15,23,42,.18))}
@media (prefers-reduced-motion:reduce){svg.dg .dg-in,svg.dg .dg-draw{animation:none!important}svg.dg .dg-pulses{display:none}}
```

（基础状态不写 `opacity:0` 或 `stroke-dashoffset`，起始态只放在关键帧里 + `both` 填充；这样减弱动效或动画被取消时元素直接可见。）

### 站点集成（`src/lib/markdown.ts` + 文章页）

- markdown 渲染：`assets/diagrams/*.svg` 的图片输出为

  ```html
  <figure class="dg-figure" data-dg-src="assets/diagrams/{ID}.svg">
    <div class="dg-stage"><img class="dg-fallback" src="assets/diagrams/{ID}.svg" alt="{alt}" loading="lazy" decoding="async"></div>
    <figcaption>{title}</figcaption>   <!-- 仅当图片有 title -->
  </figure>
  ```

  并去掉包住它的 `<p>`。
- 文章页挂载后：取回 SVG 文本（内存缓存）替换 `.dg-fallback`；随即 `svg.pauseAnimations()`，给 figure 加 `dg-armed`。页面样式 `.dg-figure.dg-armed:not(.is-playing) svg.dg :is(.dg-in,.dg-draw){animation-play-state:paused}` 让入场停在起始帧。
- IntersectionObserver：图进入视口约 25% 时加 `is-playing` 并 `svg.unpauseAnimations()`。用户开启减弱动效时直接呈现终态、不挂观察器。
- 重播：加 `is-resetting`（`animation:none`）→ 强制回流 → 去掉 → `svg.setCurrentTime(0)` → `is-playing`。
- 悬停聚焦：指针进入 `[data-dg-node]` 时给 svg 加 `dg-focus`，给该节点及 `data-dg-from` / `data-dg-to` 等于它的连线加 `dg-hot`；离开时移除。
- 放大：figure 右上角「放大」按钮打开对话框，用 `<img src>` 显示同一张 SVG（作为图片加载会自动从头播放，且不会与正文里的 id 冲突）。

## 9. 图示一致性

- 规格：kind 合法、必填字段齐全、未知字段报错、id 格式与唯一性、引用（连线端点、分组子项、`links` 下标、`fromColumn` / `toColumn`、`messages` 的参与方）都存在、矩阵每行 span 之和等于列数、文本里没有 ASCII 框线字符。
- 几何自检：每条连线首尾端点落在源/目标矩形边框上（误差 ≤ 1.5px）；同一容器内的节点互不重叠；所有文字的估算宽度不超出所在容器；画布宽度上限（`flow` > 840 告警、> 1000 报错）。
- 生成物：重新渲染的结果与 `public/assets/diagrams/` 下已提交文件逐字节一致（输出确定性：坐标保留 1 位小数，属性与元素顺序固定）。
- 正文引用：`content/**/*.md` 里引用的每个 `assets/diagrams/<ID>.svg` 都有对应规格；没被任何正文引用的规格给出告警。

### 深色配色（生成器与站点共同约定）

浅色标记（`fill` / `stroke` 属性值）一个字节都不改；深色完全靠 `<style>` 里的属性选择器覆盖，规则只为该图实际用到的颜色生成：

```css
/* 文字与图形分开映射：白底变深，色块上的白字仍是浅色 */
html.dark svg.dg.dg-inline text[fill="#FFFFFF"]{fill:#F1F5F9}
html.dark svg.dg.dg-inline :not(text):not(tspan)[fill="#FFFFFF"]{fill:#1E242F}
html.dark svg.dg.dg-inline [stroke="#FBFCFE"]{stroke:#171C26}
html.dark svg.dg.dg-inline [flood-color]{flood-color:#000;flood-opacity:.45}
@media (prefers-color-scheme:dark){svg.dg:not(.dg-inline) …（同上一套，作用域换成 :not(.dg-inline)）}
```

- **按角色取色**（`theme.mjs` 的 `darkFor(hex, role)`）：`role='text'` 先查文字专用表 `DARK_TEXT`，`role='shape'` 查通用表 `DARK_MAP`。同一颜色值既当底色又当文字时两套去向不同，所以选择器必须按元素名限定——`text[fill="X"]` 改文字、`:not(text):not(tspan)[fill="X"]` 改图形。漏掉限定就会把色块上的白字一起映射成深色字。
- 白字在深色下用 `#F1F5F9`（近白，不刺眼），对深色卡片底 14.2:1、对画布 15.6:1，在 8 个 tone 的深色标题条上最低 4.99:1。其他文字色同理：浅色里的深色文字（标题、正文、次要、行内 code、tone.text）在深色下都换成浅色，全部 ≥ 4.5:1。
- 描边（含文字光晕）不区分角色：`#FBFCFE` 一律转成画布色 `#171C26`。

- **站点内联**（`src/lib/markdown.ts` 把 `<img>` 换成内联 SVG）时给根 `<svg>` 加 `dg-inline`，深色由 `<html class="dark">` 触发。
- **没有 `dg-inline`**（直接打开 SVG 文件、`<img src>` 回退路径）按 `@media (prefers-color-scheme: dark)` 自动切换。
- 其余情况一律浅色。
- 深色画布是 **`#171C26`**（与站点深色外框同色，页面底色 `#11151D`），文字光晕描边 `#FBFCFE` 在深色下也映射成这个画布色，不会发白。

深色调色板在 `scripts/diagrams/lib/theme.mjs`（`DARK_COLOR` / `DARK_TONES` / `DARK_MAP`），与浅色一一对应：

| 用途 | 浅色 | 深色 |
| --- | --- | --- |
| 画布 | `#FBFCFE` | `#171C26` |
| 节点 / 卡片底 | `#FFFFFF` | `#1E242F` |
| 隔行底 | `#F8FAFC` | `#1B2029` |
| 标题文字 | `#0F172A` | `#E8EDF4` |
| 正文 | `#334155` | `#C4CFDC` |
| 次要 / 连线标签 | `#64748B` / `#475569` | `#9AA6B5` / `#AFBCCB` |
| 行内 `code` | `#183F32` | `#A9C7F0` |
| 连线 / 轨道 | `#94A3B8` / `#CBD5E1` | `#7C8899` / `#3B4653` |
| 网格 / 点阵 | `#E2E8F0` / `#DCE3EC` | `#2C3542` |

语义色调（`strong` 标题条白字 ≥ 4.5:1、`soft` 淡底换同色相低明度底、`text` 提亮）：

| tone | strong 浅 → 深 | soft 浅 → 深 | text 浅 → 深 |
| --- | --- | --- | --- |
| navy | `#28493F` → `#335F9B` | `#EDF5F1` → `#172233` | `#183F32` → `#A9C7F0` |
| teal | `#1F7A6D` → `#22796C` | `#E8F5F2` → `#132B27` | `#155E54` → `#82D6C5` |
| blue | `#2563EB` → `#2F63D9` | `#EBF2FE` → `#16243C` | `#1D4ED8` → `#93B7FA` |
| violet | `#6D4AA8` → `#7E5BBB` | `#F2EEFA` → `#231C31` | `#553A87` → `#C6AFE9` |
| amber | `#B7791F` → `#9A6414` | `#FDF6E7` → `#2B2317` | `#8A5A12` → `#E8BE7A` |
| red | `#C0392B` → `#B33B2E` | `#FDEEEC` → `#2E1E1C` | `#9B2C22` → `#EFA296` |
| green | `#2F855A` → `#2A7A52` | `#EAF6EF` → `#16261E` | `#22643F` → `#8FD9B0` |
| slate | `#64748B` → `#5A6779` | `#F1F5F9` → `#20262F` | `#334155` → `#C3CFDC` |

自检：渲出的任何颜色在 `DARK_MAP` 里没有对应项即报 error（`lib/check.mjs` 的 `checkDarkPalette`）；同一颜色既当文字又当底色、两套去向不同却没有按元素区分选择器，也报 error（`checkDarkRoleSplit`）；调色板 AA 对比度由 `test/dark-theme.test.mjs` 守着。**已知例外**：浅色 amber 标题条上的白字是 3.64:1（低于 AA），测试里按已知例外放行。

预览页把 SVG 内联（带 dg-inline），并提供浅色 / 深色开关，便于目检两条路径。
