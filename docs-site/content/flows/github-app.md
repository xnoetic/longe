---
title: 白瓷 GitHub 应用、设备流账户与生态接线
description: 在不引入本地代理和客户端密钥的前提下，通过宿主内置 GitHub 提供方与 RFC 8628 设备流驱动柔雕白瓷 GitHub 随附应用，贯通零网络分区缓存、分级确认写通道、日历双源去重与工作台密级水位门。
category: Longe Host
order: 85
---

## 这条主线解决什么

用户希望在桌面案头上直接审阅跨仓 PR、查看 Issue 与每日 GitHub 活动，同时把 PR 材料交给工作台 Agent 辅助审查、把开发活动收进日历，又不必在应用里粘贴 Personal Access Token、不把私有仓库正文散落到磁盘、也不把破坏性写操作或合并权限静默放给页面或 Agent。

## 流转图

![白瓷 GitHub 应用、设备流账户与生态接线主线：宿主内置 GitHub 提供方经 RFC 8628 设备流完成单账户登录与零密钥轮换，只读 GraphQL 与受控条件请求经清洗白名单驱动柔雕白瓷界面与零网络分区缓存（私有仓正文不落盘、退登原子擦除），写操作经封闭七动作通道分级确认并防丢恢复，同时贯通日历双源去重共存与工作台密级水位门。](assets/diagrams/host-github-app.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 随附安装与设备流登录 | 宿主与用户 | 随附官方签名包 `ai.longe.github` 声明内置 `github` 提供方与官方 `clientId`（`Iv23liZtvDgGwAjyKjFC`）；用户点击连接后，宿主发起 RFC 8628 设备流并在受信弹窗展示一次性 `user_code` 与校验地址。 | 用户完成浏览器确认后，宿主以 `ghu_` 驻留内存、单次轮换的 `ghr_` 写入系统钥匙串，应用页与日志全程零令牌；若显式清空官方 `clientId` 配置则返回 `GITHUB_APP_UNCONFIGURED`。 | 遇 `slow_down` 自动按新间隔退避；`expired_token` 或取消立即清理待决登录态；网络失联保留本地登录态提示重试，只有明确撤权或旧 `ghr_` 失效才标需重登。 |
| 2. 只读拉取、条件请求与清洗渲染 | 宿主与白瓷 GitHub 应用 | 列表、审阅与活动视图通过宿主代理发送预置 `queryId` 的只读 GraphQL 与受控 `If-None-Match` 条件请求，正文经 GitHub 专用 DOMParser 白名单清洗后渲染。 | 命中 `304 Not Modified` 不扣主额度并复用缓存；分页 `Link` 与限流响应头按白名单透传；恶意 `<script>`、事件属性、`svg`/`iframe`/`form` 与外链追踪图零执行零出网。 | `mutation`、多操作文档、片段或非法变量在出网前即以 `GRAPHQL_MUTATION_FORBIDDEN` 或 `GRAPHQL_QUERY_UNDECLARED` 拦截；页面直接写 REST 同样被拒；`403`/`404` 自动清掉对应仓库旧缓存。 |
| 3. 零网络分区缓存与退登擦除 | 宿主与 `Longe.GitHub.Worker` | 宿主注入按 `(档案, issuer, clientId, 数字主标识)` 派生的不透明 32 位十六进制分区键，零网络工作进程分别持久化收件箱元数据、草稿与活动快照。 | 仅 `visibility == "public"` 仓库允许缓存正文、评论与 Diff；私有、`internal` 与未知仓库只存元数据并自动清掉曾公开时的旧正文；未发送草稿按分区独立保留抗刷新。 | 退登或撤权前提示未发草稿数；擦除先落盘 `.erasing` 标记使读请求以 `GITHUB_CACHE_ERASING` 失败关闭，再物理删目录，崩溃重启自动扫尾且绝不误伤其他账号。 |
| 4. 封闭七动作通道与防丢恢复 | 宿主、应用与工作台 | 所有写入收口到七种结构化动作（`comment`、`reviewComment`、`createIssue`、`setIssueState`、`addLabels`、`removeLabel`、`submitReview`），绝不含 `merge`/`push`/`delete`。 | 第 1 级本人在单号应用内明示点击直发；第 2 级（正式 PR 评审、关他人 Issue、关 PR、多号切写及全部 Agent 提议）须经宿主绑定账户、摘要与 `headSha` 的一次性弹窗确认。 | `headSha` 漂移或重放票据以 `GITHUB_CONFIRMATION_INVALID` 拒发；明确的拒绝照实报错，遇超时或 `5xx` 才落盘 `unknownOutcome` 零自动重发，重启后提供单次只读核对，查不到仅提示「没有查到，可能仍会出现」。 |
| 5. 日历双源共存与工作台密级水位门 | 日历、工作台与宿主 | 日历在无 `gh` 时直接读取 GitHub 应用关窗活动缓存，有 `gh` 时优先 `gh` 并按 `(host, repo, sha)` 与 `(host, repo, kind, number)` 去重；审 PR 交材料使用 `longe://github/<owner>/<repo>/(pull|issues)/<n>`。 | 交工作台材料前由宿主现查仓库可见性定密级，页面只能往上调；每张卡是正文或一个文件，最多 1,500 字。Agent 在会话里检索仓库和提议写操作还没有接通（#441）。 | 未合并 PR 仅展示低调「交给 Agent」提示，用户点击后才按需探测本机 `gh` 并生成含 `--match-head-commit`（绝不含 `--admin`）的预填指令，异号时明确写明两个 `@login`。 |

## 对应的规则

宿主 R-112 至 R-116 规定内置 GitHub 提供方与 RFC 8628 设备流、零密钥轮换与诚实退登、只读 GraphQL 与受控条件请求、封闭七动作通道分级确认与 `unknownOutcome` 恢复，以及不透明账户分区擦除与 `github` 指针归属绑定；白瓷 GitHub 应用 R-1 至 R-12 规定收件箱、专注审阅、专用清洗白名单、私有仓正文不落盘与多号活动流；日历 R-8 规定 `ai.longe.github.activity@1` 无 `gh` 降级与双源去重；工作台 R-77 规定公私仓现查密级水位门、Agent 写提议确认与低调合并提示。全部八项关键取舍记于 [D-144](../../semantics/decisions.md)。

## 实现入口

形式化模型在 `formal/Formal/GitHubApp.lean`，围绕内置提供方官方绑定、设备流单账户与失联保留、只读 GraphQL 拒绝集合、分级确认与 `headSha` 漂移作废、私有仓正文不落盘、退登擦除标记隔离、日历双源去重及工作台密级水位门证完 48 条定理（如 `sym:non_official_app_cannot_use_builtin_github`、`sym:graphql_never_admits_mutation_or_subscription`、`sym:private_internal_unknown_body_never_persisted`、`sym:pending_erase_blocks_all_reads`、`sym:agent_action_always_requires_confirmation` 与 `sym:page_cannot_downgrade_host_sensitivity`，仅依赖标准公理，零 `sorry`），并产出 103 条回放向量在 `formal/dotnet/Formal.Replay.Tests/GitHubAppFormalVectorTests.cs` 逐条对拍。

宿主侧实现在 `sym:GitHubAppPolicy`、`sym:ApplicationCenter.ExecuteGitHubPageActionAsync`、`sym:ApplicationCenter.ConfirmGitHubActionAsync`、`sym:ApplicationCenter.ReconcileGitHubActionAsync`、`sym:ApplicationCenter.PrepareGitHubMaterialAsync`、`sym:ApplicationCenter.CheckGitHubMergeGhAsync` 与 `sym:CalendarVibeService`；零网络缓存工作进程在 `runtime/app-worker/Longe.GitHub.Worker/GitHubCacheStore.cs`；应用界面与清洗白名单在 `apps/github/` 与 `web/fragment-sanitizer.js`；双端指针协议在 `sym:ReferenceRegistry`、`sym:ReferenceParser` 与 `web/references.js`。

## 为什么不在应用内直连或复用 `gh` 令牌

如果让页面持有访问令牌或自己直连 GitHub，任何一次 Markdown 渲染漏洞或失控脚本都能把私钥与私有仓代码带走；而如果静默复用系统里另一套 `gh` 凭据，不仅跨应用越权，还会在本机多账号并存时把工作号与个人号混在一起。把设备流凭据、只读 GraphQL 白名单、私有仓密级现查与分级写确认收口到宿主，再把离线快照交给零网络独立工作进程分区保管，既保留柔雕白瓷应用的流畅体验，也守住了「页面零令牌、私有正文不落盘、写操作人拍板」三条红线。
