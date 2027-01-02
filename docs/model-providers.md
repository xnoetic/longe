# 模型提供方

[默认 Agent](agent.md) · [受管 Harness 模型兼容网关](managed-harnesses.md) · [工作台规则 R-8 至 R-10](../semantics/workbench/03-rules.md) · [裁定 D-30、D-35](../semantics/decisions.md)

工作台的模型配置、选择和使用按 D-30 复用 [longe-legacy 7d9f6a6](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4) 的多提供方设计，并对照 [DSH bb6cdc3](https://github.com/deepseek-ai/deepseek-harness/tree/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87)。

配置中心、输入框旁的选择器和智能路由按 D-35 参照 [Cindy 8dee20a](https://github.com/makecindy/cindy/tree/8dee20a984978da18338debef211ad5899fc14e3) 重做；D-66 再对照 [Cindy 800af913](https://github.com/xnoetic/cindy/tree/800af9137) 同步显示 / 停用双轴、默认显示 override 和增量模型发现。

## 怎么用

**配置**　打开「设置 → 模型提供方」，或输入框旁模型名里的「管理模型提供方」。

1. 点「添加提供方」，选内置、本机或预置的服务，找不到就添加自定义服务。填写密钥，需要时改地址。密钥只进系统安全存储，每家一份。
2. 右侧列出模型，显示开关只决定它是否出现在选择器里，不妨碍默认选择、显式点名或智能路由。行菜单里的「停用」才禁止新的路由选择；停用项归入底部「已停用」分区并可直接一键「启用」或「全部启用」，已选用它的会话可继续后续任务。刷新按钮只追加服务新返回的模型，新增项默认隐藏；「管理」里可以全部显示、全部隐藏、恢复默认显示或手动添加。
3. 「编辑连接」改名称、地址、协议、密钥和自动重试次数。更多操作里可以停用、恢复预置目录或移除。拖动左侧的提供方调整先后。

**选用**　点输入框旁的模型名，选一个模型或一条智能路由，立即生效。每段会话记住自己的模型和推理强度，最近一次选择成为新会话的默认。换模型时会带上这段会话可交接的历史。

**重启后继续**　打开原会话，直接发送下一句。模型、推理强度和原来允许带上的文字都在。随附工作台升级后也会直接沿用原模型选择，不用重新确认。旧附件只带文件名，需要看内容时请重新附上。只打开会话不会发请求，也不会改变新会话的默认模型。

更换连接或密钥、给智能路由加入另一个提供方、撤回授权，或非随附应用升级后，模型旁会显示「待确认」。旧版会话缺少核对记录（或早于 D-149 的旧格式记录）时也会显示一次。点模型名，核对提供方并选定模型，草稿还在。

**智能路由**　在配置中心左上角新建，放进几个已经打开的模型，选一种选法。每个任务开始时挑一个来源，出错时自动换下一个并记在轨迹里。「试一下」只显示现在会选谁和理由，不发消息。

| 选法 | 怎么挑 |
| --- | --- |
| 自动 | 主力、备用、兜底依次来；同级里看负载和近期出错，条件相近时沿用上次的来源。 |
| 按顺序用 | 总用排在最前面的，恢复后换回来。 |
| 轮流 | 每段新会话换下一个。 |
| 用不了再换 | 一直用上一次的来源，恢复后也不换回去。 |
| 按比例分配 | 新会话按权重分配。 |

「例外」按时段和星期改走另一条路由。套餐余量、价格、多账号和共享设备，Longe 没有这些数据，没有搬过来。

改连接、更换或清除密钥、停用或移除提供方会立即停止正在使用它的任务，外发授权随之失效，再发送前要重新选择。移除提供方时一并清除密钥、以它为准的默认选择和各条路由里的来源。改显示哪些模型不影响正在运行的任务。

设置按本机用户档案保存，更新 Longe 后不用重新配置（[D-41](../semantics/decisions.md)）。首次更新到这一版时，沿用随附工作台最近一次保存的设置和密钥。随附工作台保存的会话、历史、草稿、附件和产物也按 [D-59](../semantics/decisions.md) 固定保存，更换开发签名后接管最近一份随附工作台分区；外发授权、待批准操作和文档待核对不随之带过来，旧版其他发布者的会话仍可在应用管理里导出。用户从文件安装的应用各自保存，互相看不到。

## 设置格式

设置存放在工作台数据目录的 `connection/providers.json`，只有本人可读写。`providers` 的每一项与旧仓 llm-multi 的 `providers`、DSH llm-pi-ai 的 `providers` 写法相同，界面的「高级设置」直接编辑这一项。

```json
{
  "version": 2,
  "default": { "group": "daily" },
  "providers": {
    "deepseek": { "modelVisibility": { "deepseek-flash": false }, "disabledModels": ["deepseek-v4-pro"] },
    "openrouter": { "suspended": true },
    "gateway": {
      "kind": "openai-compatible",
      "api": "openai-completions",
      "baseURL": "https://gateway.example.com/v1",
      "defaultContextWindow": 262144,
      "compat": { "thinkingFormat": "deepseek", "maxTokensField": "max_tokens" },
      "models": [ { "id": "acme-think", "contextWindow": 262144, "maxTokens": 32768, "reasoningEfforts": ["off", "high"] } ],
      "retryPolicy": { "mode": "normal", "maxRetries": 2 }
    }
  },
  "groups": [
    {
      "id": "daily", "name": "日常任务", "strategy": "order", "autoSwitch": true,
      "sources": [ { "provider": "gateway", "model": "acme-think" }, { "provider": "deepseek", "model": "deepseek-v4-pro", "effort": "high" } ],
      "hours": []
    }
  ]
}
```

| 键 | 含义 |
| --- | --- |
| 路由标识 | 小写字母、数字和短横线。与模板同名时继承模板的地址、请求头、模型和逐模型兼容开关。`deepseek`、`openai`、`anthropic` 推断出对应的内置种类。 |
| `kind` | `deepseek`、`openai`、`anthropic`、`openai-compatible`（`custom` 同义）。决定默认地址、内置目录和默认兼容开关。 |
| `api` | `openai-completions` 或 `anthropic-messages`。缺省时取模板，否则 DeepSeek 和 Anthropic 走 Messages，其余走 Chat Completions。 |
| `baseURL` / `baseUrl` | 必须是 HTTPS。本机地址可以用 HTTP。不能带账号、查询或片段。 |
| `headers` | 额外请求头。不允许写凭据头。 |
| `models` | 本路由的模型目录，覆盖模板和内置目录。条目键为 `id`、`name`、`description`、`contextWindow`、`maxTokens`、`inputModalities`（或 `input`）、`reasoningEfforts`、`defaultReasoningEffort`、`defaultEnabled`。`defaultEnabled` 只给默认显示值，缺省为 `true`。 |
| `modelMap` | 逻辑编号到服务实际编号的替换。 |
| `defaultContextWindow`、`defaultMaxOutputTokens` | 目录没写容量时的取值。都没有时按旧仓和 DSH 取 1,000,000 和 128,000。 |
| `compat`、`modelCompat` | 线协议差异：`thinkingFormat`（openai、deepseek、zai、qwen、qwen-chat-template、openrouter、together、string-thinking、ant-ling）、`maxTokensField`、`supportsReasoningEffort`、`supportsUsageInStreaming`、`requiresReasoningContentOnAssistantMessages`。模板里的其他开关接受但不生效。 |
| `suspended`、`disabledModels` | 停用这家提供方；禁止新的路由选择使用的模型编号。已选用它的会话可继续后续任务。 |
| `modelVisibility` | 逐模型显示 override：`false` 隐藏、`true` 显示。没写的条目跟随 `defaultEnabled`；恢复默认显示时整项删除。隐藏不妨碍默认选择、显式点名或智能路由。 |
| `retryPolicy` | 只有 `normal`，`maxRetries` 为 0 至 5。DSH 的 `always` 被 R-9 禁止。 |
| `groups` | 智能路由。`strategy` 为 `auto`、`order`、`rotate`、`drain`、`weighted`。来源可带 `off`、`weight`（1 至 1000）、`tier`（`primary`、`secondary`、`fallback`）和 `effort`。`hours` 的 `from`、`to` 是当天的分钟数，`days` 为 0（周日）至 6，`group` 是改走的路由。 |
| `default` | 新会话的默认选择，写 `provider` 加 `model`，或写 `group`。可带 `reasoningEffort`。 |

v1 的 `disabledModels` 原义是隐藏。首次保存为 v2 时，这些条目迁移为 `modelVisibility: { "<id>": false }`；v2 的 `disabledModels` 才承担停用准入。自定义提供方发现模型采用 additions-only 合并，不删除或改写已有目录及 override，新发现条目写入 `defaultEnabled: false`。

与旧仓和 DSH 的差别：`apiKeyEnv`、`credentialId`、`credentialRecordKey` 一律拒绝，密钥只在设备安全存储里（R-8）。图片随消息以 base64 内联发送，只发给声明支持图片的模型。自定义模型在目录里写 `"input": ["text", "image"]` 或 `"inputModalities": ["text", "image"]` 声明，没写就按不支持处理。没有 Files API。故障转移由智能路由承担。Gemini 和 OpenAI Responses 协议未迁入。

## 请求怎样发出

| 协议 | 地址 | 鉴权 | 推理强度 |
| --- | --- | --- | --- |
| OpenAI Chat Completions | `{baseURL}/chat/completions` | `Authorization: Bearer` | 按 `thinkingFormat` 写 `reasoning_effort`、`thinking`、`reasoning` 等字段，同旧仓 ThinkingFormatDispatch。`max`、`xhigh` 收敛为 `high`。 |
| Anthropic Messages | `{baseURL}/v1/messages`（`baseURL` 已以 `/v1` 结尾时不重复拼接） | `x-api-key`、`anthropic-version: 2023-06-01` | 声明推理档位时，DeepSeek 写 `thinking.type` 和 `output_config.effort`（同 DSH），其他服务按 pi-ai 的档位写 `budget_tokens`（`off` 写 `disabled`）。 |

单次输出上限取模型的 `maxTokens`，最多 65,536，且不超过上下文的一半。带签名的思考块只在同一任务的下一步回传，不写进会话记录。服务没有回报用量时记为 `unreported`，不按零计。HTTP 429、5xx 和请求超时按 R-9 重试，其余失败不重试。

## 来源

| 本仓文件 | 来源 |
| --- | --- |
| `runtime/workbench/Longe.Agent/Llm/ProviderTypes.cs` | 旧仓 `src/Longe.Llm/ModelDescriptor.cs`、`src/Longe.Llm.Providers/ProviderTypes.cs`、`LlmCompat.cs`。内置目录同 DSH `packages/llm/llm-deepseek/src/models.ts`。 |
| `.../Llm/ProviderTemplates.cs`、`provider-templates.json` | 旧仓 `ProviderTemplates.cs`、`ProviderTemplateJson.cs`。JSON 原样复制，文件头记录其上游目录。 |
| `.../Llm/ProviderSettings.cs` | 旧仓 `MultiProviderPlugin.ParseProfile` 的键集与推断顺序，DSH `agent-default-model`。 |
| `.../Llm/ChatCompletionsWire.cs` | 旧仓 `ChatCompletionsWire.cs`、`ThinkingFormatDispatch.cs`。 |
| `.../Llm/AnthropicMessagesWire.cs` | 旧仓 `AnthropicMessagesWire.cs`、`AnthropicThinkingTiers.cs`，DSH `llm-deepseek/src/serialize.ts`、`translate.ts`。 |
| `.../Llm/ProviderHub.cs` | 旧仓 `MultiProviderClient`、`ProviderModelDiscovery`，DSH `session-controller` 的 `selectModel`。 |
| `.../Llm/ModelGroups.cs` | Cindy `apps/desktop/src/main/model-groups`。 |
| `web/models.js`、`web/models.css` | Cindy 的设置页、添加向导和模型选择器布局；800af913 的 `UnifiedModelList` 显示 / 停用交互。 |
| `.../Llm/ProviderSettings.cs`、`ProviderHub.cs` 的 v2 显示与停用逻辑 | Cindy `model-providers/src/disableOverrides.ts`、`modelList.ts`、`customProviders.ts` 与 `model-disable-store.ts`（800af913）。 |

旧仓与 DSH 均为 MIT 许可，旧仓许可见 `runtime/workbench/Longe.Agent/Legacy/LICENSE`。Cindy 为 Apache-2.0，见同目录 `LICENSE-cindy`。
