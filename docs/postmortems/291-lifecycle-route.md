# 291 - 生命周期查询漏入路由清册，普通界面会话也能读取

日期：2026-12-29 | 来源：#280 / PR #291 | 模块：Host | 相关规则：R-61、R-64

## 现象

评审草稿时发现，调试宿主注册了生命周期查询，但路由清册没有这条记录。最初的处理器接受通过通用认证的界面会话，且日志解析器会把含未知字段的行原样返回。

macOS 外壳请求退出与系统关机时，日志都显示 unknown。

退出写入被打断后，下一次启动可能漏记 previous-exit-missing。

## 原因

清册测试构造宿主时省略了可选的日志实例，路由自省和对拍同时漏掉了这个入口。原测试只验证所有者查询成功与条数越界，未用普通会话读取，也没检查附加字段。

外壳传来的 quit、force_quit 和 system_power_off 与日志词表不同。

读取器把没有换行符的尾段当成完整记录，且没有要求退出码和任务数。

## 修法

PR #291 在清册测试传入日志实例，给调试版查询加所有者鉴权，注册源生成的 JSON 类型。在线和离线读取都跳过含未知字段或原因与事件不匹配的行。

在管道入口把两种人工退出映射为 menu，系统关机映射为 os-shutdown。

在线和离线只读以换行符结束的记录，退出行必须有退出码与任务数。再次写入时原子替换掉残行。首次修复误用了超限压缩预算，现按完整记录加新行的大小判断是否超限，TornTail_PreservesCompleteHistoryBelowCap 核对 7000 条历史记录全部保留。

## 防再犯

- `tests/Longe.Host.Tests/HostLifecycleLogTests.cs` 的 PreviousExitMissing 覆盖只写到原因字段和仅缺换行符的退出记录。

- `tests/Longe.Host.Tests/HostLifecycleLogTests.cs` 的 LocalServer_ShutdownReasonAndReadOnlyApiLifecycle 验证界面会话被拒和未知字段被丢弃。ClosedVocabularies 校验外壳原因映射。
- `tests/lg.test.mjs` 用带额外路径字段的行核对离线解析。
- `tests/Longe.Host.Tests/RouteContractTests.cs` 和 `tools/aot/run-route-parity.py` 检查清册覆盖，并核对真实进程的启动记录。
