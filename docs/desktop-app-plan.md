# Longe Desktop App 架构与 macOS 自动更新规划

[全局规划](global-plan.md) · [应用管理](host.md) · [应用架构 v2 草案](app-architecture.md) · [本机启动](m1-start.md) · [旧仓模块的去留](legacy-modules.md) · [项目约定](../AGENTS.md) · [裁定记录](../semantics/decisions.md)

> **文档性质与范围**　本文档定义 Longe 原生桌面客户端（Longe Desktop App）的目标架构、性能优化路线、安全边界，以及基于 Apple Developer ID 与 Sparkle 2 的 macOS 自动更新和发布流水线。按[项目约定](../AGENTS.md)第 4、7 节，本规划不中断现有 M1–M3 验收，也不擅自执行公开发行或外部部署；正式裁定编号与发行动作在评审通过后另行登记和授权。

---

## 1. 现状基线与已确认方向

### 1.1 当前技术栈的天然优势

Longe 现有工程架构非常克制，具备极高的桌面端性能上限：

- **后端（[Longe.Host.csproj](../host/Longe.Host/Longe.Host.csproj)）**：纯 **.NET 10**（`WebApplication.CreateSlimBuilder` + 回环 Kestrel 随机端口），仅引用 `Cordis`、`Cordis.Loader`、`Cordis.Supervision`、`Longe.PluginArtifacts`、`Longe.Agent`、`Longe.Terminal` 与 `Longe.LocalStorage`。**不包含 Roslyn，也禁止向 Host 进程载入第三方动态 DLL**（见 [D-50](../semantics/decisions.md) 与[应用架构 v2 草案](app-architecture.md)），全部托管业务程序集约 2.5 MB。
- **前端（`web/` 与 `apps/workbench/`）**：**零构建 Vanilla ES Modules**（合计约 1.4 MB，无 React / 打包器 / Node.js 运行时），直接依赖浏览器原生沙箱 `iframe`（`sandbox="allow-scripts"`）+ `MessageChannel`、`BroadcastChannel`、S-10 独立窗口（[detached.js](../web/detached.js)）与[视觉令牌](../DESIGN.md)定义的宣纸/月夜毛玻璃界面。
- **签名凭据基础**：所有者开发机已就绪 Apple 个人开发者账号签名身份（Team ID `VG2HZ4M8RF`、`Developer ID Application` 证书）及 `notarytool` 钥匙串配置（`tether-notary`），同时具备 `Swift 6.4 / Xcode` 与 `.NET 10 (osx-arm64)` 工具链。

### 1.2 已确认的核心产品与工程选择

1. **外壳策略：macOS 极致原生优先** —— 采用 **Swift（AppKit + WKWebView）超薄原生壳 + 包内 `.NET 10 Longe.Host`**。首期专注 **Apple Silicon（`osx-arm64`）**，后续再独立补齐 `osx-x64`；Windows / Linux 在开发期继续使用浏览器模式，未来按需各自配原生薄壳（WebView2 / WebKitGTK）并共享同一套无界面 `Longe.Host`。
2. **进程拓扑：双进程受控监督** —— Swift 原生主进程拉起并监督包内独立的 `.NET 10 Longe.Host` 子进程，绝不把 CoreCLR 混入 AppKit 主进程。
3. **自动更新引擎与体验：Sparkle 2 + 后台静默下载、用户显式重启** —— 利用 Apple Developer ID + Sparkle EdDSA 双重验签与 `bsdiff` 二进制增量补丁；后台静默检查与下载，仅在界面低调提示「重启以更新」，**绝不强行打断运行中的 Agent 任务**。
4. **更新托管：双源静态发布** —— 以 **Cloudflare R2（`updates.xnoetic.com`）** 作为主自动更新源（承载 `appcast.xml`、`.zip`、`.delta` 与 `.dmg`），同步发布至 **GitHub Releases（`xnoetic/longe`）** 作为公开版本存档与首次/回退下载页。

### 1.3 明确排除的方案

| 被排除方案 | 排除原因 |
| --- | --- |
| **Electron / CEF** | 附带整套 Chromium + Node.js，安装包增加 120–180 MB、空闲常驻内存增加 200–400 MB、冷启动慢一个数量级；Longe 前后端零依赖 Node.js，完全违背性能目标。 |
| **纯原生重写 UI（SwiftUI / Avalonia）** | 破坏 Longe「宿主在沙箱 iframe 中运行任意开放分发签名 Web App」的核心定位，与 [D-50](../semantics/decisions.md) 的 Tier 0/1/2 架构冲突。 |
| **继续沿用旧仓 PhotinoX 单进程壳** | 必须先完成整个 CoreCLR 初始化才能呈现首帧；macOS 标题栏毛玻璃、原生菜单、S-10 多原生窗口与 Sparkle 2 集成都要靠脆弱的 ObjC `objc_msgSend` P/Invoke 反射（见[旧仓模块的去留](legacy-modules.md)）。 |
| **Tauri v2（Rust 壳）** | 引入 Rust + .NET 双重编译链；macOS 默认更新机制为全量覆盖替换，缺少 Sparkle 2 原生 `bsdiff` 增量补丁与 macOS XPC 权限管理体验。 |

---

## 2. 进程拓扑与生命周期设计

### 2.1 为什么选择「双进程受控监督」

对比三种 Swift + `.NET 10` 组合方式：

| 方案 | 结论 | 核心依据与反例 |
| --- | --- | --- |
| **方案 1：Swift 原生主进程 + 独立 `.NET 10 Longe.Host` 子进程** | **采纳** | ① 主 `.app` 保持纯原生 Mach-O，**零 JIT 权限放宽**；② Swift ~30–50 ms 直出原生毛玻璃窗体，零白屏；③ Host 崩溃或升级失败时 Swift 壳不闪退，可原地切换至原生恢复页；④ `Longe.Host` 保持纯粹无界面服务，零耦合复用；⑤ Sparkle 更新前可精确等待 Host 优雅停机并释放 `host.lock`。代价仅为多一个 ~10 MB 的极薄外壳进程。 |
| **方案 2：单进程内嵌 `libhostfxr`** | 否决 | 主 `.app` 必须开放 `allow-jit` / `allow-unsigned-executable-memory` / `disable-library-validation`；CoreCLR 崩溃直接导致整个应用闪退且无法原地恢复；AppKit 终止回调与 Kestrel 停机交织易产生关停竞态。 |
| **方案 3：`SMAppService` LaunchAgent 常驻** | 否决 | 退出窗口后仍在后台常驻占内存；首次安装触发系统后台项打扰；Sparkle 替换 `.app` 时无法自动重启旧守护进程，极易出现版本错配与锁冲突。 |

### 2.2 总体分层架构

```mermaid
flowchart TB
    subgraph Bundle["Longe.app (Developer ID 签名 + Apple 公证)"]
        subgraph Shell["Swift / AppKit 主进程 (零 JIT Entitlement)"]
            MainWin["主窗口 NSWindow + WKWebView + NSVisualEffectView"]
            DetachedPool["S-10 独立窗口池 NSWindow[] (共享 WKWebsiteDataStore)"]
            Bridge["最小受信桥 (NSOpenPanel / 菜单 / 快捷键 / 原生恢复页)"]
            Sparkle["Sparkle 2 引擎 (EdDSA + Team ID 双验签 / Delta 补丁)"]
        end
        subgraph Host["受控子进程: Longe.Host (.NET 10 R2R+Trim -> NativeAOT)"]
            Kestrel["回环 Kestrel (127.0.0.1:0)"]
            Cordis["Cordis 生命周期 / 单写者注册表 / ViewRegistry"]
            Agent["Longe.Agent / PTY / Keychain 凭据盲管"]
        end
    end

    Shell -->|"posix_spawn + 匿名管道零落盘交接 (port, ticket, instance)"| Host
    MainWin <-->|"http://127.0.0.1:port 同源通信 + sandbox iframe"| Kestrel
    DetachedPool <-->|"http://127.0.0.1:port + BroadcastChannel"| Kestrel
    Sparkle -.->|"静态 HTTPS 检查与增量下载"| R2["updates.xnoetic.com (Cloudflare R2)"]
    R2 -.->|"同步版本存档与人工下载"| GH["GitHub Releases (xnoetic/longe)"]
```

### 2.3 零落盘启动握手与关停语义

1. **匿名管道握手（消除轮询延迟）**
   - Swift 壳创建一对只写匿名管道（`pipe`），通过 `--desktop-pipe <fd>` 传给 `Longe.Host` 子进程（同时关闭父进程写端与无关 fd）。
   - `Longe.Host` 绑定 `127.0.0.1:0` 就绪后，立即向该管道写入单行 JSON 并关闭写端：
     ```json
     {"port":54321,"instance":"<hex>","ticket":"<64-hex-one-time-ticket>","ownerToken":"<64-hex-process-token>"}
     ```
   - `ticket` 为一次性 UI 兑换票据（与现有 [LocalServer.cs](../host/Longe.Host/LocalServer.cs) `/api/session` 完全一致），`ownerToken` 仅存 Swift 壳内存中用于查询忙碌态与发送 `/api/shutdown`，**全程不写盘、不进环境变量、不出现在命令行参数中**。
   - 同时由 Swift 壳打开一个存活监控管道（或父进程退出监听 `kqueue EVFILT_PROC / NOTE_EXIT`），若父进程异常被强杀，`Longe.Host` 立即感知并优雅自停，避免孤儿进程占锁。
2. **单实例与二次激活**
   - 生产档案目录固定在 `~/Library/Application Support/Longe/`（权限 `0700`），通过 `host.lock` 独占内核锁保证同一档案同一时刻仅运行一个宿主实例。
   - 从 Finder、Spotlight 或 Dock 再次点击 Longe 时，macOS `NSApplication` 自动唤醒已有实例并触发 `applicationShouldHandleReopen`，直接把主窗口置前；若从命令行手动重复拉起，检测到已有实例锁时通过私有 Unix Domain Socket 发送激活信号后以退出码 `0` 退出。
3. **窗口关闭与退出语义（明确默认口径）**
   - **独立窗口（S-10）**：关闭仅向 Host 调用 `/api/views/{viewId}/close` 撤销该视图订阅与未使用票据，**绝不停止运行中的 Agent 任务，也不关闭主窗口**。
   - **最后一个窗口关闭 / `Cmd+Q`**：默认遵循「不偷偷常驻后台、但绝不静默杀任务」。Swift 壳向 Host 查询是否有运行中的 Agent 任务或活跃终端会话：
     - **无运行中任务**：发送 `/api/shutdown`，等待 Host 刷盘并释放 `host.lock`（超时上限 5 秒）后优雅退出。
     - **有运行中任务**：弹出原生确认对话框，提供「取消（保持运行）」与「停止任务并退出」两项（默认焦点在「取消」）。
4. **Host 故障时的原生恢复页**
   - 若 `Longe.Host` 启动失败、10 秒内未完成管道握手，或运行期间非预期退出（退出码非 0），Swift 壳不闪退，立即切换主窗口为**内置纯原生 Swift 恢复视图**（零网络、零外部依赖）：
     - 展示稳定错误码与最近脱敏诊断摘要（严禁打印凭据、密钥或用户正文）；
     - 提供四个明确动作：**重试启动**、**在 Finder 打开数据与日志目录**、**导出只读诊断包**、**前往版本存档回退上一版**。

---

## 3. 极致性能优化蓝图与量化指标

在完全复用现有 `.NET 10` 后端与零构建前端的前提下，性能压榨分为**一期（首版达标，低风险立即落地）**与**二期（NativeAOT 极限压榨）**两个阶段：

### 3.1 量化目标矩阵

| 指标 | 一期目标（R2R + Trimmed） | 二期目标（.NET 10 NativeAOT） | Electron 参考对照 |
| --- | --- | --- | --- |
| **冷启动首帧（出原生窗口）** | **< 50 ms** | **< 40 ms** | 600–1500 ms |
| **冷启动可交互（Host 就绪并渲染工作台）** | **180–300 ms** | **< 100 ms** | 1200–2500 ms |
| **空闲常驻总内存（RSS）** | **85–140 MB** | **60–95 MB** | 350–600+ MB |
| **首次安装包体积（`.dmg`, `osx-arm64`）** | **32–45 MB** | **15–22 MB** | 120–180 MB |
| **日常自动更新下载量** | **2–6 MB**（Sparkle Delta） | **1–3 MB**（Sparkle Delta） | 80–150 MB |
| **打开 S-10 独立窗口延迟** | **< 80 ms**（共享 WebKit 进程） | **< 60 ms** | 300–600 ms |

### 3.2 一期 6 项核心性能工程措施

1. **.NET 10 发布构型最大化预编译与内存收敛**
   - `PublishReadyToRun=true`：把 `Longe.Host` 及依赖预编译为 `arm64` 原生机器码，消除冷启动 JIT 编译尖峰（实测可砍掉 50%–70% 启动耗时）。
   - `TieredPGO=true` + `InvariantGlobalization=true`（已开启）：保留热点路径分层优化，去除 ICU 全球化数据体积。
   - `PublishTrimmed=true`（配合显式 trimmer root 清单）+ 新代码统一使用 `System.Text.Json` Source Generator：削减未使用的 BCL / ASP.NET 程序集，同步缩小 `.dmg` 与工作集内存。
   - `ServerGarbageCollection=false`（Workstation GC）并启用 **.NET 10 DATAS**（Dynamic Adaptation To Application Sizes）：Agent 空闲后主动向 macOS 归还物理内存，防止长开工作台内存只升不降。
2. **Swift 首帧零等待骨架**
   - `applicationDidFinishLaunching` 同步创建主 `NSWindow`，立即挂载原生 `NSVisualEffectView` 与匹配当前浅/深色主题的宣纸/月夜背景色，**不等待 `Longe.Host` 就绪**；后台异步等待匿名管道返回后直接加载 `http://127.0.0.1:<port>/apps?home#<ticket>`，首帧与内容衔接无白屏闪烁。
3. **Kestrel 静态资产常驻内存响应**
   - `web/` 总计仅 1.1 MB。桌面生产模式下启动时将允许列表内的静态资产预读入不可变内存缓冲并预算 `ETag`，主窗口与 S-10 独立窗口加载静态资源零磁盘 I/O、零压缩开销。
4. **WebKit GPU 合成防掉帧**
   - 窗口底层的半透明毛玻璃材质由 macOS 原生 `NSVisualEffectView`（GPU 窗口合成器直接完成）承载，在 `html[data-platform="darwin"]` 样式分支下避免对大面积滚动容器叠加多层 CSS `backdrop-filter: blur()`，彻底规避 WebKit 离屏合成掉帧和风扇起飞。
   - 终端流式输出与 Agent 轨迹流在前端维持 `requestAnimationFrame` 合批渲染，避免逐字符 DOM 重排。
5. **共享单 `WKWebsiteDataStore` 与进程池**
   - 主窗口与所有 S-10 独立窗口共享同一个 `WKWebViewConfiguration` 派生配置，复用同一 WebKit 渲染进程、字体缓存与脚本字节码缓存，避免每开一个独立窗口就多吃一份 50 MB 渲染进程内存。
6. **消灭高频子进程开销**
   - 用 Swift 原生 `NSOpenPanel` 直接替换 [ProjectPicker.cs](../host/Longe.Host/ProjectPicker.cs) 中的 `/usr/bin/osascript` 子进程调用，目录选择从几百毫秒降到瞬时呼出。

### 3.3 二期演进：向 `.NET 10 NativeAOT` 收敛

当前 `Longe.Host` 距离完全 NativeAOT 的障碍非常明确且可控：
- [Cordis.Loader](../runtime/cordis/src/Cordis.Loader) 中的配置映射反射（`Activator.CreateInstance` / `GetProperties`）—— 生产桌面模式仅装配静态已知的宿主核心服务，可改用编译期源生成注册表；
- `YamlDotNet` 反射序列化 —— 替换为 `YamlDotNet` 静态上下文或纯 JSON 契约；
- ASP.NET Minimal API 与 `System.Text.Json` —— `.NET 10` 已完整支持 `CreateSlimBuilder` + 请求委托源生成 + JSON 源生成。

切入 NativeAOT 后的双重红利：**Host 启动压至 < 30 ms、常驻内存砍半、包体减半**，更重要的是连内部 `longe-host` helper 都不再需要 `com.apple.security.cs.allow-jit` 权限。

### 3.4 可重复性能验收基准

在实施 P0/P1 时配套本机基准脚本（仅使用隔离临时档案与合成数据，不污染正式档案）：
- 连续冷启动 10 次记录 `T0`（进程创建）→ `T1`（首帧 `NSWindow` 显示）→ `T2`（管道就绪）→ `T3`（工作台可交互）的 P50 / P95；
- 空闲 60 秒、打开 3 个 S-10 独立窗口、执行一次合成多轮对话后分别采样 Swift 壳 + WebKit + Host 的总 `footprint` / RSS；
- 性能对比严格遵循同场景、同数据、同机器环境复核。

---

## 4. S-10 原生多窗口、最小受信桥接与安全边界

### 4.1 S-10 独立窗口原生化与共享存储策略

现有前端（[shell.js](../web/shell.js)、[detached.js](../web/detached.js)）已按[宿主规则](../semantics/host/03-rules.md)（S-10 / R-15）与 Lean 模型 `Formal.Views` 实现了完整的 `pending -> active -> (closed | revoked)` 状态机。Swift 壳直接承接该机制，**不另造第二套窗口权限模型**：

1. **原生新窗拦截（`WKUIDelegate`）**：
   - 当主窗口调用 `window.open("http://127.0.0.1:<port>/apps?view=<viewId>#<ticket>")` 时，Swift 在 `webView(_:createWebViewWith:for:windowFeatures:)` 中严格校验目标 URL 必须匹配当前实例的 `http://127.0.0.1:<currentPort>/apps`。
   - 校验通过后，创建一个新的原生 `NSWindow`（共享同一 `WKWebViewConfiguration`），按 `windowFeatures` 初始化位置与尺寸，监听 `webView.title` 同步原生窗口标题（保持 S-10 不泄露其他工作区名称）。
   - 关闭独立窗口时执行窗口销毁并确认前端已通知 Host 关闭 `viewId`；主窗口发起停用/卸载/升级时，现有 `BroadcastChannel` 与 Host 代次校验照常即时撤权，迟到回调永不复活旧视图。
2. **外壳不落盘红线与 `WKWebsiteDataStore` 策略**：
   - 首选所有窗口共享同一个 `WKWebsiteDataStore.nonPersistent()` 实例，从内核层杜绝 WebKit 将正文、会话或缓存写入磁盘。
   - **P2 首条实机烟测硬检查**：验证当前目标 macOS 版本（macOS 14+ / 15+ / 26+）下，两个共享同一 `nonPersistent()` 实例的 `WKWebView` 之间 `BroadcastChannel('longe:app-changes')` 是否可靠投递。若某版本 WebKit 限制 `nonPersistent()` 跨窗 `BroadcastChannel`，立即回退为**进程独占的私有临时 `WKWebsiteDataStore(forIdentifier:)`**，在应用启动前与优雅退出时清空全部磁盘缓存目录，同时前端仍严格禁止向 `localStorage` / `IndexedDB` 写入任何正文、路径或凭据。
3. **导航来源硬闸（Navigation Gate）**：
   - `WKNavigationDelegate` 仅放行主框架访问 `http://127.0.0.1:<currentPort>/*`；
   - 任何 `https://` 外链一律取消内置导航并交由 `NSWorkspace.shared.open` 在系统默认浏览器打开；
   - 任何 `file://`、非本机端口、未知自定义 scheme 一律拦截拒绝。

### 4.2 最小受信原生桥（严格隔绝沙箱 `iframe`）

**最高安全铁律**：所有注册到 `WKUserContentController` 的原生桥脚本与 `WKScriptMessageHandler` **必须同时满足两条硬校验**：
1. 注入脚本配置 `forMainFrameOnly: true`（WebKit 内核保证绝不注入任何 `iframe`）；
2. Swift 侧收到每条消息时二次校验 `message.frameInfo.isMainFrame == true` 且 `securityOrigin == ("http", "127.0.0.1", currentPort)`，不满足立即静默丢弃并记异常计数。

由此确保运行在 `sandbox="allow-scripts"` `iframe` 中的工作台及所有第三方 Longe App **完全不可见、不可调用任何原生桥原语**。

原生桥仅暴露以下 5 个极简通道，不承载任何业务逻辑：

| 通道 | 方向 | 职责与安全约束 |
| --- | --- | --- |
| `chrome` | 双向 | 向 `<head>` 同步注入 `data-platform="darwin"`，推送全屏态变化（控制红绿灯避让），支持顶栏拖拽区与双击缩放。 |
| `picker.chooseFolder` | JS → Swift | 呼出原生 `NSOpenPanel`（仅目录、单选）；须先经 Host `/api/authority` 校验代次与触发来源，结果只返回给宿主受信界面，绝不直接授予应用。 |
| `updater` | 双向 | 查询 Sparkle 2 状态、手动触发「检查更新」、获取下载进度、用户点击「重启以更新」；推送更新就绪事件以点亮顶栏低调徽标。 |
| `shell.open` | JS → Swift | 仅支持两类白名单动作：`openExternal(httpsUrl)`（系统浏览器打开外链）与 `revealInFinder(hostValidatedPath)`（仅限 Host 允许的日志/导出目录）。 |
| `lifecycle` | Host ↔ Swift | 供 Swift 壳在退出或 Sparkle 更新重启前查询 Host 忙碌态（运行中 Agent 任务、未关闭终端），驱动原生确认框。 |

### 4.3 原生 macOS 体验、Keychain 与数据隔离

- **原生菜单与快捷键**：构造完整 AppKit 主菜单（`Longe`、`文件`、`编辑`、`视图`、`窗口`、`帮助`），保障 `WKWebView` 内全部标准编辑快捷键（`Cmd+C/V/X/Z/A`）、窗口切换（`` Cmd+` ``）、`Cmd+W`、`Cmd+,`、`Cmd+Q` 以及 `Longe → 检查更新…` 原生可用。
- **Keychain 跨自动更新无感继承（落实 [D-41](../semantics/decisions.md)）**：
  - 现行 [DeviceKeychain.cs](../runtime/workbench/Longe.Agent/DeviceKeychain.cs) 使用已废弃的 `SecKeychainFindGenericPassword`。桌面正式版固定 `CFBundleIdentifier = ai.longe.desktop` 与 Developer ID Team ID `VG2HZ4M8RF`，规划在 P2 将钥匙串访问迁移至现代 `SecItemCopyMatching` / `SecItemAdd`（并保持与旧条目的首次一次性平滑读取回退），确保自动更新升级到新版本 `.app` 后 **macOS 不反复弹窗要求用户重输密码授权读取 API Key**。
- **生产版与开发版严格隔离（落实 [AGENTS.md](../AGENTS.md) 第 7 节）**：
  - 当前 [DevelopmentProfile.cs](../host/Longe.Core/DevelopmentProfile.cs) 强制要求 `LONGE_DEV_HOME` 与 `Development` 环境。
  - 桌面正式版通过编译期条件 `LongeProductionDesktop=true` 启用独立生产档案入口：默认目录 `~/Library/Application Support/Longe/`（权限 `0700`），**编译期剔除全部开发开关、`LONGE_DEV_HOME` 读取与 `lg` 调试凭据路由**。
  - 仓库内的 `bash build/local.sh` 与 `./lg` 继续读写 `~/.local/share/longe-host/development`，开发版与 `/Applications/Longe.app` 可并行运行、端口互不冲突、数据完全隔离。
- **向前兼容 D-50 App 架构 v2**：Swift 壳不硬编码任何工作台 v1 路由或应用 ID，只对接 `Longe.Host` 通用回环入口与上述 5 个原生原语。后续按[应用架构 v2 草案](app-architecture.md)抽离模型配置器、Token Sage、终端及引入平行工作台 v2 时，桌面外壳无需重写。

---

## 5. macOS Bundle 布局、Apple Developer ID 签名与公证

### 5.1 完全合规 Apple Codesign 的 `.app` 目录结构

macOS `codesign` 要求 `Contents/MacOS`、`Contents/Helpers`、`Contents/Frameworks` 等代码目录内**严禁混放 `.dll` / `.json` 等非 Mach-O 文件**（否则外层 `.app` 签名直接报 `code object is not signed at all`）。据此设计完全合规的目录树：

```text
Longe.app/
└── Contents/
    ├── Info.plist                      # CFBundleIdentifier = ai.longe.desktop
    │                                   # SUFeedURL = https://updates.xnoetic.com/longe/macos/arm64/appcast.xml
    │                                   # SUPublicEDKey = <Sparkle EdDSA 公钥 Base64>
    │                                   # SUEnableAutomaticChecks = YES, SUAutomaticallyUpdate = YES
    │                                   # （后台静默下载，借 SPUUpdaterDelegate 延后至用户显式重启安装）
    │                                   # LSMinimumSystemVersion = 14.0
    ├── MacOS/
    │   └── Longe                       # 纯 Swift 原生 Mach-O（零非代码文件，零 JIT Entitlement）
    ├── Frameworks/
    │   └── Sparkle.framework/          # Sparkle 2（含内置 XPC: Installer / Downloader / Autoupdate）
    ├── Helpers/
    │   └── longe-host                  # 一期：C/Swift 极简 hostfxr 启动器 Mach-O（从 ../Resources/runtime 加载）
    │                                   # 二期（NativeAOT）：直接替换为单文件原生 Mach-O，零 JIT
    └── Resources/
        ├── Longe.icns                  # 品牌应用图标
        ├── runtime/                    # 一期 self-contained .NET 10 R2R+Trim（.dll + libhostfxr.dylib + 原生 dylib）
        │                               # 二期 NativeAOT 后整体移除
        ├── web/                        # 零构建前端静态资产（index.html, shell.js, brand/, vendor/xterm/）
        └── bundled-apps/               # 随附签名工作台包
```

### 5.2 最小化分权 Entitlements

| 签名目标 | Entitlements | 说明 |
| --- | --- | --- |
| `Contents/MacOS/Longe` 与外层 `Longe.app` | **仅标准 Hardened Runtime（无 JIT 放宽）** | 不开启 `allow-jit`、`allow-unsigned-executable-memory`、`disable-library-validation`；`Sparkle.framework` 使用同一 Team ID `VG2HZ4M8RF` 签名。 |
| `Contents/Helpers/longe-host`（一期） | `com.apple.security.cs.allow-jit`<br>`com.apple.security.cs.allow-unsigned-executable-memory` | 仅限 .NET 10 CoreCLR 子进程持有；全部内部 `.dylib` 统一由 `VG2HZ4M8RF` 重签，尽量不开启 `disable-library-validation`（P0/P3 实测验证）。二期 NativeAOT 后彻底移除 `allow-jit`。 |
| 所有 `.dylib` 与 Sparkle XPC 辅助程序 | 无（仅 `--options runtime --timestamp`） | 遵守 Apple 规范，绝不对动态库套用外层 entitlements，绝不使用 `codesign --deep` 签名。 |

### 5.3 签名、公证与验收流程（复用本机既有凭据）

1. **前置预检**：使用 `Developer ID Application: yiqi zhao (VG2HZ4M8RF)` 与钥匙串公证配置 `tether-notary`（不新建或吊销证书，私钥不落仓库）。
2. **由内向外并行签名（Inside-out）**：按文件内容识别所有 Mach-O（不依赖扩展名），依序签名 `Sparkle.framework` 内部 XPC/工具/框架 → `Resources/runtime` 内所有 `.dylib` / Mach-O → `Helpers/longe-host`（带子进程 entitlements）→ `MacOS/Longe` → 外层 `Longe.app`；并行签时间戳并对 Apple 时间戳瞬断自动重试。
3. **单次提交公证 + 双重装订（节省上传时间）**：
   - 组装包含 `Longe.app` 与 `/Applications` 软链接的 UDZO 格式 `Longe-<ver>-arm64.dmg` 并签名；
   - **仅提交一次 DMG 公证**（`xcrun notarytool submit "$DMG" --keychain-profile tether-notary --wait`），Apple 会同时为 DMG 与其内的 `Longe.app` 生成公证票据，大幅降低国际出口上传超时风险；
   - 公证通过后，对 `Longe-<ver>-arm64.dmg` 与 `Longe.app` 分别执行 `xcrun stapler staple`。
4. **严格验收**：
   - 对装订后的 `Longe.app` 与只读挂载的 `.dmg` 分别执行 `codesign --verify --deep --strict`、`spctl -a -vv`、`xcrun stapler validate`，确认 Team ID 为 `VG2HZ4M8RF` 且全部通过。

---

## 6. Sparkle 2 自动更新与双托管发布流水线

### 6.1 自动更新端到端时序

```mermaid
sequenceDiagram
    participant U as 用户
    participant S as Swift 壳 (Sparkle 2)
    participant H as Longe.Host (.NET 10)
    participant R2 as updates.xnoetic.com (R2)

    Note over S,R2: 后台定时检查 (每 4 小时，或菜单「检查更新…」)
    S->>R2: GET /longe/macos/arm64/appcast.xml
    R2-->>S: 返回最新条目 (版本 + .delta/.zip + EdDSA 签名)
    S->>R2: 后台静默下载 .delta (2-6 MB) 或 .zip (32-45 MB)
    S->>S: 双重验签: 1) EdDSA 公钥  2) Apple Developer ID (VG2HZ4M8RF) + Bundle ID
    S-->>U: 顶栏与菜单亮起低调徽标「新版本已就绪 · 重启以更新」(不弹窗打断)

    U->>S: 点击「重启以更新」
    S->>H: 查询是否有运行中 Agent 任务或活跃终端
    alt 有运行中任务
        S-->>U: 弹出原生确认框 (默认焦点在「取消」)
    end
    S->>H: POST /api/shutdown (优雅刷盘、释放 host.lock、关闭 PTY)
    H-->>S: 优雅退出 (exit 0)
    S->>S: 放行 Sparkle 2 XPC 原子替换 /Applications/Longe.app 并重新拉起
    Note over S,H: 若新版 Host 启动异常 -> Swift 壳切入原生恢复页，用户数据零丢失
```

### 6.2 双重安全防线与频道控制

1. **EdDSA + Apple Developer ID 双验签**：
   - Sparkle EdDSA 私钥由 `generate_keys` 生成并**仅存于所有者本机登录钥匙串**（绝不进仓库、绝不进 `.env`）；公钥 `SUPublicEDKey` 编译进 `Info.plist`。
   - 即使 R2 桶、域名 DNS 或中间网络遭劫持，缺少 EdDSA 私钥或缺少 `VG2HZ4M8RF` Developer ID 签名的更新包均会被 Sparkle 2 在安装前直接拒收。
2. **后台静默下载、永不擅自重启**：
   - `Info.plist` 固定 `SUEnableAutomaticChecks = YES`、`SUAutomaticallyUpdate = YES`（Sparkle 2 语义为「后台静默下载并验签，不在运行期强行重启，默认延后至退出时安装」）。
   - Swift 壳使用官方 `SPUStandardUpdaterController` 配合 `SPUUpdaterDelegate`：在 `updater(_:willInstallUpdateOnQuit:immediateInstallationBlock:)` 收到下载与双重验签完成回调后，暂存安装触发块并向主界面推送低调的「新版本已就绪 · 重启以更新」徽标；用户显式点击（或主动 `Cmd+Q` 退出）时，再依次执行「检查忙碌态 → 优雅关停 `Longe.Host` → 触发 Sparkle 原子替换重启」，并在 `updaterWillRelaunchApplication(_:)` 做二次停机兜底。
3. **双频道支持（`stable` / `beta`）**：
   - `appcast.xml` 默认提供稳定版，预发布版标记 `<sparkle:channel>beta</sparkle:channel>`。用户可在设置中显式选择是否加入 Beta 频道，默认 `stable`。
4. **跨版本数据与离线保护**：
   - 离线时后台检查静默失败不弹窗、不阻塞启动与日常使用；
   - 所有用户数据（会话、项目目录记录、模型配置、已安装 Longe Apps、Keychain 密钥）全部独立于 `Longe.app` Bundle 之外，任何版本升级、重装或人工回退均保持 100% 完整。

### 6.3 本地一键发布脚本与原子切流顺序（无 GitHub Actions）

遵循[项目约定](../AGENTS.md)第 6 节（不建 `.github/workflows/`，正式发行由所有者本机显式触发），提供本地脚本 `build/release-macos.sh`（默认 `--dry-run` 仅本地构建与校验，显式传 `--publish` 才执行远端上传）：

1. **版本与干净工作区门禁**：校验语义化版本（SemVer）、工作区干净、当前提交已通过本机 `bash build/verify.sh`。
2. **构建 + 签名 + 公证 + 装订**：产出已签、已公证、已装订的 `Longe.app` 与 `Longe-<ver>-arm64.dmg`。
3. **打包 Sparkle 更新归档**：使用 `ditto -c -k --keepParent Longe.app Longe-<ver>-arm64.zip`（**严禁普通 `tar`**，确保完整保留 Apple 签名扩展属性与装订票据）。
4. **生成 Delta 增量补丁与 `appcast.xml`**：调用 Sparkle `generate_appcast` 结合本地缓存的最近 3–5 个历史 `.zip`，自动生成 `Longe<new>-<old>.delta` 差分包、EdDSA 签名与最新 `appcast.xml`。
5. **原子发布顺序（防止客户端读到半成品清单）**：
   - **第 1 步（不可变制品）**：将 `Longe-<ver>-arm64.zip`、所有 `.delta` 与 `Longe-<ver>-arm64.dmg` 上传至 Cloudflare R2（`updates.xnoetic.com/longe/macos/arm64/releases/<ver>/`，长缓存 `immutable`），并回读校验 HTTP 200 与字节摘要；
   - **第 2 步（GitHub Releases 存档）**：`gh release create v<ver>` 上传 `Longe-<ver>-arm64.dmg`、校验和文件与变更说明；
   - **第 3 步（最后切指针）**：仅在前两步全部成功且回读验证通过后，才将最新 `appcast.xml` 覆盖上传至 `updates.xnoetic.com/longe/macos/arm64/appcast.xml`（短缓存 `max-age=300`）。

### 6.4 托管路径约定（面向未来多架构扩展）

```text
https://updates.xnoetic.com/longe/macos/
├── arm64/
│   ├── appcast.xml                         # Sparkle 2 清单（最后更新）
│   └── releases/<version>/
│       ├── Longe-<version>-arm64.dmg       # 首次安装 / 人工下载
│       ├── Longe-<version>-arm64.zip       # Sparkle 完整更新包（ditto 打包）
│       └── Longe<version>-<prev>.delta     # Sparkle bsdiff 二进制增量补丁
└── x64/                                    # 后续补齐 Intel Mac 时按同一结构平行扩展
```

---

## 7. 分批实施路线与验收门禁（P0–P4）

每批均可独立构建、实机验收，且不影响现有 `build/verify.sh` 门禁：

| 批次 | 目标与关键交付 | 验收门禁（完成证据） |
| --- | --- | --- |
| **P0 · Host 桌面模式与性能基线** | `Longe.Host` 新增 `--desktop-pipe` 匿名管道零落盘握手、生产档案模式（编译期隔离 `LONGE_DEV_HOME` 与调试路由）、`R2R + PublishTrimmed + Workstation GC/DATAS` 发布配置、静态资源内存预热；新增冷启动/RSS 基准脚本。 | R2R 冷启与空闲 RSS 落入一期目标区间；现有 `bash build/verify.sh` 100% 通过；生产构建中验证 `lg` 调试路由与环境变量均被拒绝。 |
| **P1 · Swift 原生外壳 MVP** | `desktop/macos/` SwiftPM 工程：原生 `NSWindow`（毛玻璃 + 透明标题栏 + 红绿灯避让）+ `WKWebView` + 受控拉起/监督 `Longe.Host` + 原生菜单与快捷键 + `NSOpenPanel` 桥接 + 导航来源硬闸 + Host 故障原生恢复页。 | 双击本地 `.app` 实现 < 50 ms 首帧、零白屏进入工作台；沙箱 `iframe` 实测无法触达任何原生桥；强杀 `Longe.Host` 进程后原生恢复页接管不闪退。 |
| **P2 · S-10 原生多窗口与 Keychain 升级** | `WKUIDelegate` 多原生窗口池 + 共享 `WKWebsiteDataStore`（含 `BroadcastChannel` 实机核验）+ 关闭/撤权与忙碌态退出保护 + 现代 `SecItem*` Keychain 平滑迁移 + 端到端性能与视觉核对。 | S-10 拆出会话/审阅/工具均为真正 macOS 原生窗口，停用/卸载/重装后立即撤权不可复活；升级重签后 Keychain 读取零重复弹窗；P50/P95 指标达标。 |
| **P3 · 签名公证 + Sparkle 2 自动更新闭环** | 集成 Sparkle 2（SPM）、`SPUUpdaterDelegate` 后台静默下载与非打断重启提示、更新前 Agent 忙碌态保护、`build/release-macos.sh`（签名/公证/装订/Delta 生成/R2+GitHub 双托管发布）。 | `audit-signatures.sh --team VG2HZ4M8RF --require-notarized` 全过；实机演练从 `v0.1.0` 后台静默下载 2–6 MB `.delta` → 点击「重启以更新」升至 `v0.1.1`，会话/模型/Keychain/已装应用 100% 保留；运行中任务弹出原生保护确认。 |
| **P4 · 极限性能（NativeAOT）与 `osx-x64` 扩展** | 收口 `Cordis.Loader` 与 `YamlDotNet` 反射使 `Longe.Host` 全量通过 `.NET 10 NativeAOT`，彻底移除子进程 `allow-jit` entitlement；按需追加 `osx-x64` 构建与 `x64/appcast.xml`。 | Host 冷启 < 100 ms、总 RSS < 95 MB、`.dmg` < 22 MB；整包零 JIT entitlement 通过 Apple 公证与 Gatekeeper 验收。 |

---

## 8. 风险清单与对策

| 风险 | 影响 | 对策 |
| --- | --- | --- |
| **部分 macOS 版本下 `WKWebsiteDataStore.nonPersistent()` 限制跨窗 `BroadcastChannel`** | S-10 独立窗口收不到主窗广播 | P2 首条实机烟测直接验证；若受限则切换为进程独占临时持久化 Store 并在启停时清空缓存目录，同时前端绝不写敏感数据。 |
| **Apple 公证上传至 AWS 美东超时** | 本地发布公证卡住 | 坚持只提交一次 DMG 公证（同时覆盖 `.app`）+ `PublishTrimmed` 压缩包体至 32–45 MB；按本机既定公证预案检查出口路线，不重复盲目重提。 |
| **用户从 `Downloads` 直接运行触发 App Translocation** | 只读随机路径下就地替换失败 | Sparkle 2 原生处理 Translocation 场景并引导移动/提权替换，必要时在首次启动温和提示拖入 `/Applications`。 |
| **大面积多层 CSS `backdrop-filter` 在 WebKit 掉帧** | 滚动卡顿、电量与 GPU 飙升 | 窗口底层由原生 `NSVisualEffectView` 承接，桌面端 `darwin` 样式层收紧内层重复模糊半径并实机帧率验收。 |
| **平行会话裁定编号冲突** | 合并 `semantics/decisions.md` 冲突 | 本规划暂不预占 `D-xx` 编号，待审阅合入 `main` 时由所有者统一登记裁定编号；正式发行前仍需按 [AGENTS.md](../AGENTS.md) 单独授权。 |
