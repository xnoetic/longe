状态：implemented（回归测试 `tests/Longe.Novel.Core.Tests/NovelArchiveSchemaTests.cs`、`NovelArchiveSchemaBehaviorTests.cs`、`NovelArchiveSchemaPropertyTests.cs`、`tests/Longe.Novel.Web.Tests/NovelWebRoutesTests.Archive_schema_route_serves_the_single_authority_table`、`web/packages/longe/client-novel/tests/archive.spec.tsx`）

# novel-archive-schema —— 分类档案没有 schema 版本：未知更高版本被当作当前版本读（草案还一度把规范键当成跨种类拒绝依据）

关联 issue：#1045（N03 分类档案与规范字段；M58 收口审计判 Partial，本项为其步骤 1）

## 结论

档案现在有版本化 schema 与单一权威的规范字段表，**校验器只拒明确错误**：谓词空、客体空、未知更高版本。
规范键（经历/动机/声音/弧线/条件/例外/代价/归属/状态/边界）是**录入与展示口径**，不是拒绝依据：
写在未登记它的种类上，就是那个种类的自定义谓词。所有规范字段都可空缺，没有必填项。

## Severity

Medium（语义无约束：任何版本号都被当作当前版本解释，「这是哪一版档案」无法回答）。跨种类拒绝是
**本次评审发现的草案缺陷**（不是 main 的缺陷），它会把正常断言判成错误、并因整批抛错卡死 N04 抽取。

## C# location

- `src/Longe.Novel.Core/NovelArchiveSchema.cs`（新增）
  - `Fields`：按种类的规范字段表（人物 经历/动机/声音/弧线，世界规则 条件/例外/代价，
    道具 归属/状态，能力 边界；地点/组织/概念/自定义没有规范字段）；每条字段只有「谓词键 + 显示名 + 基数提示」，
    **没有必填标记**。
  - `KindsFor` / `IsCanonicalPredicate` / `LabelFor`：规范键归属与显示名，只作录入/展示口径；未登记谓词返回空表。
  - `Validate(StoryClaim)`：只判谓词非空 ∧ 客体非空 + 版本范围，**不读取主体种类**。
  - `Validate(StoryEntity)`：种类、规范名/别名形状 + 版本范围。
  - `Migrate`（两个重载）/`MigrateVersion`：无版本（0）旧记录按当前版本读入，当前版本原样通过，
    更高未知版本 fail closed；版本只单调前进。
  - `StoryEntity.SchemaVersion` / `StoryClaim.SchemaVersion`：记录携带 schema 版本（默认 0，写时序列化省略，
    旧记录字节不变）。
- `extensions/longe-plugin-novel-core/LocalNovelStore.Archive.cs`
  - `UpsertEntityAsync`：写实体前 `Migrate` + `Validate`；`ValidateEntityShape` 委托 Core 校验器（单一权威）。
  - `NormalizeArchiveVersions`：派生写路径先盖版本、再算幂等指纹（指纹对「带不带版本」不敏感）。
  - `PlanDerived`：每条派生断言都过同一个校验器（不再按同批次实体种类判定）。
- `extensions/longe-plugin-novel-core/LocalNovelStore.cs`：`ApplyRecord` 在链校验之后做读路径迁移。
- `src/Longe.Novel.Web/NovelWebRoutes.cs`：`case "schema"` 输出规范字段表（唯一权威，前端不另存副本）。

## 反例一：main 的真实缺陷（没有版本概念）

修复前（基线 `5cb9eab36`）没有 schema 版本概念，更高未知版本被当作当前版本读入。用同样的抽象环境
（`formal/lean/LongeFormal/Novel/ArchiveSchema.lean`，Lean 4.34.1，输出原文 `/tmp/wp-i/eval2.out`）：

```
#eval legacyReadVersion 99      -- 1      （缺陷：未知更高版本按当前版本读）
#eval migrateVersion 99         -- none   （修复后：fail closed）
```

## 反例二：评审发现的草案缺陷（跨种类拒绝）

本项第一版草案把「schema 支持这些字段」误读成「词只能用在某一类」，在 `admits` 里加了种类适配判定。
反例（同一抽象环境）：

```
#eval draftAdmits ⟨some .character, "状态", true, true⟩   -- false  （草案把「沈砚 状态 重伤」判成错误）
#eval draftAdmits ⟨some .character, "归属", true, true⟩   -- false  （「沈砚 归属 青云门」同样被拒）
#eval admits ⟨some .character, "状态", true, true⟩        -- true   （修订后：该种类的自定义谓词）
#eval admits ⟨some .item, "边界", true, true⟩             -- true
#eval admits ⟨some .character, "口音", true, true⟩        -- true   （自定义谓词照旧合法）
#eval admits ⟨some .character, "", false, true⟩           -- false  （谓词空仍然拒绝）
#eval admits ⟨some .character, "状态", true, false⟩       -- false  （客体空仍然拒绝）
```

C# 侧同一批证据（`/tmp/wp-i/red-round2.log` 原文，修复前实现上跑新回归测试）：

```
失败 Longe.Novel.Core.Tests.NovelArchiveSchemaPropertyTests.Property_Validator_AcceptsEveryNonBlankClaim [615 ms]
  错误消息:
   seed=10455eed case=0 Ability/归属 应被接受，实际拒绝：规范键「归属」只适用于 道具，不适用于 能力
失败 Longe.Novel.Core.Tests.NovelArchiveSchemaBehaviorTests.CanonicalKeyOfAnotherKind_IsCustomThere_AndBatchIsPersisted [5 s]
  错误消息:
   Longe.Novel.Core.NovelException : 规范键「状态」只适用于 道具，不适用于 人物
     at LongePlugins.NovelCore.LocalNovelStore.PlanDerived(NovelBookRuntime runtime, NovelDerivedPatch patch, String requestId, NovelActor actor) in /Users/eanzhao/Code/longe/.worktrees/m58-archive-schema/extensions/longe-plugin-novel-core/LocalNovelStore.Archive.cs:line 1143
```

## 修复后的规则

1. **校验只看形状**：谓词非空 ∧ 客体非空 ∧ 版本可迁移；主体种类、主体是否已建档都不参与判定。
2. **规范键只是口径**：`KindsFor`/`LabelFor` 供 UI 与文档使用；谓词出现在未登记它的种类上，就是该种类的
   自定义谓词（「沈砚 状态 重伤」「某能力 代价 折寿」都合法）。
3. **字段全部可空**：字段表里没有必填字段，也没有「必须填几个」的下限；「未填写」既不等于「不存在」
   也不等于「未知」，只是作者还没写。
4. **基数只是录入提示**：单值/多值不参与拒绝，冲突证据（同一规范键的两条互斥断言）必须双方都保留。
5. **版本单调、迁移幂等**：0（无版本旧记录）→ 1（当前）；1 → 1；>1 fail closed（`novel/unsupported-format`），
   不当旧记录猜解释；同一记录迁移两次结果不变，且有版本不会被降低。
6. **写路径指纹稳定**：盖版本发生在幂等指纹之前，所以同一请求带不带 `schemaVersion` 指向同一个 `requestId` 指纹。
7. **读路径在链校验之后迁移**：journal 链哈希先按落盘字节校验，迁移只影响内存状态，不改历史字节。

## 回归定理（`formal/lean/LongeFormal/Novel/ArchiveSchema.lean`）

- `every_nonblank_claim_admitted`：谓词非空 ∧ 客体非空 ⇒ 接受（校验器的全部条件）。
- `admits_independent_of_subject_kind`：同一断言换主体种类，接受与否相同。
- `canonical_key_of_other_kind_is_custom_there`：「状态」写在人物上、「边界」写在道具上都接受。
- `free_predicate_admitted_everywhere` / `unknown_subject_kind_admitted`：自定义谓词与未知主体都放行。
- `blank_predicate_rejected` / `blank_object_rejected`：空谓词/空客体拒绝。
- `no_field_is_required` / `empty_archive_satisfies_schema`：没有必填字段，一个规范字段都不填也满足 schema。
- `legacy_record_version_migrates` / `current_version_is_unchanged` / `unknown_version_rejected`：
  旧记录升版本、当前版本不动、更高版本拒绝。
- `migration_is_monotone` / `migration_is_idempotent` / `migrateRecord_output`：版本单调、迁移幂等、
  迁移成功的记录两个版本都恰好是当前版本。
- `normalization_absorbs_legacy`：旧记录与当前版本记录盖成同一个版本（写路径指纹不敏感）。
- 反例对照：`legacy_accepts_unknown_version` / `fixed_rejects_unknown_version`（main 的版本缺陷）；
  `draft_rejects_status_on_character`、`draft_rejects_owner_on_character` /
  `fixed_admits_status_on_character`、`canonical_key_of_other_kind_is_custom_there`（草案的跨种类拒绝）。

## 建模假设与未覆盖

- 谓词按 ordinal 精确比较，不做同义归并；空白判定（C# `string.IsNullOrWhiteSpace`）抽象成 Bool。
- 实体规范名/别名形状规则与模型只共享「版本范围」这一条；名称长度与空白规则未建模（由单元测试覆盖）。
- 持久化格式（journal 行、链哈希、协作锁）与 HTTP 边界抽象掉；指纹只保留「规格化后相同」的结论，不建模哈希函数。
- 前端字段行的展示规则（撤回值不显示、争议值带标记、单页查询没读全不说「未填写」）由
  `web/packages/longe/client-novel/tests/archive.spec.tsx` 覆盖，未进 Lean。
- 未覆盖：并发写同一档案的竞争（由 core 的 CAS/幂等既有测试覆盖）、跨机器时钟、Windows 桌面验收。
