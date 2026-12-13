# 查看私有看板

[直接阅读](../docs/board.md) · [全局规划](../docs/global-plan.md)

主线只从 `semantics/*/02-scenarios.md` 读取。里程碑和场景状态分别由 `semantics/milestones.md` 与 `semantics/*/progress.md` 保存。GitHub Issue 用于验收分工，不提供第二套完成率。

- `python3 board/board.py check` 检查格式、依赖和引用。
- `python3 board/board.py status` 查看实时进度。用 `python3 board/board.py set --help` 查看如何修改一条主线或场景。
- `python3 board/private.py` 读取 XP 的状态输出，生成本仓库可直接查看的 Markdown 看板。`python3 board/private.py --check` 能检测未同步的页面。
- 需要可交互的本机页面时，安装 [vmap v0.7.2](https://github.com/xnoetic/vibe-map/releases/tag/v0.7.2)，运行 `python3 board/board.py render --name Longe --out docs-site/public/board/index.html`。用 `VMAP_BIN` 指定已验证的本地程序也可以。双击输出目录的 `index.html` 或从私有预览站进入。

这里采用 XP 的看板脚本与测试。[上游进度规范](tests/xp-progress.md)与版本一起固定，避免项目检出时漏测。渲染不连接 GitHub，不需要用户令牌。HTML 与 vmap 状态文件不进入版本库，不公开发布。

Linux 验证任务用 [check-board.py](../build/check-board.py) 读取仓库内[固定的 vmap v0.7.2 归档](../build/third-party/vmap/v0.7.2/README.md)，核对两份 SHA-256 后在临时目录运行对应架构的程序，验证时无需下载看板工具，也可通过 `LONGE_VMAP_ARCHIVE` 复用相同的归档。脚本跑真实渲染器的集成测试，并检查生成页包含本项目语义包中的全部主线，目前为五条。项目数据只在验证机内使用，不上传给工具发布者。
