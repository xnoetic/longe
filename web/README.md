# Longe Host 网页入口

[应用管理](../docs/host.md)随 Host 提供。根地址与独立入口进入 `/apps`。Longe 启动器进入 `/apps?home`。工作台首次由宿主预装，停用、卸载或故障后只进入管理页。没有候选包时不提供升级，没有应用时不展示虚构条目。

- `index.html` 和 `shell.css` 提供固定主区、项目与会话、顶栏的应用入口、辅助栏与页面标签。窄屏借用抽屉和上下分区。
- `projects.js` 按不透明项目身份分组，提供会话检索、排序、选择与整理。会话内容、草稿与决定仍由应用自己的服务处理。
- `terminal.js` 管理用户终端的标签、屏幕、输入权和自动补全开关，规则见 [R-23](../semantics/workbench/03-rules.md)。屏幕由随包的 [xterm.js](vendor/xterm/README.md) 绘制，首次打开终端时才加载。签名页没有通往它的通道。
- `workspace.js` 只安排布局，管理键盘、指针、尺寸边界和显示偏好。改变位置时保留原来的页面节点。
- `shell.js` 通过[本机契约](../docs/local-package.md)连接 Host，按身份和代次管理已打开的页面。每个页面拥有独立的沙箱和消息通道。切换标签不触发新安装或重新读取应用入口。

从[开发启动器](../docs/m1-start.md)进入。静态文件不能独立操作宿主。浏览器验收覆盖两个本机入口、独立进程、合成应用、多应用并排和多窗口冲突。结果见[验证记录](../docs/m1-verification.md)。

## [内置帮助](../docs/m1-start.md#查阅帮助)

「帮助」先在 `#helpReader` 内展示简介。导航、场景和动效由 `help-cover.js` 和 `help-cover.css` 维护，读取[随包品牌素材](brand/README.md)。入口通过 [mountHelpDetail](help-detail/README.md) 打开 `agent`（工作台）、`terms`（语义设计）或 `start`（使用入门）。示例与页面在进入宿主时一并加载，断网后仍能阅读。关闭帮助或返回简介无需打开新窗口，也不改变地址。

帮助正文写在 `index.html` 的 `#helpReading` 中。每篇用 `article`、`data-group` 和一级标题标明章节，小节使用 `section` 和二级标题。`help.js` 从这些内容生成目录和本地搜索结果。全屏对话框保留原应用，读者关闭后可继续编辑。新增章节时同步检查 S-6 的离线搜索、章节跳转和返回用例。
