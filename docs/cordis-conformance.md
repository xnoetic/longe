# M1 运行时还差什么

[六步规划](build-order.md) · [架构评审](cordis-review.md) · [源码与许可](../runtime/cordis/README.md) · [验收总表](m1-verification.md) · [任务 #13](https://github.com/xnoetic/longe/issues/13)

**只比较同一行为。** 在 TypeScript 中通过某项测试，不能推断 .NET 也有同一语义。运行时库通过的用例还需在真实入口检查。#13 按下面的差异收口，保留在 M1。

## 为什么原有测试还不够

| 观察点 | 修改前 | 修改后怎样验证 |
| --- | --- | --- |
| 替换服务时的清理 | 旧仓检查[提供者会等待清理完成](../runtime/cordis/tests/Cordis.Tests/PluginTests.cs)，没有检查清理所读对象的身份。新增的[五个 .NET 反例](../tests/Longe.Host.Tests/InjectedServiceTests.cs)中有四个失败。子作用域读到替代实例，移除时读到空，重试读错对象，退出的子作用域仍能取值。 | 在注册表确认激活条件时保留该次声明的依赖。清理和重试沿用它，释放后的旧调用不得取得后来者。普通观察仍看当前状态。对照 `bindings.trx` 和 `host.trx`。 |
| 正在加载时出现新配置 | 原始 DSH 用例要求先完成最新输入，旧实现可能丢掉后来的值。还缺少区分原输入、候选与运行中配置的访问方式。 | 等待和更新在同一实例上验证。失败、晚到的结果和只校验的候选都不能修改当前实例。 |
| 文件与运行中变更冲突 | 旧仓能应用补丁，只有最终结果还不足以确定变更应写回哪个文件。 | 直接跑上游的临时文件用例。独立字段合并，冲突保留文件值并报告。缺失、错误、只读时保留待写内容，恢复后重试。 |
| 旧产品的隐式依赖 | 运行热更新规格时，旧工程仍要解析缺失的启动器项目。拆出项目依赖后，Node 原生的 TypeScript 转换仍无法读取类装饰器。 | 从独立测试进程加载[旧仓监听器](../runtime/cordis/web/packages/boot/hmr/src/index.ts)，用 Cordis 的静态声明注入依赖，沿用真实队列和 Include。只有存在旧档案服务时才加载旧适配器。 |

## 能复现的基线

| 提交 | Linux 作业 | 观察 |
| --- | --- | --- |
| [067eba0](https://github.com/xnoetic/longe/commit/067eba00724f0868687fe673dbffe49a232a6a8a) | `job-20261213041423-ca5cc6` | 首批 7 份 DSH 脚本共 47 项，24 通过，23 失败。旧仓 7 项归因全部通过。 |
| [e1ee779](https://github.com/xnoetic/longe/commit/e1ee77900f4d7be240904cad6f3313e1e344b49c) | `job-20261213042240-cc7fbd` | 同样的 54 项全部通过。25 组对照、1,205 项 .NET 旧回归、独立控制台也通过。 |
| [d5b005f](https://github.com/xnoetic/longe/commit/d5b005fae6467feca69c4ff9d8435eefe19f8b83) | `job-20261213043245-346244` | 扩到全部 13 份运行时规格及旧仓归因，92 项通过。热更新的旧工程引用导致 1 项失败。 |
| [02407fb](https://github.com/xnoetic/longe/commit/02407fbb1aa99c87b7c4897c280bcc9f0e817943) | `job-20261213043730-c91dc9` | 固定 .NET 服务切换反例，5 项中 1 项通过。只执行 `InjectedServiceTests`。 |
| [0adfcc5](https://github.com/xnoetic/longe/commit/0adfcc52e4e73e27e6692efa1a22b5205898bb3e) | `job-20261213044635-358f2b` | 5 项 .NET 服务身份反例全过。旧工程引用已经移除，独立进程仍无法解析装饰器。 |
| [d22af15](https://github.com/xnoetic/longe/commit/d22af15e4b3ff9eae52f6b54e15b69bae3161855) | `job-20261213045501-031f9d` | 13 份 DSH 运行时脚本 86 项、旧仓归因 7 项、25 组对照、1,205 项 .NET 旧回归及独立控制台通过。 |

从调度机执行 `ct run verify`。按任务的快照 SHA 查阅 `artifacts/verification` 中的 `result.json`、`cordis.json`、`host.trx` 和 `upstream-browser.xml`。复现 .NET 基线时在对应提交执行以下定向检查，保留结果到同一目录。

```sh
ct run --project longe --host linux -- bash -c 'set -eu
source build/toolchain.sh
dotnet test tests/Longe.Host.Tests --nologo --filter FullyQualifiedName~InjectedServiceTests \
  --logger "trx;LogFileName=bindings.trx" --results-directory "$report"'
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

上表合计 86 项。另有[旧仓的 7 项生命周期错误归因](../runtime/cordis/web/tests/cordis-lifecycle-origin.client.spec.ts)。即使同一错误被激活和清理各抛一次，仍能区分原始来源。复制或篡改错误元信息不能伪造来源。[另外的 26 组对照](../runtime/cordis/web/scripts/behavior.test.mjs)比较两个独立加载的实现，覆盖范围有重合，不能相加当成功能总数。

## #13 剩余四项的核对

以下由本机 macOS 在提交 67417e7 的干净快照上运行，没有投递调度作业，也没有使用本机容器。库测试和正式入口分开记录。正式入口指真实启动器、HTTP 接口和安装记录，即 [本机启动与 HTTP 用例](../tests/host/test_local_host.py)。系统负载约为 3，所有分项一次通过，没有重跑。

| 范围 | 本机结果 |
| --- | --- |
| Host | 全量重新构建 0 警告。80 项通过，含两端事件 5 项和三层依赖 7 项。 |
| 正式入口 | 本机 HTTP 14 项通过，含本轮新增 2 项。Chrome 的两条真实路径通过，外部请求为 0。 |
| Cordis 的 .NET 工程 | 八套共 1,207 项通过，含本轮新增 2 项。6 项 Windows 专用用例按声明跳过，与固定名单一致。 |
| DSH 对照 | 来源检查通过。26 组对照，14 份规格共 93 项。 |
| 模型 | 形式化工具 16 项，模型相关 417 项，含 405 条向量回放。本轮没有改动模型。 |
| 没有运行 | 开发者控制台的浏览器用例和专用测试进程限定 Linux。旧仓 17 个 Lean 模型没有改动，没有重跑。看板的 vmap 渲染。 |

### 一、跨端事件：同一输入的结果

旧 .NET 契约保持不变：`EmitAsync` 依次等待，遇错即停。下表输入相同：三个监听器按注册顺序，第一个抛出 A，第二个只做记录，第三个抛出 B。DSH 一列由固定版本参照实现和本仓 TypeScript 移植各跑一遍，两者一致，见[对照](../runtime/cordis/web/scripts/behavior.test.mjs)的第 26 组。.NET 一列见[两端事件用例](../tests/Longe.Host.Tests/CrossEndEventTests.cs)。

| 派发方式 | DSH 与 TypeScript 移植 | 旧 .NET | 结论 |
| --- | --- | --- | --- |
| `emit` 与 `EmitAsync` | 三个都执行，最后抛出汇总错误，含 A、B | 只执行第一个，原样抛出 A | 不同。`EmitAsync` 对应 DSH 的 `serial`，不对应 `emit` |
| `serial` 与 `SerialAsync` | 在 A 处停止，抛出 A | 相同 | 一致 |
| `bail` 与 `BailAsync` | 在 A 处停止，抛出 A | 相同 | 一致 |
| `parallel` 与 `ParallelAsync` | 三个都执行，汇总 A、B | 相同。消息前缀相同，.NET 另在末尾附上各项原文 | 一致 |
| 通知式 `EmitContained` | 没有对应 | 三个都执行，不向调用方抛错，A、B 分别交给错误事件 | 只有 .NET 有 |
| 第一个监听器异步失败 | `emit` 不等待，失败写入该监听器的日志，后面照常执行，见[原始规格](../runtime/cordis/web/tests/dsh/cordis-core-emit.spec.ts) | `EmitAsync` 等待后停止并抛出原异常。通知式在它结束后才交给错误事件 | 不同 |

DSH `emit` 像通知式那样全部执行，又像并行那样把汇总错误抛给调用方，.NET 没有完全相同的派发。把 DSH 调用改写到 .NET 时，依赖「全部执行」的调用者选通知式或并行。把 .NET 调用改写到 DSH 时，依赖「遇错即停」的调用者选 `serial`。两端的这几种派发都不接受取消令牌。

| 调用者 | 所在端与派发 | 依赖的语义 | 跨端差异 |
| --- | --- | --- | --- |
| 开发者控制台的手动派发，[ConsoleApi](../runtime/cordis/src/Cordis.Console/ConsoleApi.cs) | 浏览器选择方式，.NET 执行。「emit」即 `EmitAsync` | 演示每种方式的原语义 | 唯一由浏览器选择 .NET 派发的地方。选「emit」时返回第一个异常的原文和类型，不是汇总错误，后面的监听器不执行，见[控制台用例](../runtime/cordis/tests/Cordis.Console.Tests/ConsoleCrossEndDispatchTests.cs)。只在独立的开发者控制台进程中出现，正式入口没有。 |
| 控制台的嵌套挂载场景，[ScenarioRunner](../runtime/cordis/src/Cordis.Console/ScenarioRunner.cs) | .NET，`EmitAsync` 与通知式对比 | 场景说明写明前者抛回、后者交给错误事件 | 与 .NET 契约一致 |
| Host 的监听计数，[HostRuntime](../host/Longe.Core/HostRuntime.cs) | .NET，`EmitAsync`，只有测试调用 | 每个应用一个监听器，只比较键并计数，从不抛错 | 两种语义结果相同 |
| 就绪事件，`ContextStartup` | .NET，`EmitAsync` | 任一就绪监听器失败即停止，启动失败 | DSH 核心没有同名派发 |
| 服务变更事件，`Registry` | .NET，每个服务键一次 `EmitAsync`，失败收集后汇总 | 同一键上前一个监听器失败，后面的不再执行，其他键照常 | DSH 用 `emit` 派发 `internal/service`，同一服务的监听器全部执行。Host 中唯一的订阅者是监督插件的恢复记录，不会抛错 |
| 错误事件的转发，`EventService` | .NET，`EmitAsync` 派发错误事件 | 错误监听器失败时改写标准错误输出 | DSH 写入监听器的日志 |
| 旧扩展的接口目录 `tool-cordis` | TypeScript，旧产品存档 | 描述旧产品的事件 | M1 不构建也不运行，未核对 |

### 二、嵌套依赖、隔离重绑定和停用后的重算

**库测试**，不经过 Host。

| 行为 | 用例 | 本机结果 |
| --- | --- | --- |
| 三层依赖下替换根服务、重启或移除中间提供者，每个清理只见自己激活时的实例，旧上下文不回落到后继 | [三层依赖](../tests/Longe.Host.Tests/NestedDependencyTests.cs) 7 项 | 通过 |
| 同一输入下的清理顺序 | 同上，DSH 一侧用本机临时脚本装载参照实现与 TypeScript 移植 | **行为差异。** .NET 先执行提供者自己的清理，再执行依赖者的清理。DSH 与 TypeScript 移植相反，依赖者清理时提供者仍可用。按 .NET 现状固定，已写进[待裁定问题](../semantics/host/open-questions.md)。替换根服务这一触发方式在 TypeScript 一侧没有建立起来，未比较 |
| 替换服务时清理与重试沿用原实例 | [服务身份](../tests/Longe.Host.Tests/InjectedServiceTests.cs) 5 项 | 通过 |
| 隔离作用域不回退到父服务 | DSH 原始规格 `core-rc12`、`core-lifecycle`，对照中的命名隔离 | 通过，只在 TypeScript。.NET 没有隔离配置 |
| 隔离列表变化之后的重绑定 | 两端都没有用例 | 未验证 |
| 停用提供者后依赖者转入等待，再启用时以新实例重算一次 | 控制台管理的停用用例与[再启用用例](../runtime/cordis/tests/Cordis.Console.Tests/ConsoleDisabledRecomputeTests.cs) | 通过 |
| 配置补丁停用子项后撤回 | 对照中的补丁撤回，原始规格 `include-journal` | 通过，只在 TypeScript |

**正式入口**，见用例 `test_s5_nested_scopes_rebinding_and_recompute_on_the_real_entry`。Host 自身的嵌套依次为监督、应用目录、每个运行中的应用各一个作用域。

| 行为 | 本机结果 |
| --- | --- |
| 空档案只有监督和应用目录。安装两个应用后各有一个作用域，活动数加二，服务不变。连续读取三次不重建 | 通过 |
| 停用 A 后 A 的作用域离开，B 的作用域标识不变，监督和应用目录不变，A 的旧凭据被拒。同一请求再次送达只得到原回执，运行时不变 | 通过 |
| 重新启用 A，换用新的作用域与代次，B 不变，旧凭据仍被拒 | 通过 |
| 试启动失败的升级不留下作用域，活动、等待和失败数都不变 | 通过 |
| 成功升级后 A 再次换用作用域，代次加一，B 不变，上一张凭据失效 | 通过 |
| 重启后作用域按安装记录恢复，代次一致，服务不变 | 通过 |
| 组合配置的停用重算、隔离重绑定、提供者替换 | 正式入口无法触发。Host 的组合固定为两项，用户不能修改。是否需要入口待裁定 |

### 三、受信扩展与普通包

**库测试**，Cordis 的独立工程，不经过 Host。

| 行为 | 代表用例 | 本机结果 |
| --- | --- | --- |
| 热替换成功 | 热更新的 `Reload_swaps_the_mounted_plugin`、`Repeated_replacements_retire_and_reclaim_alcs`，脚本的 `Twenty_updates_release_validation_and_candidate_alcs_on_undefine_or_dispose` | 通过 |
| 重复依赖与共享类型身份 | 插件装载的 `Contract_loaded_in_default_context_is_shared_not_reloaded`、`Host_loaded_dependency_conflict_is_reported_and_not_double_loaded`，脚本的 `Two_collectible_script_alcs_see_the_same_contract_type_instance`，热更新的 `Start_rejects_duplicate_service_providers` | 通过 |
| 清理竞态 | 脚本的 `Stop_or_undefine_joins_the_exact_inflight_mount`、`Concurrent_run_and_stop_leave_a_single_verifiable_outcome`、`Stale_pending_handle_transition_cannot_take_over_new_generation`，热更新的 `Retention_fence_prevents_inflight_candidate_or_restore_publication`、`Dispose_drains_an_operation_accepted_before_the_gate_closed` | 通过 |
| 失败回退 | 热更新的 `Broken_source_keeps_the_previous_version_and_reports`、`Failing_apply_keeps_the_previous_version_and_reports`，脚本的 `V2_sync_failure_restores_exact_v1`、`Rollback_failure_restores_v2_and_double_failure_faults`，组合装载的 `Failed_candidate_cleans_effects_and_restores_last_good_service` | 通过 |
| 监督告警 | 热更新的 `Throwing_observer_becomes_its_own_contained_incident`、`Background_rescan_unmount_failure_is_one_correlated_incident`，监督的 `Fiber_failed_degrades_then_active_recovers_to_healthy`、`Composition_rollback_failed_is_faulted_and_sticky` | 通过 |
| 旧仓监听器遇到刷新失败 | DSH 原始规格 `vendor-hmr-include` | 通过 |
| 开发者控制台在浏览器中断线重连 | [控制台浏览器用例](../tests/browser/console.test.mjs)与专用测试进程 | 本机未验证，代码限定 Linux |

**正式入口**，见用例 `test_s5_ordinary_packages_get_no_script_loader_or_management_entry`。

| 行为 | 本机结果 |
| --- | --- |
| 构建产物不含热更新、脚本、插件装载、开发者控制台和 Roslyn 编译器的程序集，只有 Cordis 核心、组合装载和监督 | 通过 |
| 用所有者凭据访问开发者控制台的接口，均不存在 | 通过 |
| 应用凭据调用脚本、装载、控制台和停用操作均被拒绝。把应用凭据当作所有者凭据读取状态或提交操作均被拒绝，应用仍为启用 | 通过 |
| 声明 `host.script`、`loader.manage`、`console.admin` 的包，作者工具在签名前拒绝。只声明读取的对照包能正常预检 | 通过。Host 自身的预检拒绝见进程内用例 `A37_AdmissionAndConfirmationAreIndependentOfTheFileName` |
| 受信扩展的热更新、重复依赖、清理竞态、失败回退和监督告警 | 正式入口没有受信扩展，无法从用户入口复核。已写进待裁定问题 |

### 四、平台

下列 6 项需要 Windows 控制台信号或 Windows 文件共享拒删，在这台 Mac 上由测试运行器按声明跳过。**本机未验证，不声称一致。**

- `Longe.LocalStorage.Tests.OwnerOnlyPathTests.Delete_file_reports_an_external_hold_as_transient_contention_not_a_security_failure`
- `Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_callback_throw_does_not_skip_remaining_callbacks_or_cancellation`
- `Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_failing_token_callbacks_do_not_block_cancellation`
- `Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_dispose_waits_for_in_flight_dispatch_without_console_lock_inversion`
- `Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_second_signal_forces_exit_130`
- `Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_event_after_dispose_does_not_reach_the_disposed_instance`

旧仓 17 个 Lean 模型本轮没有改动，没有重跑。

## M1 还要验证

| 按优先顺序 | 现状与关闭条件 |
| --- | --- |
| 两端事件语义 | 同一输入的结果和调用者已逐项核对，见第一节。差异已写明，不记为一致。旧 .NET 契约保持不变。 |
| 嵌套依赖和隔离 | 正式入口上应用这一层的重算与重绑定通过。提供者与依赖者的清理顺序和 DSH 相反，待裁定。隔离列表变化后的重绑定两端都没有用例，未验证。组合层是否需要正式入口待裁定。 |
| 配置和热更新 | 库测试通过，正式入口只核对了普通包被拒。受信扩展有没有正式入口待裁定。控制台断线重连本机未验证。文件损坏恢复和多进程并发写回仍未覆盖。 |
| 平台与交接 | Windows 的 6 项本机未验证。旧版 Lean 4.34.1 复测、实体设备断网、宿主启动和可取消任务的回收证据见 [#14](https://github.com/xnoetic/longe/issues/14)。 |
