# 工作台：裁定与待核实事项

[Q1–Q6](https://github.com/xnoetic/longe/issues/18) 已依据 [D-22 和 D-23](../decisions.md) 记录。三项跟进 DSH 的具体做法是当前实施基线，Longe 的授权收窄见 [R-5、R-8、R-9](03-rules.md)。

以下需要工程证据。缺少证据时保留阻断，不放宽对应规则。

1. 各目标系统能否在外部编辑与目录替换的竞争中保护原件。不能证明时拒绝原地更新，单独报告该项未通过。
2. 主干的服务撤销、回收与隔离是否满足 [W03](https://github.com/xnoetic/longe/issues/20)。M1 草稿分支和代码评审不能替代真实调用。2026-12-13 已在主干取得 macOS arm64 上的真实调用证据。[服务通道测试](../../tests/Longe.Host.Tests/ServiceChannelTests.cs)核对代次、声明的服务版本和试装副本拿不到服务实例。[入口用例](../../tests/browser/entry.test.mjs)核对旧代次的写入被拒绝，另一应用照常保存。[工作台用例](../../tests/browser/workbench.test.mjs)核对停用再启用后，迟到的批准不能发布。Linux 和 Windows 没有实跑，这两个系统上的结论留给 [W14](https://github.com/xnoetic/longe/issues/31)。
3. [W13](https://github.com/xnoetic/longe/issues/30) 实测前核实当时支持的模型、用量口径、三层额度和余额开关。常规验证不读取用户模型密钥。

以下需要所有者裁定。裁定前保持现有上限，不在代码里自行放宽。

4. [D-26](../decisions.md) 按预留额结案只解除暂停。这次请求仍占用所在阶段的作业和请求名额，也不算该阶段通过。校准 A 和校准 B 各只有一个作业名额，任务验收要四个已结算的作业才能进入回归。[W13](https://github.com/xnoetic/longe/issues/30) 的某一阶段有请求没拿到最终用量时，候选为不许重做并换一份计量记录从头验收、允许重做一次且另算名额、允许重做且不另算名额。换记录会丢掉已通过阶段的证据。另算名额会突破 18 个作业的总上限。不另算名额时，18 个作业和 90 次请求的上限不再覆盖失败的那一次。
