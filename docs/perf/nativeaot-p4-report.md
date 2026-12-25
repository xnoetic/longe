# M12 P4 二期 NativeAOT 迁移与路由契约对拍报告

[桌面客户端规划](../desktop-app-plan.md) · [路由契约清册](../../contracts/ROUTES.md) · [项目裁定](../../semantics/decisions.md) · [任务 #239](https://github.com/xnoetic/longe/issues/239)

> **报告性质**　本文记录 [#239](https://github.com/xnoetic/longe/issues/239) 在本机 macOS arm64 完成 `.NET 10 NativeAOT`（`Microsoft.DotNet.ILCompiler 10.0.16`、`TreatWarningsAsErrors=true`、零告警吞噬）编译、`EndpointDataSource` 全路由契约覆盖门禁（`contracts/ROUTES.md`）、JIT 与 NativeAOT 双轨对拍、D-99 包布局体积拆分、M11 SQLite / `libe_sqlite3.dylib` 验证以及 `osx-x64` 跨架构构建核对的实测结果。原始构建产物与 `artifacts/verification/*` **均未入仓**。
>
> **基线与范围声明**　对比基线取自 [#236](https://github.com/xnoetic/longe/issues/236)（`origin/feat/m12-pr0-perf-baseline:docs/perf/pr0-baseline-macos-arm64.md`）。本报告的 `T0→T2` 与 `phys_footprint` 实测使用**干净开发档案**（预装 0 个外部应用、1 个随附目录项），与 PR-0 基线（`Debug` + JIT + 2,048 会话 + 7 个已装应用 + 12 条接线）的夹具规模不同，下文表格逐项列明差异，不混为一谈。

## 1. 硬件、工具链与红线合规

| 维度 | 实测值 |
| --- | --- |
| 机型 / 芯片 / 内存 | `Mac16,11` · `Apple M4 Pro` · `24 GiB`（`25,769,803,776 B`） |
| 操作系统 | `macOS 26.6.2`（`25G83`，Darwin `arm64`） |
| .NET SDK / NativeAOT 编译器 | `.NET SDK 10.0.100` · `Microsoft.DotNet.ILCompiler 10.0.16`（通过 `KnownILCompilerPack` + `RuntimeFrameworkVersion=10.0.16` 修复 `10.0.0`/`10.0.13` 受影响的 `GHSA-p3jp-9v83-76w9` / `NU1903`） |
| 编译红线 | 坚持 `.NET 10 NativeAOT`；全程保持 `TreatWarningsAsErrors=true`；**零** `<NoWarn>`、**零** `#pragma warning disable`、**零** `[UnconditionalSuppressMessage]` |
| 构建命令（arm64） | `dotnet publish host/Longe.Host/Longe.Host.csproj -c Release -r osx-arm64 -p:LongePublishAot=true -o artifacts/aot/osx-arm64`（**0 警告，0 错误**） |
| 构建命令（x64 跨架构） | `dotnet publish host/Longe.Host/Longe.Host.csproj -c Release -r osx-x64 -p:LongePublishAot=true -o artifacts/aot/osx-x64`（**0 警告，0 错误**） |
| 本地验证纪律 | 全程本机 macOS arm64，零容器，零 calltable，零公开上传/发布（D-20、D-21） |

> 说明：使用 `-p:LongePublishAot=true`（在 [Longe.Host.csproj](../../host/Longe.Host/Longe.Host.csproj) 内开启 `PublishAot` 与 `RuntimeFrameworkVersion=10.0.16`），避免全局 `-p:PublishAot=true` 把 SDK `10.0.100` 自带的 `Microsoft.DotNet.ILCompiler 10.0.0` 漏洞包传播到 9 个类库项目。

## 2. 三处 NativeAOT 阻塞消除情况

基线诊断（迁前 `-p:TreatWarningsAsErrors=false`）：全图共 **514 条告警**（源码 406 条分布于 46 个文件：`Cordis` 6、`Cordis.Loader` 68、`Longe.Core` 19、`Longe.Agent.Core` 45、`Longe.Agent` 123、`Longe.Host` 145 含 1 条 `IL3000`；另含 `YamlDotNet` `IL2104` + `IL3053`）。`Longe.Terminal`、`Cordis.Supervision`、`Longe.PluginArtifacts`、`Longe.LocalStorage` 基线即零告警。

### 2.1 阻塞 ①：`Cordis.Loader` 配置映射反射 → 源生成

- 新增 Roslyn `IIncrementalGenerator`：[CordisConfigGenerator.cs](../../runtime/cordis/src/Cordis.Loader.Generator/CordisConfigGenerator.cs)（`netstandard2.0`，按 SDK `10.0.100` 固定 `Microsoft.CodeAnalysis.CSharp 5.0.0`），为 `[CordisConfig]` 以及 `PluginCatalog.Register<TConfig>` / `RegisterExternal<TConfig>` 生成 `IConfigAdapter` 与 `[ModuleInitializer]` 注册代码，覆盖 `[YamlMember(Alias=...)]`、未知属性拒收、`VolatileRef<T>`、`JsonElement`、嵌套对象、无反射 `DataAnnotations` 校验与默认值/schema 导出。
- 在 `Cordis` 与 `Cordis.Loader` 引入特性开关 `Cordis.EnableReflectionVolatile`、`Cordis.Loader.EnableReflectionConfig`；[Longe.Host.csproj](../../host/Longe.Host/Longe.Host.csproj) 在 `PublishAot=true` 时将二者设为 `false` 并启用 `Trim="true"`，使 ILC 完整裁剪掉反射回退分支。
- 更新 `build/check-cordis.py` 已审差异 SHA-256（581 份遗产文件，543 未变，38 份已审差异，17 个模型根）。

### 2.2 阻塞 ②：`YamlDotNet` 与全链路 `System.Text.Json` 源生成

- 新增 [YamlValueReader.cs](../../runtime/cordis/src/Cordis.Loader/YamlValueReader.cs)，完全基于零反射的 `YamlDotNet.RepresentationModel`（`YamlStream`）与 `LoaderJsonContext`；去除对 `DeserializerBuilder` 反射反序列化器的依赖，消除 `IL2104` / `IL3053`。
- 为全部运行时程序集补齐严格源生成上下文：
  - [CoreJsonContext.cs](../../host/Longe.Core/CoreJsonContext.cs)（`Longe.Core`）
  - [AgentCoreJsonContext.cs](../../runtime/workbench/Longe.Agent.Core/AgentCoreJsonContext.cs)（`Longe.Agent.Core`）
  - [AgentJsonContext.cs](../../runtime/workbench/Longe.Agent/AgentJsonContext.cs)（`Longe.Agent`，32 个文件，123 条 `IL2026`/`IL3050` 全部清零，零回退零抑制）
  - [HostJsonContext.cs](../../host/Longe.Host/HostJsonContext.cs)（`Longe.Host`，`Strict` / `Compact` / `Web` 三档）
- 修复两处真实运行时/AOT 缺陷：
  1. `TerminalRoutes.cs` 的 `/api/terminal/follow` 显式转为 `RequestDelegate`，消除 ASP.NET Core RequestDelegateGenerator 的 `CS9144` 拦截器签名不匹配；
  2. `ApplicationServices.Catalogue()` 从匿名 `object[]` 改为强类型 `CatalogueEntry[]` 并在 `HostJsonContext` 注册（双轨对拍实测中捕获并修复原 `GET /api/catalogue` 500 故障）；
  3. 全仓浏览器验收 `S-19..S-24` 捕获并修复 `Longe.Core` 中 5 处匿名 `HostError`/`Offer` `Detail` 载荷，改为强类型记录（`IncompatibleContractDetail`、`DeveloperModeRefusalDetail`、`DataVersionChangedDetail`），并在 `HostJsonContext` 注册全部明细数组类型（`TakeoverLine[]`、`DependencyIssue[]`、`AppRef[]`、`string`）及将 `ErrorDetailPayload.Detail` 收敛为 `JsonElement`。
- 修复 `Program.cs` 中 `Assembly.Location` 的 `IL3000` 告警（改用 `Path.Combine(AppContext.BaseDirectory, "Longe.Host.dll")`）。
- `DocumentService.cs` 迁移到 `AgentJsonContext` 后按仓内惯例通过 `build/PrepareBundledApp -- --write --rotate-development-fixture` 轮换开发目录签名。

### 2.3 阻塞 ③：M11 SQLite（`Microsoft.Data.Sqlite 10.0.9` / `SQLitePCLRaw.lib.e_sqlite3 2.1.14`）

> 说明：截至基线 `2e327fe`，PR `#222`（向 `Longe.Agent.csproj` 引入 SQLite）尚未合入 `main`；本项以独立 NativeAOT 探针（`TreatWarningsAsErrors=true`）实测确认以下事实。

- **裁剪/AOT 告警**：`Microsoft.Data.Sqlite 10.0.9` + `SQLitePCLRaw.lib.e_sqlite3 2.1.14` 在 `PublishAot=true` + `TreatWarningsAsErrors=true` 下 **0 裁剪/AOT 告警**（`IL2026` / `IL3050` / `IL2104` / `IL3053` 均为空）。
- **内置 vs 系统 SQLite 版本**：随包 `libe_sqlite3.dylib`（`1,714,256 B` ≈ `1.63 MiB`，Mach-O arm64，`@rpath/libe_sqlite3.dylib`，linker adhoc 签名无 Team ID）提供 **SQLite `3.54.0`**；本机 `macOS 26.6.2` 系统 `sqlite3 --version` 为 **`3.51.0`**（`/usr/lib/libsqlite3.dylib` 位于 dyld shared cache，磁盘无独立文件）。
- **D-99 包内放置与加载路径实测**：
  - 把二进制置于 `Longe.app/Contents/Helpers/`、把 `libe_sqlite3.dylib` 置于 `Longe.app/Contents/Resources/runtime/` 时，默认 P/Invoke 查找失败（`EXIT=134`，`DllNotFoundException`）；
  - 注册 `NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly, ...)` 解析至 `../Resources/runtime/libe_sqlite3.dylib` 后成功加载并返回 `resolved=3.54.0`。
- **Hardened Runtime 签名约束**：开启 Hardened Runtime（`codesign --options runtime`）后，adhoc 签名因缺少共同 Team ID 被 macOS Library Validation 拒绝（`LOADED=False`）；正式打包必须按 [desktop-app-plan.md](../desktop-app-plan.md) §5.3 用同一 Developer ID Team ID 对 `libe_sqlite3.dylib` 与可执行文件同步重签，**禁止**为加载库而放宽 `disable-library-validation`（临时禁用校验的对照测试确认 `LOADED=True resolved=3.54.0`）。

## 3. 全路由契约覆盖门禁（`ROUTES.md`）与双轨对拍

- **单一路由注册入口**：[HostRoutes.cs](../../host/Longe.Host/HostRoutes.cs) 由 `Program.cs` 与 [RouteContractTests.cs](../../tests/Longe.Host.Tests/RouteContractTests.cs) 共用；后者在 `await app.StartAsync()` 后通过 `((IEndpointRouteBuilder)app).DataSources` 执行运行时自省，核对全部 `// route:`、`// ws-op:`、`// pipe-verb:` 注解并校验 [contracts/ROUTES.md](../../contracts/ROUTES.md) 无漂移。
- **覆盖汇总**（详见 [contracts/ROUTES.md](../../contracts/ROUTES.md)）：
  - 运行时自省实时路由总数：**113**（`/health/{live|startup|ready}`、REST、`/api/terminal/follow` NDJSON、`/api/wiring/follow` WebSocket 与 51 个静态资源）
  - 已配 `// route:` 契约注解：**113**（未覆盖 **0**，过期注解 **0**）
  - `/api/wiring/follow` WebSocket 帧协议条目：**11**
  - `#238` 匿名管道控制动词清单：**7**（独立契约表，待 PR `#255` 合入后直接对拍）
- **双轨对拍脚本**：[run-route-parity.py](../../tools/aot/run-route-parity.py)（纯 Python 3 标准库含 RFC 6455 WebSocket 客户端），已接入 `build/verify.py` 的 `nativeaot-parity` 步骤。
- **实测结果**：`Route parity: 113 routes, 114 checks, 0 diffs`（含未鉴权 `GET /api/state` 401、`/api/wiring/follow` 非法 `Origin` 拒连、WebSocket `hello` / `refused` / `result DENIED` / 空 `page` 断连、`/api/terminal/follow` NDJSON 首帧键集合、全部静态资源 SHA-256 与安全响应头、`GET /api/catalogue` 200 返回 1 项随附目录）。
  - 注：无头对拍中对 `POST /api/developer/folder` 与 `POST /api/preferences/instructions-folder` 使用 `lg` 身份验证仅限 UI 调用的 `403 DENIED` 守卫（`ProjectPicker.Command` 硬编码调用 `/usr/bin/osascript` 弹出 GUI 对话框，不为其注入生产绕过开关；命令构造与输出解析由 `ProjectPickerTests` 12+ 单测覆盖）。
  - 动态字段仅对明确路径做强类型占位归一化：`freeBytes`、`operationGeneration`、`generation` 须为正整数，`scanId` 须匹配 24 位小写十六进制，`scannedAt` 须含 ISO 时间分隔符 `T`；其余字段均逐字严格比对。

## 4. 启动耗时、`phys_footprint` 与 D-99 包布局体积对照

> 内存统一取 `/usr/bin/footprint -p <pid>` 的 **`phys_footprint`**；NativeAOT 与 Release JIT 为同机 5 轮干净开发档案实测（`run-route-parity.py --runs 5`）。

| 指标 | `#236` PR-0 基线（Debug + JIT，2,048 会话 / 7 应用 / 12 接线） | Release JIT（干净档案，5 轮） | Release NativeAOT `osx-arm64`（干净档案，5 轮） | 说明 |
| --- | ---: | ---: | ---: | --- |
| `T0 → T2` 逐轮 (ms) | — | `498.9 / 366.1 / 374.9 / 368.6 / 427.6` | `96.2 / 90.8 / 90.3 / 86.7 / 89.2` | 注：首轮新生成二进制曾观测到 `1,216.3 ms` 首次系统扫描抖动，次轮起稳定在 `79–101 ms` |
| `T0 → T2` p50 (ms) | `4,550.212`（min `2,572.127`，max `9,361.828`） | **`374.897`** | **`90.332`** | 同夹具下 NativeAOT 较 Release JIT 快 **4.15×** |
| `phys_footprint` 就绪 (MB) | `92`（90–99；列出 2,048 会话后 `216`） | **`80.0`**（5/5 轮一致） | **`36.0`**（5/5 轮一致） | 同夹具下较 Release JIT 降低 **55.0%**（减少 **44 MB**） |

### 4.1 D-99 包布局体积拆分（分列 Host 与托管运行时）

| 组件 | 架构 | 实测字节 / 体积 | 打包去向（对齐 D-99） |
| --- | --- | ---: | --- |
| `Longe.Host`（NativeAOT 可执行文件） | `osx-arm64` | `34,764,680 B`（**`33.15 MiB`**） | `Contents/Helpers/longe-host`（移除 `allow-jit`） |
| `Longe.Host`（NativeAOT 跨架构构建） | `osx-x64` | `35,916,288 B`（**`34.25 MiB`**） | 跨架构构建已编过，运行未验证（D-20） |
| `web/` 静态前端资源 | 架构无关 | `1,616,307 B`（**`1.54 MiB`**） | `Contents/Resources/` |
| `libe_sqlite3.dylib`（SQLite `3.54.0`） | `osx-arm64` | `1,714,256 B`（**`1.63 MiB`**） | `Contents/Resources/runtime/`（随应用 Team ID 重签） |
| D-99 托管运行时基线（`jit-sc` 全量去除应用 DLL 与 `web/`） | `osx-arm64` | `116,666,072 B`（**`111.26 MiB`**） | `Contents/Resources/runtime/` + `Contents/Helpers/` 带 `allow-jit` 启动器 |
| 对照：自包含 JIT `Longe.Host` 整包（`artifacts/jit-sc/osx-arm64`） | `osx-arm64` | `129,614,284 B`（**`123.61 MiB`**） | 迁移前参考基线（其中应用 DLL 为 `10.81 MiB`） |
| 符号表 `Longe.Host.dSYM`（不随 `.app` 下发） | `arm64` / `x64` | `149.89 MiB` / `154.49 MiB` | 仅留构建机或符号归档 |

## 5. 跨架构构建与待联验边界（`outsideScope`）

- **`osx-x64` 跨架构构建**：`file artifacts/aot/osx-x64/Longe.Host` 返回 `Mach-O 64-bit executable x86_64`，**0 警告，0 错误**。按 D-20 如实标注：**「跨架构构建已编过，运行未验证」**（本机为 arm64，未在 Intel macOS 或 Rosetta 上执行运行对拍）。
- **`#241` 签名 `.app` 内 Sparkle 升级钥匙串回归**：待 `#241` 合入后联验，已列入 `build/verify.py` 的 `outsideScope`；迁入 NativeAOT 时须保持 `longe-host` 的代码签名标识与 Team ID 不变（详见 [desktop-app-plan.md](../desktop-app-plan.md) §4.5）。
- **`#238` 匿名管道控制动词实机对拍**：`contracts/ROUTES.md` 已登记 7 条动词清单，待 PR `#255` 合入 `main` 后在正式版 NativeAOT 管道上执行端到端回归。
- **M11 SQLite 宿主联编**：待 PR `#222` 合入后在完整 `Longe.Host` NativeAOT 产物上复核零告警与 `SetDllImportResolver` 加载路径。
- **2,048 会话大库 NativeAOT 复跑**：待 `#248`（PR-0 基准工具）合入 `main` 后，可对同一 2,048 会话夹具补充 NativeAOT 与 JIT 的 `T0→T2` 和列表内存峰值对照。
