---
title: 工作台可替换模块
description: 模型配置和用量与额度可按接线由别的应用接替界面与配置；终端明确不开放接替，自带设置与密钥绝不交给接替应用。
category: Longe Host
order: 68
---

## 这条主线解决什么

随附的 Agent 工作台自己保留「模型配置」「用量与额度」「终端」三块，不拆成三款独立应用（D-71）。用户装上一款提供同一接口并在清单里标出接替的应用后，模型配置或用量与额度的界面与配置随即换成它；停用、卸载或进入修复时，工作台自动回到自带的那一块。

终端涉及口令、输出和命令输入，在所有者修订工作台 R-23 之前硬拒绝接替（`TERMINAL_TAKEOVER_FORBIDDEN`，见工作台待裁定 31）。

## 流转图

![待办的清单写着要用随记开放的接口；用户确认接线后，每次调用先核对能不能用，再交给随记的页面，答复回来时再核一次才交付。](assets/diagrams/host-wiring.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 声明模块接口 | 工作台与提供方 | 工作台声明提供并使用 `longe.workbench.models@1`、`longe.workbench.usage@1`、`longe.workbench.terminal@1`；提供方按需在 `provides` 与 `supersedes` 声明。 | 预检认出可替换模块。未标 `supersedes` 的应用安装后，工作台三块均不变。 | 终端 `supersedes` 在安装确认前硬拒绝（`TERMINAL_TAKEOVER_FORBIDDEN`），零目录、零记录、零回执。 |
| 2. 预检与接替确认 | 本机用户 | 在应用管理的安装预检查看「接替工作台的『模型配置』/『用量与额度』」以及当前被接替对象（工作台自带或先前的提供方），确认安装。 | 同意落盘并切换模块归属；若先前已有接替应用，新应用接替前者，前者保持已启用。 | 取消安装则零变化；提交时接替清单变化则返回 `TAKEOVER_CHANGED`。 |
| 3. 视图挂载与隔离 | Longe Host | 打开设置页对应标签时登记 `ViewRegistry` 的 `module` 视图（沙箱 `sandbox="allow-scripts"`，无宿主凭据与密钥）。 | 存活同时校验提供方代次、宿主工作台代次与接线同意；单应用活动视图配额上限为 8，全局上限 64。 | 自带设置与密钥原样保留，绝不交给接替应用（D-17）；超配额返 `UNAVAILABLE`。 |
| 4. 回退与手动切换 | 本机用户或宿主生命周期 | 手动换回工作台自带、换为另一款已装提供方，或接替应用停用、卸载、进入修复。 | 停用或修复保留同意并暂回自带（恢复后自动接回）；卸载作废同意并回到自带，不自动改接第三款。 | 在途调用与冷审立即取消，`longe.workbench.models@1` 变化后会话已选模型要求重选。 |

## 对应的规则

宿主语义包：T-98 至 T-100、F-21（S-85 至 S-89）、R-90 至 R-93、A-149 至 A-155；工作台语义包：R-64（R-8、R-23、R-33 中「只在受信界面」的条款保持不变）。

## 实现入口

形式化模型在 `formal/Formal/WorkbenchModules.lean`（19 条已审计定理、220 条穷举确定性向量）。宿主判定在 `sym:WorkbenchModules`、`sym:Admission`、`sym:WiringCenter`、`sym:ViewRegistry`；工作台重置在 `sym:AgentDesk`；管理与设置界面在 `web/wirings.js`、`web/settings.js`、`web/shell.js`。

## 三个正式接口

| 接口 | 模块 | 开放接替 | 边界 |
| --- | --- | --- | --- |
| `longe.workbench.models@1` | 模型配置 | 是 | 只读配置与面板元数据（`describeConfig`、`openPanel`）；不含密钥原文与跨应用模型调用接口 |
| `longe.workbench.usage@1` | 用量与额度 | 是 | 只读概览与面板元数据（`describeOverview`、`openPanel`）；不含账户凭据 |
| `longe.workbench.terminal@1` | 终端 | 否 | `supersedes` 或手动接线确认一律返回 `TERMINAL_TAKEOVER_FORBIDDEN` |

## 本批未覆盖（遵循 #135 与 D-71）

- 真正能代管密钥、代发请求的密钥代理（D-71 第五点，尚未排期）。
- 终端开放接替（待所有者修订工作台 R-23，工作台待裁定 31）。
- 跨应用模型调用接口（等 M8 写作应用动手时按真实需求定形，D-71 第四点）。
