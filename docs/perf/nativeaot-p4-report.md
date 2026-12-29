# M12 P4 NativeAOT 候选构建与契约验证

[桌面客户端规划](../desktop-app-plan.md) · [路由清册](../../contracts/ROUTES.md) · [M11 大库基线](pr0-m11-macos-arm64.md) · [#239](https://github.com/xnoetic/longe/issues/239)

**默认构建仍用 ReadyToRun（R2R）。** 这台 Mac 上，NativeAOT 的首次正式交接用了 1,969.853 ms，后两轮分别为 90.921 和 94.686 ms。JIT 的三轮为 301.985、257.166 和 249.260 ms。NativeAOT 的首次代价很大，三轮结果不足以预测普通用户启动的分布。完整应用还需要计入 WebKit、会话列表、输入、签名与升级。

## 构建与加载

测量机为 Apple M4 Pro、24 GiB、macOS 26.6.2（25G83）、arm64、.NET SDK 10.0.100。候选 `c53c7bb1` 使用 .NET 10.0.16 的 NativeAOT 工具链。两个目标均以 `Release` 自包含模式编译，保留 `TreatWarningsAsErrors` 和 `-warnaserror`。下表只列发布目录里的两个文件。未在 Intel 设备上运行。

| 目标 | Host（字节） | SQLite（字节） | 执行情况 |
| --- | ---: | ---: | --- |
| osx-arm64 | 44,449,992 | 1,714,256 | 已运行 |
| osx-x64 | 45,895,680 | 1,737,920 | 仅交叉编译，运行未验证 |

- [CordisConfigGenerator](../../runtime/cordis/src/Cordis.Loader.Generator/CordisConfigGenerator.cs) 为配置映射生成静态代码。AOT 关闭 `Cordis.Loader.EnableReflectionConfig` 和 `Cordis.EnableReflectionVolatile`。[YamlValueReader](../../runtime/cordis/src/Cordis.Loader/YamlValueReader.cs) 从 YAML 表示树读取值。
- Host、Core、Agent 和 Agent.Core 采用明确注册的 `System.Text.Json` 类型。回归范围涵盖应用目录及错误详情、管道、技能库查询、任务日志与租约、记忆快照和足迹公开四列。旧候选的 `GET /api/catalogue` 曾返回 500，缺失技能库查询参数类型也会造成运行时错误。
- Host 已和 M11 使用的 `Microsoft.Data.Sqlite 10.0.9`、`SQLitePCLRaw.lib.e_sqlite3 2.1.14` 联编。两种架构的严格发布日志均未见警告。包内库加载与同团队签名另行验证。
- 早期 arm64 发布在生成 dSYM 时遇到 SDK 的 Swift 模块缓存缺失，且 `dwarfdump --verify` 报告重叠的异常处理区间。现在 [macOS Release 构建](../../host/Longe.Host/Longe.Host.csproj) 生成链接地址映射，映射留在构建目录。门禁用 [apple_link_map.py](../../build/apple_link_map.py) 核对架构、入口和运行时调试头，记录 Mach-O UUID、映射与镜像摘要。链接映射不含 dSYM 的源行级信息。Debug 沿用 SDK 配置。

## 随附应用的工作进程

按 D-99，NativeAOT 候选在发布目录的 `worker/` 中保留一个自包含的 Longe.BundledWorker 和共享 .NET 运行时。拾页与技能库沿用同一启动器，应用包只带托管程序集。上表的历史镜像大小未计入这部分。macOS arm64 本机使用 .NET 10.0.16 发布时，整个 `worker/` 目录约占 83 MiB（磁盘用量）。运行时缺件或启动器被符号链接替换时，宿主按 R-41 拒绝启动。

## 非空会话组与权限回归

首次主干合流的路由对拍中，向 `/api/rail/groups` 提交空数组命中了无需写盘的分支。随后整树验收失败，暴露出保存非空折叠列表时选错了序列化上下文。现在使用 Host 的显式类型元数据。路由检查仍保留空数组样本，另在同一检查中保存非空列表、拒绝旧修订写入并重新读取，逐个验证状态码与内容。旧版文件通过独立的严格结构验证。首轮完整检查还发现团队回执、测试夹具序列化和拾页目录检查失败，整树结论以修复后重跑为准。

## 入口和回执

[清册](../../contracts/ROUTES.md) 由 `RouteContractTests` 根据 `EndpointDataSource` 与测试注解生成。修改路由时应先补测试，再用 `LONGE_UPDATE_ROUTES=1 dotnet test tests/Longe.Host.Tests --filter RouteContractTests` 更新清册。[本机门禁](../../build/verify.py) 在新的输出目录构建 JIT 与 NativeAOT，检查原生 SQLite 和映射文件，运行相同的 [HTTP、WebSocket](../../tools/aot/run-route-parity.py) 与 [生产管道](../../tools/aot/pipe_parity.py) 用例。

- `c53c7bb1` 双轨各请求了全部 151 条清册路由，含附加检查共 156 项，差异 0 项。静态资源核对摘要，HTTP 比对状态、安全响应头和规范化载荷，终端流检查首帧。动态路径含不存在的对象，写请求含拒绝样本。覆盖每个入口并不代表每条业务分支都已运行。
- `58de82ea` 增加了动态路径及写请求的 65 个状态约束，防止两端同时返回错误状态却被判为一致。清册还核对 12 种 WebSocket 操作与返回帧、10 项管道消息与事件。使用同一组未改变的 Host 文件，双轨单轮通过，另有 11 项清册与反例测试通过。
- `b0f38db5` 在已有普通 HTTP 拒绝、错误来源、101 升级、握手、未授权页面及非法帧关闭用例上增加[跨应用接线](../../tools/aot/wiring_parity.py)。通过临时开发档案签名并安装「接线待办」和「接线随记」，完成一次双向请求，第二次在应答前撤权，核对迟到答复、重试与离开后的拒绝。试运行页面由协议对端应答，真实页面交互由浏览器套件另验。双轨单轮 151 条路由、156 项检查、0 差异。
- 正式管道覆盖真实交接、一次性票据与重放拒绝、任务、目录选择、关窗、关机、启动失败、协议错误与 EOF。这里由测试对端回答选目录。系统面板的回执单列。

## 原始启动样本

每次重新启动进程，未清操作系统缓存。第一轮 JIT 先测，第二轮交换顺序，第三轮换回。每条轨道先测隔离正式档案，再测开发 HTTP。macOS 的 T0 取内核记录的进程创建时刻。T2 是收到正式管道交接。开发 HTTP 就绪来自另一个进程。两者都没有窗口与编辑器。`phys_footprint` 为相应测点的单次读数。

| 入口和测点 | 首轮 | 第 2 轮 | 第 3 轮 | 后两轮中位数 | 最大值 |
| --- | ---: | ---: | ---: | ---: | ---: |
| JIT 正式交接 T2（ms） | 301.985 | 257.166 | 249.260 | 253.213 | 301.985 |
| JIT 交接足迹（MiB） | 91.595 | 91.423 | 91.517 | 91.470 | 91.595 |
| JIT 开发 HTTP 就绪（ms） | 419.296 | 411.672 | 401.952 | 406.812 | 419.296 |
| JIT HTTP 就绪足迹（MiB） | 106.658 | 106.611 | 106.439 | 106.525 | 106.658 |
| NativeAOT 正式交接 T2（ms） | 1,969.853 | 90.921 | 94.686 | 92.804 | 1,969.853 |
| NativeAOT 交接足迹（MiB） | 38.391 | 38.532 | 37.938 | 38.235 | 38.532 |
| NativeAOT 开发 HTTP 就绪（ms） | 111.370 | 125.995 | 110.094 | 118.044 | 125.995 |
| NativeAOT HTTP 就绪足迹（MiB） | 39.001 | 39.032 | 39.563 | 39.297 | 39.563 |

### 历史样本与失败记录

- 初始 `0fb33110` 的开发 HTTP 就绪时间，JIT 为 **378.735 / 333.353 / 337.422 ms**，NativeAOT 为 **1,823.039 / 87.589 / 91.064 ms**。首轮保留。此前把这组结果和不同构型的大库样本并列得出的加速倍数已撤下。
- 联编过程曾观察到 NativeAOT 正式交接 **2,438.353 / 96.750 / 126.163 ms**。该次还有两项契约差异，仅保留诊断记录。修正技能库查询类型、足迹与临时目录校验后，三轮为 **2,040.773 / 97.360 / 103.419 ms**，当时仍有调试符号告警。
- 与原生外壳的预演提交 `2c8c2df9` 在临时正式档案内安装工作台和技能库，验证技能工作进程实际回复。双轨 151 条路由、156 项检查、零差异。下表是该预演三轮 Host 样本，不能当作 2,048 会话或发行包样本。

| 入口和测点 | 首轮 | 第 2 轮 | 第 3 轮 | 后两轮中位数 | 最大值 |
| --- | ---: | ---: | ---: | ---: | ---: |
| JIT 正式交接 T2（ms） | 303.535 | 275.630 | 278.668 | 277.149 | 303.535 |
| JIT 交接足迹（MiB） | 91.908 | 91.658 | 91.689 | 91.673 | 91.908 |
| JIT 开发 HTTP 就绪（ms） | 424.337 | 435.811 | 431.916 | 433.863 | 435.811 |
| JIT HTTP 就绪足迹（MiB） | 106.705 | 106.892 | 106.830 | 106.861 | 106.892 |
| NativeAOT 正式交接 T2（ms） | 2,005.662 | 122.595 | 102.633 | 112.614 | 2,005.662 |
| NativeAOT 交接足迹（MiB） | 38.001 | 38.891 | 38.438 | 38.665 | 38.891 |
| NativeAOT 开发 HTTP 就绪（ms） | 131.299 | 120.056 | 107.138 | 113.597 | 131.299 |
| NativeAOT HTTP 就绪足迹（MiB） | 39.172 | 39.094 | 39.032 | 39.063 | 39.172 |

## 复现与交付边界

在当前机器的独立工作树中执行 `bash build/verify.sh`。单独复现 arm64 发布可用以下命令，跨架构编译把目标改为 `osx-x64`。输出放在新建的临时目录，不覆盖已有构建。

```sh
out=$(mktemp -d)
dotnet publish host/Longe.Host/Longe.Host.csproj -c Release -r osx-arm64 \
  --self-contained true -p:LongePublishAot=true -p:PublishReadyToRun=false \
  -p:TreatWarningsAsErrors=true -warnaserror -m:1 -o "$out"
```

按 D-99，Host 移除 JIT 权限后仍保留 `Helpers/longe-worker` 的 JIT 权限及 `Resources/runtime/` 的托管运行时。需分别核对 Host、工作进程、运行时和原生库。当前机器没有可用的 Developer ID，尚未验证同 Team ID 重签、公证、Hardened Runtime 下的实际工作进程、钥匙串身份连续性或 Intel 实机运行。未发布应用或更新清单。
