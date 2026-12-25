# M12 P0 发布构型对比、裁剪告警清点与 R2R 验收报告（macOS arm64）

[PR-0 基线对照（PR #248）](https://github.com/xnoetic/longe/blob/feat/m12-pr0-perf-baseline/docs/perf/pr0-baseline-macos-arm64.md) · [桌面客户端规划](../desktop-app-plan.md) · [项目裁定](../../semantics/decisions.md)

> 测量环境：`macOS 26.6.2`（`25G83`，Darwin arm64），`Apple Swift 6.3.3`，`.NET SDK 10.0.100`，零容器（D-20）。
> 对比方法：`dotnet publish host/Longe.Host/Longe.Host.csproj -c Release -r osx-arm64 --self-contained`，每次启动使用独立临时正式档案（`--production --shell-pipe`），通过 `/usr/bin/footprint -p <pid>` 读取真实 `phys_footprint`（不使用 `ps rss`）。原始临时目录与 JSON 已清理、未入仓。

## 1. R2R 与 GC 构型对比（各 5 轮）

| 构型 | 产物体积 | `T0 → T2` Min / p50 / Max (ms) | `phys_footprint` T2 p50 | `phys_footprint` `/api/state` 后 p50 | 备注 |
| --- | ---: | ---: | ---: | ---: | --- |
| `jit-server-datas`（现状对照） | 118.30 MB | 312.25 / **338.48** / 6,937.36 | 61.0 MB | 83.0 MB | max 含新二进制首次系统核对开销 |
| `r2r-server-datas` | 125.65 MB | 218.90 / **255.36** / 4,017.69 | 68.0 MB | 91.0 MB | 较 JIT 净增 **+8.0 MB** 物理足迹 |
| `r2r-workstation`（**选用**） | 125.65 MB | 237.63 / **260.96** / 3,915.36 | 64.0 MB | **83.0 MB** | 较 Server GC+DATAS 省 **−8.0 MB**（−8.8%），T2 较 JIT 快 **−77.5 ms**（−22.9%） |
| `r2r-workstation-conserve9`（`DOTNET_GCConserveMemory=9`） | 125.65 MB | 223.19 / **227.01** / 254.07 | 64.0 MB | 83.0 MB | 无冷二进制尖峰；常驻足迹与默认工作站 GC 一致 |

对照 PR-0 基线（`Debug + JIT`，2,048 会话重夹具下 `T0→T2` p50 `4,550.212 ms`、`phys_footprint` `92 MB`）：空正式档案下 `r2r-workstation` `T0→T2` p50 为 `260.96 ms`（较 PR-0 提到的评审抽样 Debug `317–483 ms` 明显缩短），且无 Server GC 的多堆额外足迹。已在 `host/Longe.Host/Longe.Host.csproj` 中为自包含 Release 发布（`Configuration=Release` 且指定 `RuntimeIdentifier`）启用 `PublishReadyToRun=true` 与 `ServerGarbageCollection=false`。

## 2. `PublishTrimmed` 告警清点（不放松仓库 `TreatWarningsAsErrors`）

命令：`dotnet publish -c Release -r osx-arm64 --self-contained -p:PublishTrimmed=true -p:TrimMode=partial -p:TreatWarningsAsErrors=false -p:PublishReadyToRun=false`。

- 退出码：`0`（共 **547** 条 `IL*` 裁剪告警，不能在当前 `TreatWarningsAsErrors=true` 下直接开启）。
- 按告警码分布：`IL2026: 475`（86.8%）、`IL2070: 24`、`IL2075: 20`、`IL2104: 13`、`IL2072: 8`、`IL2067: 6`、`IL2077: 1`。
- 按来源工程分布：`Longe.Host.csproj: 402`、`Longe.Agent.csproj: 61`、`Cordis.Loader.csproj: 49`、`Longe.Agent.Core.csproj: 22`、`Longe.Core.csproj: 11`、`Cordis.csproj: 2`。
- 代表性根因：`System.Text.Json.JsonSerializer` 无源生成上下文的反射重载（`Cordis/VolatileRef.cs`、`Longe.Agent.Core/CoreAgentEngine.cs`、`Longe.Agent.Core/Liupei/KernelWire.cs`、`Cordis.Loader/VolatileConfig.cs`）与 Minimal API 反射绑定。
- 结论：P0–P3 暂不开 `PublishTrimmed`，留待 P4（`#239`）统一推进 `JsonSerializerContext` 与 `Cordis.Loader` 静态化。

## 3. R2R 发布产物入口复跑

在 `r2r-workstation/Longe.Host` 上直接复跑 `LONGE_HOST_BIN=<r2r>/Longe.Host python3 -B -m unittest tests.host.test_production_pipes -v`：

- 结果：**`Ran 5 tests in 4.662s` — `OK`**（覆盖交接、版本/格式校验、`PROFILE_TOO_NEW` 只读保护、`.longe-dev-v1` 互斥、调试参数/头/`lg` 路由负例、`/api/picker` 与换票/关窗并发交错、超长帧拒收、父管道 EOF 优雅停机与锁释放、子终端 `FD_CLOEXEC` inode 核验、并行开发档案隔离，以及带 `LONGE_DEV_HOME` / `DOTNET_ENVIRONMENT=Development` 下 `longe-host _ suggest <dir>` 正常返回）。

复跑命令：`python3 -B tools/perf/p0_publish_gc_audit.py`。
