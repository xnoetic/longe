# 464 - GitHub 应用页面能绕过确认直接写 GitHub

日期：2027-01-02 | 来源：PR #465、#466、#468 评审 | 模块：Host 联网代发、账户、GitHub 应用、日历 | 相关规则：R-112、R-114、R-115、R-116

## 现象

合入前评审发现，GitHub 应用页面用普通联网请求 `POST /repos/<owner>/<repo>/issues` 就能新建 Issue、发评论或提交评审，不经过宿主动作通道，也没有确认框。申请设备码用的 `clientId` 还可能与随后轮询、刷新用的不同，登录后无法续期。

#466 的写通道还有三类问题：排队时取消会留下「结果不明」的假记录；GitHub 明确没有执行的答复（跳转、令牌过期）也记成结果不明；独立窗口的确认框根本弹不出来，主窗口的确认框只显示截短的正文。换账户后，页面上仍留着上一个账户的内容。

#468 的日历读不到页面真正存下的快照：账户名带 `@`、按 UTC 划分日期、评审算成提交。有一个账号读到快照，其余账号也会显示成功。宿主定密级和检查本机 `gh` 的接口没有页面调用，材料卡用的仍是页面自报的密级；点击 GitHub 指针也打不开应用。

## 原因

GraphQL 只能走 `POST`，清单因此放行了 `POST`，而路径表里又有 `/repos/`，两者相乘就放开了 REST 写。宿主只在 `/graphql` 上检查查询登记。原测试只验证了 `/graphql` 的拒绝，没有试过 REST 写。

`clientId` 一处读环境变量，另一处读清单，没有核对是否一致。

GraphQL 分类器分别数三种括号，交错的括号能让后面的 `mutation` 不在定义位置上。GitHub 会按语法错误拒绝，但宿主的判断不该依赖上游。

写通道先落盘再排队，落盘早于真正发出；非成功答复只分了两类。独立窗口照搬了主窗口的调用写法，而那里的同名函数参数不同，也没有测试打开过它。

#468 的测试直接调用接口，用的快照是手写的理想格式，所以接口没接上、格式对不上都测不出来。

完整门禁还发现，这些测试把 GitHub 工作进程直接载入了宿主测试进程，`A-88` 的隔离断言因此失败；单跑相关用例看不出来。路由对照表也漏了九条新路由。

页面清空账户内容的代码写好了，却监听着 `longe:account-changed`，而宿主发出的是 `longe:account`，所以从未触发。原用例退登后只查了磁盘，没有看页面。

## 修法

- 对 GitHub API，页面的 `GET`、`HEAD` 之外只留 `/graphql` 加已登记的 `queryId`，其余拒 `NETWORK_CONFIRMATION_REQUIRED`。
- 清单与官方 `clientId` 不一致时拒绝登录，全程只用一个。
- 括号改用同一个栈配对。
- 在途记录移到排队、换票和账户核对之后；跳转、DNS 失败记为没有执行，`401` 只刷新重试一次，`5xx`、`408` 和断线才算结果不明。
- 两种窗口共用一个确认框，列出将要发送的全文，Esc 与关闭都按取消处理。
- 退登先标待擦除，再删账户，并带走该账户的票据和写记录；页面在账户变化时清空，迟到的答复丢弃。
- 日历逐账号选来源，按请求的时区划分日期；快照范围以外不当作没有活动。
- 接线前由宿主现查仓库，页面自报的密级只能上调；合并提示点击后才检查 `gh`；指针绑定随附应用的真实指纹。

## 防再犯

- 回归测试：`tests/Longe.Host.Tests/GitHubDeviceFlowAndNetworkTests.cs` 的 `GraphQlRuntimeQueryIdConditional304HeadersAndEchoGuardWorkEndToEnd` 在清单放行 `POST /repos/` 的前提下直接写 REST，断言出站为零；`GraphQlClassifierAccuratelyClassifiesDocuments` 覆盖交错括号。
- `tests/Longe.Host.Tests/GitHubAppAndActionsTests.cs` 的 `WriteChannelTellsARefusalFromAnUnknownOutcomeAndLeavesNothingAfterSignOut` 逐一覆盖上面的答复、取消、退登和损坏的记录文件。
- `tests/Longe.Host.Tests/GitHubEcosystemTests.cs` 的 `CalendarVibe_ReadsWhatTheGitHubPageStores_PerAccountAndInTheAskedZone` 用页面的真实格式核对日历；`GitHubMaterialWatermarkGate_And_Q3OnDemandGhMergeCheck` 核对接线时的密级。
- `tests/Longe.Host.Tests/GitHubWorkerFixture.cs` 在独立进程里启动工作进程，按宿主的协议问答，不再引用它的程序集。
- `tests/browser/github.test.mjs` 在真实窗口里点开指针、取消确认框，并检查交给工作台的内容；退登后断言收件箱和草稿已离开页面。
