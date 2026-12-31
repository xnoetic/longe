---
title: 经差异确认由 Agent 修改笔记与书稿
description: 写入授权与只读授权严格分离；Agent 提议改动时宿主直接读取改前原文并绘制差异卡，全部四档访问模式均须用户逐次点击接受，凭一次性回执原子落盘并单调记录段落来源。
category: 拾页笔记
order: 82
---

## 这条主线解决什么

用户希望让 Agent 整理笔记、把书稿排成灯下格式或按要求补写加注，但绝不接受 Agent 静默改写已有内容、凭只读授权越权写回，或在最宽的访问模式下绕过审阅。

Longe 为外部资源写入单设正式接口 `longe.resource.write@1`（操作 `propose` 与 `apply`），只允许修改已有条目和新增条目、禁止删除，且把「读」「写」授权彻底拆开。每次写入先由宿主核对改前原文并呈现差异卡，用户点接受并复核代次与摘要后才凭一次性回执原子落盘。

## 流转图

![差异写入主线：Agent 持有独立写入授权后提议修改，宿主直接读改前原文并把同卷多处修改合成一张差异卡，全部四档访问模式均须用户点接受，凭一次性回执原子落盘并单调更新段落来源标记。](assets/diagrams/shiye-diff-write.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 单独授出写入授权 | 本机用户 | 在工作台经宿主受信界面为指定容器申请写入授权，绑定会话、应用身份、代次、容器与执行者。 | 该会话内的指定执行者获得对这一容器发起写入提议的资格；只读授权不自动拥有写入权。 | 停用再启用推进应用代次、卸载重装或撤回授权均使写入授权立即作废；存储暂停（`STORAGE_PAUSED`）下仍可随时撤回。 |
| 2. 提议修改与合卡 | Agent 与提供方 | Agent 携带读到时的旧内容摘要调用 `propose_resource_write`；宿主转调提供方 `propose` 核对条目与摘要。 | `propose` 只校验不落盘；同一回合内针对书稿同一卷的多处修改自动合成一张待决差异卡，单条上限 64 KiB、单轮最多挂 10 张待决卡。 | 删除操作、跨容器、跨执行者、无写入授权、旧摘要不符或超上限一律拒收，不展示差异卡。 |
| 3. 绘制受信差异卡 | Longe 宿主 | 宿主直接向提供方读取真实的改前原文（不信任 Agent 自报原文），在受信界面绘制差异卡，列出提供方与发布者、容器与条目的稳定编号、改前改后与字数变化。 | 全部四档访问模式（含「完全访问」）均停下等待用户逐次点击决定；改动超过一半时先展字数变化与改后全文，差异可展开。 | 沙箱页面不能直接经 `window.Longe.call` 调用 `longe.resource.write@1`，Agent、应用页与执行者均不能替用户点接受。 |
| 4. 接受复核与原子落盘 | 本机用户与提供方 | 用户点击「接受并写入」；宿主二次核对授权仍在、代次未变、旧摘要仍匹配，且用户查看期间卡片未并入新修改，随后签发一次性回执调用 `apply`。 | 提供方在同一步比对旧摘要、以临时文件 `fsync` 原子换名落盘并返回新摘要；书稿段落来源按 `human < model_edited < model` 单调演进，永不退回人写。 | 用户拒绝后原文逐字不变且拒绝正文不留在提供方。确认期间内容被别处改动则本次作废，提示 Agent 重读。 |
| 5. 结果不明核对与防伪 | Longe 宿主与工作台 | 落盘完毕后把提议者、目标条目、摘要与用户决定写入会话轨迹；若中途超时或工作进程退出则报结果不明。 | 结果不明时先向提供方只读核对最新摘要，如实告知当前是旧文、新文还是已漂移，绝不自动重试。 | 模型在回复正文口头宣称「我已经改好了」但没有已接受差异卡时，界面绝不显示已修改状态。 |

## 对应的规则

拾页 R-14、R-15 约束写入侧资源接口、独立写入授权、差异卡绘制、一次性回执落盘与结果不明核对；拾页 R-17、R-18 约束书稿三态段落来源单调演化与同卷多处修改合单张差异卡；工作台 R-60 约束工作台写入工具边界与四档全确认。

## 实现入口

形式化模型在 `formal/Formal/ResourceWrite.lean` 与 `formal/Formal/ManuscriptProvenance.lean`，已证明只读授权永不换得写入（`sym:readOnly_never_valid_write_grant`）、未接受差异永不落盘（`sym:unaccepted_diff_never_commits`）、完全访问仍须用户接受（`sym:full_mode_still_requires_user_accept`）、一次性回执不可复用（`sym:spent_receipt_never_commits`）、口头宣称无已接受差异绝不判已修改（`sym:model_claim_without_applied_diff_never_modified`），以及同卷合单卡（`sym:same_volume_in_turn_merges_into_single_card`）和段落来源永不退回人写（`sym:trace_monotonic_no_return_to_human`）。

宿主资源写桥在 `sym:HostResourceBridge` 与 `sym:ApplicationCenter`；工作台写入管理与差异卡界面在 `runtime/workbench/Longe.Agent/ResourceWrite.cs` 与 `web/authority.js`；拾页落盘与来源计算在 `runtime/app-worker/Longe.Shiye.Worker/ShiyeStore.cs` 与 `ShiyeStore.Manuscripts.cs`。

## 来源标记为什么单调不退回

书稿每一段都带稳定编号与三态来源标记：`human`（人写）、`model`（模型写）、`model_edited`（模型写，经人修改）。只要某段由模型写出或经接受差异由模型改动，后续无论用户怎么改字、拆段还是并段，来源标记只在 `model` 与 `model_edited` 之间迁移，永远不会退回 `human`，发布到灯下时宿主才能如实汇总模型写作比例。
