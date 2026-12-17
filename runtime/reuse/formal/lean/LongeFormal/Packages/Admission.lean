/-
# LongeFormal.Packages.Admission —— 插件包清单准入校验的 Lean 模型

## 对应 C# 源
- `src/Longe.PluginPackages/PackageAdmission.cs`
  - `Validate` 管线（行 200-360 区间）：packageId → version → kind → entry → abi
    → assembly 要求 catalog ≥1 → **catalog 非空时 packageId 首字符须为 [a-z]**
    （行 311 附近，packages-03 修复）→ 逐条 catalog name 校验
    （`pid.` 前缀 + `IsValidPluginName`，行 320-340 附近）。
  - `IsValidPackageId`（行 496-527）：长度 1-214；`.` 分段 ≥2；段非空；
    段首/段尾非 `-`；段字符集 `[a-z0-9-]`。**段首允许数字**。
  - `IsValidPluginName`（行 529-549）：`^[a-z][a-z0-9_.-]{0,127}$`
    （总长 ≤128，首字符小写字母）。
  - 错误码：`InvalidPackageId` / `ManifestInvalid` / `KindUnsupported` /
    `InvalidPluginName`（`PackageAdmissionCodes`）。
  - `capabilities` 的形状准入（#1100 起抽到 `IsAdmissibleCapabilityShape`，`Validate` 只调用它）
    不在本模型内，见 `Evolution/EgressOriginGrant.lean` §9。

## M59 media-library 打包数据修复（2026-10-27）

生产成员仍为 PackageAdmission.Validate 的 catalog 前缀准入，没有改变校验器规则。
数据映射证据：tests/Longe.Bundles.Tests/ExtensionDeploymentTests.cs 的
Every_tracked_extension_has_isolated_packaging_metadata、
Every_tracked_extension_has_valid_svg_icon_and_manifest_declaration、
Production_host_project_closures_provide_every_extension_shared_assembly。
它们从 csproj、manifest/SVG 与宿主 ProjectReference 传递闭包读取真实数据。
XML/JSON/SVG 不是 C# 成员，不将它们伪登记为生产锚点。
LibraryDeployment 是证据断言的有限数据投影：copiedFiles 对应 PreserveNewest None，
iconAccepted 对应 PluginMeta.ReadIcon 实际成功，isolated 对应三项隔离属性及共享引用
Private=false/ExcludeAssets=runtime。hostShared 是单一 extension / 单一生产宿主配对的
传递闭包投影；真实 evidence 对 CLI 与 WebHost 分别检查。一个模型实例不同时证明两个宿主。
不证明 SVG 解析、MSBuild 求值/实际输出或 Default ALC 身份。真实证据方法
Release_outputs_are_clean_and_plugin_contract_identities_are_default_alc_shared
按受影响集合实际构建并加载两个 media-library 包；该成员仅登记为 evidence /
out-of-scope-with-assumption，不声称本模型证明 Release 输出或 Default ALC 身份。

tests/Longe.Bundles.Tests/CompositionHygieneTests.cs 的
Bundle_rows_and_project_references_are_bidirectionally_consistent 提供双向组合卫生证据。
compositionReferencesOk 投影该方法的 referenced、assemblies 和三个精确白名单；
每个 List 成员比较与 C# Ordinal 名称相等对应，不证明 XML 解析或程序集扫描。
MediaLibrary 包含 ILibraryStore 及作用域值校验，插件在树外，因而属于一般引用
豁免而非内建 row；新增这一个精确名称不放过其它悬空引用或缺引用的 row。

## 建模假设
- 字符串 = `List Char`；`String.toList` 供 `decide` 求值具体例。
- `IsValidPackageId` 的 `Split('.')` 语义按 `splitDot` 建模（保留空段与尾空段，
  与 .NET `Split` 默认行为一致）。
- catalog name 前缀要求 `name.StartsWith(packageId + ".")` 建模为
  `List.isPrefixOf (pid ++ ['.'])`。
- version/entry/abi 校验与首字母结论无关，抽象为 `Wire` 上的 Bool 前置位。
- 修复前后以 `newCheck : Bool` 参数化同一条管线：旧行为 = `newCheck = false`
  （packages-03 之前的顺序），新行为 = `newCheck = true`。

## 抽象掉的东西
- catalog 其余字段（capability 等）、replaces / bundle.patches / icon 校验：
  在 catalog name 校验之后发生，对本模块定理无影响。
- `RequireField` 的 null/空白检查：模型中所有字段始终存在。
-/

namespace LongeFormal.Packages.Admission

/-- 字符串 = 字符列表（`decide` 可求值）。 -/
abbrev Str := List Char

-- ---------------------------------------------------------------------------
-- 字符谓词
-- ---------------------------------------------------------------------------

/-- `[a-z]`。 -/
def isLower (c : Char) : Bool := 'a' ≤ c && c ≤ 'z'

/-- `[0-9]`。 -/
def isDigit (c : Char) : Bool := '0' ≤ c && c ≤ '9'

/-- packageId 段字符集 `[a-z0-9-]`。 -/
def isPkgIdChar (c : Char) : Bool := isLower c || isDigit c || c == '-'

/-- plugin name 后缀字符集 `[a-z0-9_.-]`（首字符另须 `[a-z]`）。 -/
def isPluginTailChar (c : Char) : Bool :=
  isLower c || isDigit c || c == '_' || c == '.' || c == '-'

-- ---------------------------------------------------------------------------
-- 校验谓词
-- ---------------------------------------------------------------------------

/-- `.` 分段（保留空段，与 `String.Split('.')` 一致）。 -/
def splitDotAux : List Char → List Char → List Str
  | [], acc => [acc.reverse]
  | '.' :: cs, acc => acc.reverse :: splitDotAux cs []
  | c :: cs, acc => splitDotAux cs (c :: acc)

def splitDot (s : Str) : List Str := splitDotAux s []

/-- `IsValidPackageId`：1-214 字符、≥2 段、段非空、段首/尾非 `-`、段字符集合规。 -/
def isValidPackageId (pid : Str) : Bool :=
  decide (1 ≤ pid.length && pid.length ≤ 214) &&
    (let segs := splitDot pid
     decide (2 ≤ segs.length) &&
       segs.all (fun seg =>
         match seg with
         | [] => false
         | c :: rest => c != '-' && rest.getLast? != some '-' && seg.all isPkgIdChar))

/-- `IsValidPluginName`：`^[a-z][a-z0-9_.-]{0,127}$`（总长 1-128）。 -/
def isValidPluginName : Str → Bool
  | [] => false
  | c :: rest => decide (rest.length < 128) && isLower c && rest.all isPluginTailChar

-- ---------------------------------------------------------------------------
-- Validate 管线
-- ---------------------------------------------------------------------------

/-- 错误码（`PackageAdmissionCodes` 中与本管线相关的子集；`none` 表示接受）。 -/
inductive Code where
  | invalidPackageId | manifestInvalid | kindUnsupported | invalidPluginName
  deriving DecidableEq, Repr

inductive Kind where
  | assembly | bundle | other
  deriving DecidableEq, Repr

/-- 清单 wire：version/entry/abi 抽象为前置 Bool；catalog 只保留 name 列表。 -/
structure Wire where
  packageId : Str
  kind : Kind
  catalog : List Str
  versionOk : Bool := true
  entryOk : Bool := true
  abiOk : Bool := true

/-- catalog name 逐条校验：须带 `pid.` 前缀且通过 `isValidPluginName`；
    两种失败同码 `InvalidPluginName`（C# 行 320-340）。 -/
def catalogCheck (pid : Str) (names : List Str) : Option Code :=
  if names.any (fun n => !(pid ++ ['.']).isPrefixOf n || !isValidPluginName n)
    then some .invalidPluginName
    else none

/-- `Validate` 中 catalog 检查之前的部分（packageId → version → kind → entry → abi
    → assembly 要求 catalog ≥1），按源码顺序。 -/
def preCheck (w : Wire) : Option Code :=
  if !isValidPackageId w.packageId then some .invalidPackageId
  else if !w.versionOk then some .manifestInvalid
  else if w.kind == .other then some .kindUnsupported
  else if !w.entryOk then some .manifestInvalid
  else if !w.abiOk then some .manifestInvalid
  else if w.kind == .assembly && w.catalog.isEmpty then some .manifestInvalid
  else none

/-- `Validate` 中与本发现相关的片段；
    `newCheck` = 是否启用 packages-03 新增的 packageId 首字母检查（行 311）。 -/
def validate (newCheck : Bool) (w : Wire) : Option Code :=
  if (preCheck w).isSome then preCheck w
  else if newCheck && !w.catalog.isEmpty && !isLower w.packageId.head! then
    some .invalidPackageId
    else catalogCheck w.packageId w.catalog

/-- 前置位：截至 assembly-catalog 检查全部通过（首字母检查之前）。 -/
def preOk (w : Wire) : Prop :=
  isValidPackageId w.packageId = true ∧ w.versionOk ∧ w.kind ≠ .other ∧
    w.entryOk ∧ w.abiOk ∧ (w.kind = .assembly → w.catalog ≠ [])

-- ---------------------------------------------------------------------------
-- 基础引理
-- ---------------------------------------------------------------------------

/-- `preCheck` 通过 ⟺ 前置位逐条成立。 -/
theorem preCheck_none_iff (w : Wire) : preCheck w = none ↔ preOk w := by
  unfold preCheck preOk
  constructor
  · intro h
    repeat (first |
      (split at h <;> simp_all [Bool.not_eq_false, beq_iff_eq]))
    all_goals simp_all [Bool.not_eq_false, beq_iff_eq, beq_eq_false_iff_ne]
  · rintro ⟨hpid, hver, hkind, hentry, habi, hcat⟩
    by_cases hk : w.kind = .assembly
    · have hcatB : w.catalog.isEmpty = false :=
        List.isEmpty_eq_false_iff.mpr (hcat hk)
      simp only [hpid, hver, hentry, habi, hcatB, hk, Bool.not_true, Bool.and_false,
        Bool.false_eq_true, ite_false]
      rw [ite_eq_right]
      simp
    · have hkoth : (w.kind == .other) = false := beq_eq_false_iff_ne.mpr hkind
      have hkasm : (w.kind == .assembly) = false := beq_eq_false_iff_ne.mpr hk
      simp only [hpid, hver, hentry, habi, hkoth, hkasm, Bool.not_true,
        Bool.false_and, Bool.false_eq_true, ite_false]

/-- catalog 校验通过 ⟺ 每个 name 都带前缀且是合法 plugin name。 -/
theorem catalogCheck_none (pid : Str) (names : List Str) :
    catalogCheck pid names = none ↔
      ∀ n ∈ names, (pid ++ ['.']).isPrefixOf n = true ∧ isValidPluginName n = true := by
  unfold catalogCheck
  by_cases h : names.any (fun n =>
      !(pid ++ ['.']).isPrefixOf n || !isValidPluginName n) = true
  · rw [ite_eq_left h]
    simp only [reduceCtorEq, false_iff]
    rw [List.any_eq_true] at h
    obtain ⟨n, hn, hf⟩ := h
    intro hall
    obtain ⟨hpre, hvalid⟩ := hall n hn
    simp only [Bool.or_eq_true] at hf
    obtain hf | hf := hf
    · rw [Bool.not_eq_true'] at hf
      rw [hf] at hpre
      exact absurd hpre (by decide)
    · rw [Bool.not_eq_true'] at hf
      rw [hf] at hvalid
      exact absurd hvalid (by decide)
  · rw [ite_eq_right h]
    simp only [true_iff]
    intro n hn
    have hany : names.any (fun x =>
        !(pid ++ ['.']).isPrefixOf x || !isValidPluginName x) = false := by
      cases hany : names.any (fun x =>
          !(pid ++ ['.']).isPrefixOf x || !isValidPluginName x) with
      | false => rfl
      | true => exact absurd hany h
    have hf : (!((pid ++ ['.']).isPrefixOf n) || !isValidPluginName n) = false := by
      have h' := List.any_eq_false.mp hany n hn
      rw [Bool.not_eq_true] at h'
      exact h'
    -- f n = false ⇒ 两析取枝都 false ⇒ 原命题都 true
    constructor
    · cases hp : (pid ++ ['.']).isPrefixOf n with
      | true => rfl
      | false => simp [hp] at hf
    · cases hv : isValidPluginName n with
      | true => rfl
      | false => simp [hv] at hf

/-- `isValidPackageId` 通过 ⇒ packageId 非空。 -/
theorem isValidPackageId_nonempty (pid : Str) (h : isValidPackageId pid = true) :
    pid ≠ [] := by
  intro he
  subst he
  simp [isValidPackageId, splitDot, splitDotAux] at h

/-- `pid.` 前缀 ⇒ 非空 pid 的首字符即 name 首字符。 -/
theorem head_eq_of_prefix (pid n : Str) (hne : pid ≠ [])
    (hp : (pid ++ ['.']).isPrefixOf n = true) :
    n.head! = pid.head! := by
  have hpre : pid ++ ['.'] <+: n := List.isPrefixOf_iff_prefix.mp hp
  obtain ⟨t, ht⟩ := hpre
  subst ht
  cases pid with
  | nil => exact absurd rfl hne
  | cons c rest => rfl

/-- 合法 plugin name 的首字符是小写字母。 -/
theorem isValidPluginName_head_lower (n : Str) (h : isValidPluginName n = true) :
    isLower n.head! = true := by
  cases n with
  | nil => simp [isValidPluginName] at h
  | cons c rest =>
      simp only [isValidPluginName, Bool.and_eq_true, decide_eq_true_eq] at h
      exact h.1.2

/-- **核心引理（packages-03）**：首字符非 `[a-z]` 的 packageId 产生的任何
    catalog name 都过不了 `IsValidPluginName` —— name 首字符 = packageId 首字符。 -/
theorem digit_pkgid_catalog_impossible (pid n : Str) (hne : pid ≠ [])
    (h : isLower pid.head! = false)
    (hp : (pid ++ ['.']).isPrefixOf n = true) :
    isValidPluginName n = false := by
  have hhd : n.head! = pid.head! := head_eq_of_prefix pid n hne hp
  cases hv : isValidPluginName n with
  | false => rfl
  | true =>
      have := isValidPluginName_head_lower n hv
      rw [hhd, h] at this
      exact absurd this (by decide)

-- ---------------------------------------------------------------------------
-- packages-03：具体反例与修复后行为
-- ---------------------------------------------------------------------------

/-- 反例 wire：`9lives.tools`（合法 packageId，数字开头）assembly 包。 -/
def digitWire : Wire :=
  { packageId := "9lives.tools".toList
    kind := .assembly
    catalog := ["9lives.tools.x".toList] }

/-- **旧行为**：同一份清单走到 catalog 校验才失败，错误码是 `INVALID_PLUGIN_NAME` ——
    指认 catalog name 而非真正的根因 packageId，对包作者有误导。 -/
theorem old_digit_pkgid_misleading_code :
    validate false digitWire = some .invalidPluginName := by decide

/-- **新行为**：同一清单在 catalog 检查之前就指名 packageId 失败。 -/
theorem new_digit_pkgid_names_packageId :
    validate true digitWire = some .invalidPackageId := by decide

/-- **新行为（一般形式）**：前置校验全过后，catalog 非空且 packageId 首字符非
    `[a-z]` 的清单必然以 `INVALID_PACKAGE_ID` 被拒。 -/
theorem new_digit_pkgid_always_invalid_id (w : Wire) (hpre : preOk w)
    (hcat : w.catalog ≠ []) (hhead : isLower w.packageId.head! = false) :
    validate true w = some .invalidPackageId := by
  have hchk : preCheck w = none := (preCheck_none_iff w).mpr hpre
  have hcatB : w.catalog.isEmpty = false := List.isEmpty_eq_false_iff.mpr hcat
  simp only [validate, hchk, Option.isSome_none, Bool.false_eq_true, ite_false,
    hcatB, Bool.not_false, hhead, Bool.and_true, ite_true]

/-- bundle（catalog 可空）不受首字母检查影响：`9lives.tools` bundle 依然被接受。 -/
theorem new_digit_pkgid_bundle_ok :
    validate true
      { packageId := "9lives.tools".toList, kind := .bundle, catalog := [] } = none := by
  decide

/-- **修复保守性**：新增检查只改错误码、不改变接受集。
    新管线接受 ⟺ 旧管线接受（被拒的必然也拒，只是旧管线用误导性错误码）。 -/
theorem validate_fix_conservative (w : Wire) :
    validate true w = none ↔ validate false w = none := by
  cases hchk : preCheck w with
  | some c => simp [validate, hchk]
  | none =>
      -- 两边都进到 catalog 校验；差异只在首字母 ite。
      simp only [validate, hchk, Option.isSome_none, Bool.false_eq_true, ite_false,
        Bool.false_and, Bool.true_and]
      by_cases hcond : (!w.catalog.isEmpty && !isLower w.packageId.head!) = true
      · rw [ite_eq_left hcond]
        -- 左：some ≠ none（false）；需证右：catalogCheck ≠ none —— 即某条 name 失败。
        simp only [reduceCtorEq, false_iff]
        intro hnone
        rw [catalogCheck_none] at hnone
        have hcatne : w.catalog ≠ [] := by
          rw [Bool.and_eq_true, Bool.not_eq_true',
            List.isEmpty_eq_false_iff] at hcond
          exact hcond.1
        have hhead : isLower w.packageId.head! = false := by
          simp only [Bool.and_eq_true, Bool.not_eq_true'] at hcond
          exact hcond.2
        have hpidok : isValidPackageId w.packageId = true :=
          ((preCheck_none_iff w).mp hchk).1
        have hne : w.packageId ≠ [] := isValidPackageId_nonempty w.packageId hpidok
        obtain ⟨n0, hn0⟩ := List.exists_mem_of_ne_nil w.catalog hcatne
        obtain ⟨hpre, hvalid⟩ := hnone n0 hn0
        have := digit_pkgid_catalog_impossible w.packageId n0 hne hhead hpre
        rw [this] at hvalid
        exact absurd hvalid (by decide)
      · rw [ite_eq_right hcond]

/-! ## M59：校验规则不变，修复 extension 数据及宿主闭包 -/

/-- 旧 web catalog 把 packageId 本身当 name，不满足强制的 pid. 前缀。 -/
def oldLibraryWeb : Wire :=
  { packageId := "dev.longe.plugin.media-library-web".toList
    kind := .assembly
    catalog := ["dev.longe.plugin.media-library-web".toList] }

/-- 新 web catalog 使用包内 routes 名称；并未放宽准入规则。 -/
def fixedLibraryWeb : Wire :=
  { oldLibraryWeb with catalog := ["dev.longe.plugin.media-library-web.routes".toList] }

#eval validate true oldLibraryWeb

theorem library_web_old_catalog_rejected :
    validate true oldLibraryWeb = some .invalidPluginName := by decide

theorem library_web_fixed_catalog_accepted :
    validate true fixedLibraryWeb = none := by decide

/-- csproj/manifest/SVG 与宿主闭包的有限投影，由现有部署测试连接到磁盘数据。 -/
structure LibraryDeployment where
  wire : Wire
  copiedFiles : List String
  iconDeclared : Bool
  iconAccepted : Bool
  isolated : Bool
  /-- 当前 extension / 当前生产宿主配对的闭包；CLI 与 WebHost 分别实例化。 -/
  hostShared : List String

/-- 当前生产宿主须可解析共享契约；extension 自身不能携带共享契约副本。
    实际验收对 CLI / WebHost 各执行一次此合同。 -/
def libraryDeploymentOk (d : LibraryDeployment) : Bool :=
  (validate true d.wire).isNone &&
  d.copiedFiles.contains "longe-plugin.json" && d.copiedFiles.contains "icon.svg" &&
  d.iconDeclared && d.iconAccepted && d.isolated &&
  d.hostShared.contains "Longe.MediaLibrary"

/-- 6ba 的 web 数据：只有 manifest 复制，缺图标和宿主共享契约。 -/
def oldLibraryDeployment : LibraryDeployment :=
  { wire := oldLibraryWeb, copiedFiles := ["longe-plugin.json"]
    iconDeclared := false, iconAccepted := false, isolated := true, hostShared := [] }

/-- 修复后按已有 extension 范式复制两个文件并在 composition 闭包提供共享契约。 -/
def fixedLibraryDeployment : LibraryDeployment :=
  { wire := fixedLibraryWeb, copiedFiles := ["longe-plugin.json", "icon.svg"]
    iconDeclared := true, iconAccepted := true, isolated := true
    hostShared := ["Longe.MediaLibrary"] }

#eval libraryDeploymentOk oldLibraryDeployment

theorem library_old_deployment_rejected : libraryDeploymentOk oldLibraryDeployment = false := by decide

theorem library_fixed_deployment_accepted : libraryDeploymentOk fixedLibraryDeployment = true := by decide

/-- 单修 catalog 仍缺分发资源/契约，不能冒充完整修复。 -/
theorem library_name_only_fix_insufficient :
    libraryDeploymentOk { oldLibraryDeployment with wire := fixedLibraryWeb } = false := by decide

/-- 单补元数据仍缺契约闭包，不能靠 extension copy-local 绕过共享身份。 -/
theorem library_missing_host_contract_rejected :
    libraryDeploymentOk { fixedLibraryDeployment with hostShared := [] } = false := by decide

/-- 打包合同接受必然同时要求 manifest、icon、隔离与宿主共享契约。 -/
theorem library_accepted_requires_metadata_and_host (d : LibraryDeployment)
    (h : libraryDeploymentOk d = true) :
    d.copiedFiles.contains "longe-plugin.json" = true ∧
    d.copiedFiles.contains "icon.svg" = true ∧ d.iconDeclared = true ∧
    d.iconAccepted = true ∧ d.isolated = true ∧
    d.hostShared.contains "Longe.MediaLibrary" = true := by
  simp only [libraryDeploymentOk, Bool.and_eq_true] at h
  exact ⟨h.1.1.1.1.1.2, h.1.1.1.1.2, h.1.1.1.2, h.1.1.2, h.1.2, h.2⟩

/-- store 原名称已合法，旧数据另有 manifest/icon 分发与宿主契约缺项。 -/
def libraryStoreWire : Wire :=
  { packageId := "dev.longe.plugin.media-library".toList
    kind := .assembly
    catalog := ["dev.longe.plugin.media-library.store".toList] }

/-- store 的旧数据连 manifest 也未复制，准入名称合法并不等于可以分发。 -/
theorem library_store_old_deployment_rejected :
    libraryDeploymentOk { oldLibraryDeployment with wire := libraryStoreWire, copiedFiles := [] } = false := by decide

/-- store 修复后复用相同分发合同，其原有 catalog 名称不变。 -/
theorem library_store_fixed_deployment_accepted :
    libraryDeploymentOk { fixedLibraryDeployment with wire := libraryStoreWire } = true := by decide

/-- 双向卫生合同：row 必须有工程引用/实现豁免；引用必须有 row/契约豁免。 -/
def compositionReferencesOk (referenced rows assemblyExempt referenceExempt hostedExempt : List String) : Bool :=
  rows.all (fun name => referenced.contains name || assemblyExempt.contains name) &&
  referenced.all (fun name => rows.contains name || referenceExempt.contains name || hostedExempt.contains name)

#eval compositionReferencesOk ["Longe.MediaLibrary"] [] [] [] []

/-- 79d 的共享契约已被宿主引用，但没有同步登记一般引用豁免，旧检查失败。 -/
theorem library_host_reference_without_classification_rejected :
    compositionReferencesOk ["Longe.MediaLibrary"] [] [] [] [] = false := by decide

/-- 精确登记树外 provider 使用的共享契约，不要求凭空制造内建插件 row。 -/
theorem library_host_reference_classified_accepted :
    compositionReferencesOk ["Longe.MediaLibrary"] [] [] ["Longe.MediaLibrary"] [] = true := by decide

/-- 分类修正不豁免任何不同名的悬空引用。 -/
theorem library_classification_keeps_other_dangling_reference_rejected (name : String)
    (hne : name ≠ "Longe.MediaLibrary") :
    compositionReferencesOk ["Longe.MediaLibrary", name] [] [] ["Longe.MediaLibrary"] [] = false := by
  simp [compositionReferencesOk, hne]

/-- 引用方向的豁免不改变反向 row→工程引用检查，包括同名 row。 -/
theorem library_classification_keeps_missing_row_reference_rejected (name : String) :
    compositionReferencesOk [] [name] [] ["Longe.MediaLibrary"] [] = false := by
  simp [compositionReferencesOk]

end LongeFormal.Packages.Admission
