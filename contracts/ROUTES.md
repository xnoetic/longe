# Longe.Host 路由与契约覆盖清册

> 自动生成文件：由 ASP.NET Core `EndpointDataSource` 运行时自省 + `tests/Longe.Host.Tests/*.cs` 中的 `// route:`、`// ws-op:`、`// pipe-verb:` 注解共同产出，并由 `RouteContractTests` 与 `tools/aot/run-route-parity.py` 强制校验。手工修改会被门禁拒绝；增删路由时运行 `LONGE_UPDATE_ROUTES=1 dotnet test tests/Longe.Host.Tests --filter RouteContractTests`。

## 覆盖汇总

| 指标 | 数量 |
| --- | ---: |
| 运行时自省实时路由总数（HTTP / 静态资源 / NDJSON / WebSocket） | 274 |
| 已配 `// route:` 契约注解 | 274 |
| 未覆盖实时路由 | 0 |
| 过期注解（代码已移除） | 0 |
| `/api/wiring/follow` WebSocket 帧协议条目 | 12 |
| `#238` 匿名管道控制动词、握手与事件 | 10 |

## 实时路由清册（`EndpointDataSource`）

| 方法 | 路径 | 类别 | 契约注解 |
| --- | --- | --- | --- |
| `GET` | `/health/live` | Health | `covered` |
| `GET` | `/health/ready` | Health | `covered` |
| `GET` | `/health/startup` | Health | `covered` |
| `GET` | `/` | Static Redirect | `covered` |
| `GET` | `/api/lifecycle` | Auth & Control | `covered` |
| `POST` | `/api/session` | Auth & Control | `covered` |
| `POST` | `/api/shutdown` | Auth & Control | `covered` |
| `POST` | `/api/ticket` | Auth & Control | `covered` |
| `GET` | `/api/whoami` | Auth & Control | `covered` |
| `GET` | `/api/terminal` | Terminal REST | `covered` |
| `POST` | `/api/terminal/claim` | Terminal REST | `covered` |
| `POST` | `/api/terminal/close` | Terminal REST | `covered` |
| `GET` | `/api/terminal/follow` | Terminal NDJSON | `covered` |
| `POST` | `/api/terminal/input` | Terminal REST | `covered` |
| `POST` | `/api/terminal/model` | Terminal REST | `covered` |
| `POST` | `/api/terminal/open` | Terminal REST | `covered` |
| `POST` | `/api/terminal/resize` | Terminal REST | `covered` |
| `POST` | `/api/terminal/shell` | Terminal REST | `covered` |
| `POST` | `/api/terminal/sources` | Terminal REST | `covered` |
| `GET` | `/api/wiring` | Wiring REST | `covered` |
| `POST` | `/api/wiring/confirm` | Wiring REST | `covered` |
| `GET` | `/api/wiring/follow` | Wiring WebSocket | `covered` |
| `POST` | `/api/wiring/revoke` | Wiring REST | `covered` |
| `POST` | `/api/usage` | Usage (D-43) | `covered` |
| `GET` | `/api/accounts` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/connect` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/consent-preview` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/github/draft-count` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/github/installations` | Remote Accounts (R-82..R-86) | `covered` |
| `GET` | `/api/accounts/login/{loginId}` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/login/{loginId}/cancel` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/login/{loginId}/open-browser` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/revoke-app` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/sign-out` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/accounts/status` | Remote Accounts (R-82..R-86) | `covered` |
| `POST` | `/api/actions` | Host & Apps | `covered` |
| `GET` | `/api/agent-access` | Host & Apps | `covered` |
| `POST` | `/api/agent-access/container` | Host & Apps | `covered` |
| `POST` | `/api/agent-access/mode` | Host & Apps | `covered` |
| `POST` | `/api/agent-access/turn-off-unused` | Host & Apps | `covered` |
| `POST` | `/api/authority` | Host & Apps | `covered` |
| `GET` | `/api/calendar/footprint` | Host & Apps | `covered` |
| `POST` | `/api/calendar/memory` | Host & Apps | `covered` |
| `POST` | `/api/calendar/reminder/resolve` | Host & Apps | `covered` |
| `GET` | `/api/calendar/summary` | Host & Apps | `covered` |
| `POST` | `/api/calendar/vibe/open` | Host & Apps | `covered` |
| `POST` | `/api/calendar/vibe/query` | Host & Apps | `covered` |
| `GET` | `/api/calendar/vibe/status` | Host & Apps | `covered` |
| `POST` | `/api/call` | Host & Apps | `covered` |
| `GET` | `/api/catalogue` | Host & Apps | `covered` |
| `GET` | `/api/command-environment` | Desk (D-101) | `covered` |
| `GET` | `/api/daemon` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/devices/{deviceId}/revoke` | Remote Daemon (D-141) | `covered` |
| `GET` | `/api/daemon/devices/{deviceId}/revoke-preview` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/devices/{deviceId}/update` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/disable` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/disconnect-all` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/enable` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/notices/{id}/dismiss` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/pair` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/pair/{id}/cancel` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/pair/{id}/confirm` | Remote Daemon (D-141) | `covered` |
| `GET` | `/api/daemon/preserved-commands` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/daemon/preserved-commands/{id}/stop` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/draft` | Host & Apps | `covered` |
| `GET` | `/api/export/{key}` | Host & Apps | `covered` |
| `GET` | `/api/files/{key}` | Host & Apps | `covered` |
| `POST` | `/api/github/action/cancel` | Host & Apps | `covered` |
| `POST` | `/api/github/action/confirm` | Host & Apps | `covered` |
| `POST` | `/api/github/action/execute` | Host & Apps | `covered` |
| `GET` | `/api/github/action/pending` | Host & Apps | `covered` |
| `POST` | `/api/github/action/propose` | Host & Apps | `covered` |
| `POST` | `/api/github/action/reconcile` | Host & Apps | `covered` |
| `POST` | `/api/github/material/prepare` | Host & Apps | `covered` |
| `GET` | `/api/github/merge/gh-check` | Host & Apps | `covered` |
| `GET` | `/api/history/{key}` | Host & Apps | `covered` |
| `GET` | `/api/layout` | Window Layout (S-11) | `covered` |
| `POST` | `/api/layout` | Window Layout (S-11) | `covered` |
| `GET` | `/api/layout/apps/{key}` | Window Layout (S-11) | `covered` |
| `POST` | `/api/layout/apps/{key}` | Window Layout (S-11) | `covered` |
| `POST` | `/api/layout/restore` | Window Layout (S-11) | `covered` |
| `GET` | `/api/ledger/calendar/status` | Host & Apps | `covered` |
| `POST` | `/api/ledger/calendar/sync` | Host & Apps | `covered` |
| `POST` | `/api/m3/transfer/approve` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/m3/transfer/cancel` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/m3/transfer/meaning` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/m3/transfer/plan` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/m3/transfer/preview` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/m3/transfer/recompute` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/m3/transfer/reject` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/m3/transfer/revoke` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/m3/transfer/verify` | Lesson Transfer (R-63) | `covered` |
| `GET` | `/api/m3/transfer/{transferId}` | Lesson Transfer (R-63) | `covered` |
| `POST` | `/api/models/key/clear` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/models/key/set` | Remote Daemon (D-141) | `covered` |
| `GET` | `/api/models/providers` | Remote Daemon (D-141) | `covered` |
| `GET` | `/api/network/diagnostics` | App Network (R-77..R-81) | `covered` |
| `GET` | `/api/network/loopback` | App Network (R-77..R-81) | `covered` |
| `POST` | `/api/network/loopback` | App Network (R-77..R-81) | `covered` |
| `POST` | `/api/network/request` | App Network (R-77..R-81) | `covered` |
| `GET` | `/api/open/{key}` | Host & Apps | `covered` |
| `GET` | `/api/pack` | Local packaging (R-22..R-24) | `covered` |
| `POST` | `/api/pack` | Local packaging (R-22..R-24) | `covered` |
| `POST` | `/api/pack/folder` | Local packaging (R-22..R-24) | `covered` |
| `POST` | `/api/picker` | Host & Apps | `covered` |
| `GET` | `/api/preferences` | Preferences & Rail | `covered` |
| `POST` | `/api/preferences` | Preferences & Rail | `covered` |
| `POST` | `/api/preferences/instructions-folder` | Preferences & Rail | `covered` |
| `GET` | `/api/preferences/ui-styles` | Preferences & Rail | `covered` |
| `POST` | `/api/preferences/ui-styles` | Preferences & Rail | `covered` |
| `POST` | `/api/preview` | Host & Apps | `covered` |
| `GET` | `/api/previous` | Host & Apps | `covered` |
| `GET` | `/api/projects` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/projects` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/projects/remove` | Remote Daemon (D-141) | `covered` |
| `POST` | `/api/publish/cancel` | External Publish (R-95..R-97) | `covered` |
| `POST` | `/api/publish/execute` | External Publish (R-95..R-97) | `covered` |
| `POST` | `/api/publish/groups/execute` | External Publish (R-95..R-97) | `covered` |
| `POST` | `/api/publish/groups/prepare` | External Publish (R-95..R-97) | `covered` |
| `POST` | `/api/publish/preflight` | External Publish (R-95..R-97) | `covered` |
| `POST` | `/api/publish/reconcile` | External Publish (R-95..R-97) | `covered` |
| `POST` | `/api/publish/withdraw/execute` | External Publish (R-95..R-97) | `covered` |
| `POST` | `/api/publish/withdraw/prepare` | External Publish (R-95..R-97) | `covered` |
| `GET` | `/api/rail` | Preferences & Rail | `covered` |
| `POST` | `/api/rail` | Preferences & Rail | `covered` |
| `GET` | `/api/rail/groups` | Preferences & Rail | `covered` |
| `POST` | `/api/rail/groups` | Preferences & Rail | `covered` |
| `GET` | `/api/rearview/freeze` | Host & Apps | `covered` |
| `GET` | `/api/rearview/summary` | Host & Apps | `covered` |
| `GET` | `/api/receipt/{key}/{requestId}` | Host & Apps | `covered` |
| `POST` | `/api/references/resolve` | Explicit References | `covered` |
| `GET` | `/api/remote` | Remote Access (D-104) | `covered` |
| `GET` | `/api/remote-bridge/hosts` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote-bridge/hosts/{hostId}/address` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote-bridge/hosts/{hostId}/approve` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote-bridge/hosts/{hostId}/command` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote-bridge/hosts/{hostId}/connect` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote-bridge/hosts/{hostId}/events` | Remote Client Bridge (D-141) | `covered` |
| `GET` | `/api/remote-bridge/hosts/{hostId}/pending` | Remote Client Bridge (D-141) | `covered` |
| `GET` | `/api/remote-bridge/hosts/{hostId}/projects` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote-bridge/hosts/{hostId}/query` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote-bridge/hosts/{hostId}/remove` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote-bridge/pair` | Remote Client Bridge (D-141) | `covered` |
| `POST` | `/api/remote/cards/{cardId}/confirm` | Remote Access (D-104) | `covered` |
| `POST` | `/api/remote/cards/{cardId}/reject` | Remote Access (D-104) | `covered` |
| `POST` | `/api/remote/devices/{deviceId}/revoke` | Remote Access (D-104) | `covered` |
| `POST` | `/api/remote/emergency-disconnect` | Remote Access (D-104) | `covered` |
| `POST` | `/api/remote/enabled` | Remote Access (D-104) | `covered` |
| `POST` | `/api/remote/pair` | Remote Access (D-104) | `covered` |
| `POST` | `/api/remote/pair/{id}/cancel` | Remote Access (D-104) | `covered` |
| `POST` | `/api/service` | Host & Apps | `covered` |
| `GET` | `/api/shelf` | Desk (D-101) | `covered` |
| `POST` | `/api/shelf` | Desk (D-101) | `covered` |
| `POST` | `/api/shiye/capture` | Host & Apps | `covered` |
| `POST` | `/api/shiye/capture/prepare` | Host & Apps | `covered` |
| `POST` | `/api/shiye/migrate` | Host & Apps | `covered` |
| `GET` | `/api/shiye/migration` | Host & Apps | `covered` |
| `POST` | `/api/shiye/suban/agent-preference` | Host & Apps | `covered` |
| `GET` | `/api/shiye/suban/agents` | Host & Apps | `covered` |
| `POST` | `/api/shiye/suban/typeset` | Host & Apps | `covered` |
| `POST` | `/api/shiye/typeset` | Host & Apps | `covered` |
| `POST` | `/api/shiye/typeset/consent` | Host & Apps | `covered` |
| `POST` | `/api/shiye/typeset/revoke` | Host & Apps | `covered` |
| `POST` | `/api/shiye/typeset/status` | Host & Apps | `covered` |
| `GET` | `/api/source/{key}` | Desk (D-101) | `covered` |
| `POST` | `/api/source/{key}` | Desk (D-101) | `covered` |
| `GET` | `/api/state` | Host & Apps | `covered` |
| `GET` | `/api/storage` | Storage (R-26..R-28) | `covered` |
| `POST` | `/api/storage/audit` | Storage (R-26..R-28) | `covered` |
| `POST` | `/api/storage/clean` | Storage (R-26..R-28) | `covered` |
| `GET` | `/api/storage/overview` | Storage (R-26..R-28) | `covered` |
| `POST` | `/api/storage/recheck` | Storage (R-26..R-28) | `covered` |
| `POST` | `/api/storage/scan` | Storage (R-26..R-28) | `covered` |
| `POST` | `/api/storage/sessions/delete` | Storage (R-26..R-28) | `covered` |
| `GET` | `/api/storage/worktrees/preview` | Storage (R-26..R-28) | `covered` |
| `POST` | `/api/surfaces` | Desk (D-101) | `covered` |
| `POST` | `/api/team/connect` | Team (D-104) | `covered` |
| `POST` | `/api/team/decision` | Team (D-104) | `covered` |
| `POST` | `/api/team/disconnect` | Team (D-104) | `covered` |
| `POST` | `/api/team/forget` | Team (D-104) | `covered` |
| `POST` | `/api/team/invite` | Team (D-104) | `covered` |
| `POST` | `/api/team/object` | Team (D-104) | `covered` |
| `POST` | `/api/team/policy` | Team (D-104) | `covered` |
| `POST` | `/api/team/preview` | Team (D-104) | `covered` |
| `POST` | `/api/team/private` | Team (D-104) | `covered` |
| `POST` | `/api/team/quote` | Team (D-104) | `covered` |
| `POST` | `/api/team/revoke` | Team (D-104) | `covered` |
| `GET` | `/api/team/snapshot` | Team (D-104) | `covered` |
| `GET` | `/api/team/status` | Team (D-104) | `covered` |
| `POST` | `/api/trial` | Host & Apps | `covered` |
| `GET` | `/api/views` | System Views (S-10) | `covered` |
| `POST` | `/api/views` | System Views (S-10) | `covered` |
| `GET` | `/api/views/{viewId}` | System Views (S-10) | `covered` |
| `POST` | `/api/views/{viewId}/attach` | System Views (S-10) | `covered` |
| `POST` | `/api/views/{viewId}/close` | System Views (S-10) | `covered` |
| `POST` | `/api/void` | Host & Apps | `covered` |
| `POST` | `/api/windows/close` | Window Presence (S-32) | `covered` |
| `GET` | `/api/windows/leave-summary` | Window Presence (S-32) | `covered` |
| `POST` | `/api/windows/register` | Window Presence (S-32) | `covered` |
| `GET` | `/api/workbench/modules` | Workbench Modules (R-90..R-93) | `covered` |
| `POST` | `/api/worker/retry` | Host & Apps | `covered` |
| `GET` | `/agent-access.css` | Static Asset | `covered` |
| `GET` | `/agent-access.js` | Static Asset | `covered` |
| `GET` | `/apps` | Static Asset | `covered` |
| `GET` | `/appworker.js` | Static Asset | `covered` |
| `GET` | `/authority.css` | Static Asset | `covered` |
| `GET` | `/authority.js` | Static Asset | `covered` |
| `GET` | `/baici.generated.js` | Static Asset | `covered` |
| `GET` | `/brand/day-clouds.svg` | Static Asset | `covered` |
| `GET` | `/brand/day-far.svg` | Static Asset | `covered` |
| `GET` | `/brand/day-mid.svg` | Static Asset | `covered` |
| `GET` | `/brand/day-near.svg` | Static Asset | `covered` |
| `GET` | `/brand/day-orb.svg` | Static Asset | `covered` |
| `GET` | `/brand/pendant.svg` | Static Asset | `covered` |
| `GET` | `/brand/seal.svg` | Static Asset | `covered` |
| `GET` | `/brand/wordmark-display.svg` | Static Asset | `covered` |
| `GET` | `/connection.js` | Static Asset | `covered` |
| `GET` | `/controls.css` | Static Asset | `covered` |
| `GET` | `/controls.js` | Static Asset | `covered` |
| `GET` | `/deskart.js` | Static Asset | `covered` |
| `GET` | `/deskband.css` | Static Asset | `covered` |
| `GET` | `/deskband.js` | Static Asset | `covered` |
| `GET` | `/detached.js` | Static Asset | `covered` |
| `GET` | `/errors.json` | Static Asset | `covered` |
| `GET` | `/files.css` | Static Asset | `covered` |
| `GET` | `/files.js` | Static Asset | `covered` |
| `GET` | `/fragment-sanitizer.js` | Static Asset | `covered` |
| `GET` | `/help-cover.css` | Static Asset | `covered` |
| `GET` | `/help-cover.js` | Static Asset | `covered` |
| `GET` | `/help-detail/index.js` | Static Asset | `covered` |
| `GET` | `/help.css` | Static Asset | `covered` |
| `GET` | `/help.js` | Static Asset | `covered` |
| `GET` | `/highlight.js` | Static Asset | `covered` |
| `GET` | `/kept-ui.js` | Static Asset | `covered` |
| `GET` | `/landscape.js` | Static Asset | `covered` |
| `GET` | `/layout-recovery.js` | Static Asset | `covered` |
| `GET` | `/lesson-core.js` | Static Asset | `covered` |
| `GET` | `/m3-panels.css` | Static Asset | `covered` |
| `GET` | `/m3-panels.js` | Static Asset | `covered` |
| `GET` | `/mark.svg` | Static Asset | `covered` |
| `GET` | `/models.css` | Static Asset | `covered` |
| `GET` | `/models.js` | Static Asset | `covered` |
| `GET` | `/navigation.js` | Static Asset | `covered` |
| `GET` | `/projects.js` | Static Asset | `covered` |
| `GET` | `/references.js` | Static Asset | `covered` |
| `GET` | `/relay-e2e.js` | Static Asset | `covered` |
| `GET` | `/remote-client.js` | Static Asset | `covered` |
| `GET` | `/remote-daemon-panel.js` | Static Asset | `covered` |
| `GET` | `/remote-workbench` | Static Asset | `covered` |
| `GET` | `/remote-workbench.css` | Static Asset | `covered` |
| `GET` | `/remote.js` | Static Asset | `covered` |
| `GET` | `/rightpanel.css` | Static Asset | `covered` |
| `GET` | `/rightpanel.js` | Static Asset | `covered` |
| `GET` | `/season.js` | Static Asset | `covered` |
| `GET` | `/settings.css` | Static Asset | `covered` |
| `GET` | `/settings.js` | Static Asset | `covered` |
| `GET` | `/shell.css` | Static Asset | `covered` |
| `GET` | `/shell.js` | Static Asset | `covered` |
| `GET` | `/storage.js` | Static Asset | `covered` |
| `GET` | `/team` | Static Asset | `covered` |
| `GET` | `/team-ledger.js` | Static Asset | `covered` |
| `GET` | `/team-thread-state-ledger.js` | Static Asset | `covered` |
| `GET` | `/team.css` | Static Asset | `covered` |
| `GET` | `/team.js` | Static Asset | `covered` |
| `GET` | `/terminal.css` | Static Asset | `covered` |
| `GET` | `/terminal.js` | Static Asset | `covered` |
| `GET` | `/tracepanel.css` | Static Asset | `covered` |
| `GET` | `/tracepanel.js` | Static Asset | `covered` |
| `GET` | `/usage.css` | Static Asset | `covered` |
| `GET` | `/usage.js` | Static Asset | `covered` |
| `GET` | `/vendor/xterm/addon-fit.mjs` | Static Asset | `covered` |
| `GET` | `/vendor/xterm/xterm.css` | Static Asset | `covered` |
| `GET` | `/vendor/xterm/xterm.mjs` | Static Asset | `covered` |
| `GET` | `/wiring.js` | Static Asset | `covered` |
| `GET` | `/wirings.js` | Static Asset | `covered` |
| `GET` | `/workspace.js` | Static Asset | `covered` |

## `/api/wiring/follow` WebSocket 帧协议

| 方向 | 操作/帧 `op`/`kind` |
| --- | --- |
| `client` | `hello` |
| `client` | `attend` |
| `client` | `ready` |
| `client` | `leave` |
| `client` | `call` |
| `client` | `connections` |
| `client` | `answer` |
| `server` | `hello` |
| `server` | `refused` |
| `server` | `call` |
| `server` | `result` |
| `client` | `worker` |

## `#238` 匿名管道控制动词清单

> 正式档案的双向管道由 PR #255 引入。`tools/aot/pipe_parity.py` 在隔离档案中验证 JIT 与 NativeAOT 的交接、控制动词、并发选目录、拒绝路径和 EOF 退出。

| 方向 | 动词 | 说明 |
| --- | --- | --- |
| `host->shell` | `handoff` | 端口、实例、版本和一次性票据 |
| `host->shell` | `picker.open` | 等待选择期间仍可换票，取消返回空目录 |
| `host->shell` | `startup.error` | 档案版本过新时拒绝启动并保留原内容 |
| `host->shell` | `protocol.error` | 超长帧拒绝后下一条请求仍可用 |
| `shell->host` | `ticket.issue` | 签发不同于已消费票据的新票据 |
| `shell->host` | `tasks.status` | 报告活跃任务、操作和终端 |
| `shell->host` | `tasks.stop` | 按退出原因请求停止并报告剩余数 |
| `shell->host` | `view.close` | 区分错误标识和已不存在的视图 |
| `shell->host` | `host.shutdown` | 请求宿主退出 |
| `shell->host` | `EOF` | 父管道关闭后宿主退出 |
