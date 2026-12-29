import Formal.WorkerTaint

/-!
Longe Host · M4 统一双链指针引用协议（#228）：宿主 R-56 至 R-60 的形式化模型与安全证明。先于实现写成，照语义包写。

实现到模型的映射表（实现在 `runtime/workbench/Longe.Agent.Core/References/`、`host/Longe.Host/ReferenceRoutes.cs` 与 `runtime/workbench/Longe.Agent/`）：
  scopeAllowed     → ReferencePolicy.ScopeAllowed（跨项目、无痕与作用域隔离）
  isAuthorized     → ReferencePolicy.IsAuthorized（有效接线 + 资源授权 + 作用域）
  resolveRef       → ReferencePolicy.Resolve（先鉴权、再存在性与水位门、再停运占位、最后卡片）
  renderCard       → ReferencePolicy.RenderCard（≤ 600 字卡片与 resolve 共用同一实时门禁）
  nextWatermark    → ReferencePolicy.NextWatermark（注入高敏对象单调抬升会话水位）
  replayRefs       → ReferencePolicy.Replay（Journal 仅存 URI 引用，回放时实时重验并累进水位）
  resolveSlot      → ReferenceSlotResolver.Resolve（单写者同 sessionId 逻辑槽位，不跨 Fork）

方向前提：
  * URI 与内联令牌的字符语法、转义、未知 `kind` 拒绝及 C#/JS 对拍由 `contracts/reference-parser-vectors.json` 与双端单测核对。
  * 600 字符截断、当轮 ≤ 24 张、早轮 ≤ 16 张的工程上限由 C# 运行时单测核对，本模型固化常量并证明安全与隔离性质。
  * 敏感等级直接复用 `Formal.WorkerTaint.SensLevel`（D-91 / D-102），保持四档水位定义唯一。
-/
namespace Formal.References

open Formal.WorkerTaint

/-- 指针引用协议常量（R-58）。 -/
def maxCardChars : Nat := 600
def maxCurrentTurnCards : Nat := 24
def maxPriorTurnCards : Nat := 16

/-- 引用类型（R-56、R-87）：内置七类 + 登记扩展类（`note`、`dengxia` 及通用 `ext`）。 -/
inductive RefKind where
  | session
  | message
  | file
  | project
  | memory
  | rearview
  | app
  | note
  | dengxia
  | ext
  deriving DecidableEq, Repr

/-- 引用作用域（R-56）。 -/
inductive RefScope where
  | session
  | project
  | global
  deriving DecidableEq, Repr

def kindScope : RefKind → RefScope
  | .session | .message | .note | .dengxia => .session
  | .file | .project | .memory | .ext => .project
  | .rearview | .app => .global

/-- 接线实时授权状态（对齐宿主 R-30 至 R-33）。 -/
inductive WiringAuth where
  | active
  | revoked
  | staleGen
  | unconfirmed
  deriving DecidableEq, Repr

/-- 提供方运行状态（对齐宿主 R-31 / D-92 第四点 / R-40）。 -/
inductive ProviderRun where
  | running
  | pageClosed
  | workerDown
  deriving DecidableEq, Repr

/-- 调用方实时上下文与授权快照。 -/
structure AccessCtx where
  callerProject : Nat
  callerSession : Nat
  callerIncognito : Bool
  modelMaxSens : SensLevel
  sessionWatermark : SensLevel
  hasResourceGrant : Bool
  wiring : WiringAuth
  providerRun : ProviderRun
  isPageOnlyProvider : Bool
  deriving DecidableEq

/-- 目标引用对象的安全属性（不含原文正文）。 -/
structure TargetObj where
  existsObj : Bool
  kind : RefKind
  targetProject : Nat
  targetSession : Nat
  targetIncognito : Bool
  sensitivity : SensLevel
  hasLocalCorrelation : Bool
  deriving DecidableEq

/-- 解析或渲染精简卡片的唯一三种结果（R-58 / R-59）。 -/
inductive ResolveOutcome where
  | missing
  | providerStopped
  | card (level : SensLevel) (publicOnly : Bool)
  deriving DecidableEq

/-- R-58 / R-59. 跨应用、跨项目与无痕会话隔离判定。 -/
def scopeAllowed (ctx : AccessCtx) (obj : TargetObj) : Bool :=
  let sameSession := ctx.callerSession == obj.targetSession
  let sameProject := ctx.callerProject == obj.targetProject
  if obj.targetIncognito && !sameSession then false
  else match obj.kind with
  | .session | .message =>
    if ctx.callerIncognito then sameSession else sameProject
  | .memory | .file | .project =>
    if ctx.callerIncognito then false else sameProject
  | .note | .dengxia => !ctx.callerIncognito && !obj.targetIncognito && sameSession && sameProject
  | .rearview => true
  | .app | .ext => sameProject

/-- R-57 / R-59. 完整实时授权门：有效接线 + 资源授权 + 作用域隔离。 -/
def isAuthorized (ctx : AccessCtx) (obj : TargetObj) : Bool :=
  ctx.wiring == .active && ctx.hasResourceGrant && scopeAllowed ctx obj

/-- R-57 / R-58 / R-59. 结构化只读解析判定。
顺序严格为：授权门 → 存在性 → 出域敏感水位门 → 停运占位 → 返回卡片（`rearview` 强制仅公开四列）。 -/
def resolveRef (ctx : AccessCtx) (obj : TargetObj) : ResolveOutcome :=
  if !isAuthorized ctx obj then .missing
  else if !obj.existsObj then .missing
  else if !(decide (obj.sensitivity.rank ≤ ctx.modelMaxSens.rank)) then .missing
  else if ctx.isPageOnlyProvider && ctx.providerRun == .pageClosed then .providerStopped
  else if !ctx.isPageOnlyProvider && ctx.providerRun == .workerDown then .providerStopped
  else .card obj.sensitivity (obj.kind == .rearview)

/-- R-58. 渲染 ≤ 600 字符精简卡片必须过与 `resolveRef` 完全相同的实时授权与出域水位门。 -/
def renderCard (ctx : AccessCtx) (obj : TargetObj) : ResolveOutcome :=
  resolveRef ctx obj

/-- R-58. 成功注入对象卡片时单调抬升会话敏感水位；坍缩或停运占位不改变水位。 -/
def nextWatermark (current : SensLevel) (outcome : ResolveOutcome) : SensLevel :=
  match outcome with
  | .card lvl _ => sessionIngest current lvl
  | .missing | .providerStopped => current

/-- R-58. 日志只持久化有序 URI 引用列表；下一轮回放时按当前实时上下文逐条重验并单调累进水位。 -/
def replayRefs (ctx : AccessCtx) (refs : List TargetObj) : List ResolveOutcome × SensLevel :=
  refs.foldl (fun (acc, wm) obj =>
    let cur := { ctx with sessionWatermark := wm }
    let out := renderCard cur obj
    (acc ++ [out], nextWatermark wm out)
  ) ([], ctx.sessionWatermark)

/-- R-60. 单写者会话不可变日志中的逻辑轮次槽位记录。 -/
structure JournalSlotEvent where
  seq : Nat
  sessionId : Nat
  slotId : Nat
  isRetryOrAttemptFailed : Bool
  isCompacted : Bool
  deriving DecidableEq, Repr

/-- R-60. 单写者 `slotId` 寻址：严格限定同一 `sessionId`、忽略重试/失败事件与压缩标志偏移，
绝不跨 `Fork` 跳转至其他 `sessionId`。 -/
def resolveSlot (targetSession targetSlot : Nat) (events : List JournalSlotEvent) : Option JournalSlotEvent :=
  events.find? fun e => e.sessionId == targetSession && e.slotId == targetSlot && !e.isRetryOrAttemptFailed

/-! ## M15 #334（R-56、R-87）：扩展指针种类登记表、段范围解析与发布者指纹归属绑定 -/

/-- 指针内的 Unicode 码点左闭右开段范围 `[startPos, endPos)`（R-87）。 -/
structure ReferenceSpan where
  startPos : Nat
  endPos : Nat
  deriving DecidableEq, Repr

/-- 解析出的统一指针结构（镜像 `ReferenceProtocol.ParsedReference` 与 `web/references.js`）。 -/
structure ParsedPointer where
  raw : String
  kind : String
  id : String
  slotId : Option String
  itemId : Option String
  span : Option ReferenceSpan
  deriving DecidableEq, Repr

/-- 登记表里一类指针的语法规格（R-56、R-87）。 -/
structure KindRule where
  kind : String
  allowItemPath : Bool
  requireItemPath : Bool
  allowSpanSuffix : Bool
  deriving DecidableEq, Repr

/-- 扩展指针种类的注册归属绑定：包 ID + 发布者公钥 SHA-256 指纹（R-87）。 -/
structure KindOwnerBinding where
  packageId : String
  publisherFingerprint : String
  deriving DecidableEq, Repr

/-- 宿主核验后的提供方应用身份（取自已验签名包，不取自清单自报）。 -/
structure ProviderIdentity where
  packageId : String
  publisherFingerprint : String
  deriving DecidableEq, Repr

/-- R-87. 检验提供方身份是否满足指针种类的登记归属要求；指纹或包 ID 为空时 fail closed。 -/
def ownerMatches (binding : Option KindOwnerBinding) (provider : ProviderIdentity) : Bool :=
  match binding with
  | none => true
  | some b =>
    !b.packageId.isEmpty && !b.publisherFingerprint.isEmpty &&
    provider.packageId == b.packageId &&
    provider.publisherFingerprint == b.publisherFingerprint

/-- R-87. 带归属绑定的指针解析：先校验归属（不匹配一律不可区分坍缩为 `.missing`），再走既有实时门禁。 -/
def resolveOwnedRef (binding : Option KindOwnerBinding) (provider : ProviderIdentity)
    (ctx : AccessCtx) (obj : TargetObj) : ResolveOutcome :=
  if !ownerMatches binding provider then .missing
  else resolveRef ctx obj

def uriScheme : String := "longe://"
def maxKindLength : Nat := 32
def maxSegmentLength : Nat := 128

def isAsciiLower (c : Char) : Bool := 'a' ≤ c && c ≤ 'z'
def isAsciiUpper (c : Char) : Bool := 'A' ≤ c && c ≤ 'Z'
def isAsciiDigit (c : Char) : Bool := '0' ≤ c && c ≤ '9'

def isValidKindSyntax (kind : String) : Bool :=
  match kind.toList with
  | [] => false
  | first :: rest =>
    kind.length ≤ maxKindLength && isAsciiLower first &&
    rest.all fun c => isAsciiLower c || isAsciiDigit c || c == '-'

def isSegmentChar (c : Char) : Bool :=
  isAsciiUpper c || isAsciiLower c || isAsciiDigit c ||
  c == '.' || c == '_' || c == ':' || c == '-'

def isControlChar (c : Char) : Bool :=
  c.toNat < 0x20 || c.toNat == 0x7F

def hasControlChar (s : String) : Bool :=
  s.toList.any isControlChar

def isForbiddenUriChar (c : Char) : Bool :=
  c == '?' || c == '#' || c == '\\' || c == '%' || c == '@' || c.isWhitespace

def hasForbiddenUriChar (rest : String) : Bool :=
  rest.toList.any isForbiddenUriChar

def validateIdSegment (seg : String) : Option String :=
  if seg.isEmpty then some "EMPTY_SEGMENT"
  else if seg == "." || seg == ".." then some "PATH_TRAVERSAL"
  else if seg.length > maxSegmentLength then some "INVALID_ID"
  else if !(seg.toList.all isSegmentChar) then some "FORBIDDEN_CHAR"
  else none

/-- R-87. 规范非负十进制整数：非空、至多 9 位 ASCII 数字、除 `"0"` 外禁前导零。 -/
def parseCanonicalNat (s : String) : Option Nat :=
  if s.isEmpty || s.length > 9 || !(s.toList.all isAsciiDigit) || (s.length > 1 && s.front == '0') then
    none
  else
    s.toNat?

/-- R-87. 按最后一个冒号切开第二段；不含冒号返回 `none`。 -/
def splitLastColon (s : String) : Option (String × String) :=
  match s.splitOn ":" with
  | [] | [_] => none
  | parts =>
    match parts.reverse with
    | [] => none
    | last :: initRev => some (String.intercalate ":" initRev.reverse, last)

/-- R-87. 解析可选的 `:起-止` 码点左闭右开段范围；严格要求 `startPos < endPos`。 -/
def parseSpanSuffix (segment : String) : Except String (String × Option ReferenceSpan) :=
  match splitLastColon segment with
  | none => .ok (segment, none)
  | some (vol, rangeStr) =>
    if vol.isEmpty then .error "INVALID_RANGE"
    else if vol == "." || vol == ".." then .error "PATH_TRAVERSAL"
    else
      match rangeStr.splitOn "-" with
      | [sStr, eStr] =>
        match parseCanonicalNat sStr, parseCanonicalNat eStr with
        | some s, some e =>
          if s < e then .ok (vol, some ⟨s, e⟩)
          else .error "INVALID_RANGE"
        | _, _ => .error "INVALID_RANGE"
      | _ => .error "INVALID_RANGE"

/-- 内置七类 + 扩展登记表（`note` 与 `dengxia`）。 -/
def builtinKindRules : List KindRule :=
  [ ⟨"session", false, false, false⟩,
    ⟨"message", false, false, false⟩,
    ⟨"file", false, false, false⟩,
    ⟨"project", false, false, false⟩,
    ⟨"memory", false, false, false⟩,
    ⟨"rearview", false, false, false⟩,
    ⟨"app", false, false, false⟩ ]

/-- #336。`note` 与 `dengxia` 共用同一个段范围写法；笔记编号本来不含冒号，既有指针含义不变。 -/
def noteKindRule : KindRule := ⟨"note", true, false, true⟩
def dengxiaKindRule : KindRule := ⟨"dengxia", true, true, true⟩

def standardKindRules : List KindRule :=
  builtinKindRules ++ [noteKindRule, dengxiaKindRule]

/-- R-56 / R-87. 解析单条三段式路径 `longe://<kind>/<id>/<item>`（按登记规则决定是否切分末冒号段范围）。 -/
def parseThreeParts (raw kind id item : String) (rule : KindRule) : Except String ParsedPointer :=
  if !rule.allowItemPath then .error "INVALID_PATH"
  else match validateIdSegment item with
  | some err => .error err
  | none =>
    if rule.allowSpanSuffix then
      match parseSpanSuffix item with
      | .error err => .error err
      | .ok (vol, sp) => .ok ⟨raw, kind, id, none, some vol, sp⟩
    else
      .ok ⟨raw, kind, id, none, some item, none⟩

/-- R-56 / R-87. 解析校验通过后的路径段列表。 -/
def parseParts (rules : List KindRule) (raw : String) (parts : List String) : Except String ParsedPointer :=
  match parts with
  | [kind, id] =>
    if !isValidKindSyntax kind then .error "INVALID_KIND"
    else match rules.find? (fun r => r.kind == kind) with
    | none => .error "UNKNOWN_KIND"
    | some rule =>
      match validateIdSegment id with
      | some err => .error err
      | none =>
        if rule.requireItemPath then .error "INVALID_PATH"
        else .ok ⟨raw, kind, id, none, none, none⟩
  | [kind, id, item] =>
    if !isValidKindSyntax kind then .error "INVALID_KIND"
    else match rules.find? (fun r => r.kind == kind) with
    | none => .error "UNKNOWN_KIND"
    | some rule =>
      match validateIdSegment id with
      | some err => .error err
      | none => parseThreeParts raw kind id item rule
  | [kind, id, kw, slot] =>
    if !isValidKindSyntax kind then .error "INVALID_KIND"
    else match rules.find? (fun r => r.kind == kind) with
    | none => .error "UNKNOWN_KIND"
    | some _ =>
      match validateIdSegment id with
      | some err => .error err
      | none =>
        if kind != "session" || kw != "slot" then .error "INVALID_PATH"
        else match validateIdSegment slot with
        | some err => .error err
        | none => .ok ⟨raw, kind, id, some slot, none, none⟩
  | _ => .error "INVALID_PATH"

/-- R-56 / R-87. 统一无 IO 指针 URI 解析器（与 `ReferenceProtocol.cs` 与 `web/references.js` 逐错一致）。 -/
def parsePointerUri (rules : List KindRule) (raw : String) : Except String ParsedPointer :=
  if raw.isEmpty then .error "EMPTY"
  else if hasControlChar raw then .error "CONTROL_CHAR"
  else if !raw.startsWith uriScheme then .error "INVALID_SCHEME"
  else if (raw.drop uriScheme.length).isEmpty then .error "EMPTY_SEGMENT"
  else if hasForbiddenUriChar (raw.drop uriScheme.length) then .error "FORBIDDEN_CHAR"
  else if ((raw.drop uriScheme.length).splitOn "/").any String.isEmpty then .error "EMPTY_SEGMENT"
  else parseParts rules raw ((raw.drop uriScheme.length).splitOn "/")

/-! ## 安全、隔离、水位单调与单写者槽位性质 -/

/-- R-58 / R-59. 撤权、换代或未授权后，卡片渲染与 `resolveRef` 立即坍缩为 `(MISSING)`。 -/
theorem revoked_or_stale_collapses_to_missing (ctx : AccessCtx) (obj : TargetObj)
    (h : ctx.wiring ≠ .active ∨ ctx.hasResourceGrant = false) :
    resolveRef ctx obj = .missing ∧ renderCard ctx obj = .missing := by
  have hAuth : isAuthorized ctx obj = false := by
    cases h with
    | inl hw =>
      simp only [isAuthorized, Bool.and_eq_false_iff, beq_eq_false_iff_ne]
      exact Or.inl (Or.inl hw)
    | inr hg =>
      simp [isAuthorized, hg]
  simp [resolveRef, renderCard, hAuth]

/-- R-58. 从 `replayRefs` 的任意起始状态出发，未授权/撤权后全部回放卡片均坍缩为 `(MISSING)` 且水位不变。 -/
theorem replayRefs_unauthorized_fold_missing (ctx : AccessCtx) (refs : List TargetObj)
    (acc : List ResolveOutcome) (wm : SensLevel)
    (h : ctx.wiring ≠ .active ∨ ctx.hasResourceGrant = false) :
    refs.foldl (fun (a, w) obj =>
      let cur := { ctx with sessionWatermark := w }
      let out := renderCard cur obj
      (a ++ [out], nextWatermark w out)
    ) (acc, wm) = (acc ++ List.replicate refs.length ResolveOutcome.missing, wm) := by
  induction refs generalizing acc wm with
  | nil => simp
  | cons r rs ih =>
    simp only [List.foldl_cons, List.length_cons, List.replicate_succ]
    have hMiss : renderCard { ctx with sessionWatermark := wm } r = .missing :=
      (revoked_or_stale_collapses_to_missing { ctx with sessionWatermark := wm } r h).2
    have hRec := ih (acc ++ [.missing]) wm
    rw [hMiss]
    simpa [nextWatermark, List.append_assoc] using hRec

/-- R-58. 撤权或换代后回放日志中的全部 URI 引用列表，产出全为 `(MISSING)`，零旧文残留且不抬升水位。 -/
theorem replay_after_revoke_collapses_every_card (ctx : AccessCtx) (refs : List TargetObj)
    (h : ctx.wiring ≠ .active ∨ ctx.hasResourceGrant = false) :
    replayRefs ctx refs = (List.replicate refs.length ResolveOutcome.missing, ctx.sessionWatermark) := by
  simpa [replayRefs] using replayRefs_unauthorized_fold_missing ctx refs [] ctx.sessionWatermark h

/-- R-59. 不可区分性与零存在性泄露：未授权时，无论对象是否存在、敏感度如何、是否含本地关联列或提供方是否打开，
返回值恒为相同的 `.missing`。 -/
theorem unauthorized_indistinguishable (ctx : AccessCtx) (o1 o2 : TargetObj)
    (hUnauth1 : isAuthorized ctx o1 = false)
    (hUnauth2 : isAuthorized ctx o2 = false) :
    resolveRef ctx o1 = resolveRef ctx o2 := by
  simp [resolveRef, hUnauth1, hUnauth2]

/-- R-59. 返回 `PROVIDER_STOPPED` 必然蕴含调用方持有有效接线、资源授权且通过作用域隔离。 -/
theorem provider_stopped_requires_active_auth (ctx : AccessCtx) (obj : TargetObj)
    (h : resolveRef ctx obj = .providerStopped) :
    ctx.wiring = .active ∧ ctx.hasResourceGrant = true ∧ scopeAllowed ctx obj = true := by
  unfold resolveRef at h
  cases ha : isAuthorized ctx obj
  · simp [ha] at h
  · simp only [isAuthorized, Bool.and_eq_true, beq_iff_eq] at ha
    exact ⟨ha.1.1, ha.1.2, ha.2⟩

/-- R-59. 跨项目引用非 `rearview` 对象一律坍缩为 `(MISSING)`（即使在非无痕会话且已持有接线授权时）。 -/
theorem cross_project_collapses_to_missing (ctx : AccessCtx) (obj : TargetObj)
    (hKind : obj.kind ≠ .rearview)
    (hProj : ctx.callerProject ≠ obj.targetProject)
    (hDiffSess : ctx.callerSession ≠ obj.targetSession) :
    resolveRef ctx obj = .missing := by
  have hScope : scopeAllowed ctx obj = false := by
    unfold scopeAllowed
    simp only [beq_eq_false_iff_ne.mpr hDiffSess, beq_eq_false_iff_ne.mpr hProj]
    cases hInc : obj.targetIncognito <;> cases hK : obj.kind <;> cases hC : ctx.callerIncognito <;>
      simp_all
  simp [resolveRef, isAuthorized, hScope]

/-- 拾页 R-8。即使项目、接线和资源回执均有效，也不能从另一会话读取原会话的笔记。 -/
theorem note_other_session_is_missing (ctx : AccessCtx) (obj : TargetObj)
    (hNote : obj.kind = .note)
    (hDiffSess : ctx.callerSession ≠ obj.targetSession) :
    resolveRef ctx obj = .missing := by
  have hScope : scopeAllowed ctx obj = false := by
    simp [scopeAllowed, hNote, hDiffSess]
  simp [resolveRef, isAuthorized, hScope]

/-- R-59. 无痕目标对象绝不可被其他 `sessionId` 引用，一律坍缩为 `(MISSING)`。 -/
theorem incognito_target_isolated_across_sessions (ctx : AccessCtx) (obj : TargetObj)
    (hInc : obj.targetIncognito = true)
    (hDiffSess : ctx.callerSession ≠ obj.targetSession) :
    resolveRef ctx obj = .missing := by
  have hScope : scopeAllowed ctx obj = false := by
    simp [scopeAllowed, hInc, hDiffSess]
  simp [resolveRef, isAuthorized, hScope]

/-- R-59. 无痕会话绝不可读取记忆、文件或项目对象，一律坍缩为 `(MISSING)`。 -/
theorem incognito_caller_blocks_private_kinds (ctx : AccessCtx) (obj : TargetObj)
    (hInc : ctx.callerIncognito = true)
    (hKind : obj.kind = .memory ∨ obj.kind = .file ∨ obj.kind = .project) :
    resolveRef ctx obj = .missing := by
  have hScope : scopeAllowed ctx obj = false := by
    unfold scopeAllowed
    rcases hKind with hk | hk | hk <;>
      (cases obj.targetIncognito <;> cases (ctx.callerSession == obj.targetSession) <;>
        simp [hk, hInc])
  simp [resolveRef, isAuthorized, hScope]

/-- R-58. 超出当前模型 `EffectiveMaxSensitivity` 的对象，在任何提供方状态下都绝不会产出卡片。 -/
theorem over_watermark_never_emits_card (ctx : AccessCtx) (obj : TargetObj)
    (lvl : SensLevel) (pub : Bool)
    (hOver : ctx.modelMaxSens.rank < obj.sensitivity.rank) :
    resolveRef ctx obj ≠ .card lvl pub ∧ renderCard ctx obj ≠ .card lvl pub := by
  have hNotLe : ¬(obj.sensitivity.rank ≤ ctx.modelMaxSens.rank) := by omega
  simp [renderCard, resolveRef, hNotLe]

/-- R-59. 不存在对象和超过水位的对象均不泄露停运状态。 -/
theorem missing_or_over_limit_is_missing (ctx : AccessCtx) (obj : TargetObj)
    (h : obj.existsObj = false ∨ ctx.modelMaxSens.rank < obj.sensitivity.rank) :
    resolveRef ctx obj = .missing ∧ renderCard ctx obj = .missing := by
  rcases h with absent | high
  · simp [renderCard, resolveRef, absent]
  · have hNotLe : ¬(obj.sensitivity.rank ≤ ctx.modelMaxSens.rank) := by omega
    simp [renderCard, resolveRef, hNotLe]

theorem over_watermark_running_collapses_to_missing (ctx : AccessCtx) (obj : TargetObj)
    (_hRun : ctx.providerRun = .running)
    (hOver : ctx.modelMaxSens.rank < obj.sensitivity.rank) :
    resolveRef ctx obj = .missing ∧ renderCard ctx obj = .missing :=
  missing_or_over_limit_is_missing ctx obj (Or.inr hOver)

/-- R-58. 单步注入卡片后的水位单调不降，且成功注入卡片时水位至少达到该对象密级。 -/
theorem card_injection_monotone_raises_watermark (wm : SensLevel) (out : ResolveOutcome) :
    SensLevel.le wm (nextWatermark wm out) ∧
    (∀ lvl pub, out = .card lvl pub → SensLevel.le lvl (nextWatermark wm out)) := by
  cases out with
  | missing =>
    exact ⟨Nat.le_refl _, fun _ _ h => nomatch h⟩
  | providerStopped =>
    exact ⟨Nat.le_refl _, fun _ _ h => nomatch h⟩
  | card lvl pub =>
    simp only [nextWatermark, ResolveOutcome.card.injEq]
    refine ⟨(session_ingest_monotone wm lvl).1, ?_⟩
    intro l _ h
    rcases h with ⟨hl, _⟩
    subst hl
    exact (session_ingest_monotone wm lvl).2

/-- R-58. 回放折叠过程中的会话敏感水位单调不降。 -/
theorem replayRefs_fold_watermark_monotone (ctx : AccessCtx) (refs : List TargetObj)
    (acc : List ResolveOutcome) (wm : SensLevel) :
    SensLevel.le wm (refs.foldl (fun (a, w) obj =>
      let cur := { ctx with sessionWatermark := w }
      let out := renderCard cur obj
      (a ++ [out], nextWatermark w out)
    ) (acc, wm)).2 := by
  induction refs generalizing acc wm with
  | nil => exact Nat.le_refl _
  | cons r rs ih =>
    simp only [List.foldl_cons]
    have hStep : SensLevel.le wm (nextWatermark wm (renderCard { ctx with sessionWatermark := wm } r)) :=
      (card_injection_monotone_raises_watermark wm _).1
    exact Nat.le_trans hStep (ih (acc ++ [_]) _)

/-- R-58. 整轮引用回放不会降低会话敏感水位。 -/
theorem replay_watermark_monotone (ctx : AccessCtx) (refs : List TargetObj) :
    SensLevel.le ctx.sessionWatermark (replayRefs ctx refs).2 := by
  exact replayRefs_fold_watermark_monotone ctx refs [] ctx.sessionWatermark

/-- R-56 / #225. `rearview` 对象即使通过全部授权与水位门，返回的卡片也强制为 `publicOnly = true`（仅公开四列）。 -/
theorem rearview_always_public_only (ctx : AccessCtx) (obj : TargetObj) (lvl : SensLevel) (pub : Bool)
    (hKind : obj.kind = .rearview)
    (hCard : resolveRef ctx obj = .card lvl pub) :
    pub = true := by
  unfold resolveRef at hCard
  repeat (split at hCard <;> try cases hCard)
  simp [hKind]

/-- R-60. 单写者 `slotId` 命中结果必满足同 `sessionId`、同 `slotId` 且非重试/失败记录。 -/
theorem slot_never_crosses_fork_session (targetSession targetSlot : Nat)
    (events : List JournalSlotEvent) (ev : JournalSlotEvent)
    (h : resolveSlot targetSession targetSlot events = some ev) :
    ev.sessionId = targetSession ∧ ev.slotId = targetSlot ∧ ev.isRetryOrAttemptFailed = false := by
  unfold resolveSlot at h
  have hp := List.find?_some h
  simp only [Bool.and_eq_true, beq_iff_eq, Bool.not_eq_true'] at hp
  exact ⟨hp.1.1, hp.1.2, hp.2⟩

/-- R-60. 同链追加 `retry` 或 `attemptFailed` 事件不改变既有 `slotId` 的定位结果。 -/
theorem slot_stable_under_retry_append (targetSession targetSlot : Nat)
    (events : List JournalSlotEvent) (retryEv : JournalSlotEvent)
    (hRetry : retryEv.isRetryOrAttemptFailed = true) :
    resolveSlot targetSession targetSlot (events ++ [retryEv]) = resolveSlot targetSession targetSlot events := by
  induction events with
  | nil => simp [resolveSlot, hRetry]
  | cons e es ih =>
    simp only [List.cons_append, resolveSlot, List.find?_cons] at ih ⊢
    cases (e.sessionId == targetSession && e.slotId == targetSlot && !e.isRetryOrAttemptFailed)
    · exact ih
    · rfl

/-- R-60. 标记历史事件压缩标志（`isCompacted := true`）不改变 `slotId` 的命中位置与归属。 -/
theorem slot_stable_under_compaction_flag (targetSession targetSlot : Nat)
    (events : List JournalSlotEvent) :
    (resolveSlot targetSession targetSlot (events.map fun e => { e with isCompacted := true })).map
        (fun e => (e.seq, e.sessionId, e.slotId)) =
    (resolveSlot targetSession targetSlot events).map
        (fun e => (e.seq, e.sessionId, e.slotId)) := by
  induction events with
  | nil => rfl
  | cons e es ih =>
    simp only [List.map_cons, resolveSlot, List.find?_cons] at ih ⊢
    cases (e.sessionId == targetSession && e.slotId == targetSlot && !e.isRetryOrAttemptFailed)
    · exact ih
    · rfl

/-- R-60. 追加 `Fork` 产生的新 `sessionId` 记录绝不影响原 `sessionId` 的 `slotId` 解析结果。 -/
theorem slot_fork_copy_isolated (targetSession targetSlot : Nat)
    (events : List JournalSlotEvent) (forkEv : JournalSlotEvent)
    (hOther : forkEv.sessionId ≠ targetSession) :
    resolveSlot targetSession targetSlot (events ++ [forkEv]) = resolveSlot targetSession targetSlot events := by
  induction events with
  | nil =>
    simp [resolveSlot, beq_eq_false_iff_ne.mpr hOther]
  | cons e es ih =>
    simp only [List.cons_append, resolveSlot, List.find?_cons] at ih ⊢
    cases (e.sessionId == targetSession && e.slotId == targetSlot && !e.isRetryOrAttemptFailed)
    · exact ih
    · rfl

/-! ## M15 #334（R-87）安全性质证明 -/

/-- R-87. 即使项目、接线和资源回执均有效，也不能跨会话读取另一会话的灯下指针。 -/
theorem dengxia_other_session_is_missing (ctx : AccessCtx) (obj : TargetObj)
    (hDx : obj.kind = .dengxia)
    (hDiffSess : ctx.callerSession ≠ obj.targetSession) :
    resolveRef ctx obj = .missing := by
  have hScope : scopeAllowed ctx obj = false := by
    simp [scopeAllowed, hDx, hDiffSess]
  simp [resolveRef, isAuthorized, hScope]

/-- R-87. 登记归属绑定的充要条件：包 ID 与发布者指纹均非空且与提供方严格一致。 -/
theorem ownerMatches_some_iff (b : KindOwnerBinding) (p : ProviderIdentity) :
    ownerMatches (some b) p = true ↔
      b.packageId.isEmpty = false ∧ b.publisherFingerprint.isEmpty = false ∧
      p.packageId = b.packageId ∧ p.publisherFingerprint = b.publisherFingerprint := by
  simp [ownerMatches, Bool.and_eq_true, beq_iff_eq, and_assoc]

/-- R-87. 冒名应用（包 ID 不符、发布者指纹不符或登记指纹为空）解析受绑定指针种类恒坍缩为 `.missing`。 -/
theorem owner_mismatch_always_missing (b : KindOwnerBinding) (p : ProviderIdentity)
    (ctx : AccessCtx) (obj : TargetObj)
    (hBad : b.packageId.isEmpty = true ∨ b.publisherFingerprint.isEmpty = true ∨
            p.packageId ≠ b.packageId ∨ p.publisherFingerprint ≠ b.publisherFingerprint) :
    resolveOwnedRef (some b) p ctx obj = .missing := by
  have hFalse : ownerMatches (some b) p = false := by
    cases h : ownerMatches (some b) p with
    | false => rfl
    | true =>
      rw [ownerMatches_some_iff] at h
      rcases h with ⟨h1, h2, h3, h4⟩
      rcases hBad with hb | hb | hb | hb
      · simp [hb] at h1
      · simp [hb] at h2
      · exact (hb h3).elim
      · exact (hb h4).elim
  simp [resolveOwnedRef, hFalse]

/-- R-87. 冒名应用对存在/不存在或不同敏感度对象的返回恒为相同的 `.missing`（零存在性泄露）。 -/
theorem owner_mismatch_indistinguishable (b : KindOwnerBinding) (p : ProviderIdentity)
    (ctx : AccessCtx) (o1 o2 : TargetObj)
    (hMismatch : ownerMatches (some b) p = false) :
    resolveOwnedRef (some b) p ctx o1 = resolveOwnedRef (some b) p ctx o2 := by
  simp [resolveOwnedRef, hMismatch]

/-- R-87. 未限定单一归属（`none`）的指针种类完全沿用既有 `resolveRef` 行为（`note` 等不变）。 -/
theorem owner_none_matches_resolveRef (p : ProviderIdentity) (ctx : AccessCtx) (obj : TargetObj) :
    resolveOwnedRef none p ctx obj = resolveRef ctx obj := by
  simp [resolveOwnedRef, ownerMatches]

/-- R-87. `parseSpanSuffix` 若成功解析出段范围，必满足 `startPos < endPos`（严格左闭右开非空段）。 -/
theorem parseSpanSuffix_ordered (seg vol : String) (sp : ReferenceSpan)
    (h : parseSpanSuffix seg = .ok (vol, some sp)) :
    sp.startPos < sp.endPos := by
  unfold parseSpanSuffix at h
  cases hSplit : splitLastColon seg with
  | none => simp [hSplit] at h
  | some pair =>
    rcases pair with ⟨v, r⟩
    simp only [hSplit] at h
    split at h
    · cases h
    · split at h
      · cases h
      · cases hDash : r.splitOn "-" with
        | nil => simp [hDash] at h
        | cons sStr rest =>
          cases rest with
          | nil => simp [hDash] at h
          | cons eStr tail =>
            cases tail with
            | cons _ _ => simp [hDash] at h
            | nil =>
              simp only [hDash] at h
              cases hS : parseCanonicalNat sStr with
              | none => simp [hS] at h
              | some s =>
                cases hE : parseCanonicalNat eStr with
                | none => simp [hS, hE] at h
                | some e =>
                  simp only [hS, hE] at h
                  split at h
                  · rename_i hLt
                    cases h
                    exact hLt
                  · cases h

/-- R-87. 无冒号的卷号直接作为整卷指针解析，不产出段范围。 -/
theorem parseSpanSuffix_no_colon (seg : String) (h : splitLastColon seg = none) :
    parseSpanSuffix seg = .ok (seg, none) := by
  simp [parseSpanSuffix, h]

/-- R-87. 起止颠倒或相等（`e ≤ s`）的段范围一律被 `parseSpanSuffix` 拒收。 -/
theorem parseSpanSuffix_reversed_rejected (seg vol rangeStr sStr eStr : String) (s e : Nat)
    (hSplit : splitLastColon seg = some (vol, rangeStr))
    (hVolNonEmpty : vol.isEmpty = false)
    (hNotDot : (vol == "." || vol == "..") = false)
    (hDash : rangeStr.splitOn "-" = [sStr, eStr])
    (hS : parseCanonicalNat sStr = some s)
    (hE : parseCanonicalNat eStr = some e)
    (hGe : e ≤ s) :
    parseSpanSuffix seg = .error "INVALID_RANGE" := by
  have hNotLt : ¬(s < e) := by omega
  simp [parseSpanSuffix, hSplit, hVolNonEmpty, hNotDot, hDash, hS, hE, hNotLt]

theorem parseThreeParts_span_ordered (raw kind id item : String) (rule : KindRule)
    (ptr : ParsedPointer) (sp : ReferenceSpan)
    (hOk : parseThreeParts raw kind id item rule = .ok ptr)
    (hSpan : ptr.span = some sp) :
    sp.startPos < sp.endPos := by
  unfold parseThreeParts at hOk
  cases hAllow : rule.allowItemPath <;> simp [hAllow] at hOk
  cases hVal : validateIdSegment item <;> simp [hVal] at hOk
  cases hSuffix : rule.allowSpanSuffix <;> simp [hSuffix] at hOk
  · cases hOk; simp at hSpan
  · cases hRes : parseSpanSuffix item with
    | error _ => simp [hRes] at hOk
    | ok pair =>
      rcases pair with ⟨vol, optSp⟩
      simp [hRes] at hOk
      cases hOk
      simp only at hSpan
      subst hSpan
      exact parseSpanSuffix_ordered item vol sp hRes

theorem parseParts_span_ordered (rules : List KindRule) (raw : String) (parts : List String)
    (ptr : ParsedPointer) (sp : ReferenceSpan)
    (hOk : parseParts rules raw parts = .ok ptr)
    (hSpan : ptr.span = some sp) :
    sp.startPos < sp.endPos := by
  cases parts with
  | nil => simp [parseParts] at hOk
  | cons a t1 =>
    cases t1 with
    | nil => simp [parseParts] at hOk
    | cons b t2 =>
      cases t2 with
      | nil =>
        simp only [parseParts] at hOk
        cases hK : isValidKindSyntax a <;> simp [hK] at hOk
        cases hF : rules.find? (fun r => r.kind == a) <;> simp [hF] at hOk
        cases hV : validateIdSegment b <;> simp [hV] at hOk
        rename_i r
        cases hReq : r.requireItemPath <;> simp [hReq] at hOk
        cases hOk; simp at hSpan
      | cons c t3 =>
        cases t3 with
        | nil =>
          simp only [parseParts] at hOk
          cases hK : isValidKindSyntax a <;> simp [hK] at hOk
          cases hF : rules.find? (fun r => r.kind == a) <;> simp [hF] at hOk
          cases hV : validateIdSegment b <;> simp [hV] at hOk
          exact parseThreeParts_span_ordered raw a b c _ ptr sp hOk hSpan
        | cons d t4 =>
          cases t4 with
          | nil =>
            simp only [parseParts] at hOk
            cases hK : isValidKindSyntax a <;> simp [hK] at hOk
            cases hF : rules.find? (fun r => r.kind == a) <;> simp [hF] at hOk
            cases hV : validateIdSegment b <;> simp [hV] at hOk
            split at hOk
            · cases hOk
            · cases hSl : validateIdSegment d <;> simp [hSl] at hOk
              cases hOk; simp at hSpan
          | cons _ _ => simp [parseParts] at hOk

/-- R-87. 经统一内核 `parsePointerUri` 解析成功的任何带段范围指针必满足 `startPos < endPos`。 -/
theorem parsePointerUri_span_ordered (rules : List KindRule) (raw : String)
    (ptr : ParsedPointer) (sp : ReferenceSpan)
    (hOk : parsePointerUri rules raw = .ok ptr)
    (hSpan : ptr.span = some sp) :
    sp.startPos < sp.endPos := by
  unfold parsePointerUri at hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  exact parseParts_span_ordered rules raw _ ptr sp hOk hSpan

/-- R-56 / R-87. 含禁用字符（`#`、`?`、`%`、`\`、`@` 或空白）的 URI 一律被统一内核拒收为 `FORBIDDEN_CHAR`。 -/
theorem parsePointerUri_rejects_forbidden (rules : List KindRule) (raw : String)
    (hNonEmpty : raw.isEmpty = false)
    (hNoCtrl : hasControlChar raw = false)
    (hScheme : raw.startsWith uriScheme = true)
    (hRestNonEmpty : (raw.drop uriScheme.length).isEmpty = false)
    (hForbidden : hasForbiddenUriChar (raw.drop uriScheme.length) = true) :
    parsePointerUri rules raw = .error "FORBIDDEN_CHAR" := by
  simp [parsePointerUri, hNonEmpty, hNoCtrl, hScheme, hRestNonEmpty, hForbidden]

theorem parseParts_no_span_when_disabled (rules : List KindRule) (raw : String)
    (parts : List String) (ptr : ParsedPointer) (rule : KindRule)
    (hOk : parseParts rules raw parts = .ok ptr)
    (hFind : rules.find? (fun r => r.kind == ptr.kind) = some rule)
    (hDisabled : rule.allowSpanSuffix = false) :
    ptr.span = none := by
  cases parts with
  | nil => simp [parseParts] at hOk
  | cons a t1 =>
    cases t1 with
    | nil => simp [parseParts] at hOk
    | cons b t2 =>
      cases t2 with
      | nil =>
        simp only [parseParts] at hOk
        cases hK : isValidKindSyntax a <;> simp [hK] at hOk
        cases hF : rules.find? (fun r => r.kind == a) <;> simp [hF] at hOk
        cases hV : validateIdSegment b <;> simp [hV] at hOk
        rename_i r
        cases hReq : r.requireItemPath <;> simp [hReq] at hOk
        cases hOk; rfl
      | cons c t3 =>
        cases t3 with
        | nil =>
          simp only [parseParts] at hOk
          cases hK : isValidKindSyntax a <;> simp [hK] at hOk
          cases hF : rules.find? (fun r => r.kind == a) with
          | none => simp [hF] at hOk
          | some r0 =>
            simp only [hF] at hOk
            cases hV : validateIdSegment b <;> simp [hV] at hOk
            unfold parseThreeParts at hOk
            cases hAllow : r0.allowItemPath <;> simp [hAllow] at hOk
            cases hItemV : validateIdSegment c <;> simp [hItemV] at hOk
            cases hSuffix : r0.allowSpanSuffix with
            | false =>
              simp [hSuffix] at hOk
              cases hOk; rfl
            | true =>
              simp only [hSuffix, ite_true] at hOk
              cases hRes : parseSpanSuffix c with
              | error _ => simp [hRes] at hOk
              | ok pair =>
                rcases pair with ⟨vol, optSp⟩
                simp [hRes] at hOk
                cases hOk
                simp only [hF, Option.some.injEq] at hFind
                subst hFind
                simp [hDisabled] at hSuffix
        | cons d t4 =>
          cases t4 with
          | nil =>
            simp only [parseParts] at hOk
            cases hK : isValidKindSyntax a <;> simp [hK] at hOk
            cases hF : rules.find? (fun r => r.kind == a) <;> simp [hF] at hOk
            cases hV : validateIdSegment b <;> simp [hV] at hOk
            split at hOk
            · cases hOk
            · cases hSl : validateIdSegment d <;> simp [hSl] at hOk
              cases hOk; rfl
          | cons _ _ => simp [parseParts] at hOk

/-- R-56 / R-87. 未启用 `allowSpanSuffix` 的种类（如内置七类）经统一内核解析绝不产出段范围。 -/
theorem parsePointerUri_no_span_when_disabled (rules : List KindRule) (raw : String)
    (ptr : ParsedPointer) (rule : KindRule)
    (hOk : parsePointerUri rules raw = .ok ptr)
    (hFind : rules.find? (fun r => r.kind == ptr.kind) = some rule)
    (hDisabled : rule.allowSpanSuffix = false) :
    ptr.span = none := by
  unfold parsePointerUri at hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  split at hOk; · cases hOk
  exact parseParts_no_span_when_disabled rules raw _ ptr rule hOk hFind hDisabled

end Formal.References
