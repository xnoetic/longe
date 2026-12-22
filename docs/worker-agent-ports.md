# Longe.Agent 耦合盘点与 6 端口抽离设计

[Longe Worker 设计](longe-worker.md) · [裁定记录](../semantics/decisions.md) · [Worker 规则](../semantics/worker/03-rules.md) · [Worker 接入契约](../semantics/worker/04-protocol.md)

本文为 [#185](https://github.com/xnoetic/longe/issues/185)（按 [D-88](../semantics/decisions.md) 与 [D-90](../semantics/decisions.md) 定稿）的工程盘点与架构说明，记录 [Longe.Agent](../runtime/workbench/Longe.Agent/Longe.Agent.csproj) 中全部 20 个直接引用 `Longe.LocalStorage` 的源文件清单、逐符号去留分类，以及抽离到 [Longe.Agent.Core](../runtime/workbench/Longe.Agent.Core/Longe.Agent.Core.csproj) 的 6 个核心端口和双宿主（桌面 `Longe Host` / 服务端 `Longe Worker`）映射关系。

## 当前接入状态（请先读）

本文描述的是端口契约和目标架构，下面几点是现状，不要读成已完成：

- `CoreAgentEngine` **没有任何宿主在用**。桌面 `AgentDesk` 跑自己原有的回合循环；服务端 `Longe.Worker` 的 `WorkerSessionService` 也自带循环。`CoreAgentEngine` 只在 `Longe.Agent.Core.Tests` 的纯内存桩上跑。
- 服务端 `Longe.Worker` 已装配并使用本库的四个默认实现：`DefaultOperationWhitelistAuthorizer`（端口 6）、`LayeredPromptAssembler` 与 `ServerColdReviewPackageExtractor`（端口 4）、`DefaultToolGateway`（端口 5，供进程内工具使用；企业与个人 MCP 走 Worker 自己的网关）。它的信封加密凭证库实现了端口 2 `ISecretVaultPort`。
- 端口 1 在服务端有适配器 `WorkerCoreStorageAdapter` 并已注册，但 Worker 自己的服务直接用 `IWorkerStore`，不经这个适配器。端口 3 没有服务端的 `ISkillSourcePort` 实现，Worker 的技能目录服务只复用本库的 `SkillCatalogValidator`。
- 桌面侧真正接上端口的只有端口 6：`AgentDesk.Invoke` 每次调用都先经 `DesktopOperationPolicy` 映射，再交 `DefaultOperationWhitelistAuthorizer` 校验。
- 另外四个桌面适配器（`DesktopStorageGateAdapter`、`DesktopSecretVaultAdapter`、`DesktopSkillSourceAdapter`、`DesktopColdReviewPackageExtractor`）有代码，但**没有装配进任何调用路径**。
- 因此 [D-88](../semantics/decisions.md) 要的「桌面与服务端共用同一个核心循环」**尚未达成**。要做到这一点，还得把 `AgentDesk` 和 `WorkerSessionService` 的回合循环都迁到 `CoreAgentEngine` 上，另开任务做。

## 1. 全部 20 个 `Longe.LocalStorage` 引用源文件盘点

以下覆盖 `runtime/workbench/Longe.Agent/` 中全部 20 个引用 `Longe.LocalStorage` 的 `.cs` 源文件，逐一列明所使用的 `Longe.LocalStorage` 符号及去留分类：

| # | 源文件 | 引用的 `Longe.LocalStorage` 符号 | 归类与去留 | 说明 |
| --- | --- | --- | --- | --- |
| 1 | [AgentDesk.cs](../runtime/workbench/Longe.Agent/AgentDesk.cs) | `using Longe.LocalStorage;`（仅声明命名空间，未直接调用符号） | 抽离为端口 / 迁入 `Longe.Agent.Core` | 核心回合编排在 `CoreAgentEngine` 中另行实现（`AgentDesk` 尚未改用），操作门禁抽离为端口 6 `IOperationAuthorizer`；桌面 `AgentDesk.Invoke` 已改由端口 6 白名单背书 |
| 2 | [Attachments.cs](../runtime/workbench/Longe.Agent/Attachments.cs) | `LocalPathProbe.InspectKind`、`OwnerOnlyPath.CaptureFile`、`OwnerOnlyPath.DeleteFile`、`OwnerOnlyPath.EnsureDirectory` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 附件存取与擦除契约抽离为端口 1 `IAgentArtifactStore`；桌面单用户 `attachments/*.bin` 落盘保留在 `Longe.Agent` |
| 3 | [Authority.cs](../runtime/workbench/Longe.Agent/Authority.cs) | `LocalPathProbe.InspectKind`、`OwnerOnlyPath.EnsureDirectory` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面本地 `editor.json`、练习目录 `practice/` 与单机目录/材料授权流程 |
| 4 | [ColdReview.cs](../runtime/workbench/Longe.Agent/ColdReview.cs) | `Longe.LocalStorage.LocalPathProbe.Inspect` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 冷复核材料包提取与敏感水位门禁抽离为端口 4 `IColdReviewPackageExtractor`（服务端提供 `ServerColdReviewPackageExtractor`，D-90 Q3）；本机项目 diff / 规范体检保留在 `Longe.Agent` 并通过适配器对接 |
| 5 | [DocumentService.cs](../runtime/workbench/Longe.Agent/DocumentService.cs) | `AtomicFile.WriteAsync`、`AtomicFileExpectationException`、`AtomicFilePermissions.PreserveExisting`、`AtomicFilePublicationCapture`、`AtomicFileTargetExpectation.Existing`、`AtomicFileTargetExpectation.Missing`、`LocalPathEntryKind.RegularFile`、`LocalPathProbe.Inspect`、`LocalPathProbe.InspectKind`、`OwnerOnlyPath.CaptureFile`、`OwnerOnlyPath.DeleteFileStrict`、`OwnerOnlyPath.DescribeIdentity`、`OwnerOnlyPath.EnsureDirectory`、`OwnerOnlyPath.ValidateDirectory`、`OwnerOnlyPath.ValidateFile` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面受控本地文档原子发布与回执；端口 1 提供可选 `IAgentDocumentStore`（服务端一期为 `null`）；文件路径由 `Longe.Host.csproj` 做完整性哈希固定 |
| 6 | [GoClient.cs](../runtime/workbench/Longe.Agent/GoClient.cs) | `LocalPathProbe.InspectKind`、`OwnerOnlyPath.CaptureFile`、`OwnerOnlyPath.DeleteFileStrict`、`OwnerOnlyPath.EnsureDirectory` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面单机 OpenCode Go 计量连接与本地标记文件 |
| 7 | [GoLedger.cs](../runtime/workbench/Longe.Agent/GoLedger.cs) | `LocalPathProbe.InspectKind`、`OwnerOnlyPath.EnsureDirectory`、`OwnerOnlyPath.OpenExclusiveLease` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面单机 OpenCode Go 额度账本与排他锁 `meter.lock` |
| 8 | [HarnessProtocol.cs](../runtime/workbench/Longe.Agent/HarnessProtocol.cs) | `LocalPathEntryKind.RegularFile`、`LocalPathProbe.InspectKind`、`OwnerOnlyPath.EnsureDirectory` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 产物存储契约抽离为端口 1 `IAgentArtifactStore`，回合/确认卡/停止语义已在 `CoreAgentEngine` 中实现（桌面尚未改用，见上文「当前接入状态」）；磁盘内容寻址与 `.cleaned` 墓碑留在 `Longe.Agent` |
| 9 | [Journal.cs](../runtime/workbench/Longe.Agent/Journal.cs) | `LocalFileContentVersion`、`LocalPathIdentity`、`LocalPathProbe.InspectKind`、`LocalPathProbe.RequireOwnerControlledDirectoryChain`、`OwnerOnlyPath.CaptureContentVersion`、`OwnerOnlyPath.CaptureFile`、`OwnerOnlyPath.EnsureDirectory`、`OwnerOnlyPath.OpenExclusiveLease`、`OwnerOnlyPath.OpenFileRequiringExactCurrentOwner`、`OwnerOnlyPath.SyncDirectory`、`OwnerOnlyPath.ValidateDirectory`、`OwnerOnlyPath.ValidateFile`、`RegularFileReader.OpenRead` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 单调序号、哈希链、幂等 `requestId`、乐观并发、草稿与分叉抽离为端口 1 `IAgentSessionStore`；本地 `.events`/`.head`/`writer.lock` 文件实现留在 `Longe.Agent` |
| 10 | [LinuxSecretService.cs](../runtime/workbench/Longe.Agent/LinuxSecretService.cs) | `LocalPathEntryKind.Other`、`LocalPathEntryKind.RegularFile`、`LocalPathProbe.Inspect`、`LocalPathProbe.InspectKind` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 只写盲用凭据语义抽离为端口 2 `ISecretVaultPort`；Linux `secret-tool`/D-Bus 客户端保留在桌面适配层 `Longe.Agent` 并由 `DesktopSecretVaultAdapter` 包装 |
| 11 | [Llm/ProviderHub.cs](../runtime/workbench/Longe.Agent/Llm/ProviderHub.cs) | `LocalPathProbe.InspectKind`、`OwnerOnlyPath.EnsureDirectory` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 提供方配置与逻辑模型别名仓储抽离为端口 1 `IAgentProviderSettingsStore`，密钥操作走端口 2 `ISecretVaultPort`；桌面本地 `providers.json` 落盘与迁移留在 `Longe.Agent` |
| 12 | [PinnedInstructions.cs](../runtime/workbench/Longe.Agent/PinnedInstructions.cs) | `LocalPathEntryKind.RegularFile`、`LocalPathProbe.InspectKind` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 四层提示词装配、固定头容量试算与记忆围栏抽离为端口 4 `IPromptAssemblerPort` + `LayeredPromptAssembler`；扫描本机 `AGENTS.md`/`CLAUDE.md` 保留在 `Longe.Agent` |
| 13 | [ProjectBrowser.cs](../runtime/workbench/Longe.Agent/ProjectBrowser.cs) | `LocalPathEntryKind.Directory`、`LocalPathEntryKind.RegularFile`、`LocalPathEntryKind.SymbolicLink`、`LocalPathProbe.Inspect`、`LocalPathProbe.InspectKind`、`OwnerOnlyPath.CaptureContentVersion`、`OwnerOnlyPath.CaptureFile`、`OwnerOnlyPath.ValidateFile`、`RegularFileReader.OpenRead` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面本机项目文件夹树浏览与安全预览 |
| 14 | [ProjectFiles.cs](../runtime/workbench/Longe.Agent/ProjectFiles.cs) | `LocalPathEntryKind.RegularFile`、`LocalPathEntryKind.SymbolicLink`、`LocalPathIdentity`、`LocalPathProbe.Inspect`、`LocalPathProbe.InspectKind`、`LocalPathProbe.RequireOwnerControlledDirectoryChain`、`OwnerOnlyPath.CaptureContentVersion`、`OwnerOnlyPath.CaptureFile`、`OwnerOnlyPath.DescribeIdentity`、`OwnerOnlyPath.ValidateFile`、`RegularFileReader.OpenRead` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面本机项目根身份校验、防链接逃逸读取与资料选区快照 |
| 15 | [ProjectTools.cs](../runtime/workbench/Longe.Agent/ProjectTools.cs) | `LocalPathEntryKind.RegularFile`、`LocalPathProbe.Inspect`、`LocalPathProbe.InspectKind` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 工具注册契约、密级标注、写前确认卡绑定与 D-87 自愈机制抽离为端口 5 `IToolProvider` / `IToolGatewayPort`；本机读写文件与 `/bin/bash` 执行留在 `Longe.Agent` |
| 16 | [Records.cs](../runtime/workbench/Longe.Agent/Records.cs) | `AtomicFile.WriteAsync`、`AtomicFilePermissions.OwnerOnly`、`AtomicFileTargetExpectation.Any`、`AtomicFileTargetExpectation.Missing`、`OwnerOnlyPath.CaptureFile`、`OwnerOnlyPath.ValidateFile`、`RegularFileReader.OpenRead` | 抽离为端口 / 迁入 `Longe.Agent.Core` | 通用核心记录、SHA-256 哈希链与规范化摘要由 `Longe.Agent.Core` 独立提供（零 `Longe.LocalStorage` 依赖）；桌面 `Wire.Write`/`Wire.Read` 本地文件辅助留在 `Longe.Agent` |
| 17 | [SessionCatalog.cs](../runtime/workbench/Longe.Agent/SessionCatalog.cs) | `LocalPathProbe.InspectKind`、`OwnerOnlyPath.EnsureDirectory` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面本地项目目录映射 `project-roots.json` 持久化与目录树归类；会话列表/搜索/分叉通用语义走端口 1 `IAgentSessionStore` |
| 18 | [ShellCompletion.cs](../runtime/workbench/Longe.Agent/ShellCompletion.cs) | `LocalPathProbe.InspectKind`、`OwnerOnlyPath.EnsureDirectory` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面终端命令补全授权与本地 `shell-completion.json` 持久化 |
| 19 | [StorageMaintenance.cs](../runtime/workbench/Longe.Agent/StorageMaintenance.cs) | `LocalPathEntryKind.RegularFile`、`LocalPathProbe.InspectKind`、`OwnerOnlyPath.EnsureDirectory` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面 Host 专属磁盘健康维护、墓碑清理与归档附件零块擦除（D-86） |
| 20 | [Usage/UsageService.cs](../runtime/workbench/Longe.Agent/Usage/UsageService.cs) | `LocalPathProbe.InspectKind`、`OwnerOnlyPath.EnsureDirectory` | 留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配 | 桌面个人多账号用量查询与本机账号链接存储；服务端由管理面提供脱敏租户审计 |

**统计汇总**：20 个文件中，**10 个**涉及的核心语义已在 `Longe.Agent.Core` 中定义为 6 个端口契约（桌面调用路径尚未改用，见上文）（本机文件实现继续作为桌面适配层留在 `Longe.Agent`），**10 个**纯桌面本机部件（本地文档发布、本地目录浏览/文件校验、终端补全、本地磁盘维护、个人桌面用量与单机计量连接）留在桌面适配层 `Longe.Agent`，服务端 `Longe.Worker` 不装配。

## 2. 六端口与双宿主架构

```mermaid
flowchart TB
  subgraph Core["Longe.Agent.Core（零 Longe.LocalStorage · 零本机钥匙串 · 零项目目录）"]
    ENGINE["CoreAgentEngine\n回合循环 · 流式输出与显式停止(S-2)\nD-87 工具错误自愈 · 确认卡暂停/续跑 · ask_user 访谈 · 服务端冷复核"]
    P1["端口 1：IAgentStoragePort\nIStorageGatePort · IAgentSessionStore · IAgentArtifactStore\nIAgentProviderSettingsStore · IAgentDocumentStore?"]
    P2["端口 2：ISecretVaultPort\nSecretScope(TenantId, AccountId, Slot) · 只写盲用 UseSecretAsync"]
    P3["端口 3：ISkillSourcePort\nSkillCatalogSnapshot · ValidateSelection(R-4 / R-6)"]
    P4["端口 4：IPromptAssemblerPort & IColdReviewPackageExtractor\nLayeredPromptAssembler(4层/64KiB/40%) · ServerColdReviewPackageExtractor(D-90 Q3)"]
    P5["端口 5：IToolGatewayPort & IToolProvider\nDefaultToolGateway · 写契约校验 · Fail-Closed 密级 · 载荷哈希确认卡"]
    P6["端口 6：IOperationAuthorizer\nDefaultOperationWhitelistAuthorizer · 默认拒绝(R-1 / R-10)"]
    ENGINE --> P1
    ENGINE --> P2
    ENGINE --> P3
    ENGINE --> P4
    ENGINE --> P5
    ENGINE --> P6
  end

  subgraph Desktop["桌面适配层 Longe.Agent（Longe Host 单人本机）"]
    D1["DesktopStorageGateAdapter + Journal / ArtifactStore / DocumentService"]
    D2["DesktopSecretVaultAdapter（包装 DeviceKeychain / LinuxSecretService）"]
    D3["DesktopSkillSourceAdapter（包装 3 个内嵌 SKILL.md）"]
    D4["DesktopColdReviewPackageExtractor + PinnedInstructions"]
    D5["ProjectTools（本机文件与命令）"]
    D6["DesktopOperationPolicy（将 AgentDesk.Invoke 接入端口 6 白名单）"]
  end

  subgraph Server["服务端宿主 Longe.Worker（M10 #186–#189 多账户）"]
    S1["SQLite / PostgreSQL 多账户会话与记忆仓储 + 隔离附件卷（Documents=null）"]
    S2["信封加密盲凭证库（KMS/密钥文件主密钥 + TenantId/AccountId AAD）"]
    S3["租户版本化统一 Skills 目录（manual + always_on）"]
    S4["LayeredPromptAssembler + ServerColdReviewPackageExtractor"]
    S5["受控企业 MCP 网关（实时单次换票 + 乐观版本 + 幂等键 + 水位门禁）"]
    S6["DefaultOperationWhitelistAuthorizer（数据面 / 租户管理面严格分离）"]
  end

  Desktop -. "目标：桌面实现（现仅端口 6 已接入）" .-> Core
  Server -. "端口 2、4、5、6 已接入；回合循环未用 CoreAgentEngine" .-> Core
```

## 3. 六端口与桌面 / 服务端实现对照表

| 端口 | `Longe.Agent.Core.Ports` 契约 | 桌面适配实现（`Longe.Agent`） | 服务端实现（`Longe.Worker`） | 守住的语义规则 |
| --- | --- | --- | --- | --- |
| **1. 存储与闸门** | `IStorageGatePort`、`IAgentSessionStore`、`IAgentArtifactStore`、`IAgentProviderSettingsStore`、`IAgentDocumentStore?`、`IAgentStoragePort` | `DesktopStorageGateAdapter`、本地 `Journal` / `ArtifactStore` / `Attachments` / `ProviderHub` / `DocumentService` | 多账户持久化存储（一期 SQLite + PostgreSQL 适配）、对象/隔离卷存储、服务端提供方设置仓储；`Documents` 一期为 `null` | `R-1`、`R-2`、`R-4`、`R-7`（单调序号、哈希链、请求幂等、乐观并发） |
| **2. 盲凭证库** | `SecretScope`、`ISecretVaultPort`（仅 `SetSecretAsync` / `DeleteSecretAsync` / `DeleteScopeAsync` / `HasSecretAsync` / `UseSecretAsync<T>`） | `DesktopSecretVaultAdapter`（封装 `DeviceKeychain` / `LinuxSecretService`，缓冲用后清零） | 服务端信封加密库（绑定 `(TenantId, AccountId)` AAD，禁止明文回显，支持离职按主体清理） | `R-8`、`R-9` |
| **3. 技能来源** | `SkillTriggerMode`、`SkillPackageDescriptor`、`SkillCatalogSnapshot`、`ISkillSourcePort` | `DesktopSkillSourceAdapter`（封装 3 个内嵌 `SKILL.md`） | 租户版本化技能目录（`manual` / `always_on`，修订号与摘要校验） | `R-4`、`R-6`、`R-13`、`R-14` |
| **4. 提示词与冷复核** | `PromptAssemblyInput`、`FixedHeaderBudgetResult`、`IPromptAssemblerPort`、`LayeredPromptAssembler`、`ColdReviewMode`、`ServerColdReviewPackage`、`IColdReviewPackageExtractor`、`ServerColdReviewPackageExtractor` | `PinnedInstructions` + `DesktopColdReviewPackageExtractor`（项目 diff / 规范体检） | 直接使用 `LayeredPromptAssembler`（第 0 层不可覆写、64 KiB 与留 40% 余量试算、记忆 `min(32 KiB, 10%)` + 密级过滤）与 `ServerColdReviewPackageExtractor`（零历史、零记忆、水位阻断） | `D-90 Q3`、`R-3`、`R-4`、`R-5`、`R-7` |
| **5. 工具与执行网关** | `SensitivityLevel`、`ToolWriteContract`、`ToolDescriptor`、`ConfirmationCardProposal`、`ToolExecutionResult`、`IToolProvider`、`IToolGatewayPort`、`DefaultToolGateway` | `ProjectTools`（桌面单机文件与命令） | 企业受控 MCP 网关 +（二期）员工自配远程 MCP（写入工具必填幂等键与版本契约；缺失/非法密级标签 fail-closed 至 `Secret`；确认卡绑定版本与载荷 SHA-256；D-87 错误自愈） | `D-87`、`R-2`、`R-7`、`R-8`、`R-12` |
| **6. 操作来源与权限白名单** | `OperationActorKind`、`AgentOperationKind`、`IOperationAuthorizer`、`DefaultOperationWhitelistAuthorizer` | `DesktopOperationPolicy` 将 `AgentDesk.Invoke` 逐操作映射到 `AccountDataPlane` / `DesktopHostOnly` 并交由白名单校验 | 直接按主体平面（`AccountDataPlane` / `TenantAdminPlane`）执行默认拒绝白名单，严禁数据面触达管理面/桌面宿主操作，严禁管理面读取用户会话正文与个人记忆 | `D-88`、`R-1`、`R-10` |

## 4. 程序集隔离边界

- [Longe.Agent.Core.csproj](../runtime/workbench/Longe.Agent.Core/Longe.Agent.Core.csproj) 仅依赖 .NET 10 基础类库，**零引用** `Longe.LocalStorage`，**零引用** `Longe.Agent`，**零引用** `runtime/reuse/`。
- 单元测试项目 [Longe.Agent.Core.Tests.csproj](../tests/Longe.Agent.Core.Tests/Longe.Agent.Core.Tests.csproj) 仅引用 `Longe.Agent.Core`，通过反射断言程序集引用边界，并在纯内存桩下跑通完整多轮流式对话、停止、幂等重放、工具错误自愈、确认卡防篡改与审批、选择题访谈、四层提示词装配与服务端冷复核。
