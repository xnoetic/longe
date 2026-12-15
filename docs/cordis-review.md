# 从旧仓复用 Cordis 的评审

[实施顺序](build-order.md) · [复用 #8](https://github.com/xnoetic/longe/issues/8) · [对拍 #13](https://github.com/xnoetic/longe/issues/13) · [验收 #14](https://github.com/xnoetic/longe/issues/14)

## 结论

**保留 Cordis 作为内部框架，Longe Host 负责本机应用管理。** 旧仓对标 Cordis 的实现可以直接承担插件生命周期。保留已验证的逻辑、测试和模型。Host 只补应用签名、用户选择、安装记录、应用凭据和管理页面。安装决定持久化一次。运行中服务、窗口和诊断都从这份决定恢复，不能分别写一份「已安装」。

这份评审核对的是 [longe-legacy 7d9f6a6](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4) 与 [DSH bb6cdc3](https://github.com/deepseek-ai/deepseek-harness/tree/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87)。旧仓的浏览器分支起源于 DSH `5badb150`，后续独立维护。源码相似、编译通过、上游用例通过和 Host 完成集成，分别取证。[项目验收](m1-verification.md)只记录实际执行结果。

## 先复用的七个项目

七个生产项目共 98 个文件。七套测试和一个停机测试进程共 73 个文件。另保留 17 个 Cordis Lean 模型、对应实现锚点和 5 条历史缺陷记录。旧仓模型的 Lean 版本与本仓 XP 模型独立，不能把复制文件算作证明通过。

| 项目 | 读过的关键路径 | Longe 中的责任与反例 |
| --- | --- | --- |
| [Cordis](../runtime/cordis/src/Cordis/Context.cs) | `Context.Plugin` 把子句柄登记在父作用域，再开始激活。`PluginHandle` 跟踪异步就绪、重启和清理。`Registry.SnapshotRuntime` 同时取服务与实例。 | 新版直接持有真实上下文。以作用域回收服务和事件，不能只把按钮改成「已停用」。运行时的激活计数不替代安装代次。 |
| [Loader](../runtime/cordis/src/Cordis.Loader/CompositionLoader.cs) | 递归读取 include，按顺序叠加 patch，按稳定 ID 挂载。`MountedComposition` 在修订冲突、失败回退和必须回收时分别处理。 | 由 Host 控制可信组合。普通包不能把一段 YAML 或表达式作为宿主配置执行。 |
| [Hmr](../runtime/cordis/src/Cordis.Hmr/HotReloadCoordinator.cs) | 文件观察、错误观察者、协调器、热更新事实和 volatile 配置独立。 | 可信配置更新复用此路径。监视器重复通知不能代表用户确认升级。 |
| [PluginLoading](../runtime/cordis/src/Cordis.PluginLoading/PluginLoadContext.cs) | 共享程序集身份、冲突诊断、退役跟踪。 | 避免同一契约出现两套类型身份。程序集卸载不提供进程隔离，未知 DLL 不因签名合法就可执行。 |
| [Scripting](../runtime/cordis/src/Cordis.Scripting/DynamicPackageRegistry.Swap.cs) | Roslyn 编译、候选替换、回退与清理共享同一注册表。 | 留给可信开发扩展。旧仓动态插件服务明确说明 C# 程序集可触达真实上下文。不得把它当成不可信包沙箱。 |
| [Supervision](../runtime/cordis/src/Cordis.Supervision/LifecycleSupervisorPlugin.cs) | 提供生命周期监督及边界注册，记录事件、故障和退出信号。 | 宿主启动装配监督。设备故障与单个应用故障区分。用户页面仅展示必要事实，不输出令牌、路径或异常正文。 |
| [Console](../runtime/cordis/src/Cordis.Console/ConsolePlugin.cs) | 独立 HTTP 服务、可信来源、管理 API、事件流、脚本试验及面板资源共存。 | 复用观测能力和开发者控制台。正常启动不额外监听 8385，不注册脚本、试验或演示入口。 |

## DSH 对照标准

比较对象为 [DSH 维护的框架](https://github.com/deepseek-ai/deepseek-harness/blob/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87/vendor/README.md) 和 [使用语义](https://github.com/deepseek-ai/deepseek-harness/blob/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87/docs/cordis-primer.zh.md)。将旧仓 `web/vendor` 与 DSH `vendor` 的 cordis、cosmokit、group、include、loader、schemastery、timer 按相对路径和 Git blob 比较。旧仓 59 个文件，DSH 64 个。26 个完全相同，33 个有差异，包括包作用域和文档。DSH 另有 `include/src/journal.ts`、`include/src/patch.ts`、`loader/src/resolve.ts` 和两份 timer 语言资源。旧仓已在别处实现部分功能，不能按新增文件个数推断行为缺口。

| 检查点 | 已找到的实现 | #13 必须实际核对的反例 |
| --- | --- | --- |
| 激活和服务读取 | .NET 的注入、状态切换、清理与浏览器的 fiber。DSH 新版有 `committed` 依赖视图和 `locate` 服务定位。 | 提供者退出时旧消费者的清理是否仍看到原实例，隔离作用域能否意外回退到父服务。 |
| effect 与回收 | 旧仓 `Context.OwnEffect` 已存在。早期论文差距说明不再准确。 | 发布和撤销竞态、嵌套 inject、释放失败可诊断，重试不重复发布。 |
| 事件 | emit、parallel、serial、bail、waterfall 五种形态，另有 once、prepend 和过滤。 | 一名观察者同步抛错时其他观察者能否执行，异常能否汇总。环绕监听器不调用 next 时短路，调用后按栈序返回。 |
| 配置和装载 | .NET 组合器以及浏览器的 Include、Loader。DSH 新版增加配置变更记录和项目级解析。 | 嵌套配置延迟插值、disabled 重算、重复 ID、位置诊断和补丁撤销。仅在可信作者环境验证 `!!js`。 |
| 开发扩展 | 旧仓浏览器与 .NET 各有热替换和动态包调用路径，额外依赖旧服务。 | 相同依赖重复加载、撤销后晚到的回调、替换失败和控制台断线重连。区分开发者权限与应用权限。 |

## 哪些对照已有实测

[运行时来源与改动](../runtime/cordis/README.md)列出迁入清单、改动文件、原始许可证和重跑方法。[反例与实测明细](cordis-conformance.md)按固定版本列出 13 份运行时脚本，区分修改前后的结果。以下为 [#13](https://github.com/xnoetic/longe/issues/13) 的本轮边界。保留既有调用方依赖的差异。下表区分 M1 的实测范围和不能据此承诺的能力。

| 行为 | 本轮实际结果 | 证据边界 |
| --- | --- | --- |
| 事件、服务与回收 | 13 组，含与 .NET 共用的两类输入（五种派发错误对照与短路/取消）。另在实际 Host 中核对嵌套依赖、正式入口作用域重算、取消、释放和重新绑定。 | .NET 等待调用遇错即停，DSH 同步通知汇总错误，按各自契约检查。三层依赖下提供者与依赖者的清理顺序两端相反，已记入[待裁定问题](../semantics/host/open-questions.md)。隔离列表变化后的重绑定未覆盖。 |
| 定时任务 | 6 组，同一迭代器里两个等待者的正常、异常、作用域销毁，另测取消超时、节流与防抖。 | 应用内输入监听和待执行的保存另在真实签名包中复验。未做长期负载测试。 |
| 配置求值 | 4 组，核验表达式类型、上下文插值、易变配置与原始比较。上游原始规格另验错误定位和项目级模块解析。 | 停用后的依赖变化已在宿主和独立控制台分别检查。普通包不接受开发者配置。 |
| 配置补丁 | 4 组，撤销停用、替换嵌套组、输入脱离和错误诊断。另测主文件与上层补丁分别写回、合并、冲突、只读恢复。 | 另验受信临时文件及候选失败回退。未覆盖任意项目的多进程并发写回。 |
| 服务端与开发者控制台 | 八套 .NET 工程（计入平台专项共 1,207 项，含本轮新增 2 项）及原生 Windows 专项 6 项分别通过。独立控制台验证 9 个面板模块和内置动态包页、状态流、失败回退与重连后的同一告警。正式入口构建不含热更新、脚本、装载、控制台和 Roslyn 程序集，普通包不能取得管理入口。 | 状态重建不证明断线期间每条事件都可逐条重放。未向普通包开放开发者管理能力。 |

## 把产品耦合拆在哪里

| 可沿用的代码 | 需要重接的边界 | 验收 |
| --- | --- | --- |
| [制品归档](../runtime/cordis/src/Longe.PluginArtifacts/PluginArtifactArchive.cs)、[目录快照](../runtime/cordis/src/Longe.LocalStorage/LocalContentSnapshot.cs) | 保留路径、重复名、符号链接和体积限制，保留清单、内容与归档三种摘要。身份信任与确认在 Host 处理。 | 预检后替换同一文件、同一应用换签名者、恶意归档都不能接管内容。 |
| [旧安装器](https://github.com/xnoetic/longe-legacy/blob/7d9f6a6c78c72ac2d0db4843995c2861809e18a4/src/Longe.PluginPackages/PluginInstaller.cs) 及清单准入 | 老安装器还会处理配置补丁、内置模板与旧 profile。旧项目引用账号、引导、客户端模块、注册表和演化模块。抽取准入与 ABI 判定，保留新版单写者。 | 离线无账号能启动。不能让商店补丁绕过用户决定。 |
| 旧控制台壳、九个面板、检查器、动态运行器和 HMR | 保留旧服务的接口证据，重接身份、受信入口和构建依赖。仅来自当前进程的实际状态进入普通管理页。 | 产品首页没有假插件、演示事件或脚本执行控件。仅存档的适配器不得计入已接通的能力。 |
| [Agent、Skills 和四种模式的源码与依赖](legacy-apps.md) | 保留会话、模型、技能、编辑器和领域服务。依赖旧模式选择、全局配置、账号、市场或跨应用数据的地方做显式适配。 | M2 工作台与其他应用走同一准入。每迁一个应用，独立验证安装、升级、移除和数据归属。 |

**评审结论的使用条件**　后续接入先检查旧仓源码和对应反例。若继续沿用旧实现，就在新仓持续跑原用例。若有差异，先写明哪条用户需求或边界发生变化，再决定补丁、适配或替换。
