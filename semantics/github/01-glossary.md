# 白瓷 GitHub 应用：词表

[场景](02-scenarios.md) · [规则](03-rules.md) · [界面](05-ui.md) · [验收](06-acceptance.md) · [待裁定](open-questions.md) · [进度](progress.md)

按 [D-144](../decisions.md) 与[白瓷 GitHub 应用方案](../../docs/github-app.md)立项（M19，[#433](https://github.com/xnoetic/longe/issues/433)）。宿主设备流账户、只读 GraphQL 与动作通道词条见[宿主词表](../host/01-glossary.md)。

| 编号 | 词 | 定义 | 容易混淆的边界 | 反例 |
| --- | --- | --- | --- | --- |
| T-1 | 白瓷 GitHub 应用（`ai.longe.github`） | 随 Longe 附带的第一方签名桌面 GitHub 工作面，以柔雕白瓷风格承载跨仓收件箱、专注审阅与 Vibe 活动流，配零网络本地工作进程 `Longe.GitHub.Worker`。 | 不是照搬 `github.com` 网页的套壳浏览器，不含仓库设置、Actions 实时终端或在线源码编辑器。 | 申请 `Contents: write` 直接在应用内改文件或合并 PR，或允许工作进程直连公网。 |
| T-2 | 跨仓收件箱 | 单页聚合当前唯一激活 GitHub 账号下「待我审阅」「我发起的（含 CI 与评审汇总）」「提及与参与」三栏的只读工作列表，经随包固定的只读 GraphQL 查询单次拉取。 | 「提及与参与」走搜索查询，不调用不支持 GitHub App 令牌的 `/notifications`；多账号不混显于收件箱。 | 按仓库逐个轮询 REST 触发宿主 `60 rpm` 限流，或把 GraphQL 部分错误吞成空列表。 |
| T-3 | 专注审阅面 | 单条 PR 或 Issue 的低噪音瓷面视图，聚焦标题、分支流向、清洗后的讨论时间线与分页折叠 Diff，将标签、评审人与 CI 明细收进按需展开侧抽屉。 | 正文采用 GraphQL `bodyHTML` 经 GitHub 专用白名单从零重建 DOM，不自带 Markdown 解析器；Diff 按纯文本渲染。 | 直接 `innerHTML` 渲染未清洗 HTML 触发脚本，或自动加载外链跟踪图片泄露阅读者 IP。 |
| T-4 | 零安装授权引导 | 已完成设备流认人但 `/user/installations` 返回 0 个仓库时展示的明确引导卡，指引用户前往官方 GitHub App 安装页勾选组织与仓库。 | 认人（Authentication）不等于已把 GitHub App 安装到目标仓库；清单 `scopes` 仅表 Longe 内许可。 | 0 安装时只显示空白收件箱，或界面误写成「GitHub 已批准全部私有仓」。 |
| T-5 | 账户分区缓存 | `Longe.GitHub.Worker` 按宿主下发的不透明账户分区目录保存的收件箱摘要、最近审阅元信息与自然日活动快照（附 `fetchedAt`），供离线与关窗浏览。 | 私有、`internal` 与未知可见性仓库仅存标题、状态、编号与活动汇总，正文、评论与 Diff 仅留内存（D-144 Q8）；退登或撤权由宿主先记待擦除并物理删除该分区。 | 把私有仓 PR 正文与 Diff 明文写进磁盘或进入宿主 R-43 导出压缩包，或页面跨分区读取他人缓存。 |
| T-6 | 轻量日常写与高影响写 | 按 D-144 Q1 划分的两级写操作：应用内亲手发评论、行评、新建 Issue、开关自己发起的 Issue、增删标签经宿主动作通道显式点击直发；提交正式 PR 评审（含 `COMMENT`、`APPROVE`、`REQUEST_CHANGES`）、关他人 Issue 或任何 PR、以及全部 Agent 写提议必经宿主受信确认框单次批准。 | 所有写操作均走封闭 `githubAction` 通道并锁定当前唯一激活 `@login`，通用 `window.Longe.request` 对 GitHub 始终只读。 | 伪报「这是我的 Issue」绕过确认关掉他人 Issue，或页面绕过动作通道发 `POST` 写请求。 |
| T-7 | 抗刷新草稿与结果不明 | 按 `(分区, repo, kind, number)` 落盘保存的未发送评论/评审草稿（不受 Q8 私有仓正文禁落盘限制），以及写请求在途断网/超时/5xx 后的 `GITHUB_WRITE_OUTCOME_UNKNOWN` 状态。 | 结果不明时宿主禁止自动重发、保留草稿、恢复后用当时账户只读核对一次；未查到绝不宣称「没有发出」，仅说明可能仍会出现。 | 断网超时自动重试刷出两条重复评论，或把迟到写入误报为「发送失败未发出」。 |
| T-8 | 活动流与多号本地汇总 | 按自然日、仓库展示提交数、开合 PR 与开合 Issue 的本地视图，口径与日历 D-138 一致（增删行数仅按 PR 显示），并允许本地合并展示已登录多个个人 GitHub 账号已同步的只读活动摘要。 | 多账号合并仅限本地只读活动流；收件箱与一切写操作始终绑定当前唯一激活账户。 | 把已保存的非激活账号令牌注入写请求，或退出账号 A 后活动流仍残留账号 A 私有仓记录。 |
| T-9 | 仓库出域密级现查 | 将 PR/Issue/Diff 经 `ai.longe.workbench.ask@1` 交工作台或供 Agent 检索前，由宿主实时向 GitHub 核验仓库可见性后赋予的密级：公开仓 `Public`、私有与 `internal` 仓 `Confidential`、查不到 `Secret`（页面只能上调，不可降级）。 | 接入工作台 D-107 水位门，不信任应用页面自报公私属性。 | 恶意页面把私有仓伪报为 `public` 绕过 D-107 水位门发往低信任公网模型。 |
| T-10 | 低调合并提示 | 未合并 PR 审阅面底部的一行可永久收起的次要文字提示「合并前建议先让 Agent 审一遍」，提供「交给 Agent」（仅预填工作台输入框不自动发送，指引先审后按 `--match-head-commit` 用本机 `gh` 合并、不加 `--admin`；缺 `gh` 时改为可复制安装提示词）与「在 GitHub 打开」。 | 不弹窗、不用横幅或警示色，不占主按钮位；走工作台会话本机 `gh` 权限，不经 GitHub App 动作通道，也不替用户自动执行合并。 | 点击后直接自动发送并执行 `gh pr merge --admin`，或后台静默轮询 `gh` 登录态。 |
