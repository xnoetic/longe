# 工作台：裁定与待核实事项

[Q1–Q6](https://github.com/xnoetic/longe/issues/18) 已依据 [D-22 和 D-23](../decisions.md) 记录。三项跟进 DSH 的具体做法是当前实施基线，Longe 的授权收窄见 [R-5、R-8、R-9](03-rules.md)。

以下需要工程证据。缺少证据时保留阻断，不放宽对应规则。

1. 各目标系统能否在外部编辑与目录替换的竞争中保护原件。不能证明时拒绝原地更新，单独报告该项未通过。
2. 主干的服务撤销、回收与隔离是否满足 [W03](https://github.com/xnoetic/longe/issues/20)。M1 草稿分支和代码评审不能替代真实调用。
3. [W13](https://github.com/xnoetic/longe/issues/30) 实测前核实当时支持的模型、用量口径、三层额度和余额开关。常规验证不读取用户模型密钥。
