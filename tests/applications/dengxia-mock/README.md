# 本机灯下假服务（`dengxia-mock`）

本目录为 M15 #334 与 #336 验收及开发联调提供纯合成数据的本机 HTTP 假灯下服务，**不包含任何真实古籍正文、样式或线上凭据**。

## 启动方式

```bash
node tests/applications/dengxia-mock/server.mjs 17420
```

在「设置 → 应用管理 → 本机地址」中将 `http://127.0.0.1:17420` 加入回环白名单后，配合 `./lg data seed dengxia --write` 造出的最小阅读应用即可全链路联调。

## 合成书目（3 部）

| 书籍 ID | 书名 | 卷数 | 可见性 | 用途 |
| --- | --- | ---: | --- | --- |
| `shanlin-jia` | `山林考略`（甲本） | 2 | 公开 | 常规两卷阅读、搜索、按码点取文；`v2` 正文超过 64 KiB（约 90+ KiB UTF-8），含密集 CJK 扩展区非 BMP 代理对汉字（`𠀀`、`𠀁`、`𠀂`、`𠀃`、`𡃁`、`𪚥`）及 25 处 `长卷考记` 命中，用于验证多段读取、切口不裂代理对、整条摘要校验与分页搜索 |
| `shanlin-yi` | `山林考略`（乙本） | 2 | 公开 | 与甲本同名但 ID 不同，验证按 ID 区分、不按书名混写与未授权不可区分 `(MISSING)` |
| `qunzu-miben` | `分组秘录` | 2 | 仅分组（`yanxi`） | 需要 `Authorization: Bearer mock-dengxia-token`；未登录时不可读、不可搜；登录后密级对应 `Confidential` |

## 对外接口（`/open/v1/*`）

- `GET /open/v1/books`：列出当前账号可见书目及各卷元数据（含 `contentVersion`、整卷 UTF-8 正文 SHA-256 `contentDigest` 与 `codePointLength`）。
- `GET /open/v1/books/{book}`：返回单书详情与可见性；无权限或已动态隐藏返回 `404`。
- `GET /open/v1/books/{book}/{volume}`：返回排好 HTML 片段、`visibility`、`contentVersion`、`contentDigest` 与 `codePointLength`（`malicious` 模式下追加脚本、内联事件、`style url(...)`、`iframe`、`form`、`javascript:`/`data:` 恶意负载）。
- `GET /open/v1/books/{book}/{volume}/text?parts=0-18,20-35`：按 Unicode 码点左闭右开区间返回原文片段、`visibility`、`contentVersion`、`contentDigest`、`codePointLength` 与参考指针（接入 `longe.resource.read@1` 时提供方剥离自定义指针，由 Longe 宿主自拼）。
- `GET /open/v1/find?q=<词>&book=<可选书ID>&limit=<可选1..50>&cursor=<可选卷序:码点>`：在当前可见书目中按码点全文检索，返回命中位置码点区间、`contentDigest` 与续取游标 `nextCursor`；显式指定 `book` 且该书不存在或不可见时返回 `404`。
- `GET /open/v1/books/{book}/guide`：返回该书合成导读。
- `GET /open/v1/style`：返回合成排版 CSS（不含外链 `url()`、`@import`、`@font-face`）。
- `GET /open/v1/format`（#339，对齐灯下 `OpenWorks.cs`）：不要求令牌，返回 `{ version, markdown, palettes, subjects, limits, notice }` 当前书稿格式说明与上限。
- `POST /open/v1/works/check`（#339，对齐灯下 `OpenWorks.cs` 与 `TextFormat.cs`）：校验 `Bearer` 令牌与 `dengxia:works` 范围（缺失令牌返回 `401`，缺 `dengxia:works` 范围返回 `403 insufficient_scope`，超频返回 `429 rate_limited`，请求体限 1 MiB），逐行检查卷首 `# 书名 卷名`、小节层级与空格、代码块、水平线、Markdown 列表/加粗/脚注、HTML 标签/图片、全角括号成对与嵌套、表格栏数及命例格式，返回 `{ ok, formatVersion, markdownDigest, issues, preview }`；`preview.html` 与阅读片段采用同一块级渲染（同一段逐字一致），在 `malicious` 模式下追加恶意片段用于验证预览清洗。
- `GET /open/v1/works/groups`、`GET /open/v1/works`、`GET /open/v1/works/{work}`、`POST /open/v1/works`、`POST /open/v1/works/{work}/versions`、`PUT /open/v1/works/{work}/versions/{n}/volumes/{volume}`、`POST /open/v1/works/{work}/versions/{n}/finish`、`POST /open/v1/works/{work}/versions/{n}/publish`、`POST /open/v1/works/{work}/versions/{n}/recall`、`PUT /open/v1/works/{work}/groups`、`POST /open/v1/works/{work}/withdraw`、`GET /open/v1/w`、`GET /open/v1/w/{work}`（#340，对齐灯下 `OpenWorks.cs` 书稿发布协议）：版本状态为 `uploading`、`ready`、`review`、`live`、`retired`、`returned`、`withdrawn`；详情里的版本从新到旧，列表和详情都不含 `clientKey`；新版本的 `base` 须是最新一版的摘要，否则 `409 conflict`；已有一版待审时上架答 `409 review_exists`；改分组与撤回只对已上架的书稿有效；`groups` 仅返回 `{ id, name }` 绝不暴露能否直上（由服务端在 `publish` 时判定 `live` 或 `review`）；`POST /open/v1/works` 按 `(account, clientKey)` 幂等，`POST /open/v1/works/{work}/versions` 按整版 `digest` 幂等不产生重复版本；`publish` 强制核对 `confirmOriginal`/`confirmNoAdvice` 与 `digest`。
- `GET /open/v1/me`：验证 `Bearer` 令牌并返回合成账号与分组。
- `GET|POST /open/v1/echo`：回显请求方法、查询参数、已收到的请求头与正文（验证宿主代发不带 Cookie）。
- `GET /open/v1/timeout`：延迟响应，验证宿主代理超时返回 `NETWORK_TIMEOUT`。

## 本机控制端点（`/__mock/*`，不在 `/open/v1/` 内，应用沙箱无法访问）

- `POST /__mock/visibility`：`{ "bookId": "shanlin-jia", "visible": false }` — 运行中动态将某书改为不可见或恢复可见。
- `POST /__mock/volume-text`：`{ "bookId": "shanlin-jia", "volumeId": "v2", "text" | "appendText" | "replace": ... }` — 运行中动态修改某卷正文并递增 `contentVersion`、重算 `contentDigest` 与 `codePointLength`，用于验证分段读取中途内容变更时摘要变化不把两版拼在一起。
- `POST /__mock/mode`：`{ "mode": "normal" | "malicious" | "timeout" | "unavailable", "timeoutMs": 36000 }` — 切换正常、恶意片段注入、超时或服务出错（503）模式。
- `POST /__mock/check-limit`：`{ "limit": 60, "resetWindow": true }` — 调整 `POST /open/v1/works/check` 固定窗口每分钟频率上限，用于验收 Agent 与宿主守灯下频率上限。
- `POST /__mock/works-fault`：一次性故障注入（`dropBeforeCreate`、`dropAfterCreate`、`dropAfterFinish`、`dropBeforePublish`、`dropAfterPublish`、`failPublishHttp`），用于在提交前后、上架前后模拟断网或服务端报错。
- `POST /__mock/works-config`：动态调整当前账户可见分组（含各组服务端 `directLive` 配置）或模拟审核通过/退回及原因 `note`。
- `GET /__mock/works-state`：查询假服务中已提交书稿、版本列表、模型来源声明与各类请求计数。
- `GET /__mock/state`：查询当前模式、隐藏书目与最近请求记录。
- `POST /__mock/reset`：恢复初始书目正文、可见性与状态。

## 与灯下真接口（`dengxia.ai/open/v1/`）的已知差异

后续与真实 `dengxia.ai` / `id.xnoetic.com` 联调时，请逐项核对以下差异：

| 项目 | 本机假服务（`dengxia-mock`） | 灯下真接口（`dengxia.ai/open/v1/`） |
| --- | --- | --- |
| 协议与域名 | `http://127.0.0.1:<port>`（需逐个允许本机地址） | `https://dengxia.ai`（HTTPS 正式白名单） |
| 登录与令牌 | 固定本机样例令牌 `mock-dengxia-token`，不走 OIDC/PKCE | `https://id.xnoetic.com` OAuth2 + PKCE 签发短期 JWT，由 Longe 账户层盲注 |
| 分组可见性 | 仅单分组 `yanxi`，按请求是否携带样例令牌判定 | 按账号真实所属分组与书库授权实时鉴权，并随远端变更回收 |
| 片段返回格式 | 返回 JSON `{ bookId, volumeId, visibility, contentVersion, contentDigest, codePointLength, html }` | `GET /open/v1/books/{book}/{volume}` 按内容协商/真实字段结构返回排好片段与版本标识；联调时按真实字段名适配 |
| 坐标取文参数 | `GET /open/v1/books/{book}/{volume}/text?parts=start-end,...` 返回 `{ parts: [...], contentDigest, codePointLength }` | 同样采用 `parts=` 码点区间，需核对真实响应字段名与最大单次字数上限 |
| 搜索结果分页 | 支持 `book`、`limit`（≤50）与 `<volIdx>:<startCp>` 游标分页，隐藏书显式过滤返回 `404` | 支持真实索引检索、分页/上限及高亮结构，联调时对齐真实游标字段 |
| 导读与样式 | 极简合成导读与 4 条合成 CSS | 完整书籍导读与正式去外链阅读样式表 |
| 控制端点 | 提供 `/__mock/*` 供测试注入隐藏/改文/恶意/超时 | 真服务不存在 `/__mock/*` |
