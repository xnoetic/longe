# 415 - 普通回答能触发卡片，下一轮可见历史却不匹配

日期：2027-01-01 | 来源：#415、#417 | 模块：Worker / 白瓷 | 相关规则：Worker R-18、工作台 R-70

## 现象

一段含卡片示例的普通回答可能被当成操作界面。按用户看到的正文继续提问时，服务可能拒绝本来正确的历史。合并主干 #394 后复核还发现：工作台外部 AG-UI 消费端直接拿 `ACTIVITY_SNAPSHOT` 的外层 `content` 调用内层表面校验，无法识别 Worker 实际发出的 `{ catalogId, catalogCommit, surface, fallbackText }` 活动包，且核心侧白瓷校验副本漏掉了 #394 新增的 `__proto__` 键与路径拒绝。

## 原因

流式适配器从正文注释中拆出卡片，存储保留了带注释的全文。测试把隐藏部分主动补回历史，还在测试页另写了一套简化控件，漏掉了实际目录的绑定和引用错误。消费端单测用了未包壳的合成样例，未覆盖 Worker 实际发出的活动包结构；校验器在 #394 合入前拷贝，落后了后补的字段与路径防护。

## 修法

完整的白瓷描述从单独的响应字段进入本地校验，按客户端声明和服务开关投递。正文与历史始终一致。只在回答完整且来源受信时使用锁定版本的渲染器，按钮交出预览文字，表单状态留在本地。消费端改由 `AgUiBaiciContract.ValidateActivityContent` 统一校验 Worker 活动包（核对 `catalogCommit`、外内层 `catalogId` 一致、`fallbackText` 非空与内层 `surface`），并将 #394 的 `__proto__` 与绑定校验同步回 `Longe.Agent.Core`。

## 防再犯

- `tests/Longe.Worker.Tests/AgUiBaiciDeliveryTests.cs` 核对正文注释、结构化卡片、普通客户端重放、原可见历史续问。
- `tests/Longe.Agent.Core.Tests/AgUiBaiciContractTests.cs` 与 `tests/Longe.Agent.Tests/ExternalAgUiConsumerTests.cs` 核对 Worker 活动包格式、外内层目录一致、缺失回退文字拒绝以及 `__proto__` 键/路径拒绝。
- `tests/browser/ag-ui-baici.test.mjs` 使用官方客户端与真实组件修改报名表，检查发出的请求、模型输入和会话记录。
