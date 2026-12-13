# Cordis 运行时的复用与验证

[产品边界](../../docs/host.md) · [架构评审](../../docs/cordis-review.md) · [用户路径和验证结果](../../docs/m1-verification.md) · [未完的对照](https://github.com/xnoetic/longe/issues/13)

**Longe Host 记录用户决定，Cordis 管理本次运行。** 运行中的插件、服务和事件订阅可以销毁重建。安装决定、回执与内容需要跨进程保留。启动和恢复都以用户决定为准。

## 哪些代码已经在运行

| 接入层次 | 实际入口 | 怎样判断 |
| --- | --- | --- |
| 用户启动的 Host | [核心项目](../../host/Longe.Core/Longe.Core.csproj)的引用、[HostRuntime](../../host/Longe.Core/HostRuntime.cs) 和 [ApplicationCenter](../../host/Longe.Core/ApplicationCenter.cs) | 用真实的上下文、组合装载、监督和制品读取。每个应用按身份和代次注册。检查 A 停用后服务及监听消失、B 的调用与实例保持有效。 |
| 受信运行时的独立测试 | [解决方案](Longe.slnx)内的加载器、插件程序集、热替换、脚本和控制台 | 保留原始测试的成功及失败路径。普通安装包无法据此获得向宿主注入程序集、执行配置或修改其他应用的能力。 |
| 开发者控制台 | [专用测试进程](../../tests/Cordis.BrowserFixture/Program.cs)和[真实浏览器](../../tests/browser/console.test.mjs) | 在独立回环地址启动监督服务和控制台，打开 9 个面板模块及内置动态包页，再加载页面并重新连接状态流。正常启动不开放这套编程入口。 |
| 后续应用适配 | [旧扩展](src/Longe.Extensions)、[扩展契约](src/Longe.Extensions.Contracts)、[旧产品控制台接线](src/Longe.Web.CordisConsole) | 保留来源。它们依赖旧产品服务。`Longe.Extensions.Tests` 尚未接入，不能计为通过。详见[逐应用依赖](../../docs/legacy-apps.md)。 |

![独立进程中的 Cordis 控制台和实时状态](../../docs/assets/cordis-developer.png)

## 可追溯的修改

[清单](upstream.json)固定 [longe-legacy 7d9f6a6](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4) 的 581 个文件。575 个保持原始字节。其余 6 个差异由[来源检查](../../build/check-cordis.py)逐个校验。新增集成代码另外维护，保留[许可证](LICENSE)与[第三方声明](THIRD_PARTY_NOTICES.md)。

| 修改的旧文件 | 具体原因 |
| --- | --- |
| [Cordis.csproj](src/Cordis/Cordis.csproj) | 去掉运行时以外项目访问内部实现的授权。 |
| [RegularFileReaderTests.cs](tests/Longe.LocalStorage.Tests/RegularFileReaderTests.cs) | Linux 工作目录很长。缩短测试套接字的目录前缀，保留完整随机后缀和拒绝特殊文件的断言。 |
| [events.ts](web/vendor/cordis/src/events.ts) | 对照 DSH 的监听顺序、异常汇总、短路和环绕执行规则，保留 Longe 原有生命周期接口。 |
| [timer](web/vendor/timer/src/index.ts) | 采用固定版本 DSH 的等待队列和回收逻辑，保留本地包名。解决同时等待会遗失第一次请求以及销毁后节流函数仍可调用的问题。 |
| [loader](web/vendor/loader/src/config/utils.ts) | 只把字符串标记解释为表达式。其他数据保持原值。 |
| [include](web/vendor/include/src/index.ts) | 抽出[实际补丁实现](web/vendor/include/src/overlay.ts)。复制输入和插入项，整组替换后重建索引，让热重载可以撤回之前的补丁。 |

[DSH 清单](parity/dsh.json)记录 [bb6cdc3](https://github.com/deepseek-ai/deepseek-harness/tree/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87) 的比较样本。[对照测试](web/scripts/behavior.test.mjs)核验 29 个 Git 对象，分别加载参照版本和迁入版本，检查双方结果和明确预期。内容相同的 cosmokit 基础函数共用同一份源码。25 组用例覆盖事件、服务、计时、配置及撤回补丁。计时器已沿用上游实现，仍需用预期值约束。不能据此推断不同平台和所有插件行为一致。

## 怎样重跑

在具备项目权限的调度机上运行，项目为 `longe`，专用主机组为 `linux`。

- `ct run cordis` 检验来源、运行时工程、8 套 .NET 测试、DSH 对照及浏览器控制台。`cordis.json` 逐项目记数。只有固定的 6 个 Windows 用例允许在 Linux 跳过。
- `ct run cordis-model` 在临时副本编译全部 17 个旧模型。优先使用旧仓的 Lean 4.34.1。只有已装 XP 的 4.24.0 时才启用[兼容转换](../../build/cordis-model.py)，涉及旧库中的字符串、条件定理名称和一处多余的证明步骤。仅在副本中让 5 个私有定理的名字可见。`cordis-lean.json` 记录实际编译器、改动文件和 473 条具名定理的公理检查。旧仓实现锚点留作复核，未重新证明每个锚点与 C# 实现等价。
- `ct run verify` 汇总两组检查和应用管理、签名包、双窗、用户数据、模型回放、CLI、文档及看板。每次都核对新生成的报告。单独运行任何一项均不能作为 M1 的放行结论。
