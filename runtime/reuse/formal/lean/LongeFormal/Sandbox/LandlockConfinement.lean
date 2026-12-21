/-
# LongeFormal.Sandbox.LandlockConfinement —— Linux Landlock 原生隔离、DangerFullAccess 禁令与诚实探测回执（#1290 / PR #1297 复审）

## 对应 C# 生产锚点
- `src/Longe.Sandbox.Local/LandlockProfile.cs`
  - `EvaluateAvailability`：纯可用性判定，要求 `isLinux ∧ kernelAbi ≥ 3 ∧ helperExists ∧ probeSucceeded`；
    低于 ABI v3（缺少 `LANDLOCK_ACCESS_FS_TRUNCATE`）或内核未启用 Landlock 一律返回 `Available = false`。
  - `BuildArguments`：普通受限策略按显式系统目录 + 工作区授予 `--ro`（不放通 `--ro /`，使宿主私有目录如 `~/.ssh` 被内核读拒绝），默认追加 `--deny-net`（ABI ≥ 4 阻断 TCP bind/connect）。
- `src/Longe.Sandbox.Local/SandboxStateConfig.cs` / `src/Longe.Sandbox/SandboxPolicyConfig.cs`
  - `Validate`：`AllowDangerFullAccess = false` 时拒绝配置期声明 `danger-full-access`。
- `src/Longe.Sandbox/SandboxTypes.cs`
  - `SessionSandboxPolicyState.EnsurePolicyAvailable`：`!AllowDangerFullAccess && policy == DangerFullAccess`
    失败关闭为 `SANDBOX_UNAVAILABLE`，并与 `SandboxHostSafety` 的动态代码污点门复合。
- `src/Longe.Sandbox.Local/SandboxState.cs`
  - `EscalateAsync`：`!AllowDangerFullAccess && wider == DangerFullAccess` 失败关闭为 `SANDBOX_UNAVAILABLE`。
- `src/Longe.Sandbox.Local/SandboxedSubprocessRuntime.cs`
  - `CreateNonSessionSnapshot` / `PrepareLaunchCore`：非会话与会话路径均取 `stateAllow ∧ policyAllow ∧ configAllow` 合取，
    先验 `AllowDangerFullAccess`，再对受限策略或收窄域强制要求原生隔离可用，否则抛 `SANDBOX_UNAVAILABLE` 且不启动任何子进程。
- `src/Longe.Sandbox.Local/SandboxProbe.cs`
  - `EvaluatePassed`：`longe-sandbox-probe/v1` 通过充要条件为内嵌 `verifiedCommit` 合法（40 位 hex，无 CLI 伪造或 git 回退）
    `∧ provider == "landlock" ∧ abi ≥ 3 ∧ fsDenied ∧ readDenied ∧ shellDenied`。
  - `DescribeCapabilities`：ABI ≥ 4 如实报告 TCP 拒绝而 `networkConfined = false`（因 Landlock 不管制 UDP），ABI 3 如实报告无网络隔离。

## 建模假设
- 内核 Landlock ABI 版本建模为 `Option Nat`（`none` 表示非 Linux 或 `ENOSYS`/`EOPNOTSUPP`）。
- 程序集内嵌 `InformationalVersion` 提交哈希合法性抽象为布尔谓词 `verifiedCommitValid`。

## 抽象掉的东西
- 具体 POSIX 文件描述符、`prctl(38)` 与 syscall 444/445/446 寄存器传递细节，以及 JSON 序列化文本格式。
-/

import LongeFormal.Sandbox.Types

namespace LongeFormal.Sandbox.LandlockConfinement

open LongeFormal.Sandbox

/-- 最低要求的 Linux Landlock ABI 版本（v3 引入 `LANDLOCK_ACCESS_FS_TRUNCATE`）。 -/
def minimumLandlockAbi : Nat := 3

/-- 支持 TCP bind/connect 拒绝的最低 Landlock ABI 版本（v4，Linux 6.7+）。 -/
def networkTcpMinimumAbi : Nat := 4

/-- 支持信号与抽象 UNIX 套接字域隔离的最低 Landlock ABI 版本（v6，Linux 6.12+）。 -/
def ipcScopeMinimumAbi : Nat := 6

/-- `LandlockProfile.EvaluateAvailability` 的布尔核心判定。 -/
def landlockAvailable
    (isLinux : Bool)
    (abi? : Option Nat)
    (helperExists probeSucceeded : Bool) : Bool :=
  isLinux &&
    (match abi? with
     | some abi => decide (minimumLandlockAbi ≤ abi)
     | none => false) &&
    helperExists &&
    probeSucceeded

/-- 配置校验（`SandboxStateConfig.Validate` / `SandboxPolicyConfig.Validate`）：
    禁止 `DangerFullAccess` 时拒绝 `dfa`。 -/
def validatePolicyConfig (allowDangerFullAccess : Bool) (configured : Policy) : Bool :=
  allowDangerFullAccess || configured != .dfa

/-- 非会话与会话共用的 `AllowDangerFullAccess` 合取（对应 `SandboxedSubprocessRuntime.CreateNonSessionSnapshot`）：
    任一配置层禁止 `DangerFullAccess`，整体即禁止。 -/
def effectiveAllowDangerFullAccess (stateAllow policyAllow configAllow : Bool) : Bool :=
  stateAllow && policyAllow && configAllow

/-- 策略可用性守卫（`SessionSandboxPolicyState.EnsurePolicyAvailable` + `SessionSandboxState.Snapshot`）：
    1. `!allowDangerFullAccess ∧ policy = dfa` → `Unavailable`；
    2. `policy ≠ dfa ∧ unconfinedExecuted` → `Unavailable`。 -/
def ensurePolicyGate
    (allowDangerFullAccess unconfinedExecuted : Bool)
    (policy : Policy) : Except Err Unit :=
  if !allowDangerFullAccess && policy == .dfa then
    .error .unavailable
  else if policy != .dfa && unconfinedExecuted then
    .error .unavailable
  else
    .ok ()

/-- 带 `AllowDangerFullAccess` 守卫的 `SandboxState.EscalateAsync`。 -/
def escalateGuarded
    (allowDangerFullAccess : Bool)
    (current wider : Policy) : Except Err (Policy × Bool) :=
  if !allowDangerFullAccess && wider == .dfa then
    .error .unavailable
  else if wider == current then
    .ok (current, false)
  else if wider.rank < current.rank then
    .error .narrowDenied
  else
    .ok (wider, true)

/-- 多步升级尝试轨迹：被拒绝的升级保持原策略不变，成功升级推进到新策略。 -/
def stepEscalation (allowDangerFullAccess : Bool) (current requested : Policy) : Policy :=
  match escalateGuarded allowDangerFullAccess current requested with
  | .ok (next, _) => next
  | .error _ => current

/-- 沿任意升级请求序列折叠最终有效策略。 -/
def runEscalationTrace (allowDangerFullAccess : Bool) : Policy → List Policy → Policy
  | current, [] => current
  | current, req :: rest =>
      runEscalationTrace allowDangerFullAccess (stepEscalation allowDangerFullAccess current req) rest

/-- 子进程启动裁决结果：要么以内核隔离包装启动，要么在允许时透传启动。 -/
inductive LaunchDisposition where
  | confinedLandlock
  | passthroughUnconfined
  deriving DecidableEq, Repr

/-- Linux 宿主上 `SandboxedSubprocessRuntime.PrepareLaunchCore` 的安全闸模型。 -/
def prepareLinuxLaunch
    (allowDangerFullAccess : Bool)
    (hasScope : Bool)
    (isLinux : Bool)
    (abi? : Option Nat)
    (helperExists probeSucceeded : Bool)
    (effectivePolicy : Policy) : Except Err LaunchDisposition :=
  if !allowDangerFullAccess && effectivePolicy == .dfa then
    .error .unavailable
  else if effectivePolicy != .dfa || hasScope then
    if landlockAvailable isLinux abi? helperExists probeSucceeded then
      .ok .confinedLandlock
    else
      .error .unavailable
  else
    .ok .passthroughUnconfined

/-- `longe-sandbox-probe/v1` 的 provider 枚举。 -/
inductive ProbeProvider where
  | landlock
  | none
  deriving DecidableEq, Repr

/-- Landlock 各 ABI 层级的真实内核隔离能力面（对应 `longe-landlock-run.c` 与 `SandboxProbe.DescribeCapabilities`）：
    - TCP 阻断仅在 `denyNet = true ∧ abi ≥ 4` 时生效；
    - IPC（信号与抽象 UNIX 套接字）隔离仅在 `abi ≥ 6` 时生效；
    - 完整网络隔离（含 UDP）恒为 `false`（绝不虚报 `networkConfined = true`）。 -/
structure LandlockCapabilityReport where
  tcpConfined : Bool
  ipcScoped : Bool
  fullNetworkConfined : Bool
  deriving DecidableEq, Repr

/-- 根据 `denyNet` 与探测到的内核 ABI 计算诚实能力面。 -/
def evaluateLandlockCapabilities (denyNet : Bool) (abi? : Option Nat) : LandlockCapabilityReport :=
  match abi? with
  | none => { tcpConfined := false, ipcScoped := false, fullNetworkConfined := false }
  | some abi =>
      if abi < minimumLandlockAbi then
        { tcpConfined := false, ipcScoped := false, fullNetworkConfined := false }
      else
        { tcpConfined := denyNet && decide (networkTcpMinimumAbi ≤ abi)
          ipcScoped := decide (ipcScopeMinimumAbi ≤ abi)
          fullNetworkConfined := false }

/-- `SandboxProbe.EvaluatePassed` 的纯判定模型：
    必须具备编译嵌入的 40 位提交号（`verifiedCommitValid`）、`provider = landlock`、`abi ≥ 3`，
    且越界写（`fsDenied`）、非系统根私有路径读（`readDenied`）与孙进程越界写（`shellDenied`）全部真实被拒。 -/
def evaluateProbePassed
    (verifiedCommitValid : Bool)
    (provider : ProbeProvider)
    (abi? : Option Nat)
    (fsDenied readDenied shellDenied : Bool) : Bool :=
  verifiedCommitValid &&
    (provider == .landlock) &&
    (match abi? with
     | some abi => decide (minimumLandlockAbi ≤ abi)
     | none => false) &&
    fsDenied &&
    readDenied &&
    shellDenied

/-! ## 核心安全性质证明 -/

/-- Landlock 可用当且仅当运行在 Linux、内核 ABI ≥ 3、辅助程序存在且真实建规探针通过。 -/
theorem landlock_available_iff
    (isLinux : Bool)
    (abi? : Option Nat)
    (helperExists probeSucceeded : Bool) :
    landlockAvailable isLinux abi? helperExists probeSucceeded = true ↔
      isLinux = true ∧
      (∃ abi, abi? = some abi ∧ minimumLandlockAbi ≤ abi) ∧
      helperExists = true ∧
      probeSucceeded = true := by
  cases isLinux <;> cases abi? <;> cases helperExists <;> cases probeSucceeded <;>
    simp [landlockAvailable, minimumLandlockAbi]
  exact decide_eq_true_iff

/-- 性质 1a：受限策略（`policy ≠ dfa`）在 Landlock 不可用时必然失败关闭为 `SANDBOX_UNAVAILABLE`。 -/
theorem restricted_policy_without_landlock_unavailable
    (allowDangerFullAccess hasScope isLinux : Bool)
    (abi? : Option Nat)
    (helperExists probeSucceeded : Bool)
    (policy : Policy)
    (hRestricted : policy ≠ .dfa)
    (hUnavailable : landlockAvailable isLinux abi? helperExists probeSucceeded = false) :
    prepareLinuxLaunch allowDangerFullAccess hasScope isLinux abi? helperExists probeSucceeded policy
      = .error .unavailable := by
  cases policy with
  | dfa => exact absurd rfl hRestricted
  | ro => simp [prepareLinuxLaunch, hUnavailable]
  | ww => simp [prepareLinuxLaunch, hUnavailable]

/-- 性质 1b：受限策略在 Linux Landlock ABI < 3（如 ABI 0/1/2，缺少 truncate）时必然失败关闭为 `SANDBOX_UNAVAILABLE`。 -/
theorem restricted_policy_low_abi_unavailable
    (allowDangerFullAccess hasScope isLinux helperExists probeSucceeded : Bool)
    (abi : Nat)
    (policy : Policy)
    (hRestricted : policy ≠ .dfa)
    (hLowAbi : abi < minimumLandlockAbi) :
    prepareLinuxLaunch allowDangerFullAccess hasScope isLinux (some abi) helperExists probeSucceeded policy
      = .error .unavailable := by
  have hNotGe : ¬ minimumLandlockAbi ≤ abi := Nat.not_le_of_gt hLowAbi
  have hUnavail : landlockAvailable isLinux (some abi) helperExists probeSucceeded = false := by
    simp [landlockAvailable, hNotGe]
  exact restricted_policy_without_landlock_unavailable
    allowDangerFullAccess hasScope isLinux (some abi) helperExists probeSucceeded policy hRestricted hUnavail

/-- 性质 2a：`allowDangerFullAccess = false` 时配置层拒绝 `DangerFullAccess`。 -/
theorem config_rejects_danger_full_access_when_disallowed :
    validatePolicyConfig false .dfa = false := rfl

/-- 性质 2b：`allowDangerFullAccess = false` 时策略门拒绝 `DangerFullAccess`。 -/
theorem policy_gate_rejects_danger_full_access_when_disallowed
    (unconfinedExecuted : Bool)
    (policy : Policy)
    (hDisallowed : policy = .dfa) :
    ensurePolicyGate false unconfinedExecuted policy = .error .unavailable := by
  subst hDisallowed
  rfl

/-- 性质 2c：`allowDangerFullAccess = false` 时升级到 `DangerFullAccess` 必然被拒绝。 -/
theorem escalate_rejects_danger_full_access_when_disallowed
    (current : Policy) :
    escalateGuarded false current .dfa = .error .unavailable := by
  simp [escalateGuarded]

/-- 性质 2d：`allowDangerFullAccess = false` 时启动层（含单次 override）请求 `DangerFullAccess` 必然被拒绝。 -/
theorem launch_rejects_danger_full_access_when_disallowed
    (hasScope isLinux : Bool)
    (abi? : Option Nat)
    (helperExists probeSucceeded : Bool) :
    prepareLinuxLaunch false hasScope isLinux abi? helperExists probeSucceeded .dfa
      = .error .unavailable := by
  simp [prepareLinuxLaunch]

/-- 非会话构造合取守卫：即使 `ISandboxState.AllowDangerFullAccess = true`，只要 `policyState` 或 `policyConfig`
    禁止 `DangerFullAccess`，有效开关即为 `false` 并拒绝一切 `DangerFullAccess` 启动。 -/
theorem non_session_conjunction_forbids_dfa
    (stateAllow policyAllow configAllow : Bool)
    (hForbid : stateAllow = false ∨ policyAllow = false ∨ configAllow = false) :
    effectiveAllowDangerFullAccess stateAllow policyAllow configAllow = false := by
  rcases hForbid with h | h | h <;> subst h <;> simp [effectiveAllowDangerFullAccess]

/-- 多步轨迹不变式：当有效 `allowDangerFullAccess = false` 时，从任意非 `dfa` 初始策略出发，
    经过任意长度、任意顺序的升级请求序列 `reqs`，最终策略恒不为 `dfa`（无隔离状态不可达）。 -/
theorem dfa_unreachable_along_escalation_trace
    (reqs : List Policy)
    (start : Policy)
    (hStart : start ≠ .dfa) :
    runEscalationTrace false start reqs ≠ .dfa := by
  induction reqs generalizing start with
  | nil =>
      simpa [runEscalationTrace] using hStart
  | cons req rest ih =>
      simp only [runEscalationTrace]
      apply ih
      cases start <;> cases req <;>
        simp [stepEscalation, escalateGuarded, Policy.rank] at hStart ⊢

/-- 组合完备性：当 `allowDangerFullAccess = false` 时，任何成功启动都必然处于内核 Landlock 隔离之下，
    绝不存在任何透传未隔离（`passthroughUnconfined`）路径。 -/
theorem disallowed_dfa_eliminates_all_unconfined_launches
    (hasScope isLinux : Bool)
    (abi? : Option Nat)
    (helperExists probeSucceeded : Bool)
    (policy : Policy)
    (disp : LaunchDisposition)
    (hOk : prepareLinuxLaunch false hasScope isLinux abi? helperExists probeSucceeded policy = .ok disp) :
    disp = .confinedLandlock ∧ landlockAvailable isLinux abi? helperExists probeSucceeded = true := by
  cases policy with
  | dfa =>
      simp [prepareLinuxLaunch] at hOk
  | ro =>
      cases hAvail : landlockAvailable isLinux abi? helperExists probeSucceeded <;>
        simp [prepareLinuxLaunch, hAvail] at hOk
      exact ⟨hOk.symm, rfl⟩
  | ww =>
      cases hAvail : landlockAvailable isLinux abi? helperExists probeSucceeded <;>
        simp [prepareLinuxLaunch, hAvail] at hOk
      exact ⟨hOk.symm, rfl⟩

/-- 推论：当 `allowDangerFullAccess = false` 且宿主无可用 Landlock（或 ABI < 3）时，
    全部三种策略（`ro`/`ww`/`dfa`）一律失败关闭，无法执行任何命令。 -/
theorem disallowed_dfa_without_landlock_blocks_every_policy
    (hasScope isLinux : Bool)
    (abi? : Option Nat)
    (helperExists probeSucceeded : Bool)
    (policy : Policy)
    (hUnavail : landlockAvailable isLinux abi? helperExists probeSucceeded = false) :
    prepareLinuxLaunch false hasScope isLinux abi? helperExists probeSucceeded policy
      = .error .unavailable := by
  cases policy <;> simp [prepareLinuxLaunch, hUnavail]

/-- 性质 3：探测回执通过当且仅当内嵌 `verifiedCommit` 合法、`provider = Landlock`、`abi ≥ 3`，
    且越界写、非系统根私有路径读与孙进程越界写三项均真实被拒。 -/
theorem probe_passed_iff
    (verifiedCommitValid : Bool)
    (provider : ProbeProvider)
    (abi? : Option Nat)
    (fsDenied readDenied shellDenied : Bool) :
    evaluateProbePassed verifiedCommitValid provider abi? fsDenied readDenied shellDenied = true ↔
      verifiedCommitValid = true ∧
      provider = .landlock ∧
      (∃ abi, abi? = some abi ∧ minimumLandlockAbi ≤ abi) ∧
      fsDenied = true ∧
      readDenied = true ∧
      shellDenied = true := by
  cases verifiedCommitValid <;> cases provider <;> cases abi? <;>
    cases fsDenied <;> cases readDenied <;> cases shellDenied <;>
    simp [evaluateProbePassed, minimumLandlockAbi]
  exact decide_eq_true_iff

/-- 内嵌 `verifiedCommit` 未知或缺失时（`verifiedCommitValid = false`），即使内核隔离检查全部通过，
    探针也必然判 `passed = false`（杜绝未绑定版本回执放行生产预检）。 -/
theorem unknown_commit_never_passes_probe
    (provider : ProbeProvider)
    (abi? : Option Nat)
    (fsDenied readDenied shellDenied : Bool) :
    evaluateProbePassed false provider abi? fsDenied readDenied shellDenied = false := by
  simp [evaluateProbePassed]

/-- 私有路径读未被拒绝（如误用全盘 `--ro /` 导致 `readDenied = false`）时，探针必然判未通过。 -/
theorem missing_read_denial_never_passes_probe
    (verifiedCommitValid : Bool)
    (provider : ProbeProvider)
    (abi? : Option Nat)
    (fsDenied shellDenied : Bool) :
    evaluateProbePassed verifiedCommitValid provider abi? fsDenied false shellDenied = false := by
  cases verifiedCommitValid <;> cases provider <;> cases abi? <;> cases fsDenied <;> cases shellDenied <;>
    simp [evaluateProbePassed]

/-- 探测推论：ABI < 3 时即使其它布尔位为真，探针也绝不判通过。 -/
theorem probe_never_passes_below_abi3
    (verifiedCommitValid : Bool)
    (provider : ProbeProvider)
    (abi : Nat)
    (fsDenied readDenied shellDenied : Bool)
    (hLow : abi < minimumLandlockAbi) :
    evaluateProbePassed verifiedCommitValid provider (some abi) fsDenied readDenied shellDenied = false := by
  have hNotGe : ¬ minimumLandlockAbi ≤ abi := Nat.not_le_of_gt hLow
  cases verifiedCommitValid <;> cases provider <;> simp [evaluateProbePassed, hNotGe]

/-- 诚实网络能力报告性质 A：ABI 3 仅管文件系统，`tcpConfined` 必为 `false`。 -/
theorem abi3_does_not_claim_tcp_denial (denyNet : Bool) :
    (evaluateLandlockCapabilities denyNet (some 3)).tcpConfined = false := by
  cases denyNet <;> decide

/-- 诚实网络能力报告性质 B：`denyNet = true ∧ abi ≥ 4` 时，`tcpConfined = true`；`abi ≥ 6` 时同时激活 `ipcScoped = true`。 -/
theorem abi4_and_abi6_enforce_tcp_and_ipc_tiers (abi : Nat) (hGe4 : networkTcpMinimumAbi ≤ abi) :
    (evaluateLandlockCapabilities true (some abi)).tcpConfined = true ∧
    ((ipcScopeMinimumAbi ≤ abi) → (evaluateLandlockCapabilities true (some abi)).ipcScoped = true) := by
  have hNotLt3 : ¬ abi < minimumLandlockAbi := by
    unfold minimumLandlockAbi networkTcpMinimumAbi at *
    omega
  simp [evaluateLandlockCapabilities, hNotLt3, hGe4]

/-- 诚实网络能力报告性质 C：对任意内核 ABI（含 v4/v5/v6），因 Landlock 不管制 UDP 套接字，
    `fullNetworkConfined`（回执字段 `networkConfined`）恒为 `false`，绝不夸大隔离边界。 -/
theorem probe_never_overclaims_full_network_confinement (denyNet : Bool) (abi? : Option Nat) :
    (evaluateLandlockCapabilities denyNet abi?).fullNetworkConfined = false := by
  cases abi? with
  | none => rfl
  | some abi =>
      by_cases h : abi < minimumLandlockAbi <;> simp [evaluateLandlockCapabilities, h]

end LongeFormal.Sandbox.LandlockConfinement
