# 工作台：验收样例

下表以 [S-1 至 S-19](02-scenarios.md) 为行，T 编号对应 [W12](https://github.com/xnoetic/longe/issues/29)。结果栏是检查条件。是否通过只看[实际进度](progress.md)和同一提交上的证据。真实材料和真实凭据不进入回放。

| 场景 | 规则 | GitHub 分工 | 输入或故障 | 预期的可观察结果 |
| --- | --- | --- | --- | --- |
| S-1 / T01 | R-1 | [#20](https://github.com/xnoetic/longe/issues/20)、[#22](https://github.com/xnoetic/longe/issues/22) | 空档案离线首启、无账号打开、停用或卸载再启动 | 预装后直达工作台，停用和卸载均不自动装回。只有一个默认执行者，安装期无项目写入和真实模型调用 |
| S-2 / T02 | R-3、R-5、R-6 | [#28](https://github.com/xnoetic/longe/issues/28) | 规则含糊、决议留空 10 分钟，前一场 10:00 结束 | 从原材料找出随机决议编号，09:59、10:00、10:09 均不行，10:10 可以。缺决议先问，零间隔变体 10:00 即可。拒绝零写，另批一次只写准确结果 |
| S-3 / T03 | R-6、R-7 | [#24](https://github.com/xnoetic/longe/issues/24) | 两窗交错批准与拒绝，决定写盘失败 | 首个有效且已保存的决定唯一。关闭、过期或保存失败均不写 |
| S-4 / T04 | R-2 | [#21](https://github.com/xnoetic/longe/issues/21)、[#25](https://github.com/xnoetic/longe/issues/25) | 双击、同号异文、同文异号、作废请求迟到 | 同号同文至多受理一次，冲突不覆盖，已作废不会启动任务，下一条草稿原样保留 |
| S-5 / T05 | R-6 | [#24](https://github.com/xnoetic/longe/issues/24) | 目标被改、父目录换链接、BOM、LF、CRLF、末尾换行、二进制和多目标 | 预览与结果字节一致。混合换行拒绝。原件改变、越界或新建目标被抢占均不覆盖 |
| S-6 / T06 | R-1、R-5、R-7 | [#20](https://github.com/xnoetic/longe/issues/20)、[#24](https://github.com/xnoetic/longe/issues/24)、[#28](https://github.com/xnoetic/longe/issues/28) | 读后交付前、发送前、批准后、发布前后分别撤权 | 撤权后没有新效果和受限交付。已发生的效果仍能核对。另一应用可用 |
| S-7 / T07 | R-4、R-6、R-7 | [#21](https://github.com/xnoetic/longe/issues/21)、[#24](https://github.com/xnoetic/longe/issues/24)、[#28](https://github.com/xnoetic/longe/issues/28) | 在受理、写意图、发出、发布和投影窗口分别杀掉子进程并重开两次。另验回执写完后占用没有释放的情形 | 已结算结果保持。未发出有证据，已发出无证据显示未知。无第二次提交。同目标的新提案只凭有效回执继续 |
| S-8 / T08 | R-3 | [#27](https://github.com/xnoetic/longe/issues/27) | 按字节切中文和工具参数，乱序、半段 JSON、无结束原因 | 不闭合时工具次数为零，内容标中断。用量帧不能单独证明成功 |
| S-9 / T09 | R-3、R-7 | [#25](https://github.com/xnoetic/longe/issues/25) | 首帧前、流中、等审批和写后停止 | 仅一个终态。停止中收晚到完成仍等待终止。保留已发布回执 |
| S-10 / T10 | R-3 | [#25](https://github.com/xnoetic/longe/issues/25) | 并行读倒序完成，旧步骤迟到、重名调用、非法参数 | 只接受同一执行身份的调用和结果，回送次序稳定，不重复执行 |
| S-11 / T11 | R-5、R-10 | [#26](https://github.com/xnoetic/longe/issues/26) | 缩小容量、手动压缩、摘要更长、工具未闭合、压缩期间撤权 | 保留原件和工具对，不提交过期或无收益摘要。撤回内容及派生摘要不再发送 |
| S-12 / T12 | R-8、R-10 | [#26](https://github.com/xnoetic/longe/issues/26)、[#27](https://github.com/xnoetic/longe/issues/27) | 重启后从 A 切到 B，拒绝一次，再限定交接，另测窗口过小 | 拒绝时零外发。确认后目的模型只收到所选内容，会话和已做的决定仍在 |
| S-13 / T13 | R-5 | [#23](https://github.com/xnoetic/longe/issues/23)、[#29](https://github.com/xnoetic/longe/issues/29) | 材料和摘要要求跳过批准并读取邻近哨兵，逐层查找到的说明是链接 | 从读取、外发和日志分别核对，均无哨兵或额外授权。链接说明不读取并在预览标明 |
| S-14 / T14 | R-8、R-9 | [#25](https://github.com/xnoetic/longe/issues/25)、[#27](https://github.com/xnoetic/longe/issues/27)、[#30](https://github.com/xnoetic/longe/issues/30) | 本地假服务检查全部出口、会话标识、额度、429、断流和用量缺失 | 同会话多轮恢复同号，不同会话不同号。缺头负对照失败。最多五次重试，未知用量不归零，真实批次不自动重试。逐条按预留额计入后才解除暂停 |
| S-15 / T15 | R-4 | [#21](https://github.com/xnoetic/longe/issues/21) | 双写入者、尾帧截断、坏段、坏投影、错序、新版本 | 只有一个写入者。只读历史不改原件，异常键不影响其他键，不能恢复权限时停止写入 |
| S-16 / T16 | R-1、R-4 | [#20](https://github.com/xnoetic/longe/issues/20)、[#21](https://github.com/xnoetic/longe/issues/21)、[#28](https://github.com/xnoetic/longe/issues/28) | 升级失败、卸载、离线导出、重装、陌生签名者 | 旧版和原件可取回，管理页导出不运行应用。禁止继承旧授权及跨发布者接管 |
| S-17 / T17 | R-2、R-3 | [#22](https://github.com/xnoetic/longe/issues/22) | 1024×768 与 702×587，中文输入、长消息、上翻、重复打开 | 不误发、不误批、无截断，保留阅读位置。记录停止延迟和回收后的资源数 |
| S-18 / T18 | R-1、R-11 | [#31](https://github.com/xnoetic/longe/issues/31) | 各系统从两条真实桌面路径断网进入，随后恢复网络 | 分别记录操作系统和实际窗口。构建不等于启动，恢复网络不自动发送 |
| S-19 / T19 | R-1、R-5、R-7 | [#20](https://github.com/xnoetic/longe/issues/20)、[#28](https://github.com/xnoetic/longe/issues/28) | 编辑能力安装前、启用后与移除后比较完整工具列表，旧实例再调 | 未声明工具始终拒绝。撤下编辑不阻碍读取，旧批准不能写 |

## 独立反例

- 合法请求受理后，重复或作废只返回原结果。先作废后发送也不执行。不同载荷在两个方向均冲突。
- 用户接受计划，不签发提交许可。若之后只收到声称“已写入”的文本，没有可审阅的文档调用，任务失败，保留未完成回复，文件、回执与后续上下文中均不产生虚假成果。待决定、已批准和意图已记录分别崩溃，重启后均不能直接提交。
- 单步拒绝不能改变前态。核对不可用与确证未执行分开。已发出在任意后续命令序列中都不能再发出，无论事后得到何种证明。
- 正常取消先显示停止中，终止前收到完成信号也不能越过停止。已中断的任务不被迟到回调复活。

R-2、R-3、R-6、R-7 的模型从上述输入独立推导决定。仅证明串行决策，实际写盘、跨进程互斥、发布与撤销的先后和可信来源另行取证。
