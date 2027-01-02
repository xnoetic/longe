# 日历：规则

[词表](01-glossary.md) · [场景](02-scenarios.md) · [验收](06-acceptance.md) · [待裁定](open-questions.md) · [进度](progress.md)

依据 [D-121](../decisions.md)、[D-102](../decisions.md)、[D-129](../decisions.md) 与 [D-138](../decisions.md) 制定。

## R-1 随附身份、默认安装与私有目录保留

1. 日历以 `ai.longe.rili` 随 Longe 附带，带独立后台工作进程 `Longe.Calendar.Worker.dll` 与私有目录（`bundled-ai.longe.rili-v1/private/`），遵守宿主 R-37 至 R-45。
2. 工作台首次打开后安静自动安装一次并默认接通工作台的 `longe.resource.read@1`、`longe.resource.write@1` 与 `longe.calendar.reminder@1`（宿主 R-35、R-44）；用户停用或卸载后绝不自动装回。
3. 随附包体（清单 + 内联单页 HTML）严格不超过 512 KiB；日历页面与 `Longe.Calendar.Worker` 保持零外部网络请求（`network` 为空）。「Vibe Coding 痕迹」涉及的 GitHub 查询仅由宿主在用户主动触发时通过本机 `gh` CLI 代为执行（R-8）。

## R-2 离线历法与岁时画景

1. 公历、农历（覆盖 2000–2050 精确编码）、干支历法（年柱以立春交节换年、月柱以十二节配五虎遁换月、日柱按六十甲子连续推算）、24 节气与 2026–2028 中国法定节假日及调休均在本机纯函数离线计算，使用本机自然日历日期，不依赖 UTC 截断或外部接口。
2. 24 节气与 9 个主要节日（元旦、春节/除夕、元宵、清明、端午、七夕、中秋、重阳、冬至）的画景均在本地 Canvas 渲染，完整适配浅色（青绿设色）与深色（霁蓝描金）双主题；同一天、同一主题、同一尺寸每次画出来都一样；题款所在的一侧留白，并遵守 `DESIGN.md` 排版令牌与 `prefers-reduced-motion`。

## R-3 每日日志、闪念与原子持久化

1. 每日日志按月分文件存于 `days/<YYYY-MM>.json`，索引存于 `index.json`，提醒存于 `reminders.json`，全部写入走临时文件 + 刷盘 + 原子换名；页面与工作进程单次往返严格不超过 64 KiB UTF-8 JSON，超长单日正文分段存取（单日上限 256 KiB）。
2. 每次写盘同步更新人可读文本 `journal.txt`、`reminders.txt` 与标准 `calendar.ics`，卸载后通过宿主 R-43 导出即可直接阅读与迁移。
3. 并发修改凭 `revision` 校验，过期写入以 `STALE` 拒绝，绝不静默覆盖。过期不等于冲突：当天内容没被别处改过时，页面换用新版本号重试；当天确已被改过时，草稿原样保留，说明写在保存按钮旁边，只有用户看到说明后再次保存才覆盖，此时按钮写作「覆盖保存」；切换日期触发的保存不算同意覆盖。
4. 未保存的草稿只在保存成功或用户点「放弃草稿」后才离开编辑区。记闪念、改提醒、后台刷新都不重填正在写的内容；切换日期先保存，没存下来就留在原来那天。关闭日历页面或重启 Longe 时，未保存的日志、闪念输入框与提醒表单内容暂存于本机临时草稿（不覆盖正式记录），重开回到有草稿的那一天并保持「有未保存草稿」状态，可保存或点「放弃草稿」退回正式版（D-127）。
5. 重复提醒按天完成：在某一天打勾只算那一天做完，之后照常提醒；在提醒总览里打勾才结束整条。单次提醒两处含义相同。

## R-4 日志接入记忆的双轨门禁

1. **手选直存（人工动作）**：仅允许当前活跃的随附日历页面在真实用户点击后请求宿主受信弹窗；宿主在弹窗展示摘录、日志日期、分类、密级与置顶选项，经用户显式点击「存入记忆」后才写入桌面统一记忆库，并按该日志的本地日期锚定相对时间词（不把日志正文塞入会话日志）。
2. **Agent 提炼（待确认队列）**：一键「请 Agent 提炼记忆」仅把选定日期范围的日志拼成工作台待发送草稿并展示给用户，绝不自动发送；模型归纳出的记忆只能经 `propose_memory` 落入 `PendingCandidate` 待确认队列，由人显式转正（严格守住 D-102 与记忆 R-2）。
3. **按需回查原文（`search_calendar_journal`）**：非无痕会话且工作台与日历的 `longe.resource.read@1` 接线有效时开放只读检索；结果置于 `<calendar_journal authoritative="false">` 非授权参考围栏内（单条 ≤ 1 KiB、总计 ≤ 8 KiB），不得作为 `save_memory` 轨道一的用户原话来源；冷复核与六辔冷读完全剥离。
4. **单日密级门禁**：单日日志默认 `public`，用户可对任意日期切换「仅本机（`secret`）」锁；检索与资源读取均强制按目标实际模型出域信任级别过滤，超水位日期确定性跳过，只返回跳过计数而不泄露标题或正文。切换「仅本机」立即生效，不等保存日志，也不改动日志正文；没存下来时开关保持原样。当天为「仅本机」时，存入记忆的密级由宿主强制为 `secret`，以盘上月文件为准，读不出时按「仅本机」处理。
5. **资源读写口径**：当天日志以日期为条目编号，正文只含用户写的日志；当天闪念另列为只读条目 `<日期>-moments`，外部不可写入。确认写入只改标题与正文，闪念、情绪、标签与「仅本机」锁不变。

## R-5 Agent 提议提醒的轻量确认与待收收件箱边界

1. `longe.calendar.reminder@1` 为 Longe 正式接口（登记于 `Admission.Interfaces`），对外提供 `proposeReminder`（写）与 `listUpcoming`（读）；`resolveReminder` 与 `recordMemoryLink` 仅接受宿主受信调用；`searchJournal` 仅供工作台按 R-4 §3 检索。
2. 沙箱页面不得绕过宿主直接伪造 `autoAccept=true`；仅宿主受信确认路径（`callerTrustedProxy=true`）允许将提醒直接置为 `active`，其余提议一律以 `status="pending"` 落入日历「待收提醒」收件箱。
3. 待收提醒收件箱上限 50 条，满 50 条时确定性拒绝（`INBOX_FULL`）不静默丢弃旧条；同一 `dedupeKey` 幂等返回既有条目；单回合模型至多提议 5 条提醒；无痕会话确定性禁用 `propose_calendar_reminder`。
4. 只有用户在工作台轻量确认卡点「放进日历」或在日历收件箱点「收下」后，提醒才转为 `active`；用户点「忽略」立即物理删除该待收项。停用、卸载日历或撤回 `longe.calendar.reminder@1` 接线后，在途与后续提议立即被拒。

## R-6 今日 Longe 足迹无痕隔离

1. 宿主 `/api/calendar/footprint` 只向活跃的随附日历页面开放，仅返回指定自然日内非无痕、非教程、非空白会话的标题/项目/时间元数据及当日新增正式记忆，绝不返回无痕会话或原始聊天记录。
2. 「生成今日草稿」完全在浏览器本地拼接文本并填入编辑区，零模型调用、零自动落盘。

## R-7 存储暂停保护

当宿主处于 `STORAGE_PAUSED` 时，日历工作进程的所有写操作（保存日志、记闪念、新建或确认提醒、保存人物分组配置）一律拒绝并返回 `STORAGE_PAUSED`，只读查看、检索、忽略待收提醒与导出照常可用；删除已生效的提醒属于写操作，同样拒绝。宿主侧的 Vibe Coding 缓存层在 `STORAGE_PAUSED` 时不写磁盘，仅以内存返回。

## R-8 Vibe Coding 痕迹采集、人物分组与缓存边界（D-138）

1. **宿主单责采集与零凭据接触**：所有 `gh` CLI 探测（`GET /api/calendar/vibe/status`）与当日流水账查询（`POST /api/calendar/vibe/query`）均由宿主进程执行，仅接受 `X-Longe-Client: ui` 且仅经宿主外壳向活跃的随附日历页面开放。宿主固定复用本机 `gh` 当前激活账号凭证，绝不读取、保存或输出任何 GitHub 令牌，不切换全局 `gh` 登录态，固定只查 `github.com`（不受 `GH_HOST` 影响），所有参数以 `ArgumentList` 传递、零 Shell 拼接；严禁后台静默轮询。
2. **双通道采集与去重口径**：按本机自然日（`YYYY-MM-DD` 与时区偏移）对每个待查 GitHub 账号独立并发采集（单次最多 20 个账号，超出时页面按人物分批；并发度 ≤ 3）：GraphQL `search(type: ISSUE)` 采集当日新建 Issue/PR、关闭 Issue、合并 PR 及活跃 PR 分支 commits，REST `search/commits` 补齐默认分支 commits（Issue/PR 每类上限 300 条，提交上限 1000 条，PR 分支最多扫描 500 个 PR、每个取最近 50 个提交；可能未列全时标注 `truncated`）。查 PR 分支提交时取「当日结束前创建、当日开始后更新过」的 PR，不能只取更新时间落在当日的 PR，否则次日再动过的 PR 会从历史日消失。PR 增删行数由 GitHub 现算，不得放进搜索查询（高产日会触及其 10 秒上限而整次 502），须另按每批 20 个补取；补取失败只警告行数偏少，不丢条目。Commits 按 `(repo, sha)` 去重并标识 `isMergeCommit`；同一 PR/Issue 当日多动作合并计 1 条并保留全部 `actions`。单个账号不存在、无权限或失败时仅标记该账号状态，不影响其他账号结果。
3. **人物分组配置持久化**：人物名称与 GitHub 账号映射存于 `Longe.Calendar.Worker` 私有目录 `vibe-config.json`（通过 `getVibeConfig`/`saveVibeConfig` 原子读写，受 `revision` 并发校验与 `STORAGE_PAUSED` 保护，换签保留）。上限 30 个人物、每人最多 10 个账号；GitHub 账号须匹配 `^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,38})$` 且跨人物忽略大小写唯一。未配置时默认使用本机 `gh` 当前激活账号。
4. **缓存、限流与数据隔离**：宿主按 `(date, login)` 提供 SingleFlight 并发去重与「内存 + 宿主私有磁盘目录」两级缓存（TTL 5 分钟；该日结束满 10 分钟后才取得的完整结果视为定稿，长期供离线回看，当日取得的半天数据次日不算历史；任一通道失败、限流或只返回部分数据时不写缓存，`forceRefresh=true` 强制重拉）。遭遇 GitHub 限流时返回显式警告与冷却重置时间，绝不将失败、限流或部分结果伪装成「当天 0 条记录」，页面也不得沿用另一日或另一人物的结果。流水账与缓存绝不自动写入每日日志，不混入 `journal.txt` 与 `search_calendar_journal`。
5. **外部链接白名单**：从流水账跳转 GitHub 详情由宿主 `POST /api/calendar/vibe/open`（经 `calendarOpenGithubUrl`）在系统默认浏览器中打开，严格校验 `https://github.com/...` 来源并要求真实用户点击，拒绝任意非 GitHub 或非 HTTPS 链接。
6. **双源路由、关窗缓存与去重（D-144 Q4，M19 #435、#441）**：日历同时支持本机 `gh` CLI 与跨应用只读接线 `ai.longe.github.activity@1`（`status`、`queryDailyActivity`）。每个待查账号在 `gh` 可用时优先使用 `gh`；`gh` 未安装、未登录或不可用而 GitHub 应用有该账号缓存时，降级采用 `ai.longe.github.activity@1` 返回的本地快照（附 `fetchedAt`，关窗亦可读且不后台拉网）并显式标注「只含已授权仓库」与「打开 GitHub 应用刷新」。双源同时返回数据时，Commits 按 `(host, repo, sha)` 去重、PR 与 Issue 按 `(host, repo, number)` 去重并合并同日动作；统计口径（自然日、每类上限 300/1000、`truncated` 与限流失败不伪装 0 条）保持一致；接线授权界面须写明「日历能看到私有仓的名称和标题」。

## R-9 托管周期提醒同步、提前天数倒推与来源单向真源（D-150）

1. **受控同步操作**：`longe.calendar.reminder@1` 新增 `syncManagedReminders`（写），严格要求 `callerTrustedProxy=true` 且具备宿主注入的 `callerIdentity`，拒绝任何沙箱页伪造或无有效接线的调用；单次同步上限 200 条、256 KiB，超出时整次拒绝，按 `callerIdentity` 严格隔离分区，不得修改或删除手动提醒、Agent 提醒及其他调用方的托管提醒。
2. **幂等对齐与历史勾选保留**：同一 `callerIdentity` 下以 `externalId` 精确对账：既有托管项更新标题、日期、时刻、备注、周期与提前天数并保留既有 `id` 与 `doneDates`；新增项以 `status="active"`、`managed=true` 写入；不再出现于本次同步清单的旧托管项立即移出生效提醒并重刷 `reminders.txt` 与 `calendar.ics`；无任何变化时不推进 `revision`。
3. **每季周期与提前天数倒推**：日历提醒重复规则新增 `quarterly`（每 3 个月，月末 29–31 日遇小月吸附至该月最后一天）及可选 `advanceDays`（0 至 30 天）；当 `advanceDays > 0` 时，判断目标日 `D` 是否命中以 `D + advanceDays` 是否匹配锚定日与重复周期为准，月历前端、工作进程、`.ics` 导出与宿主零拉起摘要四处口径完全一致。`.ics` 中带提前天数的每月、每季、每年提醒从当前周期附近起逐条写出日期，创建多年的提醒也始终含未来日期。
4. **单向真源**：日历工作进程拒绝通过 `deleteReminder` 或整条 `saveReminder` 删改 `managed=true` 的提醒（返回 `managed`），但允许通过 `completeOccurrence` 对某日单次实例打勾「本期已处理」；界面对托管提醒隐藏删除钮并提供「去账本」跳转入口。`STORAGE_PAUSED` 时 `syncManagedReminders` 一律拒绝。
