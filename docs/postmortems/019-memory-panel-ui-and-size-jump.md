# 019 - 桌面工作台记忆面板尺寸随内容反复跳动且混用系统原生控件

日期：2027-01-03 | 来源：桌面工作台界面缺陷修复 | 模块：Workbench / UI | 相关规则：Memory R-1..R-8、D-102、D-32、D-35

## 现象

打开桌面工作台「个人记忆」弹窗后，切换「已记住」「待确认建议」「30 天软归档」页签、展开或收起「手动添加记忆」、筛选无结果、打开导出或出现操作提示时，弹窗高度大幅伸缩并反复上下跳动；表单暴露浏览器原生 `<select>` 下拉、`<input type="search">` 清空钮与 `<details>` 折叠框，且上半部堆叠多层灰盒与大量框线按钮挤压记忆列表，深色模式下凹槽发黑。

## 原因

- `apps/workbench/memory.css` 仅为 `#memoryDialog` 设置 `max-height` 而未固定 `height`，且滚动区缺少 `scrollbar-gutter: stable`，内容区高度变化直接驱动整个居中弹窗反复缩放移位；操作状态条 `#memStatusLine` 嵌在列表上方，显隐时推动主体跳动。
- `apps/workbench/memory.js` 的 `makeSelect()` 直接生成原生 `<select>`、搜索框使用原生 `type="search"`、开关使用边框文字按钮，未对齐宿主自研控件体系；列表行把三枚默认值灰标签压在正文上方并常驻三枚框线按钮，且页签未绑定键盘方向键切换。
- 原浏览器用例 `tests/browser/memory-desktop.test.mjs` 只验证了增删整理功能与截图生成，未断言弹窗外框几何稳定性、零原生控件约束或窄屏零横向溢出。

## 修法

- `apps/workbench/memory.css` 与 `apps/workbench/index.html`：将 `#memoryDialog` 锁定为固定浮动尺寸（桌面 `760×640`、窄屏自适应），内部采用「顶栏 / 页签与新建入口 / 单滚动内容区（`scrollbar-gutter: stable`）/ 底部状态条 / 固定配额与自动记住底栏」结构，并将深浅色凹槽与分段筛选器独立对齐 `DESIGN.md` 令牌。
- `apps/workbench/memory.js`：移除所有原生 `<select>`、`<input type="search">` 与 `<details>`，实现自研 `combobox/listbox` 顶层弹层（含 `Esc` 仅关弹层不关弹窗与全键盘导航）、自研搜索框与自研胶囊滑动开关；页签接入 `tabs()` 方向键切换；列表改为正文优先、仅突出非默认属性（已置顶、项目、高于公开密级）与轻量化行内操作；并重签工作台随附开发样例。

## 防再犯

- 浏览器端到端验收：`tests/browser/memory-desktop.test.mjs` 断言 `#memoryDialog` 在空态、新建展开、3 条列表、搜索 0 命中、行内编辑、切页签、整理与归档还原、Markdown/JSON 导出及深浅色切换全过程中宽高与坐标零跳动（`<= 1px`），同时校验弹窗内零原生表单控件、自定义下拉不越视口、窄屏零横向溢出与键盘页签导航。
- 样式静态门禁：`build/check-typography.py` 校验 `apps/workbench/memory.css` 符合 `DESIGN.md` 字体排版六条硬约束。
