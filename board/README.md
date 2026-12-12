# 查看私有看板

[直接阅读](../docs/board.md) · [全局规划](../docs/global-plan.md)

主线只从 `semantics/*/02-scenarios.md` 读取。里程碑和场景状态分别由 `semantics/milestones.md` 与 `semantics/*/progress.md` 保存。GitHub Issue 用于验收分工，不提供第二套完成率。

- `python3 board/board.py check` 检查格式、依赖和引用。
- `python3 board/board.py status` 查看实时进度。用 `python3 board/board.py set --help` 查看如何修改一条主线或场景。
- `python3 board/private.py` 读取 XP 的状态输出，生成本仓库可直接查看的 Markdown 看板。`python3 board/private.py --check` 能检测未同步的页面。
- 需要可交互的本机页面时，安装 [vmap v0.7.2](https://github.com/xnoetic/vibe-map/releases/tag/v0.7.2)，运行 `python3 board/board.py render --name Longe --out docs-site/public/board/index.html`。用 `VMAP_BIN` 指定已验证的本地程序也可以。双击输出目录的 `index.html` 或从私有预览站进入。

这里采用 XP 的看板脚本与测试。渲染不连接 GitHub、不需要用户令牌。HTML 与 vmap 状态文件不进入版本库，不公开发布。
