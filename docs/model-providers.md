# 模型提供方

[默认 Agent](agent.md) · [工作台规则 R-8 至 R-10](../semantics/workbench/03-rules.md) · [裁定 D-30](../semantics/decisions.md)

工作台的模型配置、选择和使用按 D-30 复用 [longe-legacy 7d9f6a6](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4) 的多提供方设计，并对照 [DSH bb6cdc3](https://github.com/deepseek-ai/deepseek-harness/tree/bb6cdc38265d7e445b9ae6e18ff025cc918a9b87)。

## 怎么用

1. 「模型 → 管理模型提供方」，在「添加模型提供方」里选 DeepSeek、OpenAI、Anthropic，选本机或预置模板，或选自定义服务并填写标识、地址和协议。添加时可直接一并保存密钥，或添加后在提供方卡片下保存。
2. 密钥只进系统安全存储，每家一份。本机地址和不需要密钥的模板可以不填。本机或可改地址的模板（如 LM Studio、vLLM、llama.cpp、LiteLLM）添加时即可自定义地址，添加后也可在「连接与重试设置」里调整显示名称、地址、协议与最大自动重试次数（0 至 5 次）。
3. 模型来自内置目录或模板。也可以点「获取可用模型」筛选并勾选服务返回的编号，手动添加或逐条移除模型；修改过目录的内置/模板提供方可以「恢复预置目录」。
4. 在「默认模型」里选新会话预选的模型和推理强度。回到「模型与交接」可搜索模型、调整当前推理强度，确认外发后即可发送。确认使用的模型和推理强度也会成为下一个会话的默认选择。

修改、移除提供方或更换、清除密钥会立即撤回正在使用它的任务，并使绑定该提供方的外发授权失效，后续发送须重新确认目的地。移除提供方时一并清除密钥和以它为准的默认选择；移除默认模型时同样清除失效的默认选择。

## 设置格式

设置存放在工作台数据目录的 `connection/providers.json`，只有本人可读写。`providers` 的每一项与旧仓 llm-multi 的 `providers`、DSH llm-pi-ai 的 `providers` 写法相同，界面的「高级设置」直接编辑这一项。

```json
{
  "version": 1,
  "default": { "provider": "deepseek", "model": "deepseek-flash", "reasoningEffort": "high" },
  "providers": {
    "deepseek": {},
    "openrouter": {},
    "gateway": {
      "kind": "openai-compatible",
      "api": "openai-completions",
      "baseURL": "https://gateway.example.com/v1",
      "defaultContextWindow": 262144,
      "compat": { "thinkingFormat": "deepseek", "maxTokensField": "max_tokens" },
      "models": [ { "id": "acme-think", "contextWindow": 262144, "maxTokens": 32768, "reasoningEfforts": ["off", "high"] } ],
      "retryPolicy": { "mode": "normal", "maxRetries": 2 }
    }
  }
}
```

| 键 | 含义 |
| --- | --- |
| 路由标识 | 小写字母、数字和短横线。与模板同名时继承模板的地址、请求头、模型和逐模型兼容开关。`deepseek`、`openai`、`anthropic` 推断出对应的内置种类。 |
| `kind` | `deepseek`、`openai`、`anthropic`、`openai-compatible`（`custom` 同义）。决定默认地址、内置目录和默认兼容开关。 |
| `api` | `openai-completions` 或 `anthropic-messages`。缺省时取模板，否则 DeepSeek 和 Anthropic 走 Messages，其余走 Chat Completions。 |
| `baseURL` / `baseUrl` | 必须是 HTTPS。本机地址可以用 HTTP。不能带账号、查询或片段。 |
| `headers` | 额外请求头。不允许写凭据头。 |
| `models` | 本路由的模型目录，覆盖模板和内置目录。条目键为 `id`、`name`、`description`、`contextWindow`、`maxTokens`、`inputModalities`（或 `input`）、`reasoningEfforts`、`defaultReasoningEffort`、`recommended`。 |
| `modelMap` | 逻辑编号到服务实际编号的替换。 |
| `defaultContextWindow`、`defaultMaxOutputTokens` | 目录没写容量时的取值。都没有时按旧仓和 DSH 取 1,000,000 和 128,000。 |
| `compat`、`modelCompat` | 线协议差异：`thinkingFormat`（openai、deepseek、zai、qwen、qwen-chat-template、openrouter、together、string-thinking、ant-ling）、`maxTokensField`、`supportsReasoningEffort`、`supportsUsageInStreaming`、`requiresReasoningContentOnAssistantMessages`。模板里的其他开关接受但不生效。 |
| `retryPolicy` | 只有 `normal`，`maxRetries` 为 0 至 5。DSH 的 `always` 被 R-9 禁止。 |

与旧仓和 DSH 的差别：`apiKeyEnv`、`credentialId`、`credentialRecordKey` 一律拒绝，密钥只在设备安全存储里（R-8）。图片随消息以 base64 内联发送，只发给声明支持图片的模型。自定义模型在目录里写 `"input": ["text", "image"]` 声明，没写就按不支持处理。没有 Files API、虚拟路由和故障转移。Gemini 和 OpenAI Responses 协议未迁入。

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

旧仓与 DSH 均为 MIT 许可，旧仓许可见 `runtime/workbench/Longe.Agent/Legacy/LICENSE`。
