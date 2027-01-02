---
title: 个人远程守护进程与直连工作台
description: 在不引入云账号和中继的前提下，由主机独立端口直连自己的工作台，保持回环隔离、防主机掉包、设备档位上限、绑定摘要逐次审批与无头 Linux 常驻。
category: Longe Host
order: 84
---

## 这条主线解决什么

用户在一台常开的工作站、家用主机或无桌面 Linux 服务器上运行 Longe，希望用随身笔记本客户端或手机浏览器在局域网、VPN 或自有公信 HTTPS 域名下直接查看进度、发送指令与审批修改，同时不把本机 `127.0.0.1:17310` 暴露到网络，也不开放本机终端、模型密钥读取、应用安装或设备管理接口。

## 流转图

![个人远程守护与直连工作台主线：无头或桌面主机在独立端口开启守护进程后，经 256-bit P-256 一次性握手配对并钉扎主机公钥指纹，远端按角色和设备上限在三游标断线续流下查看与操作工作台，写入与命令经绑定摘要单次审批落入双账本，支持改地址免重配、即时吊销与失窃重置。](assets/diagrams/host-remote-daemon.svg)

## 步骤

| 步骤 | 谁 | 输入与动作 | 结果 | 失败与恢复 |
| --- | --- | --- | --- | --- |
| 1. 无头准备与开启独立端口 | 主机主人（本机界面或 CLI） | 在无桌面 Linux 上用 `longe daemon init` 初始化 `vault-v1/` 信封密库，用 `longe project add` 授权项目、用不回显标准输入录入模型密钥；随后通过本机界面或交互确认的 `longe daemon enable` 开启独立远程端口（默认 `17311`）。 | 宿主继续把 `127.0.0.1:17310` 锁在回环；独立端口只挂载封闭的 `/remote/v1/*` 协议与最小浏览器静态壳，命令沙箱对密库、主密钥与 `cli-admin.key` 拒读。 | 默认关闭；`0.0.0.0` 监听未填广播地址、`behindTlsProxy` 绑定非回环或密钥文件权限过宽一律拒绝开启。 |
| 2. 256-bit 一次性配对与身份钉扎 | 主机与随身客户端 / 浏览器 | 主机生成 10 分钟单次配对码与链接（`#pair=` 片段）。客户端（路径 A）或浏览器（路径 B 公信 HTTPS / 路径 C 自签）先送 `helloMac` 与临时 ECDH 公钥，验证 `hostPub` 指纹与主机签名后生成设备 P-256 私钥完成 `pair/finish`。 | 客户端将私钥存入设备安全存储并在 `known-hosts-v1.json` 钉扎 `hfp`；浏览器立即擦除 URL 片段、以 `extractable: false` 存入 IndexedDB，15 分钟会话令牌仅驻留内存。 | `?pair=` 查询参数一律返回 `400 PAIR_QUERY_FORBIDDEN`；证书指纹或 `hostSig` 不符立刻以 `HOST_IDENTITY_MISMATCH` 硬阻断且不发设备签名。 |
| 3. 查看、操作与三游标断线续流 | 远端 `viewer` 或 `operator` | 凭 P-256 挑战-应答换取短期内存令牌，列出允许项目下的可见会话并建立 WebSocket（`/remote/v1/stream`，兼容 HTTP/1.1 与 HTTP/2）或自动切 HTTPS 分块流（`/remote/v1/events`）。 | `viewer` 纯读不落账也不触发模型；`operator` 建会话、发消息、插话或停止，断网不停任务，重连按 `(committedSeq, streamEpoch, deltaSeq)` 补齐零漏字、零重复气泡。 | 仅本机记忆、无痕与未绑定项目会话默认隐藏；提交结果未知进入 `OutcomeUnknown`，重连先只读 `lookup`，绝不自动换号重发。 |
| 4. 回合钳制与绑定摘要审批 | 远端 `operator` 与本机主人 | 远端介入的回合按 `min(会话档位, 设备上限)` 运行；遇待审文件写入、命令或计划时，远端查看改动内容并核对规范化 `payloadSha256` 提交 `POST /remote/v1/workbench/approve`，或由主人在本机显式放开。 | 锁内原子 CAS 保证双设备并发至多执行一次，决议经流即时广播并同步写入会话 `Journal` 与宿主 `RearviewLedger` 留痕。 | 摘要或序号变化返 `409 STALE_DECISION`；越界升档、非封闭种类或 `revise` 返 `403 REMOTE_CAPABILITY_FORBIDDEN`；外部本机 Agent 的会话不接受远端操作，返 `403 REMOTE_EXECUTOR_RESTRICTED`；超过 256K 字符的改动只能在本机批准。 |
| 5. 改地址、升级保配对、吊销与失窃重置 | 主机与客户端 | 主机 IP/端口变化时客户端更新地址沿用原钉扎与私钥；`longe update` 重启保留身份与配对账本；主机随时吊销单设备、断开全部或按失窃处理。 | 吊销在服务端即时切断活跃流、作废排队插话并把该设备待审项转 `Superseded`；失窃处理同步吊销全部设备并轮换 `hostId`、`hfp` 与 `cli-admin.key`。 | 吊销已启动的后台命令不强杀，列出供主人手动停止；失窃重置明示无法清除已植入系统的程序。 |

## 对应的规则

宿主 R-105 至 R-110 规定独立远程端口、回环隔离、256-bit 一次性配对、P-256 挑战重连、双档角色、主机 CLI 管理身份与三路径接入；工作台 R-73 至 R-75 规定远端工作台派发边界、三游标断线续流、`RemoteTurnState` 有效档位钳制与本机放开，以及绑定摘要单次审批与双账本审计；工作台 R-8 扩展规则规定无头 Linux 信封加密盲金库与命令沙箱拒读前提。

## 实现入口

形式化模型在 `formal/Formal/RemoteDaemon.lean`，证明了只读角色永不写入、远端回合钳制受设备上限约束、宿主禁行能力永不放行、配对槽位与挑战单次消费、设备吊销隔离并切断旧代次以及绑定摘要审批至多生效一次等 19 条定理（如 `sym:viewer_never_mutates`、`sym:clamped_mode_bounded`、`sym:forbidden_host_caps_never_allowed`、`sym:pairing_and_challenge_single_use`、`sym:revoke_isolates_target_and_cuts_old_gen`、`sym:bound_approval_at_most_once`），并生成穷尽回放向量在 `Longe.Core` 对拍。

核心策略与宿主实现在 `sym:RemoteDaemonPolicy`、`sym:RemoteDaemonService`、`sym:RemoteDaemonServer`、`sym:RemoteWorkbenchDispatcher`、`sym:RemoteStreamHub`、`sym:RemoteClientBridge` 与 `sym:HeadlessEnvelopeSecretStore`；工作台侧审批桥接在 `runtime/workbench/Longe.Agent/RemoteApprovalBridge.cs`；远程页面（浏览器直连与本机客户端共用）在 `web/remote-workbench.html`、`web/remote-workbench.css` 与 `web/remote-client.js`。

## 为什么必须双端口与设备上限

把远程接口挂在独立端口上，能让回环端口 `127.0.0.1:17310` 的 Host 与 Origin 守卫一行不放松，也让终端、密钥录入、目录授权和应用安装从路由表上物理不可达。同时把每台配对设备的权限上限与会话档位分开，让主人在允许主力设备高效操作的前提下，仍可把浏览器自签连接或次要设备限制在 `ask` 或只读 `viewer`，并在设备失窃时通过代次吊销与主机身份轮换迅速切断继续滥用。
