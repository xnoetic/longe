# 313 - 主干切换 JSON 源生成后，协作请求无法读写

日期：2026-12-29 | 来源：#313 / 0bf9ce31 | 模块：Agent 工作台 | 相关规则：CR-31、CR-34、CR-35、CR-37

## 现象

同步主干后，协作面板读取状态失败，原先仍会展示空列表和预设工具。级联停止测试在构造请求时抛出序列化异常。补齐请求类型后，宿主契约测试还查出三种枚举会被编码成数字。

## 原因

协作接口返回匿名对象，输入和输出都没有在 AgentJsonContext 注册。测试也拿生产用的严格序列化配置构造匿名输入。此前服务层用例直接调用协调器，绕过了工作台的请求和响应转换。

## 修法

在 #313 将响应改为具名记录，注册请求和响应，给级联原因、阵型、复验结论指定字符串转换。面板读失败时显示重试提示。测试用 TestWire 构造输入，仍经真实 AgentDesk 读写。

## 防再犯

- `tests/Longe.Agent.Tests/LeadCoordinatorTests.cs` 的 CA42 用例覆盖配置、派发、回读和停止的请求与响应。
- `tests/Longe.Host.Tests/JsonContractTests.cs` 的 EveryReachableEnumKeepsItsStringForm 遍历可达枚举，拒绝数字编码。
- `tests/browser/lead-legion.test.mjs` 通过宿主窗口保存预授权限、停止并确认小队。

## 复核补充：普通项目无法指定验收目标

普通项目确认小队后，宿主只检查当前目录，导致验收必然被拒。受信窗口现列出本项目的托管工作树，提交时宿主重新核验目录身份与 Git 双向链接。无目标时显示提示。

- `tests/Longe.Agent.Tests/LegionSquadTests.cs` 的 CA46 覆盖父项目、工作树自身、跨项目、已清理和断链。
- `tests/browser/lead-legion.test.mjs` 覆盖无目标时没有执行入口。

## 复核补充：新会话遗失常备编制

状态与复验原本只读取当前会话。两处现在共用项目范围的确认记录查询，行动回执仍由各自会话读取。

- `tests/Longe.Agent.Tests/LegionSquadTests.cs` 的 CA44 覆盖同项目新会话、按小队标识查找、跨项目和隐身隔离。

## 复核补充：同一行动在不同工作树之间串用采纳状态

复验回执原来没有记录目标。选择另一工作树又沿用原行动标识时，结算会沿用旧目标的采纳结果。现在宿主记录目标身份，执行前拒绝跨目标复用，旧回执缺少目标时也要求另用行动标识。

- `tests/Longe.Agent.Tests/LegionSquadTests.cs` 的 CA49 覆盖同目标复验、换小队或行动、跨目标和旧回执。

## 复核补充：旧工作台会话导出

重签时自动登记的旧身份取决于签名前所用的开发包。本分支历次开发包有八个身份未登记，导致这些安装缺少导出入口。按历史清单的包名及公钥指纹补齐，并核对当前身份仍有效。

- `tests/Longe.Host.Tests/LaunchTests.cs` 的 D27_PreviousMainIsRetiredButTheCurrentWorkbenchIsLive 检查这八个旧身份和当前工作台。
