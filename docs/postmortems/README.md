# 事故复盘库

[复盘模板](TEMPLATE.md) · [项目裁定](../../semantics/decisions.md) · [演进护栏](../agent-evolution-guardrails.md) · [工作约定](../../AGENTS.md) · [检查脚本](../../build/check-postmortems.py)

本目录按「一事一页」记录 Longe 真实踩过的故障与评审缺陷，回答**为什么会坏、怎么修的、靠什么防止再踩**。

## 编写与使用约定

1. **动手前先查**：排查问题、修 bug 或改动某模块之前，先在本目录按模块或关键词检索历史条目，避免重复踩同一类坑。
2. **修 bug 必留复盘**：修复真实缺陷的 PR 须新增或更新一页 `NNN-slug.md`（纯文档与纯重构除外），严格使用 [TEMPLATE.md](TEMPLATE.md) 的头部元数据与固定四节（`现象`、`原因`、`修法`、`防再犯`），建议不超过 60 行，并在本页索引登记。
3. **不产生产品规则**：复盘只记事实与因果，不替代 [decisions.md](../../semantics/decisions.md) 或 issue；若结论需要新规则，另开 `D-xx` 请所有者裁定，再由复盘页回链。
4. **防再犯与护栏挂钩**：对照[演进护栏第三节](../agent-evolution-guardrails.md)，「防再犯」必须指向仓库内真实存在的测试或探针相对路径，并能被反例撞红；由 `python3 -B build/check-postmortems.py` 离线校验。
5. **内容红线**：严禁写入真实业务资料、用户数据、凭据、本机私有路径或上游错误原文（工作台 R-8）。

## 按模块索引

### 技能库

- [389-shared-skill-removal.md](389-shared-skill-removal.md) — 扫描中断时共用技能可能被误删，恢复前上级目录的用途也可能改变（PR #389）
- [013-skill-review-result.md](013-skill-review-result.md) — 审查缺少报告或改进草稿时误报完成（PR #389）

### GitHub 应用

- [464-github-app-review.md](464-github-app-review.md) — 应用页面能绕过确认直接写 GitHub，专项测试却全绿（PR #464 至 #468）

### 远程守护

- [460-remote-daemon-gate-gaps.md](460-remote-daemon-gate-gaps.md) — 空档案窗口读取失败，本地启动验收和 AOT 对拍还没开始检查就报错（PR #460 评审时发现）
- [458-remote-daemon-review.md](458-remote-daemon-review.md) — Linux 沙箱未拒读凭据、远端越权缺口与远程页面不可用，专项测试却全绿（PR #444 至 #458）

### 日历

- [446-calendar-vibe-half-day-history.md](446-calendar-vibe-half-day-history.md) — 当天的半天数据次日被当成完整历史，次日再更新的 PR 丢失历史提交，部分失败被缓存（PR #446）

### Workbench / Web

- [461-trace-side-by-side.md](461-trace-side-by-side.md) — 轨迹并排后，运行中详情反复重置、点记录跳错消息、并排栏里打不开（PR #461）
- [317-web-review.md](317-web-review.md) — 连续联网审阅取到上一次决定（PR #316）

### Host / Windows

- [316-window-layout.md](316-window-layout.md) — 主窗正常关闭后缺少会话布局引用（PR #316）

### 拾页笔记

- [462-shiye-suban-rules-not-delivered.md](462-shiye-suban-rules-not-delivered.md) — 本机 Agent 收不到排版规则，界面却标「正文一字不改」（PR #462）
- [354-shiye-mixed-note.md](354-shiye-mixed-note.md) — 两个窗口同时读写时，长笔记混入旧版开头（PR #354）
- [355-shiye-twin-editor.md](355-shiye-twin-editor.md) — 双窗口验收切换同名笔记时重复读到同一份正文（#320 集成验收）

### 账本

- [491-ledger-subscriptions-review.md](491-ledger-subscriptions-review.md) — 取消订阅后日历旧提醒可能一直留着，从日历也跳不回订阅（PR #491）

### 日历

- [386-calendar-interactions.md](386-calendar-interactions.md) — 冲突后的记忆操作误覆盖日志，延迟回包清掉新输入，周历焦点和提醒日期不一致（PR #386）

- [382-calendar-draft-loss.md](382-calendar-draft-loss.md) — 记闪念或版本过期后的刷新覆盖了未保存的日志草稿（PR #382）

### 思维白板

- [378-whiteboard-lost-boards.md](378-whiteboard-lost-boards.md) — 长白板读不回来，示例随后盖掉了它（PR #378）
- [391-whiteboard-table-editing.md](391-whiteboard-table-editing.md) — 编辑中删列后，白板已经存成两列，画面还留着三列（PR #391）

### 案头

- [451-surface-app-saving.md](451-surface-app-saving.md) — 做成应用后最后一次修改会丢，太大的界面装得上却存不了（PR #451）
- [421-surface-copy-edits.md](421-surface-copy-edits.md) — 留着的界面丢掉没保存的改动，白板卡片存进校验不认的值（PR #421）
- [008-desk-style-popover-dismiss.md](008-desk-style-popover-dismiss.md) — 切换案头样式后点击应用页面或调色盘按钮无法关闭样式弹窗
- [384-desk-agent-status.md](384-desk-agent-status.md) — 案头把会话的状态写成了 Agent 的状态（PR #384）

### Host / Terminal

- [331-account-choice.md](331-account-choice.md) — 退出后再次登录可能选回原账户

- [001-terminal-dispose-lock-deadlock.md](001-terminal-dispose-lock-deadlock.md) — `TerminalHub` 与核心宿主组件在持锁状态下同步进入异步释放并等待 `ContinueWith` 自旋死锁（PR #193）
- [014-otty-zsh-keymap.md](014-otty-zsh-keymap.md) — 终端验收继承 vi 键位，Esc 后的尺寸查询只输入了 `ze`（S-45）

### Host / Browser

- [392-draft-recovery.md](392-draft-recovery.md) — 另一窗口保存时清掉了未接手的草稿，部分满额草稿写入后无法读回（PR #392）
- [385-split-layout.md](385-split-layout.md) — 缩窄窗口后项目栏遮住主区，超宽屏调到尽头又回跳（PR #385）
- [034-note-save-pointer.md](034-note-save-pointer.md) — 多页面验收在随记收到首次点击前就开始等待保存回执（A-34 至 A-36）

### Host / Lifecycle

- [015-longe-update-missing-submodules.md](015-longe-update-missing-submodules.md) — `longe update` 拉取主干及自举切换未同步 `git submodule`，导致发布 `Longe.Host` 缺少 `vendor/suban`
- [291-lifecycle-route.md](291-lifecycle-route.md) — 生命周期查询遗漏路由对拍与所有者鉴权（#280 / PR #291）

### Host / 应用管理

- [020-bundled-key-rotation-drops-account-consent.md](020-bundled-key-rotation-drops-account-consent.md) — 升级 Longe 轮换随附应用开发签名后，GitHub 登录授权状态丢失
- [016-tun-fake-ip-refused.md](016-tun-fake-ip-refused.md) — 本机启用 TUN Fake-IP 透明代理时，直连 HTTPS 登录与代发请求误报 `NETWORK_ADDRESS_REFUSED`
- [388-production-pack.md](388-production-pack.md) — 正式档案要求排除调试标记，但打包只认调试标记（PR #388）
- [359-wiring-late-refresh.md](359-wiring-late-refresh.md) — 旧查询覆盖确认或撤回后的接线列表（PR #359）

### Host / Storage

- [128-storage-recheck.md](128-storage-recheck.md) — 旧写满重复暂停，检查途中耗尽后回升又误解除暂停（#128）

- [002-storage-cleanup-corrupt-session-and-settings-conflict.md](002-storage-cleanup-corrupt-session-and-settings-conflict.md) — 会话日志受损时清理误删附件与在用练习副本，且后台回收推进偏好修订号打断设置保存（#160 / PR #170）

### Host / NativeAOT

- [315-m3-transfer-json.md](315-m3-transfer-json.md) — 第一课迁移路由在 NativeAOT 严格发布时触发 IL2026 和 IL3050（PR #367）

### Workbench / Agent

- [414-agui-handoff.md](414-agui-handoff.md) — 工作台外部交接没有接通真实宿主
- [010-answer-during-command-drain.md](010-answer-during-command-drain.md) — 后台命令收尾时，已经显示的回答从会话中短暂消失
- [303-journal-reservation.md](303-journal-reservation.md) — 日志层允许未归档或仍有待办的会话取得删除占位（#303）
- [395-chat-model-restart.md](395-chat-model-restart.md) — 每次重启后旧会话都要重新选择模型（PR #395）
- [393-agent-access.md](393-agent-access.md) — 关闭读取后，旧授权和日历回查仍可读到内容（PR #393）
- [325-background-write-denial.md](325-background-write-denial.md) — 后台列表与输出回读漏报可能的写入限制（PR #325）

- [335-ask-agent.md](335-ask-agent.md) — 问 Agent 首次接线中断、选段与回查不一致（PR #362）
- [293-refused-field-scope.md](293-refused-field-scope.md) — 来源隔离、部分输出与推理档位固化（PR #293）
- [275-turn-guard-boundaries.md](275-turn-guard-boundaries.md) — 工具完成、流式超时与换源边界（PR #295）
- [273-reasoning-loop-period.md](273-reasoning-loop-period.md) — 推理段落内部的重复尾缀掩盖整段复读（PR #295）

- [003-turn-check-interrupted-exit-zero-and-redraw-error.md](003-turn-check-interrupted-exit-zero-and-redraw-error.md) — 宿主中断后未闭合工具误报「均退出 0」与「只读」，无答复回合重绘核对卡抛 `NotFoundError`（PR #162）

- [007-steer-draft-capacity.md](007-steer-draft-capacity.md) — 多条插话退回时超出草稿容量导致正文和附件被截断（PR #296）

### Workbench / UI

- [021-account-consent-modal-layout-and-clipping.md](021-account-consent-modal-layout-and-clipping.md) — 账户授权弹窗窄栏堆叠双黄框、信息失序且底部说明被裁剪
- [018-github-zero-install-missing-url.md](018-github-zero-install-missing-url.md) — GitHub 应用零仓库授权提示缺少可点击的安装链接
- [017-accounts-device-flow-ux-and-layout.md](017-accounts-device-flow-ux-and-layout.md) — 账户页设备流抢先弹浏览器遮挡验证码，且页面布局挤压错乱
- [012-agent-switch-submit.md](012-agent-switch-submit.md) — 切换执行者后立即输入，草稿保存和发送会抢在切换完成前提交
- [009-session-switch-after-archive.md](009-session-switch-after-archive.md) — 归档后立即新建会话，自动切换覆盖了用户的选择
- [011-workbench-redraw.md](011-workbench-redraw.md) — 任务进度刷新时，设置输入被清空，会话组按钮漏掉点击
- [390-settings-tag-draft.md](390-settings-tag-draft.md) — 刷新设置时丢失正在输入的会话标签名，连续填写高级设置时提前提交下一项（PR #390）

- [313-lead-legion-json.md](313-lead-legion-json.md) — 主干切换 JSON 源生成后，协作请求无法读写（PR #313）

- [274-advanced-settings-refresh.md](274-advanced-settings-refresh.md) — 后台刷新使高级设置折回（PR #295）
- [147-workbench-focus-scroll.md](147-workbench-focus-scroll.md) — 异步刷新抢走左栏焦点、把阅读位置拉回底部（#147 / PR #324）

- [087-interview-first-option.md](087-interview-first-option.md) — 紧凑窗访谈首个选项的反例被操作栏截断（D-87）

- [004-workbench-esc-stop-swallowed-during-submit-settle.md](004-workbench-esc-stop-swallowed-during-submit-settle.md) — 停止按钮已可点但发送收尾标记仍为真时第一次 `Esc` 被吞，需按三次才能停止（PR #201）

- [294-continue-draft-attachments.md](294-continue-draft-attachments.md) — 点击「继续」会带上未发送的草稿附件（PR #294）

### Worker

- [410-agui-admission.md](410-agui-admission.md) — 无效版本受理和断线后文本缺失
- [412-agui-receipts.md](412-agui-receipts.md) — 访谈问题过早消费、续答重试与停止归属
- [413-agui-interop.md](413-agui-interop.md) — 客户端没有真正走完续答与恢复
- [415-agui-baici.md](415-agui-baici.md) — 从回答正文误提取卡片与可见历史不一致

- [371-worker-a11-script-race.md](371-worker-a11-script-race.md) — A-11 的外部回合抢先取走无效标签工具调用（#294、#295）

### Memory / AgentCore

- [005-memory-compaction-pinned-loss-and-watermark-backflow.md](005-memory-compaction-pinned-loss-and-watermark-backflow.md) — 压缩后置顶失忆、记忆总预算超支、非授权围栏逃逸与过往会话检索命中高敏未抬升会话水位（#212、#213 / PR #221）

### Relay / E2E

- [006-relay-concurrent-frame-order-and-close-boundary.md](006-relay-concurrent-frame-order-and-close-boundary.md) — 并发加密帧乱序破坏单调帧序、关闭后仍有在途交付，以及双端配对码与凭据压缩边界漂移（#244 / PR #254）
- [469-linux-browser-gate.md](469-linux-browser-gate.md) — Linux 上终端用比例字体绘制，两条浏览器用例只按 macOS 写（修主干门禁时发现）
