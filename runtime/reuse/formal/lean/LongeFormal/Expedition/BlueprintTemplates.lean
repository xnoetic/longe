/-
Source:
- src/Longe.Expedition.Logbook/BuiltinTemplateCatalog.cs
- src/Longe.Expedition.Logbook/PluginCatalogTemplateAdapter.cs
- src/Longe.PluginPackages/PluginExpeditionCatalog.cs
- web/packages/longe/client-expedition/src/client/blueprints/catalog.ts

Anchor:
- formal/lean/anchors/Expedition/BlueprintTemplates.yaml

Scope:
- Models builtin and verified external blueprint template catalog verification (`index.json` metadata,
  path confinement inside package/builtin root, 64-hex SHA-256 digest matching, closed schema validation,
  document ID match), update detection (`templateUpdated`), and fail-closed render gating.
- Abstracts away raw JSON byte parsing and SHA-256 compression internals (collision resistance modeled via
  abstract `Nat` digests).
-/

namespace LongeFormal.Expedition.BlueprintTemplates

/-- Digest verification outcome for a template catalog entry. -/
inductive TemplateVerifyError where
  | digestMismatch
  | blueprintInvalid
  deriving DecidableEq, Repr

/-- Manifest item coupled with the resolved file, digest, and schema observations. -/
structure ManifestItem where
  templateId : Nat
  filePresent : Bool
  pathConfined : Bool
  isHexSha256 : Bool
  declaredSha256 : Nat
  actualSha256 : Nat
  schemaValid : Bool
  docId : Nat
  deriving DecidableEq, Repr

/-- Verify a single builtin template entry following `BuiltinTemplateCatalog.LoadAndVerifyBuiltinTemplatesAsync`
    and `verifyBuiltinTemplateManifest`. -/
def verifyTemplateItem (item : ManifestItem) : Except TemplateVerifyError Nat :=
  if !(item.isHexSha256 && item.filePresent && item.pathConfined) then
    .error .digestMismatch
  else if item.actualSha256 != item.declaredSha256 then
    .error .digestMismatch
  else if !(item.schemaValid && item.docId == item.templateId) then
    .error .blueprintInvalid
  else
    .ok item.templateId

/-- Whether a template entry is usable in the verified catalog. -/
def itemUsable (item : ManifestItem) : Bool :=
  match verifyTemplateItem item with
  | .ok _ => true
  | .error _ => false

/-- Whole-manifest verification (`packageId == "builtin"`, non-empty, every item verified). -/
def verifyManifest (packageIsBuiltin : Bool) (items : List ManifestItem) : Bool :=
  packageIsBuiltin && !items.isEmpty && items.all itemUsable

/-- Update detection in `buildBlueprintCatalog`: only mismatched SHA-256 against origin template triggers `templateUpdated`. -/
def isTemplateUpdated (originSha : Option Nat) (savedSha : Option Nat) : Bool :=
  match originSha, savedSha with
  | some a, some b => a != b
  | _, _ => false

/-- Pixel render gate in `renderBlueprintPixels`: returns produced shape count (0 on failure). -/
def renderShapesCount (validationOk : Bool) (declaredShapes : Nat) : Nat :=
  if validationOk then declaredShapes else 0

/-- Digest consistency equivalence: a manifest entry is usable if and only if metadata, path confinement,
    actual SHA-256 equality with the manifest declaration, closed schema validity, and document ID all hold. -/
theorem template_digest_iff (item : ManifestItem) :
    itemUsable item = true ↔
      item.isHexSha256 = true ∧
      item.filePresent = true ∧
      item.pathConfined = true ∧
      item.actualSha256 = item.declaredSha256 ∧
      item.schemaValid = true ∧
      item.docId = item.templateId := by
  unfold itemUsable verifyTemplateItem
  cases hHex : item.isHexSha256 <;>
  cases hFile : item.filePresent <;>
  cases hPath : item.pathConfined <;>
  cases hSchema : item.schemaValid <;>
  simp <;>
  (by_cases hSha : item.actualSha256 = item.declaredSha256 <;>
   by_cases hId : item.docId = item.templateId <;>
   simp [hSha, hId])

/-- One-way usability corollary: any usable template has `actualSha256 = declaredSha256`. -/
theorem usable_implies_digest_eq (item : ManifestItem) (h : itemUsable item = true) :
    item.actualSha256 = item.declaredSha256 :=
  ((template_digest_iff item).mp h).2.2.2.1

/-- Manifest soundness: an accepted manifest has `packageId = "builtin"`, at least one template,
    and every listed item exists on disk inside the root, matches its SHA-256 digest, and passes schema validation. -/
theorem manifest_sound (pkgOk : Bool) (items : List ManifestItem)
    (h : verifyManifest pkgOk items = true) :
    pkgOk = true ∧ items ≠ [] ∧
      ∀ item ∈ items,
        item.filePresent = true ∧
        item.pathConfined = true ∧
        item.actualSha256 = item.declaredSha256 ∧
        item.schemaValid = true ∧
        item.docId = item.templateId := by
  unfold verifyManifest at h
  simp only [Bool.and_eq_true, Bool.not_eq_true', List.isEmpty_eq_false_iff,
    List.all_eq_true] at h
  rcases h with ⟨⟨hPkg, hNonEmpty⟩, hAll⟩
  refine ⟨hPkg, hNonEmpty, ?_⟩
  intro item hMem
  have hItem := (template_digest_iff item).mp (hAll item hMem)
  exact ⟨hItem.2.1, hItem.2.2.1, hItem.2.2.2.1, hItem.2.2.2.2.1, hItem.2.2.2.2.2⟩

/-- Any file tamper changing `actualSha256` fails closed with `digestMismatch`. -/
theorem tampered_digest_rejected (item : ManifestItem)
    (hHex : item.isHexSha256 = true)
    (hFile : item.filePresent = true)
    (hPath : item.pathConfined = true)
    (hTamper : item.actualSha256 ≠ item.declaredSha256) :
    verifyTemplateItem item = .error .digestMismatch ∧ itemUsable item = false := by
  unfold itemUsable verifyTemplateItem
  simp [hHex, hFile, hPath, bne_iff_ne, hTamper]

/-- Missing file or symlink escape fails closed with `digestMismatch`. -/
theorem missing_or_escaped_rejected (item : ManifestItem)
    (hMissing : item.filePresent = false ∨ item.pathConfined = false) :
    verifyTemplateItem item = .error .digestMismatch ∧ itemUsable item = false := by
  unfold itemUsable verifyTemplateItem
  cases hMissing with
  | inl h => simp [h]
  | inr h => simp [h]

/-- Schema failure fails closed with `blueprintInvalid` even when digest matches. -/
theorem invalid_schema_rejected (item : ManifestItem)
    (hHex : item.isHexSha256 = true)
    (hFile : item.filePresent = true)
    (hPath : item.pathConfined = true)
    (hSha : item.actualSha256 = item.declaredSha256)
    (hBad : item.schemaValid = false) :
    verifyTemplateItem item = .error .blueprintInvalid ∧ itemUsable item = false := by
  unfold itemUsable verifyTemplateItem
  simp [hHex, hFile, hPath, hSha, hBad]

/-- Empty manifests are rejected. -/
theorem empty_manifest_rejected (pkgOk : Bool) : verifyManifest pkgOk [] = false := by
  unfold verifyManifest
  simp

/-- Template update notice fires iff both digests exist and differ. -/
theorem template_update_detected (a b : Nat) :
    isTemplateUpdated (some a) (some b) = true ↔ a ≠ b := by
  unfold isTemplateUpdated
  simp [bne_iff_ne]

/-- Invalid blueprints produce zero rendered shapes (`renderBlueprintPixels` guard). -/
theorem render_requires_valid_blueprint (declaredShapes : Nat) :
    renderShapesCount false declaredShapes = 0 := by
  rfl

/-- External template entry validation candidate (`IExpeditionTemplateSource` / `ValidateExternalEntry`). -/
inductive ExternalEntryOutcome where
  | valid (templateId : Nat) (packageIsBuiltin : Bool) (isHexSha256 : Bool)
          (declaredSha256 actualSha256 : Nat) (schemaValid : Bool) (docId : Nat)
  | throwsOnValidate
  deriving DecidableEq, Repr

/-- External template source outcome (`IExpeditionTemplateSource.GetTemplatesAsync`). -/
inductive ExternalTemplateSource where
  | throwing
  | entries (items : List ExternalEntryOutcome)
  deriving DecidableEq, Repr

/-- Fault-isolated external entry validation matching `BuiltinTemplateCatalog.ValidateExternalEntry`. -/
def validateExternalEntry (e : ExternalEntryOutcome) (seenIds : List Nat) : Option Nat :=
  match e with
  | .throwsOnValidate => none
  | .valid tid pkgIsBuiltin isHex declSha actSha schemaOk docId =>
      if !pkgIsBuiltin && isHex && declSha == actSha && schemaOk && docId == tid &&
         !(seenIds.contains tid) then
        some tid
      else
        none

/-- Fold external template entries while skipping invalid, throwing, or duplicate-ID entries. -/
def foldExternalEntries (seen : List Nat) (items : List ExternalEntryOutcome) : List Nat :=
  match items with
  | [] => seen
  | e :: rest =>
      match validateExternalEntry e seen with
      | some tid => foldExternalEntries (seen ++ [tid]) rest
      | none => foldExternalEntries seen rest

/-- Fold registered `IExpeditionTemplateSource` providers, catching source-level exceptions. -/
def collectExternalSources (seen : List Nat) (sources : List ExternalTemplateSource) : List Nat :=
  match sources with
  | [] => seen
  | .throwing :: rest => collectExternalSources seen rest
  | .entries items :: rest =>
      collectExternalSources (foldExternalEntries seen items) rest

private def firstManifestError : List ManifestItem → Option TemplateVerifyError
  | [] => none
  | item :: rest =>
      match verifyTemplateItem item with
      | .error e => some e
      | .ok _ => firstManifestError rest

/-- Full `BuiltinTemplateCatalog.ListVerifiedTemplatesAsync`:
    1) Builtins are verified fail-closed via `LoadAndVerifyBuiltinTemplatesAsync`;
    2) Throwing/invalid external sources or entries are isolated and skipped without affecting builtins. -/
def listVerifiedTemplates (pkgIsBuiltin : Bool) (builtins : List ManifestItem)
    (externalSources : List ExternalTemplateSource) : Except TemplateVerifyError (List Nat) :=
  if !verifyManifest pkgIsBuiltin builtins then
    match firstManifestError builtins with
    | some e => .error e
    | none => .error .digestMismatch
  else
    .ok (collectExternalSources (builtins.map ManifestItem.templateId) externalSources)

private theorem foldExternalEntries_prefix (seen : List Nat) (items : List ExternalEntryOutcome) :
    ∃ extra, foldExternalEntries seen items = seen ++ extra := by
  induction items generalizing seen with
  | nil => exact ⟨[], by simp [foldExternalEntries]⟩
  | cons e rest ih =>
      unfold foldExternalEntries
      cases hVal : validateExternalEntry e seen with
      | none => exact ih seen
      | some tid =>
          rcases ih (seen ++ [tid]) with ⟨ex, hex⟩
          refine ⟨tid :: ex, ?_⟩
          dsimp only
          rw [hex, List.append_assoc]
          rfl

private theorem collectExternalSources_prefix (seen : List Nat) (sources : List ExternalTemplateSource) :
    ∃ extra, collectExternalSources seen sources = seen ++ extra := by
  induction sources generalizing seen with
  | nil => exact ⟨[], by simp [collectExternalSources]⟩
  | cons src rest ih =>
      cases src with
      | throwing => exact ih seen
      | entries items =>
          rcases foldExternalEntries_prefix seen items with ⟨ex1, hex1⟩
          rcases ih (foldExternalEntries seen items) with ⟨ex2, hex2⟩
          refine ⟨ex1 ++ ex2, ?_⟩
          simp only [collectExternalSources, hex1] at hex2 ⊢
          rw [hex2, List.append_assoc]

/-- Tampered, missing, or invalid official builtins ALWAYS fail closed regardless of external sources. -/
theorem builtin_tampering_still_fails_closed (pkgIsBuiltin : Bool) (builtins : List ManifestItem)
    (externalSources : List ExternalTemplateSource)
    (hBad : pkgIsBuiltin = false ∨ builtins = [] ∨ ∃ item ∈ builtins, itemUsable item = false) :
    ∃ e, listVerifiedTemplates pkgIsBuiltin builtins externalSources = .error e := by
  have hFail : verifyManifest pkgIsBuiltin builtins = false := by
    unfold verifyManifest
    rcases hBad with hPkg | hEmpty | ⟨item, hMem, hItem⟩
    · simp [hPkg]
    · simp [hEmpty]
    · cases hAll : builtins.all itemUsable
      · simp
      · rw [List.all_eq_true] at hAll
        have hOk := hAll item hMem
        rw [hItem] at hOk
        cases hOk
  unfold listVerifiedTemplates
  simp only [hFail, Bool.not_false, ↓reduceIte]
  cases firstManifestError builtins with
  | none => exact ⟨.digestMismatch, rfl⟩
  | some err => exact ⟨err, rfl⟩

/-- External source failures or invalid entries never abort catalog loading and preserve all verified
    official builtins at their exact prefix positions. -/
theorem external_source_failure_preserves_builtins (pkgIsBuiltin : Bool)
    (builtins : List ManifestItem) (externalSources : List ExternalTemplateSource)
    (hBuiltinsOk : verifyManifest pkgIsBuiltin builtins = true) :
    ∃ (out extra : List Nat),
      listVerifiedTemplates pkgIsBuiltin builtins externalSources = .ok out ∧
      out = builtins.map ManifestItem.templateId ++ extra ∧
      (∀ id ∈ builtins.map ManifestItem.templateId, id ∈ out) := by
  unfold listVerifiedTemplates
  simp only [hBuiltinsOk, Bool.not_true, Bool.false_eq_true, ↓reduceIte]
  rcases collectExternalSources_prefix (builtins.map ManifestItem.templateId) externalSources with ⟨extra, hPref⟩
  refine ⟨collectExternalSources (builtins.map ManifestItem.templateId) externalSources, extra, rfl, hPref, ?_⟩
  intro id hMem
  rw [hPref]
  exact List.mem_append.mpr (Or.inl hMem)

/-- External entries spoofing `packageId = "builtin"`, failing validation, or colliding with an already
    seen `templateId` are rejected without disrupting subsequent entries. -/
theorem external_spoof_builtin_package_rejected (tid declSha actSha docId : Nat)
    (isHex schemaOk : Bool) (seenIds : List Nat) :
    validateExternalEntry (.valid tid true isHex declSha actSha schemaOk docId) seenIds = none ∧
    validateExternalEntry .throwsOnValidate seenIds = none ∧
    (tid ∈ seenIds →
      validateExternalEntry (.valid tid false isHex declSha actSha schemaOk docId) seenIds = none) := by
  refine ⟨rfl, rfl, ?_⟩
  intro hMem
  unfold validateExternalEntry
  dsimp only
  rw [List.contains_iff_mem.mpr hMem]
  simp

/-- `decide` counterexamples verifying external source fault isolation vs builtin fail-closed tampering. -/
theorem external_isolation_counterexamples_decide :
    let validBuiltin : ManifestItem :=
      { templateId := 1, filePresent := true, pathConfined := true, isHexSha256 := true,
        declaredSha256 := 111, actualSha256 := 111, schemaValid := true, docId := 1 }
    let tamperedBuiltin : ManifestItem := { validBuiltin with actualSha256 := 999 }
    let goodExternal : ExternalEntryOutcome := .valid 2 false true 222 222 true 2
    let spoofedBuiltinPkg : ExternalEntryOutcome := .valid 3 true true 333 333 true 3
    let collidingId : ExternalEntryOutcome := .valid 1 false true 444 444 true 1
    (listVerifiedTemplates true [validBuiltin]
      [.throwing, .entries [.throwsOnValidate, spoofedBuiltinPkg, collidingId, goodExternal]] = .ok [1, 2]) ∧
    (listVerifiedTemplates true [tamperedBuiltin] [.entries [goodExternal]] = .error .digestMismatch) := by
  exact ⟨rfl, rfl⟩

end LongeFormal.Expedition.BlueprintTemplates
