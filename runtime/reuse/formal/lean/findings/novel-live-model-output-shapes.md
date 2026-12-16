状态：fixed（回归测试 `tests/Longe.Novel.Production.Tests/NovelEnvelopeShapeTests.cs`，夹具 `tests/Longe.Novel.Production.Tests/Fixtures/concept-text-32k.txt`、`concept-text-truncated.txt`；模型 `formal/lean/LongeFormal/Novel/ModelEnvelopeShape.lean`）

# novel-live-model-output-shapes —— 真实模型输出形状漂移：严格信封解析让真实供应商每次开书都 422

关联 issue：#1055（M58 验收场景「真实模型」；WP-L1）

## 结论

真实 DeepSeek 输出与 `NovelEnvelopeJson` 的严格形状假设不一致，**同一份提示两次调用的字段形状会漂移**：
`firstThreeChapters` 给成 `{chapter,title,summary}` 对象数组、`minimalWorldRules` 一类列表字段给成
**一个字符串**。严格解析把这两种都判成“不可解析”，开书因此稳定返回 422 `novel/invalid-model-output`
——任何真实用户都开不出书来。

修复保留“读宽容、写不变”：`string` 与 `IReadOnlyList<string>` 的**读取**接受任意 JSON 形状，
按**确定、保留全部叶子内容**的展平规则读取；写出一律走标准 JSON 形状，与放宽前**逐字节一致**
（memo 键与内容指纹不因读取宽容而改变）。非 JSON、截断的 JSON、根包装歧义仍然失败——宽容只放宽
形状，绝不把失败宽容成成功。同时每个生成提示都显式声明字段类型，把“形状漂移”当首选修法而不是唯一修法。

## Severity

High（真实供应商上功能不可用：开书 `conceptCalls=1` 的第一次调用就失败，且重试同样失败；
`/novel/live-trial` 与真实用户走同一条路径）。

## C# location

- `src/Longe.Novel.Production/INovelGenerationModel.cs`
  - `NovelEnvelopeJson.Options`：注册 `LenientStringConverter` 与 `LenientStringListConverter`（读取侧）。
  - `NovelEnvelopeJson.Flatten(JsonElement)`：展平规则（见下）。
  - `NovelEnvelopeJson.TryParseArray<T>`：先 `JsonDocument.Parse`（非 JSON/截断 → null），
    根是数组就直接用，根是对象时**恰好一个**数组属性才解开，其余 null。
  - `NovelEnvelopeJson.TryParse<T>`：单对象信封，同一套读取选项。
  - `NovelEnvelopeJson.Serialize/Canonicalize/ToElement`：写出路径，**未改动**；两个转换器的 `Write`
    写标准 JSON 形状（字符串写字符串、列表写字符串数组）。
  - `LenientStringConverter.Read` / `LenientStringListConverter.Read`：两类字段的宽容读取。
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`
  - `ConceptSystemPrompt(int count)`：概念提示显式声明“外层是数组；title/storyPromise/… 是字符串；
    minimalWorldRules/longTermRisks 是字符串数组；firstThreeChapters 是 3 个字符串的数组”。
    候选数按 `ConceptGenerationOptions.Count`（1–8，缺省 3、`Validated()` 夹取）插值，
    不写死：写死成“3 个”会与用户载荷里的 `options.count` 自相矛盾（要 5 个仍答 3 个）；
    “firstThreeChapters 是 3 个字符串”是字段语义（前三章），与候选数无关。
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - 章纲提示追加“plan 是字符串；events 是字符串数组”；起草提示追加
    “title/bodyMarkdown/nextChapterPlan 是字符串；plotChanges/characterChanges/coverageGaps 是字符串数组”。
- `tests/Longe.WebHost.Browser.Tests/novel-live-trial.mjs`：单次调用输出上限 8192 → 32768
  （DeepSeek 的 `max_tokens` **含思考 token**：8192 下思考吃掉预算、JSON 在字符串中间被截断），
  收据增加 `llm-responses.jsonl` 与 `llm-responses-captured` 断言。
- `tests/fixtures/fixture-llm-capture/LlmCapturePlugin.cs`：录制应答（文本、model、finishReason、usage），
  请求录制顺序与计数不变，异常照旧原样上抛。

## 反例一：对象数组的三章（32768 上限下的完整输出）

真实输出（`concept-text-32k.txt`，围栏 ```json）里 `firstThreeChapters` 是对象数组：

```
"firstThreeChapters": [
  { "chapter": 1, "title": "三十七只", "summary": "陈默回到小城…" },
  { "chapter": 2, "title": "还没走准", "summary": "一位老太太来取亡夫的表…" },
  { "chapter": 3, "title": "看铺子的人", "summary": "中介带人来看铺面…" }
]
```

修复前规则（只接受字符串数组）：

```
#eval! strictList (.arr chapterValues)    -- none
```

## 反例二：列表字段给成单个字符串（8192 上限下的截断输出，形状同一性质）

```
"minimalWorldRules": "现实世界，无超能力。阿尔茨海默症病程有真实节奏。"
```

```
#eval! strictList (.str singleStringRules)   -- none
#eval! strictText (.obj [("章", .str "第一章")]) -- none   （字符串字段给对象同样被拒）
```

C# 侧同一批证据（`/Users/eanzhao/Code/longe-artifacts/m58/l1/l1-red-envelope.log` 原文，修复前规则上跑新回归测试）：

```
[xUnit.net 00:00:00.76]     Longe.Novel.Production.Tests.NovelEnvelopeShapeTests.RealOutputWithObjectArrayChapters_ParsesThreeUsableCandidates [FAIL]
[xUnit.net 00:00:00.76]     Longe.Novel.Production.Tests.NovelEnvelopeShapeTests.StringListField_AcceptsSingleStringBlankStringAndScalarElements [FAIL]
[xUnit.net 00:00:00.76]     Longe.Novel.Production.Tests.NovelEnvelopeShapeTests.RootObjectWrapper_UnwrapsOnlyASingleArrayProperty [FAIL]
[xUnit.net 00:00:01.14]     Longe.Novel.Production.Tests.NovelEnvelopeShapeEndToEndTests.GenerateConcepts_RealShapeDriftedOutput_Succeeds [FAIL]
失败!  - 失败:     6，通过:     7，已跳过:     0，总计:    13，持续时间: 1 s - Longe.Novel.Production.Tests.dll (net10.0)
```

修复后同一批输入（模型 `#eval` 原文）：

```
#eval! (lenientList (.arr chapterValues)).map List.length   -- some 3
#eval! lenientList (.str singleStringRules)                 -- some ["现实世界，无超能力。阿尔茨海默症病程有真实节奏。"]
#eval! lenientList (.str "   ")                             -- some []
#eval! render (chapterValues.getD 0 (.str ""))              -- "chapter：1；title：三十七只；summary：陈默回到小城"
#eval! leaves (chapterValues.getD 0 (.str ""))              -- ["1", "三十七只", "陈默回到小城"]
```

## 修复后的规则（`Flatten` 的精确定义）

展平（`Flatten`／模型 `flatten` + `render`，返回片段序列再顺序拼接）：

1. **字符串**取原文（不 trim、不改写、不转义改写）。
2. **数字 / 布尔**取 JSON 字面文本（`12`、`true`、`false`）。
3. **数组**逐元素展平后用 `、` 连接；每个元素都占一个位置（空数组为空文本；`["a","b"]` → `a、b`）。
4. **对象**按出现顺序逐属性展平成 `键：值`，再用 `；` 连接（空对象为空文本；
   `{"chapter":1,"title":"三十七只"}` → `chapter：1；title：三十七只`）。
5. **null** 为空文本。

由此展平只会引入三个分隔符（`、`、`；`、`：`）与输入里已存在的键名，**不新造内容**；
每个叶子原文都作为片段按原顺序出现在结果里，**不丢内容**。

字符串列表字段的读取：

- 字符串数组逐项保留（含空串，与放宽前完全一致）；
- 单个非空白字符串 → 一项；空白字符串 → 空列表；
- 数组元素逐项展平（数字/布尔取字面、对象/嵌套数组展成一条文本）；
- 顶层给对象/数字/布尔 → 展平成一项（展平结果为空 → 空列表）；
- **JSON null 不经过转换器**（`HandleNull` 缺省 false），仍是 C# `null`，由调用方按必填缺失处理。

根包装：根是数组直接用；根是对象时**恰好一个**数组属性才解开（`{"concepts":[…]}` 可用，
`{"concepts":[…],"chapters":[…]}` 或 `{"name":"…"}` 仍然失败——不猜哪个是列表）。

解析失败保持失败：非 JSON、截断 JSON（`Unterminated string`）、根包裹歧义一律 null，映射到 422
`novel/invalid-model-output`，不伪造成功。

## 回归定理（`formal/lean/LongeFormal/Novel/ModelEnvelopeShape.lean`，37 条）

反例对照（修复前规则）：

- `legacy_list_rejects_object_array_chapters` / `legacy_list_rejects_single_string` /
  `legacy_text_rejects_object`：旧规则对两种真实形状都给 none。

修复后可读：

- `lenient_list_reads_object_array_chapters` / `lenient_list_reads_single_string`。

保守扩展（旧规则接受的输入结果完全不变）：

- `lenient_text_extends_strict`、`lenient_list_extends_strict`、`strict_array_extends_lenient`、
  `allTexts_true_map_render`（全字符串数组的展平就是逐项取原文）、`render_str`。

不伪造、不丢内容：

- `flatten_mem_input`：展平的每个片段都来自输入叶子、输入键名或三个结构分隔符之一；
- `leaves_mem_flatten`：输入的每个叶子原文都是展平片段之一（`render` 是这些片段的顺序拼接）；
- `lenient_list_items_come_from_input`：列表项只可能是某个子值的展平文本或整值的展平文本；
- 辅助：`joined_mem_input`、`mem_joined_head`、`mem_joined_tail`、`flattenItems_in`、`flattenFields_in`、
  `flattenItems_mem_of_mem`、`flattenFields_mem_of_mem`、`leavesItems_mem_flatten`、`leavesFields_mem_flatten`、
  `pair_chunks`、`mem_of_blank_ite`、`mem_of_ite_list`。

失败保持失败：

- `malformed_stays_invalid`（非 JSON/截断在修复前后都无效）。

根包装唯一性：

- `unwrapped_passthrough`、`unwrapped_single_array`、`unwrapped_ambiguous_two_arrays`、
  `unwrapped_zero_arrays`、`non_array_root_without_wrapper_stays_invalid`。

## 建模假设与未覆盖

- JSON 词法与解析器抽象掉：截断/非 JSON 都归为 `Payload.malformed`；不建模 `System.Text.Json`
  的零拷贝读取、错误定位与 `JsonException` 分类。
- 空白判定（C# `string.IsNullOrWhiteSpace`）抽象成 `blank`（逐字符 `char.IsWhiteSpace` 的全量判断）。
- 写路径“逐字节一致”**不在 Lean 里证明**：模型只覆盖读取规则；`Serialize` 锚点标
  `disposition: out-of-scope-with-assumption`，理由是写出路径未改动且两个转换器的 `Write` 只写标准形状，
  由既有 memo/指纹单元测试与 `NovelEnvelopeShapeTests` 的写出用例看护。
- 未建模：键重名与转义细节、字段缺席与 JSON null 的区别（都走序列化器默认）、
  提示文案逐字（提示只由 `ConceptSystemPrompt`/`NovelBatchEngine` 的锚点哈希与单元测试看护）、
  真实供应商 token 预算（`max_tokens` 含思考 token 属供应商行为，由 `novel-live-trial.mjs` 的证据说明）。
- 真实模型调用不在本轮范围内（禁止调用付费 API）；`llm-responses.jsonl` 的生成路径由 fixture 与
  `--dry-run` 收据断言覆盖。
