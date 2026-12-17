# 旧仓模块的复用批次

[旧仓模块的去留](../../docs/legacy-modules.md) · [复用纪律](../../docs/build-order.md#复用纪律) · [Cordis 运行时](../cordis/README.md) · [来源清单](upstream.json)

**从 longe-legacy 迁入的模块和它们的原测试，按批次放在这里。** 来源固定为 [longe-legacy 7d9f6a6](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4)，目录结构照旧仓的 `src/`、`extensions/`、`tests/` 排列。按 D-10 能原样用的原样迁入，依赖旧产品的地方拆掉，每处改动在[来源清单](upstream.json)里写明理由。

**这里的代码没有接入宿主和工作台。** M4 至 M6 还没有语义包，安装、授权、数据归属和界面要等规则定下后再接。测试通过只说明迁入的代码仍按旧测试描述的方式工作，不算任何场景的验收。

## 已迁入的批次

| 批次 | 迁入的工程 | 原测试 | 没有迁入 |
| --- | --- | --- | --- |
| 底层存储、协议帧与持久任务（`foundation`） | Longe.Storage、Longe.Storage.Json、Longe.Protocols、Longe.DurableTasks；longe-plugin-durable-tasks 的引擎、调度器、存储、服务和注册表；Longe.Core.Contracts 只含 `RemoteFailures.cs` | Storage 34、Storage.Json 46、Protocols 8、DurableTasks 49，均无跳过 | 持久任务的 HTTP 接口、Web 插件与面板资源、插件清单；会话耐久准入的契约和服务（依赖旧会话运行时与 Agent 收件箱） |

Cordis 与 LocalStorage 不另存副本，[构建目标](Directory.Build.targets)把旧工程里指向它们的相对引用改指 `runtime/cordis`，工程文件保持原样。

## 改了哪些地方

| 文件 | 原因 |
| --- | --- |
| `Directory.Build.props`、`Directory.Build.targets`、`Directory.Packages.props` | 只留本目录用到的设置、测试辅助和包版本，测试辅助取自 `runtime/cordis/tests/TestSupport` |
| `extensions/longe-plugin-durable-tasks/longe-plugin-durable-tasks.csproj`、`DurableTasksPlugin.cs` | 去掉 Boot、旧会话持久化和 Web 依赖。组合来源只取显式选项，不再注入会话耐久准入 |
| `src/Longe.DurableTasks/DurableTaskErrors.cs` | 删去指向未迁入契约的文档引用 |
| `tests/Longe.DurableTasks.Tests/DurableTasksTests.cs` | 旧测试有竞态：收尾计数先于调度器提交停车态递增，单独运行 15 次失败 6 次。改为等记录离开 Running 再断言，终态化或一直停在 Running 照样失败 |
| `tests/Longe.DurableTasks.Tests/Longe.DurableTasks.Tests.csproj`（新增） | 旧仓的持久任务测试放在 `Longe.PluginExtensions.Tests` 里，单独成工程，只引用本批工程 |

## 怎样复核

在仓库根目录运行：

```sh
python3 -B build/check-reuse.py --legacy ../longe-legacy   # 用旧仓 Git 对象重算每个文件的上游摘要
bash build/verify-reuse.sh                                  # 来源核对、构建、逐个运行原测试
```

`build/verify.sh` 的 `legacy-reuse` 一步执行同样的检查，结果写入 `artifacts/verification/reuse.json`。来源核对拒绝三种情况：原样文件与旧仓不同、改写文件没有理由或被再次改动、目录里出现清单外的文件。每个测试工程的通过数不得低于清单记录的数目，跳过的用例必须事先登记。

## 加一个批次

1. 从固定提交原样取文件，路径与旧仓一致，在 `upstream.json` 的 `files` 里记上游摘要。
2. 必须改的文件写明原因并记改后摘要，新增文件记在 `added`。能拆掉旧依赖就不搬旧依赖。
3. 在 `batches` 里登记工程和每个测试工程的最少通过数，把工程加入 [Longe.Reuse.slnx](Longe.Reuse.slnx)。
4. 运行上面两条命令，再更新本页和[旧仓模块的去留](../../docs/legacy-modules.md)。