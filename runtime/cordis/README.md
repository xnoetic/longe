# Cordis 运行时的复用与验证

[产品边界](../../docs/host.md) · [架构评审](../../docs/cordis-review.md) · [用户路径和验证结果](../../docs/m1-verification.md) · [未完的对照](https://github.com/xnoetic/longe/issues/13)

**Longe Host 记录用户决定，Cordis 管理本次运行。** 运行中的插件、服务和事件订阅可以销毁重建。安装决定、回执与内容需要跨进程保留。启动和恢复都以用户决定为准。

## 哪些代码已经在运行

| 接入层次 | 实际入口 | 怎样判断 |
| --- | --- | --- |
| 用户启动的 Host | [核心项目](../../host/Longe.Core/Longe.Core.csproj)的引用、[HostRuntime](../../host/Longe.Core/HostRuntime.cs) 和 [ApplicationCenter](../../host/Longe.Core/ApplicationCenter.cs) | 用真实的上下文、组合装载、监督和制品读取。每个应用按身份和代次注册。检查 A 停用后服务及监听消失、B 的调用与实例保持有效。 |
| 受信运行时的独立测试 | [解决方案](Longe.slnx)内的加载器、插件程序集、热替换、脚本和控制台 | 保留原始测试的成功及失败路径。普通安装包无法据此获得向宿主注入程序集、执行配置或修改其他应用的能力。 |
| 开发者控制台 | [专用测试进程](../../tests/Cordis.BrowserFixture/Program.cs)和[真实浏览器](../../tests/browser/console.test.mjs) | 在独立回环地址启动监督服务和控制台，打开 9 个面板模块及内置动态包页。A-33 通过界面预览并确认两个依赖服务，重复注册引发真实回退。核对回执、状态流和重连后的监督记录，再停用和恢复提供者。正常启动不开放这套编程入口。 |
| 后续应用适配 | [旧扩展](src/Longe.Extensions)、[扩展契约](src/Longe.Extensions.Contracts)、[旧产品控制台接线](src/Longe.Web.CordisConsole) | 保留来源。它们依赖旧产品服务。`Longe.Extensions.Tests` 尚未接入，不能计为通过。详见[逐应用依赖](../../docs/legacy-apps.md)。 |

![独立进程中的 Cordis 控制台和实时状态](../../docs/assets/cordis-developer.png)

## 可追溯的修改

[清单](upstream.json)固定 [longe-legacy 7d9f6a6](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4) 的 581 个文件。553 个保持原始字节。其余 28 个差异由[来源检查](../../build/check-cordis.py)逐个核对摘要。新增文件另计，保留[许可证](LICENSE)与[第三方声明](THIRD_PARTY_NOTICES.md)。

| 旧仓文件 | 修改数 | 具体原因 |
| --- | ---: | --- |
| [Cordis.csproj](src/Cordis/Cordis.csproj) 与[文件类型测试](tests/Longe.LocalStorage.Tests/RegularFileReaderTests.cs) | 2 | 收窄可访问内部实现的程序集。缩短 Unix 套接字测试路径。Linux 若禁止创建通信端点，创建真正的套接字文件，仍要求读取被拒。 |
| [目录权限测试](tests/Longe.LocalStorage.Tests/OwnerOnlyPathTests.cs) | 1 | 核对原生路径只修改同一目录。受信 procfs 要求兼容路径也成功。若系统把根所有者映射成 UID 65534，要求非受信链接被拒，目录权限维持原状。Linux 和 macOS 专项在另一系统上明示跳过。 |
| [动态包测试](tests/Cordis.Scripting.Tests/DynamicPackageRegistryTests.cs) | 1 | 状态快照可先于客户端收到通知。触发前订阅，核对本次发布或撤回的包、版本、运行标识和内容。 |
| [.NET 核心](src/Cordis)的 Registry、PluginHandle、Context 和 EffectScope | 4 | 服务替换后，旧消费者在清理和重试期间仍只能读取它本次激活声明的实例。清理完成后旧上下文不得回落至同名新服务。未声明的服务观察保持原行为。 |
| [TypeScript 核心](web/vendor/cordis/src) | 8 | 对照固定 DSH 的事件、服务定位、上下文、生命周期及配置规则。保留旧仓对激活失败与清理失败的可信来源识别。 |
| [Timer](web/vendor/timer/src/index.ts) | 1 | 解决并行等待丢失、销毁后节流回调仍执行的问题。 |
| [Loader](web/vendor/loader/src) | 6 | index、entry、group、tree、utils、isolate 共同处理候选配置、已生效配置、变更来源、隔离及条目生命周期。另引入[按项目解析](web/vendor/loader/src/resolve.ts)。 |
| [Include](web/vendor/include) | 2 | 用 YAML 1.2 读取配置和定位错误。新增[变更记录](web/vendor/include/src/journal.ts)及[补丁归属](web/vendor/include/src/patch.ts)。旧工具通过[兼容入口](web/vendor/include/src/overlay.ts)读取脱离原数据的条目数组。 |
| [Longe 热更新](web/packages/boot/hmr) | 3 | 保留旧仓监听器、模块更新和串行队列。像 Include 一样以 `static inject` 声明 `loader` 和 `timer`，调整根上下文与配置接口。独立使用时解除对旧产品命令行和启动工程的依赖，显式收到旧档案服务才加载其适配器。 |

## DSH 来源与可验证范围

对照版本为 [deepseek-harness bb6cdc3](https://github.com/deepseek-ai/deepseek-harness/tree/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87)。[行为对照表](../../docs/cordis-conformance.md)记录基线、失败实例及待查边界。

- [移植来源](parity/port.json)列出 19 个 DSH 文件。17 个将包作用域改回 `@longe` 后可逐字节还原。另 2 个在 fiber 与 logger 保留旧仓的生命周期归因，实现与[旧仓测试](web/tests/cordis-lifecycle-origin.client.spec.ts)一起检查。迁入和改动清单有重合，不相加。
- [独立比较样本](parity/dsh.json)固定 29 个 Git 对象。[26 组对照](web/scripts/behavior.test.mjs)分别装载参照实现与本仓实现，逐条检查明确的预期值。基础函数共用字节相同的 cosmokit。部分模块采用同版上游逻辑，因此另需产品与历史反例。
- [13 份原始规格和 MIT 许可](web/tests/dsh/upstream.json)逐项核对 Git 对象。[运行配置](web/vitest.config.mjs)让原始规格直接执行本仓的 Cordis、Loader、Include、Timer、Schemastery 和 Longe 监听器。只有受信的热更新测试子进程可访问 Node 模块缓存。正式的应用管理入口不会开启开发者加载器。

## 怎样重跑

按[本机环境说明](../../docs/m1-start.md#本机验收)从仓库根在 Linux 或 macOS 本机运行。不同文件系统的实际覆盖见 `cordis.json` 中的 `dotnet.storage`。

- `bash build/verify-cordis.sh` 检验来源、运行时工程、8 套 .NET 测试、DSH 对照及浏览器控制台。`cordis.json` 逐项目记数。`upstream-browser.xml` 单列原始规格和旧仓归因。除固定的 6 个 Windows 用例外，macOS 上另有 2 个 Linux 目录用例，Linux 上另有 1 个 macOS 目录用例无法执行。检查逐项核对跳过名单，分别写入 `dotnet.windowsOnly` 和 `dotnet.directorySkips`。
- `bash build/cordis-model.sh` 在临时副本编译全部 17 个旧模型。优先使用旧仓的 Lean 4.34.1。只有已装 XP 的 4.24.0 时才启用[兼容转换](../../build/cordis-model.py)，涉及旧库中的字符串、条件定理名称和一处多余的证明步骤。仅在副本中让 5 个私有定理的名字可见。`cordis-lean.json` 记录实际编译器、改动文件和 473 条具名定理的公理检查。旧仓实现锚点留作复核，未重新证明每个锚点与 C# 实现等价。
- `bash build/verify.sh` 汇总两组检查和应用管理、签名包、双窗、用户数据、模型回放、CLI、文档及看板。每次都核对新生成的报告。单独运行任何一项均不能作为 M1 的放行结论。
