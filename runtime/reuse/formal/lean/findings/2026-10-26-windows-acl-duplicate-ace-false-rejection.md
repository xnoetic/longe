状态：fixed（开发阶段 Windows 真实 OS 与确定性谓词旧红新绿已核实；最终候选三平台验收待完成）。

# 2026-10-26-windows-acl-duplicate-ace-false-rejection —— Windows AtomicFile PreserveExisting 对继承目标重复等价 ACE 假拒绝

## Severity
High（在 Windows 上对任何非受保护继承文件使用 `AtomicFile.WriteAsync(..., PreserveExisting)` 进行原子替换写时，系统级 `File.Replace` 合并显式与继承 ACE 的行为会导致 publication receipt 校验误报 `LocalPathSecurityException: atomic replace syscall published unexpected target permissions`，直接阻塞真实配置与持久化文件更新）

## 真实失败场景与证据
在 Windows x64 验收中，套件 `Longe.Web.Client.Tests.dll` 运行结果 1005 pass / 1 fail：
- 失败用例：`Longe.Web.Client.Tests.WebClientRosterPluginHostSettingsTests.TranscriptView_legacy_describes_verbatim_and_unknown_writes_normalize_to_unset`
- 堆栈追踪：
  ```
  ConfigEditorService.EditCoreAsync:182
  → SettingsService.WriteAsync:279
  → ProfilePatchStore.MutateAsync:563
  → AtomicFile.WriteAsync (PreserveExisting)
  → AtomicFile:754: unexpected target permissions: C:\m59-367\longe-host-settings-k5cf0c10.wzi\home-0\profiles\test\cordis.patch.yml
  ```
- 原始日志：`/Users/eanzhao/Code/longe-artifacts/m59/development/takeover-367b3d6a4/windows-web-client-first.log`
- 关联问题：#1032, #1026

## Lead 真实最小探针与实机验证证据
Lead 使用同候选产物 DLL 编写了独立复现探针并进行了实机运行：
- 源码与日志：`/Users/eanzhao/Code/longe-artifacts/m59/development/takeover-367b3d6a4/acl-probe/{Program.cs,probe.log}`
- 探针通过 `AtomicFileTestHooks` 的 `BeforePublicationSyscall` 与 `AfterPublicationSyscallBeforeReceipt` 挂钩观测。
- 观测矩阵（`PreserveExisting` / `OwnerOnly` × `inherited` / `private`）：
  - `Private` 创建 + `PreserveExisting`：通过；
  - `OwnerOnly`（两种创建）：均通过；
  - **唯一失败**：`File.WriteAllTextAsync`（继承创建）+ `PreserveExisting`。
- 探针精确 DACL 观察：
  - `before`: `O:BAD:(A;ID;FA;;;S-1-5-21-4110851796-3583435605-4076830873-1002)`
  - `published`: `O:S-1-5-21-4110851796-3583435605-4076830873-1002D:AI(A;;FA;;;S-1-5-21-4110851796-3583435605-4076830873-1002)(A;ID;FA;;;S-1-5-21-4110851796-3583435605-4076830873-1002)`
  - 注意：`WindowsPathSecurity.ReadSecurity` 仅请求 `DaclSecurityInformation`，返回的 `WindowsSecurity` 仅包含 Access（`D:...`），`Owner` 字段由 `LocalEntry.Owner` 独立存储并由 `SameObject` 校验，两者不混淆。
- **Lead 实机红绿运行记录**（`development/windows-acl-duplicate-fix/red-green-r1/lead-verified-results.json`）：
  - 旧版产物运行（`old-red`）：8 pass / 3 fail（失败的 3 个均为纯谓词折叠用例：`Adjacent_identical_deny_aces_fold_to_single`、`Multiple_adjacent_identical_allow_aces_fold_to_single`、`Probe_case_reproducing_windows_replace_file_duplicate_aces_is_accepted`；初版 OS 测试在该环境未触发相同 DACL 变化，具体差异未确认）；
  - 新版产物运行（`fixed-green`）：11 pass / 0 fail（10 个谓词用例 + 1 个 OS 初版用例全绿）；
  - 全套本地存储测试（`local-storage-full`）：270 pass / 0 fail；
  - 触发原始失败的集成用例（`original-web-client`）：`WebClientRosterPluginHostSettingsTests.TranscriptView_legacy_describes_verbatim_and_unknown_writes_normalize_to_unset` 从原先的 1005 pass / 1 fail 转为 1/1 通过。
  - 对比与探针运行（`probe-red-green-comparison.json` 与 `probe-fixed/probe.log`）：确认在相同 before/published ACL 下，旧规则拒绝、新规则成功接受；四种组合探针全绿。

## 真因分析
在 Windows NTFS 上，对未设 protected 保护位（无 `P` flag）的继承文件调用 `File.Replace`（底层 `ReplaceFileW`）时：
1. 系统会保留该文件现存的显式 ACE；
2. 同时重新评估并合并父目录继承规则（auto-inheritance），给目标追加继承 ACE，并在 DACL 头部打上 `AI` 标记；
3. 其结果为 published DACL 具有两个 ACE：
   - 显式 Allow ACE：`(A;;FA;;;SID)`
   - 继承 Allow ACE：`(A;ID;FA;;;SID)`
4. 修复前的 `NormalizeDaclProvenance` 仅剥除 header 的 `AI` 和 ACE flags 的 `ID`，使得两个 ACE 都变成了 `(A;;FA;;;SID)`：
   - `before` 归一结果为 1 个 ACE：`D:(A;;FA;;;SID)`；
   - `published` 归一结果为 2 个 ACE：`D:(A;;FA;;;SID)(A;;FA;;;SID)`；
   - 纯字符串比对导致 `HaveEquivalentPermissions` 返回 `false`，从而在 `AtomicFile.cs:754` 抛出 `unexpected target permissions`。

## 幂等性与安全收窄验证
根据 Windows AccessCheck 标准评估算法：
- 评估遍历按 DACL ACE 列表由前向后逐项执行；
- 当遇到主体匹配且包含被请求权限位的首个普通 Allow ACE 时立即放行；
- 当遇到主体匹配且包含被请求权限位的首个普通 Deny ACE 时立即拒绝；
- 如果列表中存在两个**相邻且完全相同**的普通 Allow（`A;`）或 Deny（`D;`）ACE：
  - 若调用主体与权限位匹配：前一个 ACE 已经确定了该权限位的结果（Deny 立即拒绝，Allow 记录 granted）；相邻的完全相同后一个 ACE 在相同授权状态下再次执行为纯粹空操作（`granted |= r` 对相同 `r` 幂等；Deny 前者已终止）；
  - 若调用主体或权限位不匹配：两者均跳过；
  - 因此，相邻且完全相同的普通 ACE 在任何主体和请求下的 AccessCheck 评估结果恒等。
- **收窄安全边界（不泛化）**：
  - 非普通 ACE（如 `AU` 审计、`AL` 警报、`XA`/`XD` 回调、`OA`/`OD` 对象）可能具有副作用（如审计日志生成）或动态属性，**禁止折叠**；
  - 非相邻 ACE（如 `Allow A`、`Deny B`、`Allow A`）折叠会破坏与中间 ACE 的相对次序，**禁止折叠**；
  - 权限掩码、主体 SID、非继承标志（CI/OI/IO/NP 等）或对象 GUID/条件 payload 不同者**禁止折叠**；
  - Protection 位 `P`、SACL、Owner 文本一律保持原样参与比较。

## C# 修复与测试
1. `src/Longe.LocalStorage/WindowsPathSecurity.cs`：
   - `NormalizeDaclProvenance`（设为 `internal` 以便可测）：在剥除 `ID` 标记后，仅对相邻、完全相同的标准普通（`(A;` 或 `(D;`）ACE 执行幂等折叠；
   - 引入 `NormalizeAce` 与 `IsStandardPlainAce`，保持零越界风险与确定性字段解析。
2. 单元测试 `tests/Longe.LocalStorage.Tests/WindowsDaclProvenanceTests.cs`（跨平台确定性谓词测试，10 个用例）：
   - 实机探针复现案例（`Probe_case_reproducing_windows_replace_file_duplicate_aces_is_accepted`）；
   - 多重相邻 Allow 折叠、相邻 Deny 折叠；
   - 负例：权限变化拒绝、Allow/Deny 次序变化拒绝、P 位变化拒绝、非相邻交错同名 ACE 保留原样、Owner 差异拒绝、SACL 差异拒绝、非普通 ACE（AU/XA/OA）不折叠；
   - （注意区分：非 ID 标志 CI/OI/IO/NP 与扩展 payload 差异拒绝为 Lean 形式化负例定理，C# 生产代码按标准 SDDL 文本全等覆盖，单元测试未单独为其设用例）。
3. 真实 OS 回归 `tests/Longe.LocalStorage.Tests/AtomicFileTests.cs`：
   - 用例：`Windows_preserve_existing_replaces_an_inherited_target_without_rejecting_duplicate_equivalent_aces`；
   - 初版用例在旧代码上也通过，未复现原探针的 DACL 变化，具体环境差异未确认。目录的 P 位仅阻止它从祖先继承，不阻止其可继承 ACE 传给子文件，不能据此解释旧规则通过；
   - 改进：将 target 改至 `Path.GetTempPath()` 下新建唯一子目录，并通过 `OwnerOnlyPath.EnsureDirectory` 递归构建完整私有链，在其下建立 `PreserveExisting/inherited` 目标与 `File.WriteAllTextAsync` 叶子文件，与 Lead 验证探针的目录布局完全一致；配合 try/finally 确保测试完成后清理新建的临时 root；
   - 改进后的 OS 用例已完成 Windows 实机旧红新绿：red-green-r2 旧规则 7/11 通过、4 失败（含此 OS 用例），新规则 11/11 通过。原始 TRX 与 Lead 核验为 development/windows-acl-duplicate-fix/red-green-r2/{old-red.trx,fixed-green.trx,lead-verified-results.json}；运行后检出恢复干净。

## Lean 4 形式化模型与证明
模块：`formal/lean/LongeFormal/LocalStorage/DaclProvenance.lean`
- `isStandardPlain` 与 C# 语义对齐：按 Allow/Deny 前缀判定（`isStandardPlain a := match a.type with | .allow | .deny => true | _ => false`）；在合法 Win32 SDDL 中普通 A/D 均为 6 个标准分号字段，模型保留 `opaquePayload` 作为比较框架字段，不假称 C# 进行了字段数解析。
- `evalBit` 与适用性（eligibility）精化：普通 ACE 引入 `(eligibility : Ace → Bool)` 参数，将 Windows AccessCheck 中 `IO`（`INHERIT_ONLY_ACE`）在叶子文件上不生效以及 Token 匹配等精化为该断言，并在来源无关假设（`helig`）下证明相邻普通 ACE 折叠对任意 eligibility 严格保持；注明未建模内核级访问令牌、用户组、仅拒绝 SID、所有者特权、通用权限掩码、NULL DACL 等。
- 非普通 ACE 不透明环境契约：Audit/Alarm/Callback/Object 等非普通 ACE 行为作为环境契约（`opaqueEnv : Ace → Option Decision`）建模，不虚构其无授权效果；保留非普通 SDDL 文本不等价于已证明其实际授权。
- 定理 `evalBit_adjacent_plain_idempotent`：证明任意相邻完全相同的普通 ACE 在单权限位评估下对任意适用性断言完全幂等。
- 定理 `evalBit_foldAdjacentPlain` 与 `evalBit_map_stripInherited`：证明在来源无关假设下，来源标记剥除与相邻重复折叠严格保持评估决策。
- 定理 `normalizeDacl_preserves_evalBit` 与 `equivalentDacl_preserves_authorization`：证明比较器接受的两组 DACL 保持相同的授权判定。
- 反例定理 `old_rules_reject_probe`（RED）：证明修复前规则下实机探针 published DACL 被误拒（`oldEquivalentDacl = false`）。
- 回归定理 `new_rules_accept_probe`（GREEN）：证明修复后规则正确接受实机探针 DACL（`equivalentDacl = true`）。
- 语义等价定理 `probe_authorizations_identical`：独立证明探针 before 与 published 在默认环境与适用性下的授权判定完全等价。
- 负例定理：覆盖权限变化拒绝（`negative_rights_change_rejected`）、次序变化拒绝（`negative_order_change_rejected`）、P 保护位变化拒绝（`negative_protection_change_rejected`）、非相邻同名 ACE 不折叠（`negative_non_adjacent_duplicates_not_folded`）、审计 ACE 不折叠（`negative_audit_aces_not_folded`）、非 ID 标志差异拒绝（`negative_flags_change_rejected`）、扩展 payload 差异拒绝（`negative_payload_change_rejected`）、带载荷的非普通 ACE 不折叠（`negative_payload_aces_not_folded`）。
- 门禁通过：零 `sorry`，零 `native_decide`，零自定义 `axiom`。
