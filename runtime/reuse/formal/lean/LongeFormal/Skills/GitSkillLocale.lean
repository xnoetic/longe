/-
# Skill Git Acquisition Locale Pinning（#1437）

## 1. Corresponding C# Files & Member Anchors
- `src/Longe.Skill.Library.Local/GitSkillSource.cs`
  - `GitSkillSource.AcquireAsync`：`git --version` 的 stdout 经
    `Regex.Match(version, @"git version (\d+)\.(\d+)")` 判定是否 ≥ 2.32——
    `git version` 是 gettext 包装的人类可读文案，没有 porcelain / `-z` 形态。
  - `GitSkillSource.IsolatedEnvironment`：以 `Environment.GetEnvironmentVariables()`
    的全量拷贝为底，只删除 `GIT_*` / `DYLD_*` / `BASH_ENV` / `ENV` / `SSH_ASKPASS` /
    `LD_PRELOAD`，再叠加 `GIT_CONFIG_*` 等隔离键；修复后追加 `LC_ALL = "C"`
    （先写 ambient 拷贝、后写显式键 ⇒ 显式键赢过任何 ambient 同键值）。
  - 其余 git 调用（`init` / `fetch` / `rev-parse --verify` / `ls-tree -z -l` /
    `cat-file blob`）只读退出码与机器可读输出，不在本模型内。
- `tests/Longe.Skill.Library.Local.Tests/GitSkillSourceTests.cs`
  - `Git_version_gate_is_pinned_to_the_C_locale`：POSIX wrapper 按 gettext 优先级
    模拟「会翻译 `--version` 的 git」，ambient `LANGUAGE=zh_CN` 下断言 import 成功。

## 2. Modeling Assumptions
- locale 变量值抽象为 `CatalogTag`：`c` / `posix`（禁用翻译）、`english`（`en` 及
  `en_*` 变体，输出形状与 C locale 相同）、`localized name`（其余非英文目录，
  保守计为不可再被英文正则识别；`name` 只参与互异判定）。
- 只建模与消息目录相关的两个环境变量 `LC_ALL` 与 `LANGUAGE`（GNU gettext：
  `LC_ALL=C`/`POSIX` 一律禁用翻译并让 `LANGUAGE` 失效；否则 `LANGUAGE` 优先于
  `LC_ALL`/`LC_MESSAGES`/`LANG`；全未设时回退 `c`）。`LC_MESSAGES`/`LANG` 抽象进
  `lcAll` 的同一语义槽：未设 `LC_ALL` 时 `LANGUAGE` 缺席 ⇒ 有效目录取 ambient
  基 locale，模型把它记为该槽值或缺省 `c`。
- 修复前 `IsolatedEnvironment` 不写 `LC_ALL` ⇒ 子进程的有效 locale 变量就是
  ambient 原值；修复后追加 `LC_ALL := "C"` ⇒ 显式覆盖任何 ambient 值。

## 3. What Is Abstracted Away
- 真实 gettext 的 `LANGUAGE` 冒号优先级列表、`LC_MESSAGES` 与 `LANG` 的三级回退、
  具体 locale 字符串拼写，以及个别目录「保留了英文 msgstr」的翻译完备性差异。
- `AcquireAsync` 的 staging、字节预算、`ls-tree`/`cat-file` 的机器可读解析与
  `DirectoryBytes` 监控。
-/

namespace LongeFormal.Skills

/-- 消息目录标签：`c`/`posix` 禁用翻译；`english` 为 `en*` 变体归并；
    `localized name` 为其余非英文目录。 -/
inductive CatalogTag where
  | c
  | posix
  | english
  | localized (name : String)
  deriving DecidableEq, Repr

/-- 该标签选中禁用翻译的目录（`C`/`POSIX`）。 -/
def CatalogTag.disablesTranslation : CatalogTag → Bool
  | .c | .posix => true
  | _ => false

/-- 该标签的输出形状与英文目录相同。 -/
def CatalogTag.neutral : CatalogTag → Bool
  | .c | .posix | .english => true
  | .localized _ => false

/-- 与消息目录相关的环境变量子集（ambient ⇒ 子进程经 `IsolatedEnvironment` 继承）。 -/
structure LocaleEnv where
  lcAll : Option CatalogTag := none
  language : Option CatalogTag := none
  deriving DecidableEq, Repr

/-- gettext 有效目录标签：`LC_ALL` 为 `c`/`posix` 时短路；否则 `LANGUAGE` 优先于
    `LC_ALL` 原值；全缺省为 `c`。 -/
def effectiveTag (env : LocaleEnv) : CatalogTag :=
  match env.lcAll with
  | some v => if v.disablesTranslation then .c else env.language.getD v
  | none => env.language.getD .c

/-- 该环境下 `git --version` 的输出仍能被英文正则识别。 -/
def englishOutput (env : LocaleEnv) : Bool := (effectiveTag env).neutral

/-- 修复前 `IsolatedEnvironment`：ambient locale 变量原样透传（不写 `LC_ALL`）。 -/
def childEnvOld (ambient : LocaleEnv) : LocaleEnv := ambient

/-- 修复后 `IsolatedEnvironment`：显式 `LC_ALL := "C"` 覆盖任何 ambient 值。 -/
def childEnvNew (ambient : LocaleEnv) : LocaleEnv := { ambient with lcAll := some .c }

/-- 版本门：能识别 `git version <major>.<minor>` 文案才算通过。 -/
def versionGateOk (childEnv : LocaleEnv) : Bool := englishOutput childEnv

/-- 修复前规则只是透传：子进程有效标签逐位等于 ambient。 -/
theorem unpinned_preserves_ambient (env : LocaleEnv) :
    effectiveTag (childEnvOld env) = effectiveTag env := rfl

/-- 修复后：任意 ambient locale 下有效目录恒为 `c`（显式键赢过 ambient 同键值）。 -/
theorem fixed_effective_tag_is_C (env : LocaleEnv) :
    effectiveTag (childEnvNew env) = .c := by
  unfold effectiveTag childEnvNew CatalogTag.disablesTranslation
  simp

/-- 修复后：版本门对任意 ambient locale 恒通过。 -/
theorem fixed_version_gate_always_ok (env : LocaleEnv) :
    versionGateOk (childEnvNew env) = true := by
  unfold versionGateOk englishOutput
  rw [fixed_effective_tag_is_C]
  decide

/-- 反例 1：ambient `LANGUAGE=zh_CN`（未设 `LC_ALL`）在修复前原样透传 ⇒
    有效目录非英文 ⇒ 版本门失配（修复前 `AcquireAsync` 在此环境下抛
    `InvalidOperationException`）。 -/
theorem counterexample_unpinned_language_localizes :
    versionGateOk (childEnvOld { language := some (.localized "zh_CN") }) = false := by
  decide

/-- 反例 2：ambient `LC_ALL=zh_CN.UTF-8` 同样在修复前原样透传 ⇒ 版本门失配。 -/
theorem counterexample_unpinned_lc_all_localizes :
    versionGateOk (childEnvOld { lcAll := some (.localized "zh_CN.UTF-8") }) = false := by
  decide

/-- 修复前的缺陷刻画：存在 ambient 环境使版本门失败。 -/
theorem old_gate_fails_for_some_ambient :
    ∃ env : LocaleEnv, versionGateOk (childEnvOld env) = false :=
  ⟨{ language := some (.localized "zh_CN") }, by decide⟩

/-- 回归：同一 ambient 环境在修复后版本门恢复通过。 -/
theorem same_ambient_passes_under_fix :
    versionGateOk (childEnvNew { language := some (.localized "zh_CN") }) = true := by
  decide

/-- 显式覆盖赢过 ambient 同键值：即使 ambient `LC_ALL` 与 `LANGUAGE` 都非英文，
    修复后有效目录仍强制为 `c`。 -/
theorem fixed_overrides_ambient_locale :
    effectiveTag (childEnvNew
      { lcAll := some (.localized "zh_CN.UTF-8"), language := some (.localized "zh_TW") }) = .c := by
  decide

/-- 英文 ambient（`LC_ALL=en_US`、未设 `LANGUAGE`）在修复前后都通过版本门——
    修复不改变既有英文用户的行为。 -/
theorem english_ambient_passes_both_ways :
    versionGateOk (childEnvOld { lcAll := some .english }) = true
    ∧ versionGateOk (childEnvNew { lcAll := some .english }) = true := by
  decide

end LongeFormal.Skills
