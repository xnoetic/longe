---
title: 书稿试排、受信确认与发布到灯下
description: 书稿经 Host 按文件代发试排并通过排版技能差异卡改至无误后，只能在宿主通用对外发布受信界面由用户勾选须知确认发布，留存本地回执并按结果不明先查再续。
category: Longe Host
order: 83
---

## 这条主线解决什么

在拾页把笔记整理成书稿并请 Agent 排好版后，读者需要把书稿发到灯下的指定分组。这条链路横跨四条硬边界：后台工作进程绝不直接联网；清单标为「要确认」的写路径不能走普通 `window.Longe.request`；只有用户在受信界面点下确认才能发布，Agent 永远没有发布工具；网络中断时必须先查远端真实状态，绝不静默重发制造重复版本。

## 流转图

![书稿发布主线：在拾页整理成书稿后，先登录远端账户槽位并同意本稿试排，宿主按文件代发试排并通过排版技能差异卡改至通过，最后由用户在通用对外发布受信界面勾选须知确认发布，留存本地回执并支持结果不明先查再续。](assets/diagrams/host-publish.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 整理书稿与登录 | 本机用户 | 在拾页新建书稿或从笔记本深拷贝整理成书稿；未登录时点击试排或「发布到灯下」，由宿主拉起系统浏览器完成 OAuth2 + PKCE 临时回环登录。用户也可以到「设置 → 账户 → 切换账户」选择本机记住的账户，或添加另一个账户。切换成功后按当前账户重新核对试排同意。 | 打开与编辑书稿全程零联网、零自动模型任务；主刷新令牌按 `(本机用户档案, issuer, clientId)` 存进安全存储，仅在宿主内换取受众锁定的短效访问令牌。 | 取消登录、5 分钟超时或远端拒绝立即关闭临时端口并保留书稿原样；未登录时照常写作保存，仅阻断试排与发布。 |
| 2. 按文件代发试排与排版修正 | 拾页工作进程、宿主与 Agent | 首次试排在受信界面为当前 `(书稿, 目的地, 账户)` 同意一次；工作进程把待试排内容写成私有目录临时文件，宿主核对路径与 SHA-256 摘要后按卷代发 `/open/v1/format` 与 `/open/v1/works/check` 并立即删临时文件。 | 拾页保存逐卷问题与白名单清洗后的只读预览；用户可在工作台经 `/` 选用随附「灯下排版」技能，由 Agent 提差异卡修正并复试（单轮最多 20 次）至通过。 | 越界路径、软硬链接或摘要不符一律拒收且零请求发出。书稿改任一字立即标旧试排「不是这一稿的」。收回试排同意或撤回写入授权立刻中止剩余分卷。 |
| 3. 通用对外发布受信确认 | Longe 宿主与本机用户 | 用户在拾页点「发布到灯下」；宿主经私有目录文件核对摘要与 1 MiB 上限，实时拉取可选分组，弹出通用发布确认界面展示书名、署名、卷数字数、模型写作占比与清单原样 `confirmNotice`。 | 用户勾选发布须知并点击确认，宿主签发绑定 `(应用, 书稿, 目的地, 账户, 动作, 摘要, 分组, 须知摘要)` 的一次性确认票据。 | 试排未过或非当前稿禁用发布；普通 `window.Longe.request` 命中 `requiresConfirmation` 路径硬拒 `NETWORK_CONFIRMATION_REQUIRED`；Agent 无任何发布工具。确认界面开着期间改任一字立即作废（`PUBLISH_DRAFT_CHANGED`）且零出站请求。 |
| 4. 两步提交上架与结果不明对账 | Longe 宿主 | 在发出第一个写请求前先落盘记为结果不明，随后携同一摘要与分组依次完成提交建版与请求上架；仅在得到明确结果时清除不明记录。 | 同一摘要重复提交幂等不生重版；成功后在拾页本地保存回执（远端编号、版本、状态、分组、地址 `/w/<id>`）并更新 `lastPublished`，工作台轨迹不另记回执。 | 断网、超时、5xx 或宿主退出记 `PUBLISH_OUTCOME_UNKNOWN`，严禁自动重发；之后须由同一账户先点「查询远端状态」只读对账，再决定仅补办上架、收尾或重新确认。 |
| 5. 发布后改稿、改分组与撤回 | 本机用户与宿主 | 发布后继续编辑书稿；按需点击「刷新状态」；需要改分组或撤回时在拾页发起独立受信确认。 | 发布后改稿在回执旁醒目标明「发布的不是当前稿」；改分组仅对已上架书稿开放，撤回确认明示「已经被读到的收不回」。 | 打开书稿只读本地回执，绝不自动联网；待审版本须先撤回审核才能发新版。 |

## 对应的规则

宿主 R-82 至 R-86 规定远端账户槽位与受众隔离，R-94 规定按文件代发试排与五道门禁，R-95 至 R-97 规定清单「要确认」路径、通用对外发布受信确认、一次性消费与结果不明对账。拾页 R-16、R-21 至 R-24 规定书稿容器、试排预览清洗与本地回执。工作台 R-65、R-66 与技能库 R-8 规定试排工具双门禁、随附「灯下排版」技能红线及 Agent 绝无发布能力。

## 实现入口

形式化模型在 `formal/Formal/ManuscriptTypeset.lean`、`formal/Formal/ExternalPublish.lean`、`formal/Formal/Admission.lean` 与 `formal/Formal/AppNetwork.lean`，已证明普通请求恒不可触发要确认路径（`sym:ordinary_request_never_sends_confirmed`）、Agent 工具与试排同意恒不可发布（`sym:agent_tool_never_sends`、`sym:typeset_consent_never_sends_confirmed`）、未勾须知或开窗改字零发出（`sym:unchecked_notice_never_sends`、`sym:edit_while_open_invalidates_confirmation`）、结果不明阻塞全部写操作直到只读对账完成（`sym:unknown_outcome_blocks_all_sends`、`sym:query_remote_is_readonly_and_settles`）。

宿主实现在 `sym:ManuscriptTypesetPolicy`、`sym:ApplicationCenter.TypesetManuscriptAsync`、`sym:ExternalPublishPolicy`、`sym:ApplicationCenter`（`host/Longe.Core/ExternalPublishCenter.cs`）与 `sym:AppNetworkPolicy`；拾页工作进程在 `runtime/app-worker/Longe.Shiye.Worker/ShiyeStore.Manuscripts.cs`；随附技能在 `runtime/reuse/src/Longe.Skill.Worker`。

## 为什么 Agent 绝不能替人发布

发到远端分组的内容别人立刻看得到，撤回也收不回已经被读到的部分。因此 Longe 把「能修改书稿」「能反复试排」和「能对外发布」拆成三道完全隔离的边界：

- 写入授权只允许 Agent 提议差异卡，逐次由人点接受；
- 试排同意严格标记为 `typeset_only`，只允许把书稿交给检查接口看格式问题，不能触发任何发布写路径；
- 清单里的 `requiresConfirmation` 规则由宿主在建连前硬拦截，且升级时删减规则会被判定为联网变宽并停在重确认。
