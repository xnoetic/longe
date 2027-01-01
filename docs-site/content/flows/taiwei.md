---
title: 外部 Git 盯盘、动脑时段与太微三官督办
description: 太微随附但不自动安装，启用后按三官独立身份与办验分离运行，结合半小时无路径外部 Git 盯盘和受信批准的每日只读动脑时段。
category: Longe Host
order: 87
---

## 这条主线解决什么

日常开发与写作经常在 Longe 外面改代码，或改完忘记验证、评审、试排与复核。太微作为随附但不自动安装的督办应用，平时只按纯规则零费用运行，把零散事务整理为每日简报与呈报；需要动脑归纳时，严格收束在用户批好的每日一两次只读时段和额度内执行。

## 流转图

![太微三官治理与外部 Git 盯盘主线：太微随附但不自动安装，启用后按三官独立身份分权与办验分离，结合半小时无路径外部 Git 盯盘与受信批准的每日只读动脑时段运行。](assets/diagrams/host-taiwei.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 按需手动安装太微 | 本机用户 | 在应用管理「随附应用」手动安装并启用 `ai.longe.taiwei`，逐种确认其声明的事件订阅。 | 未安装启用前 Longe 界面与行为零变化；安装后 0 条默认接线，开发 4 条与写作 3 条职掌存入私有目录。 | 升级不覆盖用户改过的职掌开关与时限；停用或卸载立即停叫官署并作废未办呈报。 |
| 2. 三官分权与办验分离 | 本机用户与宿主 | 在「设置 → 太微治理」分别为天官冢宰、冬官司空、秋官司寇授权与撤权，并配置首版允许的两项预批。 | 天官获权后可与 Longe Agent 并存为工作台可选执行者；冬官办、秋官验，禁止自验，销账归用户。 | 太微页无权修改官署权限；高危七类动作预批硬拒 `PREAPPROVAL_FORBIDDEN`；污点轮只能呈报。 |
| 3. 外部 Git 半小时无路径盯盘 | Longe 宿主 | 在受信页勾选关注的本机项目，宿主运行期间每 30 分钟核查其工作树与本地新提交。 | 排除远端拉下的他人提交，仅统计改动件数与指纹哈希，以 `external_git` 注入 `project.files_changed`。 | 未勾选项目绝不扫描；磁盘账本与事件信封中绝不保存任何文件路径或正文。 |
| 4. 平时纯规则督办与动脑时段 | 太微工作进程与宿主 | 平时按纯规则零模型请求产出每日简报与呈报；用户按需在受信页批准每日 1 至 2 次动脑时段、模型与额度。 | 仅在时段内以只读身份执行整理排序、修改方案或预批冷复核，额度用尽即停。 | 未开时段、非时段内或额度耗尽硬拒 `THINKING_WINDOW_CLOSED`，绝不自动续跑或偷花钱。 |
| 5. 停用卸载与跨重启收敛 | 本机用户与宿主 | 桌面重开后补呈错过项；若停用或卸载太微，宿主清零未办呈报并撤销工作台天官入口。 | 停用或卸载后太微零唤醒、零模型调用，宿主任务看板与「等你拍板」清单照常使用。 | 重新启用时重新按现态快照接续，不自动恢复已撤回的官署授权与动脑时段。 |

## 对应的规则

宿主 R-44 例外与 R-102（D-122，#376）规定了太微的治理边界。太微随附但不自动安装，按三官独立身份与办验分离运行，严禁预批高危动作且限制污点轮。外部 Git 半小时无路径计数盯盘与每日只读动脑时段预算均由宿主受信页控制。

## 实现入口

形式化模型在 `formal/Formal/TaiweiGovernance.lean`。已证明官署禁止自验（`sym:office_cannot_verify_own_work`），销账仅归用户（`sym:only_user_can_close_out`），高危七类永不预批（`sym:high_risk_never_preapproved`），污点轮永不直接执行（`sym:tainted_round_never_executes_directly`）。另证非动脑时段零调用（`sym:outside_thinking_window_zero_model_calls`），预算耗尽即停（`sym:thinking_budget_exhausted_stops`），未勾选项目不扫描（`sym:unselected_project_never_scanned`），随附不自动安装（`sym:taiwei_bundled_never_auto_installs`），停用卸载零唤醒清呈报（`sym:disabled_taiwei_wakes_zero_and_voids_proposals`）。

宿主治理底座与路由在 `sym:TaiweiGovernanceDecisions`、`sym:TaiweiGovernanceCenter`（`host/Longe.Core/TaiweiGovernanceCenter.cs`）与 `sym:TaiweiRoutes`（`host/Longe.Host/TaiweiRoutes.cs`）；太微工作进程与界面在 `runtime/app-worker/Longe.Taiwei.Worker/` 与 `apps/taiwei/`。
