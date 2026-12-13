# M1 验收证据和未验证项

[六步实施顺序](build-order.md) · [验收样例](../semantics/host/06-acceptance.md) · [私有看板](board.md) · [草稿 PR #7](https://github.com/xnoetic/longe/pull/7)

**当前为私有开发版，M1 仍在进行。** 从启动器进入的管理页、旧仓运行时、与 DSH 的逐项对照，分别保留证据。测试使用合成内容和独立档案。查看[入口截图](m1-experience.md)和[复现步骤](m1-start.md)。

## 已实际运行

全部作业均由 `longe` 项目投递到 `linux` 主机组。下表记录分项的可复核基线，最终同一提交的汇总结果另记在 [PR #7](https://github.com/xnoetic/longe/pull/7)。

| 范围 | 提交和作业号 | 结果 |
| --- | --- | --- |
| Host、窗口、XP 资料 | [31466e9](https://github.com/xnoetic/longe/commit/31466e9c6b2f70ff6ca880a6575208b0ac78c637) · `job-20261213032835-49fff0` | 53 项 Host 测试，16 项验证工具测试，385 项模型相关测试，11 项本机服务验收，2 条真实浏览器路径，均通过。CLI 6 项、文档 100 项和 1 个浏览器检查、看板 332 项通过。 |
| 新版模型 | 上列作业及 `job-20261213021038-c46e4c` | 385 项中有 373 项逐条回放模型向量。重复生成的 SHA-256 同为 `80b35cbca267a39f3b67c5106e6c314ef3db842de96d73b5a236e36d47058635`。覆盖所列状态判定，签名、文件系统和界面另外检验。 |
| 旧仓运行时 | [9e03695](https://github.com/xnoetic/longe/commit/9e036957decacb69ddf946483ece6477c976e6d1) · `job-20261213034722-4d928b` | 八套 .NET 回归通过 1,205 项。5 项 Windows 控制台信号、1 项 Windows 文件共享跳过。25 组 DSH 对照通过。独立控制台 10 个页签、真实状态流和刷新后重连通过。 |
| 旧仓形式化资产 | [3ba660b](https://github.com/xnoetic/longe/commit/3ba660b24f00d0e3d3c8de7633b7c4a74f554410) · `job-20261213034928-806f61` | 17 个模型在 XP 预装 Lean 4.24.0 的[兼容副本](../build/cordis-model.py)中编译，473 条具名定理通过标准公理核查。原始文件保留。未用旧仓指定的 4.34.1 复测。 |

## 哪些用户行为得到了证明

| 场景 | 实际观察 | 仍需注意 |
| --- | --- | --- |
| S-1、S-6 添加与首页 | 两个启动器和根地址都进入 `/apps`。Chrome 151 中，用户选包和确认前不取候选入口。按 Esc 取消后焦点返回，安装仍为空。管理页主动加载应用正文 0 次。两条浏览器路径记录的外部请求都为 0。 | 验证机通过系统打开命令取得一次性地址，用真正的 Chrome 浏览器完成操作。没有在物理断网设备或原生 macOS 窗口测试。S-1 保留进行中。 |
| S-2 候选失败和恢复 | 候选先改副本再抛出错误。旧版本仍是第 1 代，原稿逐字节未变，B 仍可用。另测副本过期、两版损坏、只读导出、兼容版本恢复和注册表不可读。 | 开发版由可信管理页报告准备结果，Host 绑定请求、摘要和原稿。未证明第三方代码可信、就绪后长期稳定或操作系统级隔离。 |
| S-3 停用、卸载、重装 | 停用与卸载都经过重启。旧入口消失，数据仍可导出。重装同一身份后读到「第一章」，旧调用不能恢复，不同签名者不能接管。 | 验证的是本机包与应用调用。Agent 单本笔记授权是后续单独验收。 |
| S-4 双窗口 | 真实浏览器从第 8 代开始，升级请求只发一次，丢失响应后用同一请求查询第 9 代。旧窗口不能覆盖新版。重装后进入第 10 代。另测未决请求、回执冲突、迟到成功和失败。 | 设备断电、文件系统故障和远端事务未作认证。 |
| S-5 运行时 | Host 启动真实 Cordis。单独回收 A 后检查服务与监听，B 的实例不变。开发者控制台独立启动。 | [运行时清单](../runtime/cordis/README.md)和[差异表](cordis-review.md)分列证据。[#13](https://github.com/xnoetic/longe/issues/13) 继续核对依赖切换、配置写回和热替换等行为。 |
| S-7 至 S-9 接入与隔离 | 两份独立签名包有不同身份和入口，共用同一个 Host。分别保存后重启。拒绝同代跨应用、缺少能力、旧凭据、包被替换和不兼容输入。 | 目前只承诺已描述的本地契约和受控数据调用。接入不同格式和复杂应用时须逐项验证。 |

## 复核

从调度机运行 `ct run verify`。在 `artifacts/verification/result.json` 中核对实际作业号、提交、分项结果和未覆盖项。排查使用以下对应材料。

- [本机启动与 HTTP](../tests/host/test_local_host.py)、[真实浏览器](../tests/browser/entry.test.mjs)对应 `acceptance.json`、`entry.json`、`recovery.json`、`browser.xml` 和截图。
- [应用与隔离](../tests/Longe.Host.Tests/CenterScenarios.cs)、[时序与失败恢复](../tests/Longe.Host.Tests/OperationScenarios.cs)对应 `host.trx`。`model.trx` 另查向量回放数量。
- [旧运行时](../build/verify-cordis.py)对应 `cordis.json`、各工程 TRX、`cordis-parity.xml`、`cordis-console.xml` 和 `cordis-console.png`。`cordis-lean.json` 另查编译器与公理检查。

[原单应用报告](https://github.com/xnoetic/longe/blob/4d59b84ee14f9e7d0a593089b114dc038a3a8637/docs/m1-verification.md)只说明早期开发过程。原型、样例包、静态设计稿和早期通过数均不计入本轮放行。

M1 仍需核实实体设备断网、跨系统目录保护和 DSH 行为差异。系统安装器、第三方远程安装、真实 Agent、生产许可、发行和公开部署另行规划。
