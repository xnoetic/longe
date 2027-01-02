# 464 - GitHub 应用页面能绕过确认直接写 GitHub

日期：2027-01-02 | 来源：PR #465 评审 | 模块：Host 联网代发、账户 | 相关规则：R-112、R-114、R-115

## 现象

合入前评审发现，GitHub 应用页面用普通联网请求 `POST /repos/<owner>/<repo>/issues` 就能新建 Issue、发评论或提交评审，不经过宿主动作通道，也没有确认框。申请设备码用的 `clientId` 还可能与随后轮询、刷新用的不同，登录后无法续期。

## 原因

GraphQL 只能走 `POST`，清单因此放行了 `POST`，而路径表里又有 `/repos/`，两者相乘就放开了 REST 写。宿主只在 `/graphql` 上检查查询登记。原测试只验证了 `/graphql` 的拒绝，没有试过 REST 写。

`clientId` 一处读环境变量，另一处读清单，没有核对是否一致。

GraphQL 分类器分别数三种括号，交错的括号能让后面的 `mutation` 不在定义位置上。GitHub 会按语法错误拒绝，但宿主的判断不该依赖上游。

## 修法

- 对 GitHub API，页面的 `GET`、`HEAD` 之外只留 `/graphql` 加已登记的 `queryId`，其余拒 `NETWORK_CONFIRMATION_REQUIRED`。
- 清单与官方 `clientId` 不一致时拒绝登录，全程只用一个。
- 括号改用同一个栈配对。

## 防再犯

- 回归测试：`tests/Longe.Host.Tests/GitHubDeviceFlowAndNetworkTests.cs` 的 `GraphQlRuntimeQueryIdConditional304HeadersAndEchoGuardWorkEndToEnd` 在清单放行 `POST /repos/` 的前提下直接写 REST，断言出站为零；`GraphQlClassifierAccuratelyClassifiesDocuments` 覆盖交错括号。
