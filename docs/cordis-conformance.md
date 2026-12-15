# M1 运行时对照与验收

[六步规划](build-order.md) · [架构评审](cordis-review.md) · [源码与许可](../runtime/cordis/README.md) · [验收总表](m1-verification.md) · [任务 #13](https://github.com/xnoetic/longe/issues/13)

**只比较同一行为。** 在 TypeScript 中通过某项测试，不能推断 .NET 也有同一语义。运行时库通过的用例还需在真实入口检查。#13 的验收范围见[实际入口与差异](#s-5-验收边界)。

## 为什么原有测试还不够

| 观察点 | 修改前 | 修改后怎样验证 |
| --- | --- | --- |
| 替换服务时的清理 | 旧仓检查[提供者会等待清理完成](../runtime/cordis/tests/Cordis.Tests/PluginTests.cs)，没有检查清理所读对象的身份。新增的[五个 .NET 反例](../tests/Longe.Host.Tests/InjectedServiceTests.cs)中有四个失败。子作用域读到替代实例，移除时读到空，重试读错对象，退出的子作用域仍能取值。 | 在注册表确认激活条件时保留该次声明的依赖。清理和重试沿用它，释放后的旧调用不得取得后来者。普通观察仍看当前状态。对照 `bindings.trx` 和 `host.trx`。 |
| 正在加载时出现新配置 | 原始 DSH 用例要求先完成最新输入，旧实现可能丢掉后来的值。还缺少区分原输入、候选与运行中配置的访问方式。 | 等待和更新在同一实例上验证。失败、晚到的结果和只校验的候选都不能修改当前实例。 |
| 文件与运行中变更冲突 | 旧仓能应用补丁，只有最终结果还不足以确定变更应写回哪个文件。 | 直接跑上游的临时文件用例。独立字段合并，冲突保留文件值并报告。缺失、错误、只读时保留待写内容，恢复后重试。 |
| 旧产品的隐式依赖 | 运行热更新规格时，旧工程仍要解析缺失的启动器项目。拆出项目依赖后，Node 原生的 TypeScript 转换仍无法读取类装饰器。 | 从独立测试进程加载[旧仓监听器](../runtime/cordis/web/packages/boot/hmr/src/index.ts)，用 Cordis 的静态声明注入依赖，沿用真实队列和 Include。只有存在旧档案服务时才加载旧适配器。 |

## 能复现的基线

| 提交 | 平台 | 观察 |
| --- | --- | --- |
| [067eba0](https://github.com/xnoetic/longe/commit/067eba00724f0868687fe673dbffe49a232a6a8a) | Linux | 首批 7 份 DSH 脚本共 47 项，24 通过，23 失败。旧仓 7 项归因全部通过。 |
| [e1ee779](https://github.com/xnoetic/longe/commit/e1ee77900f4d7be240904cad6f3313e1e344b49c) | Linux | 同样的 54 项全部通过。25 组对照、1,205 项 .NET 旧回归、独立控制台也通过。 |
| [d5b005f](https://github.com/xnoetic/longe/commit/d5b005fae6467feca69c4ff9d8435eefe19f8b83) | Linux | 扩到全部 13 份运行时规格及旧仓归因，92 项通过。热更新的旧工程引用导致 1 项失败。 |
| [02407fb](https://github.com/xnoetic/longe/commit/02407fbb1aa99c87b7c4897c280bcc9f0e817943) | Linux | 固定 .NET 服务切换反例，5 项中 1 项通过。只执行 `InjectedServiceTests`。 |
| [0adfcc5](https://github.com/xnoetic/longe/commit/0adfcc52e4e73e27e6692efa1a22b5205898bb3e) | Linux | 5 项 .NET 服务身份反例全过。旧工程引用已经移除，独立进程仍无法解析装饰器。 |
| [d22af15](https://github.com/xnoetic/longe/commit/d22af15e4b3ff9eae52f6b54e15b69bae3161855) | Linux | 13 份 DSH 运行时脚本 86 项、旧仓归因 7 项、25 组对照、1,205 项 .NET 旧回归及独立控制台通过。 |

以上为历史记录。现在按[本机说明](m1-start.md#本机验收)运行 `bash build/verify.sh`，按提交查看 `artifacts/verification` 的 `result.json`、`cordis.json`、`host.trx` 和 `upstream-browser.xml`。单独复核 .NET 服务绑定时，在仓库根运行以下命令。

```sh
set -eu
source build/toolchain.sh
dotnet test tests/Longe.Host.Tests --nologo --filter FullyQualifiedName~InjectedServiceTests \
  --logger "trx;LogFileName=bindings.trx" --results-directory "$report"
```

## DSH 脚本覆盖

[固定版本](https://github.com/deepseek-ai/deepseek-harness/tree/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87/scripts)的 `cordis-*.spec.ts` 有 15 份。下表 13 份直接测试运行时。其余两份是 [配置文件查找工具](https://github.com/deepseek-ai/deepseek-harness/blob/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87/scripts/cordis-config-files.spec.ts)和 [API 文档生成器](https://github.com/deepseek-ai/deepseek-harness/blob/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87/scripts/cordis-core-api.spec.ts)，单列为开发工具，尚未运行。上游完整测试集、DSH 对话界面和 Longe Host 三者的范围各不相同。

| 原始脚本 | 展开参数后 | 检查内容 |
| --- | ---: | --- |
| [access-error](../runtime/cordis/web/tests/dsh/cordis-access-error.spec.ts) | 2 | 成功读取不捕获无用调用栈，失败指向直接调用者。 |
| [config-access](../runtime/cordis/web/tests/dsh/cordis-config-access.spec.ts) | 4 | 候选校验不改运行实例。等待依赖时保留最新输入，包装句柄操作同一实例。 |
| [core-emit](../runtime/cordis/web/tests/dsh/cordis-core-emit.spec.ts) | 4 | 同步监听都得到通知，异常汇总。异步拒绝有日志。 |
| [core-events-removal](../runtime/cordis/web/tests/dsh/cordis-core-events-removal.spec.ts) | 9 | 分派期间移除监听立即生效，并发触发 once 仍只执行一次。 |
| [core-lifecycle](../runtime/cordis/web/tests/dsh/cordis-core-lifecycle.spec.ts) | 12 | 激活中更新、依赖退出、嵌套隔离、清理、重启及过期回调。 |
| [core-rc12](../runtime/cordis/web/tests/dsh/cordis-core-rc12.spec.ts) | 9 | 根上下文符号、拦截元数据、隔离、销毁后的状态与错误格式。 |
| [timer](../runtime/cordis/web/tests/dsh/cordis-timer.spec.ts) | 7 | 并行等待、提前结束、节流和防抖随作用域回收。 |
| [entry-commit](../runtime/cordis/web/tests/dsh/cordis-entry-commit.spec.ts) | 6 | 创建、保存、移动、移除和主动退出有对应记录，文件刷新不反写。 |
| [entry-yaml](../runtime/cordis/web/tests/dsh/cordis-entry-yaml.spec.ts) | 6 | YAML 1.2 标量、表达式、未知标签、长行、别名与错误定位。 |
| [include-journal](../runtime/cordis/web/tests/dsh/cordis-include-journal.spec.ts) | 12 | 并发合并、冲突、只读重试、补丁归属、稳定 ID、跨树移动。 |
| [loader-rc9](../runtime/cordis/web/tests/dsh/cordis-loader-rc9.spec.ts) | 9 | 条目校验失败前不改变树，指出错误值在主文件或上层补丁中的位置。 |
| [loader-resolve](../runtime/cordis/web/tests/dsh/cordis-loader-resolve.spec.ts) | 5 | 按配置所在项目解析依赖，区分子路径、同名包和辅助文件不可写。 |
| [vendor-hmr-include](../runtime/cordis/web/tests/dsh/cordis-vendor-hmr-include.spec.ts) | 1 | 旧仓真实监听器遇到 Include 刷新被拒，报告错误且不遗留未处理的 Promise。 |

上表合计 86 项。另有[旧仓的 7 项生命周期错误归因](../runtime/cordis/web/tests/cordis-lifecycle-origin.client.spec.ts)。即使同一错误被激活和清理各抛一次，仍能区分原始来源。复制或篡改错误元信息不能伪造来源。[另外的 27 组对照](../runtime/cordis/web/scripts/behavior.test.mjs)比较两个独立加载的实现，覆盖范围有重合，不能相加当成功能总数。

## S-5 验收边界

验收针对 M1 的本地可信包和受信运行时。不同入口分别留证，任务号和版本见[宿主实测](m1-verification.md)。不将独立控制台的调试能力授予应用。

| 入口 | 检查结果 | 证据 |
| --- | --- | --- |
| 事件分发 | 让三个监听依次抛出 A、正常返回、抛出 B。DSH 与本仓浏览器端的同步通知执行全部监听，最后交还 A、B。.NET 的等待调用在 A 处停止，取消第一个异步监听时不调用下一个。通知入口继续投递并记录错误。两端并行调用都汇总 A、B，短路时跳过 false 和 null，0 是有效结果。开发者控制台选「emit」时沿用 .NET 契约，不执行后续监听。 | [共用输入](../tests/fixtures/runtime-events.json) · [DSH 与浏览器对照](../runtime/cordis/web/scripts/behavior.test.mjs) · [.NET Host](../tests/Longe.Host.Tests/RuntimeAcceptance.cs) · [五种派发对照](../tests/Longe.Host.Tests/CrossEndEventTests.cs) · [控制台派发](../runtime/cordis/tests/Cordis.Console.Tests/ConsoleCrossEndDispatchTests.cs) |
| 嵌套依赖 | 同一宿主中挂载两个应用，受信消费者在两层子作用域内取得服务和监听。停用第一个应用，等待任务接到取消并释放。清理仍看到原实例，之后旧上下文取不到服务，原监听不再触发。另一实例未重建。三层依赖下各清理仅见自己激活时的实例；提供者与依赖者的清理顺序在两端相反，记为差异待裁定。 | [宿主交接](../tests/Longe.Host.Tests/RuntimeAcceptance.cs) · [异步清理与失败重试](../tests/Longe.Host.Tests/InjectedServiceTests.cs) · [三层依赖](../tests/Longe.Host.Tests/NestedDependencyTests.cs) · [正式入口作用域](../tests/host/test_local_host.py) |
| 可信配置 | 宿主只挂载一份组合。实际替换临时 YAML 文件，文件监听触发刷新。重复输入保留同一服务。语法错误和未知插件在加载前被拒绝。已通过解析但启动失败的候选触发回滚，监督记录关联同一更新。停用再启用只保留一个有效订阅。 | [宿主中的真实文件监听](../tests/Longe.Host.Tests/RuntimeAcceptance.cs) · [停用后再启用重算](../runtime/cordis/tests/Cordis.Console.Tests/ConsoleDisabledRecomputeTests.cs) |
| 独立开发控制台 | 从界面预览并确认添加提供者及依赖方。重复注册同一服务导致回退。回执、实时事实和重新连接后的监督记录具有相同更新编号。再停用、启用提供者，核对两个服务一起消失再各恢复一个。普通管理页不会加载该控制台，正式入口构建产物不含热更新、脚本、装载、控制台和 Roslyn 程序集，也没有 `/api/cordis/*` 接口。 | [独立进程](../tests/Cordis.BrowserFixture/Program.cs) · [浏览器](../tests/browser/console.test.mjs) · [普通包拒绝](../tests/host/test_local_host.py) · `console-recovery.json` |
| 签名应用 | 一次终止通知释放输入监听，旧窗口仍可复制，迟到写入被 Host 拒绝。新代次可读写，另一应用可以继续保存。若停用前已经写入，旧页保留输入、提示核对，不补发。新窗口核实修订号只增加一次。 | [双窗实测与截图](m1-experience.md) · `consumer.json` |

### 跨端事件：同一输入与调用者核对

旧 .NET 契约保持不变：`EmitAsync` 依次等待，遇错即停。下表输入相同：三个监听器按注册顺序，第一个抛出 A，第二个只做记录，第三个抛出 B。DSH 一列由固定版本参照实现和本仓 TypeScript 移植各跑一遍，两者一致，见[对照](../runtime/cordis/web/scripts/behavior.test.mjs)的 `cross-end input per dispatch mode`。.NET 一列见[两端事件用例](../tests/Longe.Host.Tests/CrossEndEventTests.cs)。

| 派发方式 | DSH 与 TypeScript 移植 | 旧 .NET | 结论 |
| --- | --- | --- | --- |
| `emit` 与 `EmitAsync` | 三个都执行，最后抛出汇总错误，含 A、B | 只执行第一个，原样抛出 A | 不同。`EmitAsync` 对应 DSH 的 `serial`，不对应 `emit` |
| `serial` 与 `SerialAsync` | 在 A 处停止，抛出 A | 相同 | 一致 |
| `bail` 与 `BailAsync` | 在 A 处停止，抛出 A | 相同 | 一致 |
| `parallel` 与 `ParallelAsync` | 三个都执行，汇总 A、B | 相同。消息前缀相同，.NET 另在末尾附上各项原文 | 一致 |
| 通知式 `EmitContained` | 没有对应 | 三个都执行，不向调用方抛错，A、B 分别交给错误事件 | 只有 .NET 有 |
| 第一个监听器异步失败 | `emit` 不等待，失败写入该监听器的日志，后面照常执行，见[原始规格](../runtime/cordis/web/tests/dsh/cordis-core-emit.spec.ts) | `EmitAsync` 等待后停止并抛出原异常。通知式在它结束后才交给错误事件 | 不同 |

DSH `emit` 像通知式那样全部执行，又像并行那样把汇总错误抛给调用方，.NET 没有完全相同的派发。把 DSH 调用改写到 .NET 时，依赖「全部执行」的调用者选通知式或并行；把 .NET 调用改写到 DSH 时，依赖「遇错即停」的调用者选 `serial`。

| 调用者 | 所在端与派发 | 依赖的语义 | 跨端差异 |
| --- | --- | --- | --- |
| 开发者控制台的手动派发，[ConsoleApi](../runtime/cordis/src/Cordis.Console/ConsoleApi.cs) | 浏览器选择方式，.NET 执行。「emit」即 `EmitAsync` | 演示每种方式的原语义 | 唯一由浏览器选择 .NET 派发的地方。选「emit」时返回第一个异常的原文和类型，不是汇总错误，后面的监听器不执行，见[控制台用例](../runtime/cordis/tests/Cordis.Console.Tests/ConsoleCrossEndDispatchTests.cs)。只在独立开发者控制台进程中出现，正式入口没有。 |
| 控制台的嵌套挂载场景，[ScenarioRunner](../runtime/cordis/src/Cordis.Console/ScenarioRunner.cs) | .NET，`EmitAsync` 与通知式对比 | 场景说明写明前者抛回、后者交给错误事件 | 与 .NET 契约一致 |
| Host 的监听计数，[HostRuntime](../host/Longe.Core/HostRuntime.cs) | .NET，`EmitAsync`，只有测试调用 | 每个应用一个监听器，只比较键并计数，从不抛错 | 两种语义结果相同 |
| 就绪事件，`ContextStartup` | .NET，`EmitAsync` | 任一就绪监听器失败即停止，启动失败 | DSH 核心没有同名派发 |
| 服务变更事件，`Registry` | .NET，每个服务键一次 `EmitAsync`，失败收集后汇总 | 同一键上前一个监听器失败，后面的不再执行，其他键照常 | DSH 用 `emit` 派发 `internal/service`，同一服务的监听器全部执行。Host 中唯一的订阅者是监督插件的恢复记录，不会抛错 |
| 错误事件的转发，`EventService` | .NET，`EmitAsync` 派发错误事件 | 错误监听器失败时改写标准错误输出 | DSH 写入监听器的日志 |
| 旧扩展的接口目录 `tool-cordis` | TypeScript，旧产品存档 | 描述旧产品的事件 | M1 不构建也不运行，未核对 |

### 不作推论

- 文件重载与开发控制台分别在可信测试环境启动。普通包无权自行挂载服务、执行宿主脚本或读写配置文件；正式入口通过 `test_s5_ordinary_packages_get_no_script_loader_or_management_entry` 核对构建产物、路由 404、应用凭据 401/403 及签名前拒绝声明 `host.script`、`loader.manage`、`console.admin`。此轮不证明 DSH 全部开发工具或旧产品服务已接入。
- **行为差异（待裁定）：** 三层依赖下，.NET 先执行提供者后登记的清理，再执行依赖者的清理；固定版本 DSH 与本仓 TypeScript 移植相反，依赖者清理时提供者仍可用。按 .NET 现状固定在[三层依赖用例](../tests/Longe.Host.Tests/NestedDependencyTests.cs)，已写入[待裁定问题](../semantics/host/open-questions.md)。隔离列表变化后的重绑定两端都没有用例，**未验证**。
- 进程内的任务依赖运行作用域的取消信号。页面的 `AbortSignal` 用于协作式回收。拒绝过期调用始终由 Host 决定。未验证不合作的第三方脚本停止执行，也未接入真实 Agent。
- [Windows 6 项旧库测试](m1-verification.md#d-19-语义定稿与平台复验)在原生系统上单列。旧版 Lean 4.34.1 已在 [macOS 复验](m1-verification.md#合入前的界面复核)，Linux 兼容构建另计。实体设备断网见 [#14](https://github.com/xnoetic/longe/issues/14)。
