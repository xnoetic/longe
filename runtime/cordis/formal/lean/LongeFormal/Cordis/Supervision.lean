/-!
# Cordis.Supervision 生命周期监督 — 形式化模型

## 对应 C# 源
- `src/Cordis.Supervision/LifecycleSupervisorPlugin.cs`
  - `Supervisor`：`Snapshot` (335-350)、`Subscribe` (352-380)、`MarkPending`
    (382-388)、`RecoverFiber` (390-396)、`RecoverScope` (398-412)、
    `RecoverService`/`ResolveConditionsLocked` (416-439)、`Record` (441-568)、
    `ApplyCurrentHealthLocked` (570-626)、`Dispose` (636-656)；
  - `DeliveryTarget`：`Offer` (76-102)、`Start` (104-107)、`Dispose` (109-134)、
    `RunAsync` (136-170)、`BeginNext` (172-209)、`StopAfterTimeout` (225-235)；
  - 接线 `ApplyAsync` (671-782) 的五个 listener：`internal/error`、
    `dispose`、`cordis/fiber-status`、`service`/`service/started`、
    `cordis/composition-update`；
  - `RecordError` (784-823)、`RecordFiberFailure` (825-844)、
    `RecoverabilityOf`/`ActionOf` (846-860)、`Classify` (862-877)、
    `LegacyCorrelation` (879-899)、`SummaryOf` (901-909)、
    `ContainsCleanupIntegrityFailure` (911-918)。
- `src/Cordis.Supervision/LifecycleHealth.cs`：severity/health 词汇与
  `LifecycleIncident` 形状。
- 上游发射点（决定取值域）：`src/Cordis/PluginHandle.cs`（activation 用
  `fiber:{id}@{gen}`，restart alarm 用 `plugin-restart:{id}@{gen}:{guid}`，
  dispose 用共享 `_disposalCorrelation`）、`src/Cordis/Registry.cs`
  （reconcile alarm `fiber:` correlation、`service` 事件携带契约 `Type`、
  `ServiceRegistration.AlarmCorrelation`）、`src/Cordis/Service.cs`
  （`service/start` 失败 correlation kind=Service、`service/started` 携带
  具体实现类型名）、`src/Cordis/EffectScope.cs`（scope-dispose correlation
  kind=Scope）、`src/Cordis.Scripting/DynamicPackageRegistry.cs`
  （kind=Package）、`src/Cordis.Hmr/HotReloadWatcher.cs`（kind=Artifact）、
  `src/Cordis/Loop.cs`（kind=Scope）、`src/Cordis/LifecycleAlarm.cs`
  （kind=Runtime）。

## 建模假设
- `lock (_gate)` 是线性化点：锁内整段为一个原子 step。并发交错不在本文件
  展开成并发机——每条结论要么是全事件归纳的不变性定理，要么是具体脚本
  （事件序列）的 `decide` 反例。
- `LifecycleIncident` 只保留与本模型相关的字段（seq/severity/identity/
  correlationId）；source/summary/timestamp/recoverability/requiredAction
  不进入健康与去重语义。
- `conditionId` 按 C# 的 `"{kind}:{identity}@{generation}"` 字面拼接成
  `String`；`RecoverService` 的 `StartsWith(prefix, Ordinal)` 用字符串前缀
  判定 `strStarts` 建模（区分大小写天然满足 Ordinal）。
- `LifecycleCorrelation.Generation` 是 long，模型用 Nat（语义只做等值比较）。
- `Composition` kind 的 `Guid.TryParseExact(identity,"N")` 用 "恰好 32 位
  十六进制字符"判定 `isHexN`。
- 容量常数照抄：history 100、correlation 256、condition 256、
  DeliveryTarget 队列 64。callback 超时（1s）与进程级同步名额（16）不建模
  时间/计数本身，只建模其结果："超时/名额耗尽 → 该 target 永久摘除"。
- legacy 路径（无 `LifecycleCorrelation` 的 internal/error 调用）的
  incidentId 按 exception 实例新鲜分配（`ConditionalWeakTable`），模型中
  由调用方传入 `legacyId`；同一实例重复上报同 id（去重）。

## 抽象掉的内容
- sink/订阅者 callback 体（不透明；可观察语义归约成 `delivered` 序列）。
- `Subscription.Attach`/`DetachFrom*` 的 Interlocked 细节、worker task 的
  调度、`LifecycleFallback` channel 与 stderr、GC 可回收性断言。
- `MarkPending`/`RecoverFiber`/`RecoverScope`/`RecoverService` 在
  `_disposed` 之后仍改状态（C# 不检查）——模型照抄，因为此时 `Record`
  已经短路、投递已无意义，差异不可观察。

## 核心一般性质（含 #979 有界队列与监督历史不变量）
- `faulted_is_sticky`、`delivered_grows`、`target_detached_is_terminal`；
- `TargetInv` 与 `offer_preserves_targetInv`、`beginNext_preserves_targetInv`、
  `finish_preserves_targetInv`、`dispose_preserves_targetInv`：`DeliveryTarget`
  待投递队列容量有界（`≤ TARGET_CAP`）且终态摘除后不再收信/积压；
- `SupBounded` 与 `apply_preserves_supBounded`：`Supervisor` 的 `history`、
  `correlationOrder`、`conditionOrder` 在任意事件步下均保持各自容量上限。
-/

namespace LongeFormal.Cordis.Supervision

-- ---------------------------------------------------------------------------
-- 词汇表（LifecycleHealth.cs:4-42）
-- ---------------------------------------------------------------------------

/-- `LifecycleSeverity`：`Recoverable < Degraded < Faulted`（枚举序参与
    `severity <= existing.Severity` 去重判定，必须保序）。 -/
inductive Severity where
  | recoverable | degraded | faulted
  deriving DecidableEq, Repr

/-- `LifecycleHealthState`。 -/
inductive Health where
  | healthy | degraded | faulted
  deriving DecidableEq, Repr

def Severity.rank : Severity → Nat
  | .recoverable => 0
  | .degraded    => 1
  | .faulted     => 2

/-- `LifecycleIdentityKind`（LifecycleEvents.cs:4-35）。 -/
inductive IdentityKind where
  | runtime | startup | fiber | scope | service | serviceRegistration
  | observer | composition | pkg | artifact
  deriving DecidableEq, Repr

/-- `$"{correlation.IdentityKind}"` 插值得到的枚举名——conditionId 的前半段
    与 `RecoverService` 前缀都以它为锚。 -/
def IdentityKind.label : IdentityKind → String
  | .runtime => "Runtime"           | .startup => "Startup"
  | .fiber => "Fiber"               | .scope => "Scope"
  | .service => "Service"           | .serviceRegistration => "ServiceRegistration"
  | .observer => "Observer"         | .composition => "Composition"
  | .pkg => "Package"               | .artifact => "Artifact"

/-- `LifecycleOperationKind`（LifecycleEvents.cs:38-69）。 -/
inductive OperationKind where
  | observer | startup | activation | restart | dispose | cleanup
  | serviceStart | rollback | hotReload | artifactRetention
  deriving DecidableEq, Repr

-- ---------------------------------------------------------------------------
-- 异常形状与 `Classify`（行 862-918）
-- ---------------------------------------------------------------------------

/-- C# 异常的形状抽象：`PluginApplyException.CleanupFailed` 只在**顶层**看
    （`RecordFiberFailure` 的判定）；`AggregateException.InnerExceptions` 递归
    （`ContainsCleanupIntegrityFailure`）；普通 `InnerException` 链不递归。 -/
inductive FailureShape where
  | plain
  | pluginApply (cleanupFailed : Bool)
  | wrapped (inner : FailureShape)        -- 非 AggregateException 包装
  | aggregate (inners : List FailureShape)
  deriving Repr

/-- 顶层异常是否 `PluginApplyException{CleanupFailed=true}`——
    `RecordFiberFailure` 只看顶层（行 825-844），不递归包装链。 -/
def FailureShape.topCleanupFailed : FailureShape → Bool
  | .pluginApply cf => cf
  | _ => false

mutual
/-- `ContainsCleanupIntegrityFailure`（修复后）：顶层 `PluginApplyException`
    看 `CleanupFailed`；`AggregateException` 递归 `Flatten().InnerExceptions`；
    普通 `InnerException` 链同样递归（与 `DynamicPackageRegistry`
    `HasCleanupIntegrityLoss` 对齐）。 -/
def ccif : FailureShape → Bool
  | .plain => false
  | .pluginApply cf => cf
  | .wrapped inner => ccif inner
  | .aggregate inners => ccifAny inners
def ccifAny : List FailureShape → Bool
  | [] => false
  | f :: rest => ccif f || ccifAny rest
end

/-- `Classify`（行 862-877）：Startup/Dispose/Cleanup/Rollback/
    ArtifactRetention → Faulted；Activation/Restart 仅在含 cleanup-integrity
    失败时 → Faulted；HotReload → Recoverable；其余 → Degraded。 -/
def classify (op : OperationKind) (f : FailureShape) : Severity :=
  match op with
  | .startup | .dispose | .cleanup | .rollback | .artifactRetention => .faulted
  | .activation | .restart => if ccif f then .faulted else .degraded
  | .hotReload => .recoverable
  | _ => .degraded

-- ---------------------------------------------------------------------------
-- 字符串判定（Ordinal）
-- ---------------------------------------------------------------------------

/-- `StartsWith(pre, StringComparison.Ordinal)`：取前 `pre.length` 个字符比较。 -/
def strStarts (s pre : String) : Bool :=
  s.toList.take pre.toList.length == pre.toList

/-- `Contains(sub, StringComparison.Ordinal)` 的模型：非空子串按字符序列
    逐位查找（纯 Bool，可在 kernel 中求值）。 -/
def containsSub (s sub : String) : Bool :=
  let need := sub.toList
  let rec go (l : List Char) : Bool :=
    match l with
    | [] => false
    | c :: rest => ((c :: rest).take need.length == need) || go rest
  if need.isEmpty then false else go s.toList

/-- `Contains(sub, StringComparison.OrdinalIgnoreCase)` 的模型：
    先把 `s` 逐字符小写化再做子串匹配（`sub` 调用方已小写）。 -/
def containsSubIgnoreCase (s sub : String) : Bool :=
  containsSub (String.ofList (s.toList.map Char.toLower)) sub

/-- `LegacyCorrelation` 的 operation 推断：前缀判定 **Ordinal 区分大小写**；
    `dispose` 是任意位置子串匹配且**不区分大小写**（修复后）。 -/
def legacyOperation (source : String) : OperationKind :=
  if strStarts source "cordis/startup" then .startup
  else if strStarts source "cordis/plugin-activation" then .activation
  else if strStarts source "cordis/plugin-restart" then .restart
  else if containsSubIgnoreCase source "dispose" then .dispose
  else if strStarts source "service/start" then .serviceStart
  else .observer

-- ---------------------------------------------------------------------------
-- Correlation → IncidentIdentity → conditionId（行 784-823）
-- ---------------------------------------------------------------------------

/-- `LifecycleCorrelation`（LifecycleEvents.cs:77-134）。 -/
structure Correlation where
  incidentId : String
  kind : IdentityKind
  identity : String
  generation : Nat
  operation : OperationKind
  packageId : Option String := none
  packageGeneration : Option Nat := none
  artifactId : Option String := none
  artifactGeneration : Option Nat := none
  deriving Repr

/-- `Guid.TryParseExact(identity, "N")`：恰好 32 个十六进制字符。 -/
def isHexN (s : String) : Bool :=
  s.toList.length == 32 && s.toList.all (fun c =>
    decide (('0' ≤ c ∧ c ≤ '9') ∨ ('a' ≤ c ∧ c ≤ 'f') ∨ ('A' ≤ c ∧ c ≤ 'F')))

/-- `IncidentIdentity`（行 298-307）+ `RecordError` 的 kind→identity 映射
    （行 792-812）。注意：**只有** Fiber / Service / ServiceRegistration /
    Composition 四种 kind 在 switch 里有分支，其余 kind（Scope、Runtime、
    Startup、Package、Artifact）落到 `_` → 空 identity——`serviceGeneration`
    尤其只为 Service/ServiceRegistration 填值。 -/
structure Identity where
  fiberId : Option String := none
  fiberGeneration : Option Nat := none
  serviceId : Option String := none
  serviceGeneration : Option Nat := none
  updateId : Option String := none
  packageId : Option String := none
  packageGeneration : Option Nat := none
  artifactId : Option String := none
  artifactGeneration : Option Nat := none
  deriving DecidableEq, Repr

/-- `RecordError` 的 switch（行 792-805）+ `identity with { Package*/Artifact* }`
    （行 806-812）。 -/
def identityOf (c : Correlation) : Identity :=
  let base : Identity := match c.kind with
    | .fiber => { fiberId := some c.identity, fiberGeneration := some c.generation }
    | .service | .serviceRegistration =>
        { serviceId := some c.identity, serviceGeneration := some c.generation }
    | .composition => if isHexN c.identity then { updateId := some c.identity } else {}
    | _ => {}
  { base with
    packageId := c.packageId, packageGeneration := c.packageGeneration,
    artifactId := c.artifactId, artifactGeneration := c.artifactGeneration }

/-- conditionId（修复后）：legacy、Observer 或无 owner 恢复缝的 kind 一律
    `null`；只有 Service/ServiceRegistration 生成
    `"{kind}:{identity}@{generation}"`——其余 kind（Package、Artifact、
    Scope、Runtime、Startup、Composition）没有任何恢复入口，挂粘滞条件
    即单向棘轮，修复后只记 incident 不进 `_degradedConditions`。 -/
def conditionIdOf (isLegacy : Bool) (c : Correlation) : Option String :=
  if isLegacy || c.operation == .observer then none
  else match c.kind with
    | .service | .serviceRegistration => some s!"{c.kind.label}:{c.identity}@{c.generation}"
    | _ => none

-- ---------------------------------------------------------------------------
-- Supervisor 状态（行 311-330）与容量常数（行 311-313）
-- ---------------------------------------------------------------------------

def HISTORY_CAP : Nat := 100
def CORR_CAP : Nat := 256
def COND_CAP : Nat := 256

/-- `LifecycleIncident` 的相关字段（行 49-104 中健康/去重可见的部分）。 -/
structure Incident where
  seq : Nat
  severity : Severity
  correlationId : String
  fiberId : Option String := none
  fiberGeneration : Option Nat := none
  serviceId : Option String := none
  serviceGeneration : Option Nat := none
  updateId : Option String := none
  deriving DecidableEq, Repr

/-- 锁内共享状态。`delivered` 是本模型的观察缝：`Record` 对每个
    `DeliveryTarget` 的 `Offer` 在锁内按序发生，所有 target 的入队顺序一致，
    用"已投递 seq 流"表示（升级重投递会重复同 seq）。 -/
structure Sup where
  faulted : Bool := false
  degradedFibers : List String := []
  degradedConditions : List String := []
  conditionOrder : List (String × Option Nat) := []
  scopeMap : List (Nat × List String) := []
  history : List Incident := []
  correlations : List (String × Incident) := []
  correlationOrder : List String := []
  delivered : List Nat := []
  seq : Nat := 0
  disposed : Bool := false
  deriving Repr

def addUnique (xs : List String) (x : String) : List String :=
  if xs.contains x then xs else xs ++ [x]

def rmStr (xs : List String) (x : String) : List String := xs.filter (· != x)

def scopeMapAdd (m : List (Nat × List String)) (scope : Nat) (c : String)
    : List (Nat × List String) :=
  match m.find? (·.1 == scope) with
  | some _ => m.map (fun p => if p.1 == scope then (p.1, addUnique p.2 c) else p)
  | none => m ++ [(scope, [c])]

/-- 条件淘汰的一步（行 613-624）：弹队首 `(id, scope)`；`Remove(id)` 为真才
    继续清 `scopeMap[scope]` 中的 `id`，清空才删 scope 条目。
    忠实点：`Remove(id)` 为假（幽灵条目）时什么都不做，slot 白占。 -/
def evictCondOne (conds : List String) (order : List (String × Option Nat))
    (m : List (Nat × List String))
    : List String × List (String × Option Nat) × List (Nat × List String) :=
  match order with
  | [] => (conds, order, m)
  | (eid, esc) :: rest =>
    let removed := conds.contains eid
    let conds' := if removed then rmStr conds eid else conds
    let m' := if removed then
      match esc with
      | none => m
      | some es =>
        match m.find? (·.1 == es) with
        | none => m
        | some (_, set) =>
          let set' := rmStr set eid
          if !(set' == set) && set'.isEmpty then m.filter (·.1 != es)
          else m.map (fun p => if p.1 == es then (es, set') else p)
    else m
    (conds', rest, m')

/-- `while (_conditionOrder.Count > ConditionCapacity) Dequeue()`：
    每步严格缩短 order，至多 `order.length` 步。 -/
def evictConditions (conds : List String) (order : List (String × Option Nat))
    (m : List (Nat × List String))
    : List String × List (String × Option Nat) × List (Nat × List String) :=
  let rec loop (fuel : Nat) (cs os ms) :=
    match fuel with
    | 0 => (cs, os, ms)
    | n + 1 =>
      if os.length > COND_CAP then
        let (cs', os', ms') := evictCondOne cs os ms
        loop n cs' os' ms'
      else (cs, os, ms)
  loop (order.length + 1) conds order m

/-- `while (_correlationOrder.Count > CorrelationCapacity)
    _correlations.Remove(Dequeue())`（行 524-527）。 -/
def evictCorrelations (corr : List (String × Incident)) (order : List String)
    : List (String × Incident) × List String :=
  let rec loop (fuel : Nat) (cs os) :=
    match fuel with
    | 0 => (cs, os)
    | n + 1 =>
      if os.length > CORR_CAP then
        match os with
        | [] => (cs, os)
        | c :: rest => loop n (cs.filter (·.1 != c)) rest
      else (cs, os)
  loop (order.length + 1) corr order

/-- `ApplyCurrentHealthLocked`（行 570-626）。忠实点：
    - `fiberId` 非空直接短路，`conditionId` 被**无视**（fiber 的
      `"fiber:{id}"` conditionId 是死参数）；
    - 条件仅在 `_degradedConditions.Add` 返回真时入队 + 登记 scopeMap；
    - scopeMap 只认 `identity.ServiceGeneration`——即只有 Service/
      ServiceRegistration kind 的条件有 owner-scope 映射。 -/
def Sup.applyHealth (s : Sup) (sev : Severity) (fiberId : Option String)
    (condId : Option String) (serviceGen : Option Nat) : Sup :=
  if sev == .faulted then { s with faulted := true }
  else if sev != .degraded then s
  else match fiberId with
  | some f => { s with degradedFibers := addUnique s.degradedFibers f }
  | none => match condId with
    | none => s
    | some c =>
      if s.degradedConditions.contains c then s
      else
        let m' := match serviceGen with
          | some sg => scopeMapAdd s.scopeMap sg c
          | none => s.scopeMap
        let order' := s.conditionOrder ++ [(c, serviceGen)]
        let (cs', os', ms') := evictConditions (s.degradedConditions ++ [c]) order' m'
        { s with degradedConditions := cs', conditionOrder := os', scopeMap := ms' }

/-- `Record`（修复后）。忠实点：
    - `_disposed` 之后直接 return；
    - 同 correlationId 且新严重度 ≤ 旧 → 只 `ApplyCurrentHealthLocked`，
      **不投递**（去重吞并）；
    - 新严重度 > 旧且原条目仍在 history → 以**原 seq** 就地替换并
      重新投递同 seq（in-place 升级的既定重投递语义）；
    - 新严重度 > 旧且原条目已被 history 容量淘汰 → **按同一
      correlationId 的新事故重登记**：取新 seq 追加（history 保持
      seq 有序、delivered 单调、快照找得到致因条目）。 -/
def Sup.record (s : Sup) (sev : Severity) (corrId : String) (id : Identity)
    (condId : Option String) : Sup :=
  if s.disposed then s
  else match s.correlations.find? (·.1 == corrId) with
  | some (_, existing) =>
    if sev.rank ≤ existing.severity.rank then
      s.applyHealth sev id.fiberId condId id.serviceGeneration
    else
      let upgraded : Incident :=
        { existing with
          severity := sev,
          fiberId := id.fiberId.or existing.fiberId,
          fiberGeneration := id.fiberGeneration.or existing.fiberGeneration,
          serviceId := id.serviceId.or existing.serviceId,
          serviceGeneration := id.serviceGeneration.or existing.serviceGeneration,
          updateId := id.updateId.or existing.updateId }
      if s.history.any (·.seq == existing.seq) then
        let s1 := { s with
          history := s.history.map (fun (i : Incident) =>
            if i.seq == existing.seq then upgraded else i),
          correlations := s.correlations.map
            (fun (p : String × Incident) =>
              if p.1 == corrId then (corrId, upgraded) else p),
          delivered := s.delivered ++ [existing.seq] }
        s1.applyHealth sev id.fiberId condId id.serviceGeneration
      else
        let reRegistered : Incident := { upgraded with seq := s.seq + 1 }
        let hist := s.history ++ [reRegistered]
        let hist' := hist.drop (hist.length - HISTORY_CAP)
        let s1 := { s with
          seq := s.seq + 1, history := hist',
          correlations := s.correlations.map
            (fun (p : String × Incident) =>
              if p.1 == corrId then (corrId, reRegistered) else p),
          delivered := s.delivered ++ [reRegistered.seq] }
        s1.applyHealth sev id.fiberId condId id.serviceGeneration
  | none =>
    let inc : Incident :=
      { seq := s.seq + 1, severity := sev, correlationId := corrId,
        fiberId := id.fiberId, fiberGeneration := id.fiberGeneration,
        serviceId := id.serviceId, serviceGeneration := id.serviceGeneration,
        updateId := id.updateId }
    let hist := s.history ++ [inc]
    let hist' := hist.drop (hist.length - HISTORY_CAP)
    let corr := s.correlations ++ [(corrId, inc)]
    let order := s.correlationOrder ++ [corrId]
    let (corr', order') := evictCorrelations corr order
    let s1 := { s with
      seq := s.seq + 1, history := hist', correlations := corr',
      correlationOrder := order', delivered := s.delivered ++ [inc.seq] }
    s1.applyHealth sev id.fiberId condId id.serviceGeneration

-- ---------------------------------------------------------------------------
-- 恢复路径（行 382-439、628-656）
-- ---------------------------------------------------------------------------

/-- `MarkPending`（行 382-388；不检查 `_disposed`）。 -/
def Sup.markPending (s : Sup) (fiberId : String) : Sup :=
  { s with degradedFibers := addUnique s.degradedFibers fiberId }

/-- `RecoverFiber`（行 390-396）。 -/
def Sup.recoverFiber (s : Sup) (fiberId : String) : Sup :=
  { s with degradedFibers := rmStr s.degradedFibers fiberId }

/-- `RecoverScope`（修复后）：清 **scopeMap[scopeId]** 登记过的条件，
    并把该 scope 的 `_conditionOrder` 条目一并摘除——死条目出队会
    误删同 conditionId 的重报活登记（幽灵淘汰）。 -/
def Sup.recoverScope (s : Sup) (scope : Nat) : Sup :=
  match s.scopeMap.find? (·.1 == scope) with
  | none => s
  | some (_, conds) =>
    { s with
      degradedConditions := s.degradedConditions.filter (fun c => !conds.contains c),
      scopeMap := s.scopeMap.filter (·.1 != scope),
      conditionOrder := s.conditionOrder.filter (·.2 != some scope) }

/-- `RecoverService`（修复后）：前缀匹配 `Service:{name}#` /
    `ServiceRegistration:{name}#`，清 `_degradedConditions` 并把回收条件
    的 `_conditionOrder` 条目一并摘除（同幽灵淘汰修复）。 -/
def Sup.recoverService (s : Sup) (name : String) : Sup :=
  let pfx1 := "Service:" ++ name ++ "#"
  let pfx2 := "ServiceRegistration:" ++ name ++ "#"
  let resolved := s.degradedConditions.filter
    (fun c => strStarts c pfx1 || strStarts c pfx2)
  { s with
    degradedConditions := s.degradedConditions.filter
      (fun c => !strStarts c pfx1 && !strStarts c pfx2),
    conditionOrder := s.conditionOrder.filter (fun e => !resolved.contains e.1) }

/-- `Dispose`（行 636-656）：只影响 `Record` 的早期返回；snapshot 仍可读。 -/
def Sup.dispose (s : Sup) : Sup := { s with disposed := true }

-- ---------------------------------------------------------------------------
-- 五个 listener（行 677-779）
-- ---------------------------------------------------------------------------

/-- `internal/error` listener + `RecordError`（行 677-704、784-823）。
    `corr = none` 走 legacy 路径：`LegacyCorrelation`（行 879-899）。 -/
def Sup.recordError (s : Sup) (f : FailureShape) (source : String)
    (corr : Option Correlation) (legacyId : String := "legacy") : Sup :=
  let c := corr.getD
    { incidentId := legacyId, kind := .observer, identity := source,
      generation := 0, operation := legacyOperation source }
  s.record (classify c.operation f) c.incidentId (identityOf c)
    (conditionIdOf corr.isNone c)

/-- `RecordFiberFailure`（行 825-844）：`disposed` 或顶层
    `PluginApplyException { CleanupFailed = true }` → Faulted，否则 Degraded；
    correlationId 取 `fact.Correlation?.IncidentId ?? "fiber:{id}@{gen}"`；
    conditionId `"fiber:{id}"`（因 fiberId 非空而被 applyHealth 无视）。 -/
def Sup.recordFiberFailure (s : Sup) (fiberId : String) (gen : Nat)
    (failure : Option FailureShape) (factCorr : Option String) (disp : Bool) : Sup :=
  let sev :=
    if disp || (failure.map FailureShape.topCleanupFailed) == some true
    then .faulted else .degraded
  s.record sev (factCorr.getD s!"fiber:{fiberId}@{gen}")
    { fiberId := some fiberId, fiberGeneration := some gen }
    (some s!"fiber:{fiberId}")

/-- `FiberPhase`（FiberStatus.cs:4-23）与 fiber-status listener（行 718-738）。 -/
inductive FiberPhase where
  | pending | loading | active | failed | unloading | disposed
  deriving DecidableEq, Repr

def Sup.fiberFact (s : Sup) (phase : FiberPhase) (fiberId : String) (gen : Nat)
    (failure : Option FailureShape) (factCorr : Option String := none) : Sup :=
  match phase with
  | .pending => s.markPending fiberId
  | .failed => s.recordFiberFailure fiberId gen failure factCorr false
  | .active => if gen > 0 then s.recoverFiber fiberId else s
  | .disposed =>
    match failure with
    | none => s.recoverFiber fiberId
    | some _ => s.recordFiberFailure fiberId gen failure factCorr true
  | _ => s

/-- `CompositionUpdatePhase`（CompositionUpdateFacts.cs:4-41）。 -/
inductive CompPhase where
  | started | retained | mounted | completed | rollingBack | rolledBack
  | rollbackFailed | conflict | rejected | aborted | cleanupIntegrityFailed
  deriving DecidableEq, Repr

/-- composition-update listener（行 756-779）：RollbackFailed /
    CleanupIntegrityFailed → Faulted；RolledBack → Recoverable；其余相位
    不产生事故。correlationId = `updateId.ToString("N")`。 -/
def Sup.compositionFact (s : Sup) (updateId : String) (phase : CompPhase) : Sup :=
  match phase with
  | .rollbackFailed | .cleanupIntegrityFailed =>
    s.record .faulted updateId { updateId := some updateId }
      (some s!"composition:{updateId}")
  | .rolledBack =>
    s.record .recoverable updateId { updateId := some updateId }
      (some s!"composition:{updateId}")
  | _ => s

/-- `dispose` listener（行 706-716）：`args[0] is Context` →
    `RecoverScope(disposedContext.Scope.ScopeId)`。 -/
def Sup.scopeDisposeEvent (s : Sup) (scope : Nat) : Sup := s.recoverScope scope

/-- `Snapshot`（行 335-350）。 -/
def Sup.health (s : Sup) : Health :=
  if s.faulted then .faulted
  else if s.degradedFibers.isEmpty && s.degradedConditions.isEmpty then .healthy
  else .degraded

-- ---------------------------------------------------------------------------
-- 事件序列与全事件归纳
-- ---------------------------------------------------------------------------

/-- 锁外事件汇总：任意交错归约为按任意顺序应用 `Ev`。 -/
inductive Ev where
  | recordError (f : FailureShape) (source : String) (corr : Option Correlation) (legacyId : String)
  | fiberFact (phase : FiberPhase) (fiberId : String) (gen : Nat)
      (failure : Option FailureShape) (factCorr : Option String)
  | serviceRecover (name : String)
  | scopeDispose (scope : Nat)
  | record (sev : Severity) (corrId : String) (id : Identity) (condId : Option String)
  | markPending (fiberId : String)
  | recoverFiber (fiberId : String)
  | compositionFact (updateId : String) (phase : CompPhase)
  | dispose
  deriving Repr

def Sup.apply (s : Sup) : Ev → Sup
  | .recordError f src c lid => s.recordError f src c lid
  | .fiberFact ph f g fl fc => s.fiberFact ph f g fl fc
  | .serviceRecover n => s.recoverService n
  | .scopeDispose sc => s.recoverScope sc
  | .record sev c id cid => s.record sev c id cid
  | .markPending f => s.markPending f
  | .recoverFiber f => s.recoverFiber f
  | .compositionFact u p => s.compositionFact u p
  | .dispose => s.dispose

def Sup.run (evs : List Ev) (s : Sup := {}) : Sup := evs.foldl Sup.apply s

-- ---------------------------------------------------------------------------
-- 不变性定理
-- ---------------------------------------------------------------------------

/-- `applyHealth` 不会把 `faulted` 洗回去（Faulted sticky，行 576-579）。 -/
theorem applyHealth_preserves_faulted (s : Sup) (sev : Severity)
    (fid : Option String) (cid : Option String) (sg : Option Nat) :
    s.faulted → (s.applyHealth sev fid cid sg).faulted := by
  intro h
  unfold Sup.applyHealth
  cases sev
  · simpa using h
  · simp
    cases fid
    · cases cid
      · simpa using h
      · rename_i c
        simp
        by_cases hc : c ∈ s.degradedConditions
        · simpa [hc] using h
        · simpa [hc] using h
    · simpa using h
  · simp

theorem record_preserves_faulted (s : Sup) (sev : Severity) (corrId : String)
    (id : Identity) (cid : Option String) :
    s.faulted → (s.record sev corrId id cid).faulted := by
  intro h
  unfold Sup.record
  by_cases hd : s.disposed = true
  · simpa [hd] using h
  · simp only [Bool.not_eq_true] at hd
    cases hf : s.correlations.find? (·.1 == corrId) with
    | none =>
      simp only [hd, hf]
      exact applyHealth_preserves_faulted _ _ _ _ _ h
    | some p =>
      cases p with
      | mk _c ex =>
        simp only [hd, hf]
        by_cases hle : sev.rank ≤ ex.severity.rank
        · simp [hle]; exact applyHealth_preserves_faulted _ _ _ _ _ h
        · simp only [hle, ↓reduceIte]
          cases hany : (s.history.any (·.seq == ex.seq))
          · simp [hany]; exact applyHealth_preserves_faulted _ _ _ _ _ h
          · simp [hany]; exact applyHealth_preserves_faulted _ _ _ _ _ h

theorem recordFiberFailure_preserves_faulted (s : Sup) (f : String) (g : Nat)
    (fl : Option FailureShape) (fc : Option String) (disp : Bool) :
    s.faulted → (s.recordFiberFailure f g fl fc disp).faulted :=
  record_preserves_faulted _ _ _ _ _

theorem recordError_preserves_faulted (s : Sup) (f : FailureShape)
    (src : String) (c : Option Correlation) (lid : String) :
    s.faulted → (s.recordError f src c lid).faulted :=
  record_preserves_faulted _ _ _ _ _

theorem apply_preserves_faulted (s : Sup) (e : Ev) :
    s.faulted → (s.apply e).faulted := by
  intro h
  cases e
  case recordError f src c lid => exact recordError_preserves_faulted _ _ _ _ _ h
  case fiberFact ph f g fl fc =>
    cases ph
    · exact h
    · exact h
    · simp only [Sup.apply, Sup.fiberFact]
      split <;> exact h
    · exact record_preserves_faulted _ _ _ _ _ h
    · exact h
    · cases fl
      · exact h
      · exact record_preserves_faulted _ _ _ _ _ h
  case serviceRecover n => exact h
  case scopeDispose sc =>
    simp only [Sup.apply]
    unfold Sup.recoverScope
    split <;> (try split) <;> exact h
  case record sev c id cid => exact record_preserves_faulted _ _ _ _ _ h
  case markPending f => exact h
  case recoverFiber f => exact h
  case compositionFact u p =>
    cases p <;> first | exact h | exact record_preserves_faulted _ _ _ _ _ h
  case dispose => exact h

/-- **Faulted sticky**：任何事件序列之后 faulted 不回退（文档
    "sticky until rebuild" 与本模型一致）。 -/
theorem faulted_is_sticky (evs : List Ev) (s : Sup) :
    s.faulted → (Sup.run evs s).faulted := by
  induction evs generalizing s with
  | nil => exact id
  | cons e evs ih => exact fun h => ih _ (apply_preserves_faulted s e h)

/-- `applyHealth` 不碰 `delivered`。 -/
theorem applyHealth_delivered (s : Sup) (sev : Severity)
    (fid : Option String) (cid : Option String) (sg : Option Nat) :
    (s.applyHealth sev fid cid sg).delivered = s.delivered := by
  unfold Sup.applyHealth
  cases sev
  · simp
  · simp
    cases fid
    · cases cid
      · simp
      · rename_i c
        simp
        by_cases hc : c ∈ s.degradedConditions <;> simp [hc]
    · simp
  · simp

/-- `Record` 的 `delivered`：fresh 追加新 seq；in-place upgrade 追加旧
    seq；被淘汰的升级以新 seq 重登记；demoted/disposed 不变。 -/
theorem record_delivered (s : Sup) (sev : Severity) (corrId : String)
    (id : Identity) (cid : Option String) :
    ∃ extra, (s.record sev corrId id cid).delivered = s.delivered ++ extra := by
  unfold Sup.record
  by_cases hd : s.disposed = true
  · exact ⟨[], by simp [hd]⟩
  · simp only [Bool.not_eq_true] at hd
    cases hf : s.correlations.find? (·.1 == corrId) with
    | none =>
      simp only [hd]
      exact ⟨[s.seq + 1], by simp [applyHealth_delivered]⟩
    | some p =>
      cases p with
      | mk _c ex =>
        simp only [hd]
        by_cases hle : sev.rank ≤ ex.severity.rank
        · exact ⟨[], by simp [hle, applyHealth_delivered]⟩
        · simp only [hle, ↓reduceIte]
          cases hany : (s.history.any (·.seq == ex.seq))
          · exact ⟨[s.seq + 1], by simp [hany, applyHealth_delivered]⟩
          · exact ⟨[ex.seq], by simp [hany, applyHealth_delivered]⟩

theorem recordError_delivered (s : Sup) (f : FailureShape) (src : String)
    (c : Option Correlation) (lid : String) :
    ∃ extra, (s.recordError f src c lid).delivered = s.delivered ++ extra :=
  record_delivered _ _ _ _ _

theorem recordFiberFailure_delivered (s : Sup) (f : String) (g : Nat)
    (fl : Option FailureShape) (fc : Option String) (disp : Bool) :
    ∃ extra, (s.recordFiberFailure f g fl fc disp).delivered = s.delivered ++ extra :=
  record_delivered _ _ _ _ _

theorem markPending_delivered (s : Sup) (f : String) :
    (s.markPending f).delivered = s.delivered := by simp [Sup.markPending]

theorem recoverFiber_delivered (s : Sup) (f : String) :
    (s.recoverFiber f).delivered = s.delivered := by simp [Sup.recoverFiber]

theorem recoverService_delivered (s : Sup) (n : String) :
    (s.recoverService n).delivered = s.delivered := by simp [Sup.recoverService]

theorem recoverScope_delivered (s : Sup) (sc : Nat) :
    (s.recoverScope sc).delivered = s.delivered := by
  unfold Sup.recoverScope; split <;> (try split) <;> simp
theorem dispose_delivered (s : Sup) :
    (s.dispose).delivered = s.delivered := by simp [Sup.dispose]

theorem compositionFact_delivered (s : Sup) (u : String) (p : CompPhase) :
    ∃ extra, (s.compositionFact u p).delivered = s.delivered ++ extra := by
  cases p <;> simp only [Sup.compositionFact] <;>
    first | exact record_delivered _ _ _ _ _ | exact ⟨[], by simp⟩

/-- `delivered` 只增长（`Record` 只在 fresh/upgrade 时 `++ [seq]`）。 -/
theorem delivered_grows (s : Sup) (e : Ev) :
    ∃ extra, (s.apply e).delivered = s.delivered ++ extra := by
  cases e
  case recordError f src c lid => exact recordError_delivered _ _ _ _ _
  case fiberFact ph f g fl fc =>
    cases ph
    · exact ⟨[], by simp [Sup.apply, Sup.fiberFact, markPending_delivered]⟩
    · exact ⟨[], by simp [Sup.apply, Sup.fiberFact]⟩
    · simp only [Sup.apply, Sup.fiberFact]
      split <;> first
        | exact ⟨[], by simp [recoverFiber_delivered]⟩ | exact ⟨[], by simp⟩
    · exact recordFiberFailure_delivered _ _ _ _ _ _
    · exact ⟨[], by simp [Sup.apply, Sup.fiberFact]⟩
    · cases fl
      · exact ⟨[], by simp [Sup.apply, Sup.fiberFact, recoverFiber_delivered]⟩
      · exact recordFiberFailure_delivered _ _ _ _ _ _
  case serviceRecover n => exact ⟨[], by simp [Sup.apply, recoverService_delivered]⟩
  case scopeDispose sc => exact ⟨[], by simp [Sup.apply, recoverScope_delivered]⟩
  case record sev c id cid => exact record_delivered _ _ _ _ _
  case markPending f => exact ⟨[], by simp [Sup.apply, markPending_delivered]⟩
  case recoverFiber f => exact ⟨[], by simp [Sup.apply, recoverFiber_delivered]⟩
  case compositionFact u p => exact compositionFact_delivered _ _ _
  case dispose => exact ⟨[], by simp [Sup.apply, dispose_delivered]⟩

-- ---------------------------------------------------------------------------
-- 反例（decide）
-- ---------------------------------------------------------------------------

/-- 典型 Package-kind 失败上报（对应 `DynamicPackageRegistry.ReportAlarm` +
    `PackageCorrelation`）：一次失败 → Degraded 且条件入 `_degradedConditions`，
    但 `identity.ServiceGeneration = none` → scopeMap 无登记。 -/
def packageFail (s : Sup := {}) : Sup :=
  s.recordError (.pluginApply false) "dynamic-package:pkg1" (some
    { incidentId := "pkg-inc-1", kind := .pkg, identity := "runner:pkg1",
      generation := 3, operation := .activation })

/-- 典型 Artifact-kind 失败上报（`HotReloadWatcher._reloadCorrelation`：
    kind=Artifact、generation=0、op=Activation）。 -/
def artifactFail (s : Sup := {}) : Sup :=
  s.recordError .plain "hmr:foo.csx" (some
    { incidentId := "art-inc-1", kind := .artifact, identity := "watcher:foo.csx",
      generation := 0, operation := .activation })

/-- **Finding 1 修复后**：Package/Artifact 失败只记 incident、不挂粘滞
    条件（无 owner 恢复缝）——任何恢复路径都无需处理它们，聚合健康
    不受影响，事故仍留在 history。 -/
theorem package_condition_incident_only :
    packageFail.health = .healthy ∧ packageFail.degradedConditions = [] ∧
    packageFail.history.length = 1 ∧
    artifactFail.health = .healthy ∧ artifactFail.degradedConditions = [] ∧
    artifactFail.history.length = 1 := by
  decide

/-- `strStarts` 的前缀单调引理：`strStarts c (p ++ rest) → strStarts c p`。 -/
theorem strStarts_of_append (c p rest : String)
    (h : strStarts c (p ++ rest) = true) : strStarts c p = true := by
  unfold strStarts at h ⊢
  rw [beq_iff_eq] at h ⊢
  rw [String.toList_append, List.length_append] at h
  have h2 : (p.toList ++ rest.toList).take p.toList.length = p.toList := by
    rw [List.take_append_of_le_length (Nat.le_refl _), List.take_length]
  have h3 : c.toList.take p.toList.length =
      (p.toList ++ rest.toList).take p.toList.length := by
    rw [← h, List.take_take, Nat.min_eq_left (Nat.le_add_right _ _)]
  rw [h3, h2]

/-- `"Package:…"` 开头的条件不可能匹配 `Service:{name}#` 前缀（对任意 name）。 -/
theorem package_not_service_prefix (name : String) :
    strStarts "Package:runner:pkg1@3" ("Service:" ++ name ++ "#") = false := by
  cases h : strStarts "Package:runner:pkg1@3" ("Service:" ++ name ++ "#") with
  | false => rfl
  | true =>
    exact absurd
      (strStarts_of_append "Package:runner:pkg1@3" "Service:" name
        (strStarts_of_append "Package:runner:pkg1@3" ("Service:" ++ name) "#" h))
      (by decide)

/-- `"Package:…"` 也不可能匹配 `ServiceRegistration:{name}#` 前缀。 -/
theorem package_not_sr_prefix (name : String) :
    strStarts "Package:runner:pkg1@3" ("ServiceRegistration:" ++ name ++ "#") = false := by
  cases h : strStarts "Package:runner:pkg1@3" ("ServiceRegistration:" ++ name ++ "#") with
  | false => rfl
  | true =>
    exact absurd
      (strStarts_of_append "Package:runner:pkg1@3" "ServiceRegistration:" name
        (strStarts_of_append "Package:runner:pkg1@3" ("ServiceRegistration:" ++ name) "#" h))
      (by decide)

/-- packageFail 落地后的可观察状态：空粘滞条件集、空 scopeMap、
    faulted=false、incident 已入 history。 -/
theorem packageFail_state :
    packageFail.degradedConditions = [] ∧ packageFail.scopeMap = [] ∧
    packageFail.faulted = false ∧ packageFail.health = .healthy ∧
    packageFail.history.length = 1 := by decide

/-- **Finding 1 全称版（修复后）**：对任意服务名，`recoverService` 对
    Package 上报无副作用（无粘滞条件可清），incident 仍保留。 -/
theorem package_incident_survives_recoverService (name : String) :
    (packageFail.recoverService name).degradedConditions = [] ∧
    (packageFail.recoverService name).history.length = 1 := by
  have h : packageFail.degradedConditions = [] := packageFail_state.1
  have hlen : packageFail.history.length = 1 := packageFail_state.2.2.2.2
  simp [Sup.recoverService, h, hlen]

/-- **Finding 1 全称版之二（修复后）**：对任意 scope，`recoverScope` 对
    Package 上报无副作用。 -/
theorem package_incident_survives_recoverScope (scope : Nat) :
    (packageFail.recoverScope scope).degradedConditions = [] ∧
    (packageFail.recoverScope scope).history.length = 1 := by
  have h : packageFail.scopeMap = [] := packageFail_state.2.1
  have h2 : packageFail.degradedConditions = [] := packageFail_state.1
  have hlen : packageFail.history.length = 1 := packageFail_state.2.2.2.2
  simp [Sup.recoverScope, h, h2, hlen]

/-- **Finding 2 反例**：事故被 history 容量淘汰后，同 correlationId 的更高
    严重度走 upgrade 分支：`FindIndex == -1` → 升级**不落** authoritative
    history——快照 Health=Faulted 却找不到致因事故；订阅者却实时收到了
    这条（delivered 里 seq 1 出现两次、且乱序）。 -/
def upgradeLostRun : Sup := Id.run do
  let s0 := ({} : Sup).record .degraded "c0" {} none
  let s' := (List.range 100).foldl
    (fun st i => st.record .degraded s!"n{i}" {} none) s0
  s'.record .faulted "c0" {} none

set_option maxRecDepth 1000000 in
/-- **Finding 2 修复后**：事故被 history 容量淘汰后的升级按同一
    correlationId 的新事故重登记——history 找得到致因条目（新 seq 102）、
    delivered 保持单调（末位是新 seq 而非旧 seq 1）。 -/
theorem upgrade_reregisters_after_eviction :
    (upgradeLostRun.history.any (·.correlationId == "c0")) = true ∧
    upgradeLostRun.health = .faulted ∧
    upgradeLostRun.delivered.getLast? = some 102 ∧
    (upgradeLostRun.history.find? (·.correlationId == "c0")).map (·.seq) =
      some 102 ∧
    (upgradeLostRun.correlations.find? (·.1 == "c0")).map (·.2.severity) =
      some .faulted := by
  decide

/-- **in-place 升级重投递**：原条目仍在 history 时，升级以原 seq 就地
    更新并重新投递同一 seq——订阅者再次收到该事故（语义上即"你看到
    的那条事故已升级"），这是既定行为；只有被淘汰的升级才换新 seq。 -/
theorem upgrade_redelivers_stale_seq :
    let s := (({} : Sup).record .degraded "c0" {} none).record .degraded "n1" {} none
    (s.record .faulted "c0" {} none).delivered = [1, 2, 1] := by decide

/-- **Finding 3 修复后**：restart 失败的告警与 fiber 事实共享
    `fiber:{id}@{gen}` incidentId——两路报告按 correlationId 去重成一条
    （与 dispose 路径共享 `_disposalCorrelation` 同构）。 -/
theorem restart_paths_dedup :
    let s := (({} : Sup).recordError (.pluginApply false) "cordis/plugin-restart:f1@2"
      (some { incidentId := "fiber:f1@2", kind := .fiber,
              identity := "f1", generation := 2, operation := .restart }))
    let s' := s.fiberFact .failed "f1" 2 (some (.pluginApply false)) (some "fiber:f1@2")
    (s'.history.countP (·.fiberId == some "f1")) = 1 ∧
    (s'.history.countP (·.correlationId == "fiber:f1@2")) = 1 := by
  decide

/-- 对照组：dispose 路径 fact 与 alarm 共享 correlation → 去重为一条。 -/
theorem dispose_paths_dedup :
    let s := (({} : Sup).recordError .plain "cordis/plugin-dispose:f1"
      (some { incidentId := "plugin-dispose:f1@2:xyz", kind := .fiber,
              identity := "f1", generation := 2, operation := .dispose }))
    let s' := s.fiberFact .disposed "f1" 2 (some .plain) (some "plugin-dispose:f1@2:xyz")
    s'.history.length = 1 := by
  decide

/-- **Finding 4 场景**（修复后死条目不再残留）：条件被 `RecoverService` 清掉后
    `_conditionOrder` 同步摘除；同 conditionId 重新 Add 再入队后，队列凑满
    时弹出的都是活条目——重报条件不再被自己的旧条目误删。 -/
def ghostRun : Sup := Id.run do
  let s0 := ({} : Sup).record .degraded "r0"
    { serviceId := some "Svc#scope9:g", serviceGeneration := some 9 }
    (some "Service:Svc#scope9:g@1")
  let s1 := s0.recoverService "Svc"     -- 恢复信号清条件；修复后队列条目同摘
  let s2 := (List.range 255).foldl      -- 队列凑到 256
    (fun st i => st.record .degraded s!"q{i}"
      { serviceId := some s!"Svc{i}#scope9:g", serviceGeneration := some 9 }
      (some s!"Service:Svc{i}#scope9:g@1")) s1
  s2.record .degraded "r0b"
    { serviceId := some "Svc#scope9:g", serviceGeneration := some 9 }
    (some "Service:Svc#scope9:g@1")

set_option maxRecDepth 1000000 in
/-- 完整 256 风暴反例（保留 def；机制由下面的单步定理证明——
    `decide` 跑 257 条 record 超过 heartbeat 预算，场景描述见 findings）。 -/
def ghostRunResult := ghostRun

/-- **幽灵淘汰的机制单步**（淘汰原语本身不变）：队首死条目做
    `Remove(id)` 不分新旧——修复点不在淘汰原语，而在于 `recoverService`/
    `recoverScope` 不再让死条目留在队列（见下面两条 purge 定理）。 -/
theorem ghost_eviction_step :
    let st := evictCondOne ["c9", "a1"] [("c9", some 9), ("a1", some 9)]
      [(9, ["c9", "a1"])]
    st.1 = ["a1"] ∧ st.2.1 = [("a1", some 9)] ∧
    (st.2.2.find? (·.1 == 9)).map (·.2.contains "c9") = some false ∧
    st.2.2 = [(9, ["a1"])] := by
  decide

/-- **修复后（幽灵淘汰根治）**：`recoverService` 把回收条件的队列条目
    一并摘除——重报同 conditionId 后队列里只有一条活登记，凑满淘汰
    不会再误删它。 -/
theorem recoverService_purges_dead_queue_entries :
    let s0 := ({} : Sup).record .degraded "r0"
      { serviceId := some "Svc#scope9:g", serviceGeneration := some 9 }
      (some "Service:Svc#scope9:g@1")
    let s1 := s0.recoverService "Svc"
    s1.conditionOrder = [] ∧ s1.degradedConditions = [] ∧
    (s1.record .degraded "r0b"
      { serviceId := some "Svc#scope9:g", serviceGeneration := some 9 }
      (some "Service:Svc#scope9:g@1")).conditionOrder =
        [("Service:Svc#scope9:g@1", some 9)] := by
  decide

/-- **修复后之二**：`recoverScope` 同样摘除该 scope 的队列条目。 -/
theorem recoverScope_purges_dead_queue_entries :
    let s0 := ({} : Sup).record .degraded "r0"
      { serviceId := some "Svc#scope9:g", serviceGeneration := some 9 }
      (some "Service:Svc#scope9:g@1")
    let s1 := s0.recoverScope 9
    s1.conditionOrder = [] ∧ s1.degradedConditions = [] ∧
    s1.scopeMap = [] := by
  decide

/-- **对照**：未触发淘汰时重报的条件正常存活（区分"幽灵淘汰"与正常语义）。 -/
theorem readd_survives_without_eviction :
    let s := (({} : Sup).record .degraded "r0"
      { serviceId := some "Svc#scope9:g", serviceGeneration := some 9 }
      (some "Service:Svc#scope9:g@1")).recoverService "Svc"
    ((s.record .degraded "r0b"
      { serviceId := some "Svc#scope9:g", serviceGeneration := some 9 }
      (some "Service:Svc#scope9:g@1")).degradedConditions.contains
        "Service:Svc#scope9:g@1") = true := by
  decide

/-- **Active 代次守卫**：`FiberPhase.Active` 仅在 `Generation > 0` 时恢复
    （行 728）；generation 0 的 Active fact 不清 pending/failed 条件。 -/
theorem active_gen0_no_recover :
    let s := ({} : Sup).markPending "f1"
    (s.fiberFact .active "f1" 0 none none).health = .degraded ∧
    (s.fiberFact .active "f1" 1 none none).health = .healthy := by
  decide

/-- **_pending 条目也永不超时/摘除**（注记级观察）：`MarkPending` 只写入
    `_degradedFibers`，没有计时器；该 fiber 若从此不再发 fact，其
    Degraded 条件永久滞留。 -/
theorem pending_stuck_forever :
    (({} : Sup).markPending "ghost-fiber").health = .degraded ∧
    ((({} : Sup).markPending "ghost-fiber").recoverScope 0).health = .degraded := by
  decide

/-- legacy 分类器的两个忠实细节：
    (a) `"dispose"` 是**任意子串**匹配——label 含该子串的非回收失败也判
        Dispose → Faulted；
    (b) 修复后不区分大小写——`"cordis/Dispose"` 同样判 Dispose → Faulted。 -/
theorem legacy_classifier_quirks :
    classify (legacyOperation "transient/dispose-helper") .plain = .faulted ∧
    classify (legacyOperation "cordis/Dispose:x") .plain = .faulted ∧
    legacyOperation "cordis/plugin-activation-failover:A" = .activation := by
  decide

/-- cleanup-integrity 判定递归普通 InnerException 链（修复后，与
    `DynamicPackageRegistry.HasCleanupIntegrityLoss` 对齐）：包在非
    Aggregate 包装里的 `PluginApplyException{CleanupFailed=true}` 同样判
    Faulted；`AggregateException` 内层亦然。 -/
theorem ccif_unwraps_wrapped_inner :
    classify .activation (.wrapped (.pluginApply true)) = .faulted ∧
    classify .activation (.aggregate [.pluginApply true]) = .faulted ∧
    classify .restart (.wrapped (.pluginApply true)) = .faulted := by
  decide

/-- `MarkPending`/`Failed`/`Active`/`Disposed` 的完整恢复链（pin 住的行为：
    `Pending_degrades_and_clean_disposed_clears` 与
    `Fiber_failed_degrades_then_active_recovers`）。 -/
theorem fiber_lifecycle_roundtrip :
    let s0 := ({} : Sup).fiberFact .pending "f1" 1 none
    s0.health = .degraded ∧
    (s0.fiberFact .disposed "f1" 1 none none).health = .healthy ∧
    (s0.fiberFact .failed "f1" 1 (some .plain)).health = .degraded ∧
    ((s0.fiberFact .failed "f1" 1 (some .plain)).fiberFact .active "f1" 2 none).health
      = .healthy ∧
    (s0.fiberFact .disposed "f1" 1 (some .plain) none).health = .faulted := by
  decide

/-- 服务条件的两条恢复缝都通（pin：`Service_start_failure_in_child_scope_
    recovers_when_scope_disposed` 与 `Service_republished_or_restarted_…`）。 -/
theorem service_condition_recovers_two_ways :
    let id : Identity := { serviceId := some "Svc#scope7:g", serviceGeneration := some 7 }
    let s := ({} : Sup).record .degraded "svc-1" id (some "Service:Svc#scope7:g@7")
    s.health = .degraded ∧
    (s.scopeDisposeEvent 7).health = .healthy ∧
    (s.recoverService "Svc").health = .healthy ∧
    (s.scopeDisposeEvent 8).health = .degraded := by
  decide

/-- `service`/`service/started` 两个事件名字空间不同：`service` 携带**契约**
    类型名、`service/started` 携带**具体**类型名；条件记的是 `Service:` +
    具体类型名——契约名（接口）的 `service` 事件清不掉它。 -/
theorem service_event_namespace_split :
    let id : Identity := { serviceId := some "FooImpl#scope7:g", serviceGeneration := some 7 }
    let s := ({} : Sup).record .degraded "svc-1" id (some "Service:FooImpl#scope7:g@7")
    (s.recoverService "IFoo").health = .degraded ∧
    (s.recoverService "FooImpl").health = .healthy ∧
    (s.recoverService "FooImpl").degradedConditions = [] := by
  decide

-- ---------------------------------------------------------------------------
-- DeliveryTarget（行 20-248）：有界邮箱、超时/名额摘除、dispose 时序
-- ---------------------------------------------------------------------------

/-- `DeliveryTarget` 可观察语义。`delivered` 是 callback 真正执行的 seq 流
    （FIFO）；`inFlight` 是已弹出但尚未完成的 Invocation；
    `detached` = `StopAfterTimeout`/`Dispose` 后 `accepting=false` 且
    `callback=null` 的终态——target 从此再不接受任何 offer。 -/
def TARGET_CAP : Nat := 64

structure Target where
  pending : List Nat := []
  accepting : Bool := true
  callback : Bool := true          -- _callback != null
  workerActive : Bool := false
  overflowReported : Bool := false
  detached : Bool := false         -- StopAfterTimeout / Dispose 之后
  delivered : List Nat := []
  inFlight : Option Nat := none
  deriving Repr

/-- `Offer`（行 76-102）：锁内。返回 (t', needStart, reportOverflow)。
    满员时先 `Dequeue()` 丢最旧、`reportOverflow = !_overflowReported` 后置位；
    `_workerActive` 已在跑则不重启 worker。 -/
def Target.offer (t : Target) (seq : Nat) : Target × Bool × Bool :=
  if !t.accepting then (t, false, false)
  else
    let (t1, rep) :=
      if t.pending.length == TARGET_CAP then
        ({ t with pending := t.pending.tail, overflowReported := true },
         !t.overflowReported)
      else (t, false)
    let t2 := { t1 with pending := t1.pending ++ [seq] }
    if t2.workerActive then (t2, false, rep)
    else ({ t2 with workerActive := true }, true, rep)

/-- `StopAfterTimeout`（行 225-235）/`Dispose` 的共核：`_accepting=false`、
    `_callback=null`、`_pending.Clear()`、`_overflowReported=false`。 -/
def Target.hardStop (t : Target) : Target :=
  { t with accepting := false, callback := false, pending := List.nil, overflowReported := false, workerActive := false, detached := true }

inductive NextStep where
  | stopped | deliver (seq : Nat) | slotDenied | timeoutDetach
  deriving Repr

/-- `BeginNext`（行 172-209）：锁内判停 → 弹一条 → 出锁后
    `s_invocationSlots.Wait(0)`；名额失败 → `StopAfterTimeout` + Fallback，
    且**已弹出的那条直接丢**。`slotFree` 抽象 16 名额的可用性。 -/
def Target.beginNext (t : Target) (slotFree : Bool) : Target × NextStep :=
  if !t.accepting || !t.callback || t.pending.isEmpty then
    ({ t with workerActive := false }, .stopped)
  else
    let seq := t.pending.head!
    let t' := { t with
      pending := t.pending.tail,
      overflowReported := false,
      inFlight := some seq }
    if !slotFree then (t'.hardStop, .slotDenied)
    else (t', .deliver seq)

/-- `RunAsync` 的一次循环迭代：`invocation` 成功/异常 → 继续；超时 →
    `StopAfterTimeout` + Fallback + 退出；取消 → 退出。 -/
def Target.finish (t : Target) (outcome : Sum Unit Unit) : Target × NextStep :=
  match t.inFlight, outcome with
  | some seq, .inl () =>
    let t' := { t with inFlight := none, delivered := t.delivered ++ [seq] }
    t'.beginNext true
  | _, _ => (t.hardStop, .timeoutDetach)

/-- `Dispose`（行 109-134）：`_callback` 已空直接返回（不再 cancel）；
    否则置终态并 `_stop.Cancel()`——在途 Invocation 的 handler **照常跑完**
    （inFlight 保留；其迟到 fault 由 `ObserveLateFault` 进 fallback）。 -/
def Target.dispose (t : Target) : Target :=
  if !t.callback then t else t.hardStop

/-- 终态吸收：`accepting=false` 后 `offer` 既不排队也不启动 worker——
    一次超时/名额失败把 target **永久**摘除（"the bounded delivery target
    was detached"，行 200-201、161-162；对 `_logTarget` 即宿主 sink 终身失联）。 -/
theorem target_detached_is_terminal (t : Target) (seq : Nat) (slotFree : Bool) :
    t.accepting = false →
    (t.offer seq).1 = t ∧ (t.beginNext slotFree).2 = .stopped := by
  intro h
  constructor
  · simp [Target.offer, h, Bool.not_false]
  · simp [Target.beginNext, h]

/-- 队列满员丢最旧（drop-oldest）且首波上报一次。 -/
theorem offer_overflow_drop_oldest :
    let t : Target := { pending := List.range 64, accepting := true,
                        callback := true, workerActive := true }
    let (t', start, rep) := t.offer 999
    t'.pending = (List.range 64).tail ++ [999] ∧ rep = true ∧ start = false := by
  decide

/-- in-flight 投递在 `Dispose` 之后照常落地（晚到 fault 走 fallback）：
    dispose 不碰 `inFlight`，`finish` 仍把 seq 写入 delivered。 -/
theorem inflight_survives_dispose :
    let t : Target := { pending := [], accepting := true, callback := true,
                        inFlight := some 7 }
    ((t.dispose.finish (.inl ())).1.delivered) = [7] := by
  decide

/-- `DeliveryTarget` 有界队列与终态清空不变量：
    (1) `pending` 队列长度不超过 `TARGET_CAP`（64）；
    (2) 一旦 `detached`（超时/名额拒绝/Dispose），则 `accepting = false` 且 `pending = []`。 -/
def TargetInv (t : Target) : Prop :=
  t.pending.length ≤ TARGET_CAP ∧ (t.detached = true → t.accepting = false ∧ t.pending = [])

theorem hardStop_preserves_targetInv (t : Target) : TargetInv t.hardStop := by
  simp [TargetInv, Target.hardStop]

theorem offer_preserves_targetInv (t : Target) (seq : Nat) (h : TargetInv t) :
    TargetInv (t.offer seq).1 := by
  obtain ⟨hlen, hdet⟩ := h
  unfold Target.offer
  cases hacc : t.accepting with
  | false =>
    simp only [Bool.not_false, ↓reduceIte]
    exact ⟨hlen, fun hd => ⟨hacc, (hdet hd).2⟩⟩
  | true =>
    have hnotdet : t.detached = false := by
      cases hd : t.detached with
      | false => rfl
      | true => exact absurd (hdet hd).1 (by simp [hacc])
    simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte]
    by_cases hcap : t.pending.length = TARGET_CAP
    · have hbeq : (t.pending.length == TARGET_CAP) = true := beq_iff_eq.mpr hcap
      simp only [hbeq, ↓reduceIte]
      cases t.workerActive <;>
        exact ⟨by simp [List.length_tail, hcap, TARGET_CAP], by simp [hnotdet]⟩
    · have hbeq : (t.pending.length == TARGET_CAP) = false := beq_eq_false_iff_ne.mpr hcap
      simp only [hbeq, Bool.false_eq_true, ↓reduceIte]
      cases t.workerActive <;>
        exact ⟨by simp; omega, by simp [hnotdet]⟩

theorem beginNext_preserves_targetInv (t : Target) (b : Bool) (h : TargetInv t) :
    TargetInv (t.beginNext b).1 := by
  obtain ⟨hlen, hdet⟩ := h
  unfold Target.beginNext
  split
  · exact ⟨hlen, hdet⟩
  · rename_i hactive
    simp only [Bool.or_eq_true, Bool.not_eq_true', not_or, Bool.not_eq_false] at hactive
    have hacc : t.accepting = true := hactive.1.1
    have hnotdet : t.detached = false := by
      cases hd : t.detached with
      | false => rfl
      | true => exact absurd (hdet hd).1 (by simp [hacc])
    cases b with
    | false =>
      simpa using hardStop_preserves_targetInv _
    | true =>
      simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte, TargetInv, List.length_tail, hnotdet]
      exact ⟨by omega, by simp⟩

theorem finish_preserves_targetInv (t : Target) (o : Sum Unit Unit) (h : TargetInv t) :
    TargetInv (t.finish o).1 := by
  unfold Target.finish
  cases t.inFlight with
  | none => exact hardStop_preserves_targetInv t
  | some seq =>
    cases o with
    | inl u =>
      cases u
      exact beginNext_preserves_targetInv
        { t with inFlight := none, delivered := t.delivered ++ [seq] } true h
    | inr _ => exact hardStop_preserves_targetInv t

theorem dispose_preserves_targetInv (t : Target) (h : TargetInv t) :
    TargetInv t.dispose := by
  unfold Target.dispose
  split
  · exact h
  · exact hardStop_preserves_targetInv t

-- ---------------------------------------------------------------------------
-- Supervisor 容量有界不变量（`SupBounded`）
-- ---------------------------------------------------------------------------

/-- `Supervisor` 三大有界结构（`history`、`correlationOrder`、`conditionOrder`）容量不变量。 -/
def SupBounded (s : Sup) : Prop :=
  s.history.length ≤ HISTORY_CAP ∧ s.correlationOrder.length ≤ CORR_CAP ∧ s.conditionOrder.length ≤ COND_CAP

theorem evictConditions_loop_bounded (fuel : Nat) (cs : List String)
    (os : List (String × Option Nat)) (ms : List (Nat × List String))
    (hfuel : os.length - COND_CAP ≤ fuel) :
    (evictConditions.loop fuel cs os ms).2.1.length ≤ COND_CAP := by
  induction fuel generalizing cs os ms with
  | zero =>
    unfold evictConditions.loop
    simp only
    omega
  | succ n ih =>
    unfold evictConditions.loop
    split
    · rename_i hgt
      cases os with
      | nil => simp [COND_CAP] at hgt
      | cons hd tl =>
        simp only [evictCondOne]
        apply ih
        simp only [List.length_cons] at hgt hfuel
        omega
    · simp only
      omega

theorem evictConditions_bounded (conds : List String) (order : List (String × Option Nat))
    (m : List (Nat × List String)) :
    (evictConditions conds order m).2.1.length ≤ COND_CAP := by
  unfold evictConditions
  apply evictConditions_loop_bounded
  omega

theorem evictCorrelations_loop_bounded (fuel : Nat) (cs : List (String × Incident))
    (os : List String) (hfuel : os.length - CORR_CAP ≤ fuel) :
    (evictCorrelations.loop fuel cs os).2.length ≤ CORR_CAP := by
  induction fuel generalizing cs os with
  | zero =>
    unfold evictCorrelations.loop
    simp only
    omega
  | succ n ih =>
    unfold evictCorrelations.loop
    split
    · rename_i hgt
      cases os with
      | nil => simp [CORR_CAP] at hgt
      | cons c rest =>
        simp only
        apply ih
        simp only [List.length_cons] at hgt hfuel
        omega
    · simp only
      omega

theorem evictCorrelations_bounded (corr : List (String × Incident)) (order : List String) :
    (evictCorrelations corr order).2.length ≤ CORR_CAP := by
  unfold evictCorrelations
  apply evictCorrelations_loop_bounded
  omega

theorem applyHealth_preserves_supBounded (s : Sup) (sev : Severity)
    (fid : Option String) (cid : Option String) (sg : Option Nat) (h : SupBounded s) :
    SupBounded (s.applyHealth sev fid cid sg) := by
  obtain ⟨hh, hcorr, hcond⟩ := h
  unfold Sup.applyHealth
  cases sev
  · exact ⟨hh, hcorr, hcond⟩
  · simp
    cases fid
    · cases cid
      · exact ⟨hh, hcorr, hcond⟩
      · rename_i c
        simp
        by_cases hc : c ∈ s.degradedConditions
        · simpa [hc] using ⟨hh, hcorr, hcond⟩
        · simp [hc, SupBounded, hh, hcorr, evictConditions_bounded]
    · exact ⟨hh, hcorr, hcond⟩
  · exact ⟨hh, hcorr, hcond⟩

theorem drop_cap_length_le {α : Type} (xs : List α) (cap : Nat) :
    (xs.drop (xs.length - cap)).length ≤ cap := by
  rw [List.length_drop]
  omega

theorem record_preserves_supBounded (s : Sup) (sev : Severity) (corrId : String)
    (id : Identity) (cid : Option String) (h : SupBounded s) :
    SupBounded (s.record sev corrId id cid) := by
  obtain ⟨hh, hcorr, hcond⟩ := h
  unfold Sup.record
  split
  · exact ⟨hh, hcorr, hcond⟩
  · cases hf : s.correlations.find? (·.1 == corrId) with
    | none =>
      simp only
      apply applyHealth_preserves_supBounded
      refine ⟨drop_cap_length_le _ _, ?_, hcond⟩
      exact evictCorrelations_bounded _ _
    | some p =>
      cases p with
      | mk _c ex =>
        simp only
        split
        · exact applyHealth_preserves_supBounded _ _ _ _ _ ⟨hh, hcorr, hcond⟩
        · split
          · apply applyHealth_preserves_supBounded
            refine ⟨?_, hcorr, hcond⟩
            simpa using hh
          · apply applyHealth_preserves_supBounded
            exact ⟨drop_cap_length_le _ _, hcorr, hcond⟩

theorem apply_preserves_supBounded (s : Sup) (e : Ev) (h : SupBounded s) :
    SupBounded (s.apply e) := by
  obtain ⟨hh, hcorr, hcond⟩ := h
  cases e with
  | recordError f src c lid =>
    exact record_preserves_supBounded _ _ _ _ _ ⟨hh, hcorr, hcond⟩
  | fiberFact ph f g fl fc =>
    cases ph with
    | pending => exact ⟨hh, hcorr, hcond⟩
    | loading => exact ⟨hh, hcorr, hcond⟩
    | active =>
      simp only [Sup.apply, Sup.fiberFact]
      split <;> exact ⟨hh, hcorr, hcond⟩
    | failed =>
      exact record_preserves_supBounded _ _ _ _ _ ⟨hh, hcorr, hcond⟩
    | unloading => exact ⟨hh, hcorr, hcond⟩
    | disposed =>
      cases fl with
      | none => exact ⟨hh, hcorr, hcond⟩
      | some _ => exact record_preserves_supBounded _ _ _ _ _ ⟨hh, hcorr, hcond⟩
  | serviceRecover n =>
    refine ⟨hh, hcorr, ?_⟩
    exact Nat.le_trans (List.length_filter_le _ _) hcond
  | scopeDispose sc =>
    simp only [Sup.apply, Sup.recoverScope]
    split
    · exact ⟨hh, hcorr, hcond⟩
    · refine ⟨hh, hcorr, ?_⟩
      exact Nat.le_trans (List.length_filter_le _ _) hcond
  | record sev c id cid =>
    exact record_preserves_supBounded _ _ _ _ _ ⟨hh, hcorr, hcond⟩
  | markPending f => exact ⟨hh, hcorr, hcond⟩
  | recoverFiber f => exact ⟨hh, hcorr, hcond⟩
  | compositionFact u p =>
    cases p <;> simp only [Sup.apply, Sup.compositionFact] <;>
      first | exact record_preserves_supBounded _ _ _ _ _ ⟨hh, hcorr, hcond⟩
            | exact ⟨hh, hcorr, hcond⟩
  | dispose => exact ⟨hh, hcorr, hcond⟩

end LongeFormal.Cordis.Supervision
