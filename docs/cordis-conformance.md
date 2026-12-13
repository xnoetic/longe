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

上表合计 86 项。另有[旧仓的 7 项生命周期错误归因](../runtime/cordis/web/tests/cordis-lifecycle-origin.client.spec.ts)。即使同一错误被激活和清理各抛一次，仍能区分原始来源。复制或篡改错误元信息不能伪造来源。[另外的 25 组对照](../runtime/cordis/web/scripts/behavior.test.mjs)比较两个独立加载的实现，覆盖范围有重合，不能相加当成功能总数。

## M1 还要验证

| 按优先顺序 | 关闭条件 |
| --- | --- |
| 两端事件语义 | DSH 同步 `emit` 继续通知并汇总异常。[旧 .NET 测试](../runtime/cordis/tests/Cordis.Tests/EventsTests.cs)要求 `EmitAsync` 顺序等待且遇错停止，`EmitContained` 才会继续并记录失败。核对跨端调用者选择的 API、顺序、错误传递、取消和诊断。保留旧调用者依赖的语义。 |
| 嵌套依赖和隔离 | 通过管理入口切换包含嵌套依赖的受信扩展。检查旧实例、子作用域、重新绑定和失败重试，验证窗口、服务观察和权限回收的一致性。 |
| 配置和热更新 | 从受信入口使用真实配置文件，变更共享依赖，重复通知，候选失败后回退，观察控制台重连和监督告警。检查禁用后的重新计算和文件损坏恢复。保留普通包不能执行配置、脚本或管理请求的反例。 |
| 平台与交接 | [Windows 6 项旧库测试](m1-verification.md#d-19-语义定稿与平台复验)已在原生工作机逐一通过。仍需实体设备断网、宿主启动和可取消任务的回收证据。旧版 Lean 4.34.1 已在 [macOS 复验](m1-verification.md#合入前的界面复核)，Linux 兼容构建单列。见 [#14](https://github.com/xnoetic/longe/issues/14)。 |
