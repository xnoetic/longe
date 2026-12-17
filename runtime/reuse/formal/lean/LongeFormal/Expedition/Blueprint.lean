/-
Source: src/Longe.Expedition.Logbook/BlueprintValidator.cs, web/packages/longe/client-expedition/src/client/blueprints/validate.ts, web/packages/longe/client-expedition/src/client/blueprints/schema.ts
Anchor: formal/lean/anchors/Expedition/Blueprint.yaml
Scope: Pure constructive formalization of G18 closed blueprint format (`longe.expedition.blueprint/v1`): total deterministic validator (`validate_total`), closed-world rejection for unknown parts, unknown/executable fields, oversized pixels (>48×48), palette violations, missing outline, and unknown anchors (`closed_rejects`), fail-closed rendering invariant (`reject_never_drawn`, H2), and data-not-code property allowlist disjointness (`no_code_field`).

## Modeling Assumptions
- Raw blueprint inputs capture object properties (`topLevelKeys`), schema string, kind, parts list, optional pixel grid `(w, h, rows)` where each pixel cell is classified into `{ transparent, outline, body, highlight, invalid }`, placement anchor `(anchor, w, h)`, and optional external/source/fields/rules metadata.
- The 44 official parts and 5 official anchors match `BlueprintValidator.ApprovedParts` / `PART_CATALOG` and `BlueprintValidator.ApprovedAnchors` / `APPROVED_ANCHORS`.
- Rendering takes a raw blueprint and calls `validateBlueprint`; only `ok = true` permits emitting draw primitives.

## What Is Abstracted Away
- Reverse-DNS character-by-character parsing details (`IsValidReverseDnsId`), UTF-8 control-char checks, and `Uri.TryCreate` host validation.
- SHA-256 canonicalization (`NormalizeAndHash`) and builtin template digest verification (`BuiltinTemplateCatalog`).
-/

namespace LongeFormal.Expedition.Blueprint

/-- Maximum limits matching `BlueprintValidator` and `schema.ts`. -/
def maxBlueprintParts : Nat := 32
def maxBlueprintFields : Nat := 4
def maxBlueprintRules : Nat := 16
def maxPixelDimension : Nat := 48
def maxPartCoord : Int := 64
def maxPartSize : Int := 64
def maxPlacementSpan : Int := 32

/-- Closed top-level schema allowlist (`TopLevelAllowedProperties`). -/
def topLevelAllowedProperties : List String :=
  ["schema", "id", "kind", "name", "parts", "pixel", "placement", "external", "source", "fields", "rules"]

/-- Forbidden executable / script / markup property names (§6.5 data-not-code boundary). -/
def executableFieldNames : List String :=
  ["script", "html", "url", "eval", "code", "onclick", "onload", "onerror", "javascript", "iframe"]

/-- Closed 5 camp placement anchors (`ApprovedAnchors`). -/
def approvedAnchors : List String :=
  ["yard-side", "camp-edge", "plaza", "north-wall", "south-gate"]

/-- Closed 5 board component kinds (`AllowedComponents`). -/
def approvedComponents : List String :=
  ["number", "list", "bars", "sparkline", "link"]

/-- Canonical 13 `tool-family` IDs shared across `BlueprintValidator` / `schema.ts` / `mapping.ts`. -/
def canonicalToolFamilies : List String :=
  [ "read", "search", "write", "edit", "commands", "code",
    "webSearch", "webFetch", "subagents", "plan", "questions", "pact", "tools" ]

/-- Closed 44 official building/prop parts (`ApprovedParts` / `PART_CATALOG`). -/
def approvedParts : List String :=
  [ "wall/plaster", "wall/timber", "wall/plank", "wall/stone", "wall/notice", "wall/shelf",
    "floor/wood", "floor/stone", "floor/grass", "floor/dirt", "floor/deck", "floor/water",
    "floor/stone-path", "floor/rug",
    "roof/shingle-red", "roof/shingle-blue", "roof/shingle-green", "roof/plank",
    "prop/bench", "prop/flag", "prop/sign", "prop/statue", "prop/fountain", "prop/fence",
    "prop/pumpkin", "prop/scarecrow", "prop/bed", "prop/desk", "prop/chair", "prop/stool",
    "prop/table", "prop/bookshelf", "prop/cabinet", "prop/cauldron", "prop/barrel", "prop/crate",
    "plant/pine", "plant/fruittree", "plant/bush", "plant/flowerbed", "plant/potted",
    "light/lamp", "light/lantern", "light/candle" ]

/-- Pixel cell palette class (`transparent` = `.`, `outline` = dark uppercase, `body` = lowercase, `highlight` = `1..4`, `invalid`). -/
inductive PixelCell where
  | transparent
  | outline
  | body
  | highlight
  | invalid
  deriving DecidableEq, Repr

/-- Structured validation error codes matching `BlueprintValidator` / `validate.ts`. -/
inductive ValidationErrorCode where
  | unknownField
  | invalidSchema
  | invalidKind
  | tooManyParts
  | unknownPart
  | invalidPartBounds
  | pixelTooLarge
  | rowWidthMismatch
  | paletteViolation
  | missingOutline
  | unknownAnchor
  | invalidPlacementSize
  | tooManyFields
  | invalidFieldKey
  | invalidFieldComponent
  | invalidFieldOrder
  | tooManyRules
  | invalidRule
  | unknownToolFamily
  deriving DecidableEq, Repr

/-- Single blueprint part entry (`0 ≤ x,y ≤ 64`, `1 ≤ w,h ≤ 64`). -/
structure PartSpec where
  part : String
  x : Int
  y : Int
  w : Int
  h : Int
  deriving DecidableEq, Repr

/-- Optional custom pixel block (`≤ 48 × 48`). -/
structure PixelGrid where
  w : Nat
  h : Nat
  rows : List (List PixelCell)
  deriving DecidableEq, Repr

/-- Blueprint placement entry (`anchor ∈ approvedAnchors`, `1 ≤ w,h ≤ 32`). -/
structure PlacementSpec where
  anchor : String
  w : Int
  h : Int
  deriving DecidableEq, Repr

/-- Field `component` value (`missingOrNull` is rejected; string must be in `approvedComponents`). -/
inductive ComponentSpec where
  | missingOrNull
  | string (name : String)
  deriving DecidableEq, Repr

/-- Field `order` value (`omitted` or `intVal` is valid; explicit `nullValue` or `invalidType` is rejected). -/
inductive OrderSpec where
  | omitted
  | intVal (n : Int)
  | nullValue
  | invalidType
  deriving DecidableEq, Repr

/-- Blueprint telemetry field binding specification. -/
structure FieldSpec where
  keyNonEmpty : Bool := true
  component : ComponentSpec
  order : OrderSpec := .omitted
  deriving DecidableEq, Repr

/-- Blueprint attribution rule kinds. -/
inductive RuleKindSpec where
  | toolFamily
  | toolName
  | workspace
  | unknown
  deriving DecidableEq, Repr

/-- Blueprint attribution rule specification. -/
structure RuleSpec where
  kind : RuleKindSpec
  value : String
  deriving DecidableEq, Repr

/-- Blueprint kind (`building | pet | crop`). -/
inductive BlueprintKind where
  | building
  | pet
  | crop
  deriving DecidableEq, Repr

/-- Raw blueprint submission modeled cleanly with property keys and structured body. -/
structure BlueprintInput where
  topLevelKeys : List String
  schema : String
  kind : Option BlueprintKind
  parts : List PartSpec
  pixel : Option PixelGrid
  placement : PlacementSpec
  fields : List FieldSpec := []
  rules : List RuleSpec := []
  deriving DecidableEq, Repr

/-- Validation result (`{ ok, errors }`). -/
structure ValidationResult where
  ok : Bool
  errors : List ValidationErrorCode
  deriving DecidableEq, Repr

/-- Safe list indexing helper returning `.transparent` outside bounds. -/
def pixelAt (rows : List (List PixelCell)) (y x : Nat) : PixelCell :=
  match rows[y]? with
  | some row => (row[x]?).getD .transparent
  | none => .transparent

/-- Check whether pixel `(x, y)` touches border or 4-neighbor transparent void. -/
def touchesVoid (w h : Nat) (rows : List (List PixelCell)) (y x : Nat) : Bool :=
  x == 0 || x + 1 == w || y == 0 || y + 1 == h ||
  pixelAt rows y (x - 1) == .transparent ||
  pixelAt rows y (x + 1) == .transparent ||
  pixelAt rows (y - 1) x == .transparent ||
  pixelAt rows (y + 1) x == .transparent

/-- Check all coordinates in `[0, h) × [0, w)` for palette validity, opaqueness, and outline enclosure. -/
def pixelCoords (w h : Nat) : List (Nat × Nat) :=
  (List.range h).flatMap (fun y => (List.range w).map (fun x => (y, x)))

/-- Validate top-level keys against closed allowlist (`additionalProperties: false`). -/
def checkAllowedTopKeys (keys : List String) : List ValidationErrorCode :=
  (keys.filter (fun k => !topLevelAllowedProperties.contains k)).map (fun _ => .unknownField)

/-- Check part coordinates (`0 ≤ x, y ≤ 64`) and spans (`1 ≤ w, h ≤ 64`). -/
def validPartBounds (p : PartSpec) : Bool :=
  if (0 : Int) ≤ p.x ∧ p.x ≤ maxPartCoord ∧
     (0 : Int) ≤ p.y ∧ p.y ≤ maxPartCoord ∧
     (1 : Int) ≤ p.w ∧ p.w ≤ maxPartSize ∧
     (1 : Int) ≤ p.h ∧ p.h ≤ maxPartSize then
    true
  else
    false

/-- Validate part list (`≤ 32` items, closed `approvedParts`, valid coordinates & sizes). -/
def validateParts (parts : List PartSpec) : List ValidationErrorCode :=
  if parts.length > maxBlueprintParts then
    [.tooManyParts]
  else
    (parts.filter (fun p => !approvedParts.contains p.part)).map (fun _ => .unknownPart) ++
    (parts.filter (fun p => !validPartBounds p)).map (fun _ => .invalidPartBounds)

/-- Validate optional pixel grid (`1 ≤ w, h ≤ 48`, exact row widths, palette chars, opaque & outline check). -/
def validatePixel : Option PixelGrid → List ValidationErrorCode
  | none => []
  | some px =>
    if px.w == 0 || px.h == 0 || px.w > maxPixelDimension || px.h > maxPixelDimension then
      [.pixelTooLarge]
    else if px.rows.length != px.h || px.rows.any (fun row => row.length != px.w) then
      [.rowWidthMismatch]
    else
      let coords := pixelCoords px.w px.h
      let hasInvalidChar := coords.any (fun (y, x) => pixelAt px.rows y x == .invalid)
      if hasInvalidChar then
        [.paletteViolation]
      else
        let hasOpaque := coords.any (fun (y, x) => pixelAt px.rows y x != .transparent)
        if !hasOpaque then
          [.missingOutline]
        else
          let missingEdge := coords.any (fun (y, x) =>
            let cell := pixelAt px.rows y x
            cell != .transparent && touchesVoid px.w px.h px.rows y x && cell != .outline)
          if missingEdge then [.missingOutline] else []

/-- Check placement dimensions (`1 ≤ w, h ≤ 32`). -/
def validPlacementSize (pl : PlacementSpec) : Bool :=
  if (1 : Int) ≤ pl.w ∧ pl.w ≤ maxPlacementSpan ∧
     (1 : Int) ≤ pl.h ∧ pl.h ≤ maxPlacementSpan then
    true
  else
    false

/-- Validate placement anchor & dimensions (`1 ≤ w, h ≤ 32`, `anchor ∈ approvedAnchors`). -/
def validatePlacement (pl : PlacementSpec) : List ValidationErrorCode :=
  let anchorErr := if approvedAnchors.contains pl.anchor then [] else [.unknownAnchor]
  let sizeErr := if validPlacementSize pl then [] else [.invalidPlacementSize]
  anchorErr ++ sizeErr

/-- Validate single telemetry field (`keyNonEmpty`, non-null `component ∈ approvedComponents`, non-null `order`). -/
def validateField (f : FieldSpec) : List ValidationErrorCode :=
  let keyErr := if f.keyNonEmpty then [] else [.invalidFieldKey]
  let compErr :=
    match f.component with
    | .missingOrNull => [.invalidFieldComponent]
    | .string name => if approvedComponents.contains name then [] else [.invalidFieldComponent]
  let orderErr :=
    match f.order with
    | .omitted | .intVal _ => []
    | .nullValue | .invalidType => [.invalidFieldOrder]
  keyErr ++ compErr ++ orderErr

/-- Validate telemetry fields (`≤ 4` entries). -/
def validateFields (fields : List FieldSpec) : List ValidationErrorCode :=
  if fields.length > maxBlueprintFields then
    [.tooManyFields]
  else
    fields.flatMap validateField

/-- Validate single attribution rule (`value ≠ ""`, `kind ≠ .unknown`, `tool-family ∈ canonicalToolFamilies`). -/
def validateRule (r : RuleSpec) : List ValidationErrorCode :=
  if r.value == "" || r.kind == .unknown then
    [.invalidRule]
  else
    match r.kind with
    | .toolFamily => if canonicalToolFamilies.contains r.value then [] else [.unknownToolFamily]
    | .toolName | .workspace | .unknown => []

/-- Validate attribution rules (`≤ 16` entries). -/
def validateRules (rules : List RuleSpec) : List ValidationErrorCode :=
  if rules.length > maxBlueprintRules then
    [.tooManyRules]
  else
    rules.flatMap validateRule

/-- Total deterministic validator matching `BlueprintValidator.Validate` and `validateBlueprint`. -/
def validateBlueprint (bp : BlueprintInput) : ValidationResult :=
  let keyErrs := checkAllowedTopKeys bp.topLevelKeys
  let schemaErrs := if bp.schema == "longe.expedition.blueprint/v1" then [] else [.invalidSchema]
  let kindErrs := match bp.kind with | some _ => [] | none => [.invalidKind]
  let partErrs := validateParts bp.parts
  let pixelErrs := validatePixel bp.pixel
  let placeErrs := validatePlacement bp.placement
  let fieldErrs := validateFields bp.fields
  let ruleErrs := validateRules bp.rules
  let allErrs := keyErrs ++ schemaErrs ++ kindErrs ++ partErrs ++ pixelErrs ++ placeErrs ++ fieldErrs ++ ruleErrs
  { ok := allErrs.isEmpty, errors := allErrs }

/-- Render output: either rejection notice with zero draw calls, or validated draw commands. -/
inductive RenderOutput where
  | rejectionNotice (firstCode : ValidationErrorCode) (drawCalls : List String)
  | drawn (drawCalls : List String)
  deriving DecidableEq, Repr

/-- Render only after full validation passes (`blueprintRejectionNotice` / §4 fail-closed gate). -/
def renderBlueprint (bp : BlueprintInput) : RenderOutput :=
  let res := validateBlueprint bp
  match res.ok, res.errors with
  | true, _ => .drawn (bp.parts.map PartSpec.part)
  | false, err :: _ => .rejectionNotice err []
  | false, [] => .rejectionNotice .invalidSchema []

/-- Extract draw calls emitted by `renderBlueprint`. -/
def drawCallsOf : RenderOutput → List String
  | .rejectionNotice _ calls => calls
  | .drawn calls => calls

/-- G18: `validateBlueprint` is a total deterministic function returning `ok = true` iff `errors = []`. -/
theorem validate_total (bp : BlueprintInput) :
    let res := validateBlueprint bp
    (res.ok = true ∧ res.errors = []) ∨ (res.ok = false ∧ res.errors ≠ []) := by
  dsimp only
  unfold validateBlueprint
  dsimp only
  cases h :
    (checkAllowedTopKeys bp.topLevelKeys ++
      (if bp.schema == "longe.expedition.blueprint/v1" then [] else [.invalidSchema]) ++
      (match bp.kind with | some _ => [] | none => [.invalidKind]) ++
      validateParts bp.parts ++
      validatePixel bp.pixel ++
      validatePlacement bp.placement ++
      validateFields bp.fields ++
      validateRules bp.rules) with
  | nil => left; exact ⟨rfl, rfl⟩
  | cons e es => right; exact ⟨rfl, List.cons_ne_nil e es⟩

private theorem append_nonempty_if_part {a b c d e f g h : List ValidationErrorCode}
    (hNon : a ≠ [] ∨ b ≠ [] ∨ c ≠ [] ∨ d ≠ [] ∨ e ≠ [] ∨ f ≠ [] ∨ g ≠ [] ∨ h ≠ []) :
    a ++ b ++ c ++ d ++ e ++ f ++ g ++ h ≠ [] := by
  intro heq
  simp only [List.append_eq_nil_iff] at heq
  rcases heq with ⟨⟨⟨⟨⟨⟨⟨ha, hb⟩, hc⟩, hd⟩, he⟩, hf⟩, hg⟩, hh⟩
  rcases hNon with hx | hx | hx | hx | hx | hx | hx | hx <;> contradiction

private theorem validate_fails_of_errors (bp : BlueprintInput)
    (h : checkAllowedTopKeys bp.topLevelKeys ≠ [] ∨
         (if bp.schema == "longe.expedition.blueprint/v1" then [] else [ValidationErrorCode.invalidSchema]) ≠ [] ∨
         (match bp.kind with | some _ => [] | none => [ValidationErrorCode.invalidKind]) ≠ [] ∨
         validateParts bp.parts ≠ [] ∨
         validatePixel bp.pixel ≠ [] ∨
         validatePlacement bp.placement ≠ [] ∨
         validateFields bp.fields ≠ [] ∨
         validateRules bp.rules ≠ []) :
    (validateBlueprint bp).ok = false := by
  unfold validateBlueprint
  dsimp only
  have hne := append_nonempty_if_part h
  cases hlist :
    (checkAllowedTopKeys bp.topLevelKeys ++
      (if bp.schema == "longe.expedition.blueprint/v1" then [] else [.invalidSchema]) ++
      (match bp.kind with | some _ => [] | none => [.invalidKind]) ++
      validateParts bp.parts ++
      validatePixel bp.pixel ++
      validatePlacement bp.placement ++
      validateFields bp.fields ++
      validateRules bp.rules) with
  | nil => exact absurd hlist hne
  | cons x xs => rfl

/-- Rejects unregistered part names (`unknown-part`). -/
theorem rejects_unknown_part (bp : BlueprintInput) (p : PartSpec)
    (hCount : bp.parts.length ≤ maxBlueprintParts)
    (hMem : p ∈ bp.parts) (hUnknown : approvedParts.contains p.part = false) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; left
  unfold validateParts
  have hnotgt : ¬ (bp.parts.length > maxBlueprintParts) := Nat.not_lt_of_ge hCount
  simp only [hnotgt, ↓reduceIte, ne_eq, List.append_eq_nil_iff, List.map_eq_nil_iff, List.filter_eq_nil_iff]
  intro ⟨hAll, _⟩
  have hp := hAll p hMem
  rw [hUnknown] at hp
  exact absurd rfl hp

/-- Rejects any unknown field outside the closed schema allowlist (`unknown-field`). -/
theorem rejects_unknown_field (bp : BlueprintInput) (k : String)
    (hMem : k ∈ bp.topLevelKeys) (hUnknown : topLevelAllowedProperties.contains k = false) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  left
  unfold checkAllowedTopKeys
  simp only [ne_eq, List.map_eq_nil_iff, List.filter_eq_nil_iff]
  intro hAll
  have hk := hAll k hMem
  simp at hk hUnknown
  exact hUnknown hk

/-- Rejects oversized or zero-dimension pixel grids (`pixel-too-large`). -/
theorem rejects_oversize_pixel (bp : BlueprintInput) (px : PixelGrid)
    (hPx : bp.pixel = some px)
    (hBig : px.w = 0 ∨ px.h = 0 ∨ px.w > maxPixelDimension ∨ px.h > maxPixelDimension) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; right; left
  rw [hPx]
  unfold validatePixel
  have hcond : (px.w == 0 || px.h == 0 || px.w > maxPixelDimension || px.h > maxPixelDimension) = true := by
    rcases hBig with h | h | h | h <;> simp [h]
  simp [hcond]

/-- Rejects pixel grids containing any non-palette cell (`palette-violation`). -/
theorem rejects_bad_palette_char (bp : BlueprintInput) (px : PixelGrid)
    (hPx : bp.pixel = some px)
    (hDims : px.w > 0 ∧ px.h > 0 ∧ px.w ≤ maxPixelDimension ∧ px.h ≤ maxPixelDimension)
    (hShape : px.rows.length = px.h ∧ ∀ r ∈ px.rows, r.length = px.w)
    (y x : Nat) (hy : y < px.h) (hx : x < px.w)
    (hBad : pixelAt px.rows y x = .invalid) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; right; left
  rw [hPx]
  unfold validatePixel
  have hdimfalse : (px.w == 0 || px.h == 0 || px.w > maxPixelDimension || px.h > maxPixelDimension) = false := by
    rcases hDims with ⟨hw0, hh0, hwm, hhm⟩
    have h1 : (px.w == 0) = false := by simpa using Nat.ne_of_gt hw0
    have h2 : (px.h == 0) = false := by simpa using Nat.ne_of_gt hh0
    have h3 : ¬ (px.w > maxPixelDimension) := Nat.not_lt_of_ge hwm
    have h4 : ¬ (px.h > maxPixelDimension) := Nat.not_lt_of_ge hhm
    simp [h1, h2, h3, h4]
  have hshapefalse : (px.rows.length != px.h || px.rows.any (fun row => row.length != px.w)) = false := by
    simp [hShape.1]
    intro r hr
    exact hShape.2 r hr
  have hCoordMem : (y, x) ∈ pixelCoords px.w px.h := by
    simp only [pixelCoords, List.mem_flatMap, List.mem_map, List.mem_range]
    exact ⟨y, hy, x, hx, rfl⟩
  have hAnyBad : (pixelCoords px.w px.h).any (fun (yy, xx) => pixelAt px.rows yy xx == .invalid) = true := by
    rw [List.any_eq_true]
    exact ⟨(y, x), hCoordMem, by simp [hBad]⟩
  simp [hdimfalse, hshapefalse, hAnyBad]

/-- Rejects pixel grids with no opaque pixels or with an opaque boundary/void-adjacent non-outline pixel (`missing-outline`). -/
theorem rejects_missing_outline (bp : BlueprintInput) (px : PixelGrid)
    (hPx : bp.pixel = some px)
    (hDims : px.w > 0 ∧ px.h > 0 ∧ px.w ≤ maxPixelDimension ∧ px.h ≤ maxPixelDimension)
    (hShape : px.rows.length = px.h ∧ ∀ r ∈ px.rows, r.length = px.w)
    (y x : Nat) (hy : y < px.h) (hx : x < px.w)
    (hOpaque : pixelAt px.rows y x ≠ .transparent)
    (hVoid : touchesVoid px.w px.h px.rows y x = true)
    (hNotOutline : pixelAt px.rows y x ≠ .outline) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; right; left
  rw [hPx]
  unfold validatePixel
  have hdimfalse : (px.w == 0 || px.h == 0 || px.w > maxPixelDimension || px.h > maxPixelDimension) = false := by
    rcases hDims with ⟨hw0, hh0, hwm, hhm⟩
    have h1 : (px.w == 0) = false := by simpa using Nat.ne_of_gt hw0
    have h2 : (px.h == 0) = false := by simpa using Nat.ne_of_gt hh0
    have h3 : ¬ (px.w > maxPixelDimension) := Nat.not_lt_of_ge hwm
    have h4 : ¬ (px.h > maxPixelDimension) := Nat.not_lt_of_ge hhm
    simp [h1, h2, h3, h4]
  have hshapefalse : (px.rows.length != px.h || px.rows.any (fun row => row.length != px.w)) = false := by
    simp [hShape.1]
    intro r hr
    exact hShape.2 r hr
  simp only [hdimfalse, hshapefalse, Bool.false_eq_true, ↓reduceIte]
  by_cases hChar : (pixelCoords px.w px.h).any (fun (yy, xx) => pixelAt px.rows yy xx == .invalid) = true
  · simp [hChar]
  · simp only [hChar, Bool.false_eq_true, ↓reduceIte]
    have hCoordMem : (y, x) ∈ pixelCoords px.w px.h := by
      simp only [pixelCoords, List.mem_flatMap, List.mem_map, List.mem_range]
      exact ⟨y, hy, x, hx, rfl⟩
    have hAnyOpaque : (pixelCoords px.w px.h).any (fun (yy, xx) => pixelAt px.rows yy xx != .transparent) = true := by
      rw [List.any_eq_true]
      exact ⟨(y, x), hCoordMem, by simpa [bne_iff_ne] using hOpaque⟩
    have hEdge : (pixelCoords px.w px.h).any (fun (yy, xx) =>
        let cell := pixelAt px.rows yy xx
        cell != .transparent && touchesVoid px.w px.h px.rows yy xx && cell != .outline) = true := by
      rw [List.any_eq_true]
      refine ⟨(y, x), hCoordMem, ?_⟩
      simp [bne_iff_ne, hOpaque, hVoid, hNotOutline]
    simp [hAnyOpaque, hEdge]

private theorem validPlacementSize_false_of_invalid (pl : PlacementSpec)
    (h : pl.w < 1 ∨ pl.w > maxPlacementSpan ∨ pl.h < 1 ∨ pl.h > maxPlacementSpan) :
    validPlacementSize pl = false := by
  unfold validPlacementSize maxPlacementSpan
  simp only [maxPlacementSpan] at h
  split
  · next hOk => omega
  · rfl

private theorem validPartBounds_false_of_invalid (p : PartSpec)
    (h : p.x < 0 ∨ p.x > maxPartCoord ∨ p.y < 0 ∨ p.y > maxPartCoord ∨
         p.w < 1 ∨ p.w > maxPartSize ∨ p.h < 1 ∨ p.h > maxPartSize) :
    validPartBounds p = false := by
  unfold validPartBounds maxPartCoord maxPartSize
  simp only [maxPartCoord, maxPartSize] at h
  split
  · next hOk => omega
  · rfl

private theorem flatMap_ne_nil_of_mem {α β : Type} (f : α → List β) (xs : List α) (x : α)
    (hx : x ∈ xs) (hne : f x ≠ []) : xs.flatMap f ≠ [] := by
  intro heq
  cases hfx : f x with
  | nil => exact hne hfx
  | cons y _ =>
      have hy : y ∈ xs.flatMap f := List.mem_flatMap.mpr ⟨x, hx, by simp [hfx]⟩
      rw [heq] at hy
      cases hy

/-- Rejects unknown placement anchors (`unknown-anchor`). -/
theorem rejects_unknown_anchor (bp : BlueprintInput)
    (hBadAnchor : approvedAnchors.contains bp.placement.anchor = false) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; right; right; left
  unfold validatePlacement
  rw [hBadAnchor]
  simp

/-- Rejects placement dimensions outside `1 ≤ w, h ≤ 32` (`invalid-placement-size`). -/
theorem rejects_invalid_placement_size (bp : BlueprintInput)
    (hBadSize : bp.placement.w < 1 ∨ bp.placement.w > maxPlacementSpan ∨
                bp.placement.h < 1 ∨ bp.placement.h > maxPlacementSpan) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; right; right; left
  unfold validatePlacement
  rw [validPlacementSize_false_of_invalid bp.placement hBadSize]
  cases approvedAnchors.contains bp.placement.anchor <;> simp

/-- Rejects parts with out-of-bounds coordinates (`0 ≤ x, y ≤ 64`) or spans (`1 ≤ w, h ≤ 64`). -/
theorem rejects_invalid_part_bounds (bp : BlueprintInput) (p : PartSpec)
    (hCount : bp.parts.length ≤ maxBlueprintParts)
    (hMem : p ∈ bp.parts)
    (hBad : p.x < 0 ∨ p.x > maxPartCoord ∨ p.y < 0 ∨ p.y > maxPartCoord ∨
            p.w < 1 ∨ p.w > maxPartSize ∨ p.h < 1 ∨ p.h > maxPartSize) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; left
  unfold validateParts
  have hnotgt : ¬ (bp.parts.length > maxBlueprintParts) := Nat.not_lt_of_ge hCount
  simp only [hnotgt, ↓reduceIte, ne_eq, List.append_eq_nil_iff, List.map_eq_nil_iff, List.filter_eq_nil_iff]
  intro ⟨_, hAllBounds⟩
  have hp := hAllBounds p hMem
  have hFalse := validPartBounds_false_of_invalid p hBad
  simp [hFalse] at hp

/-- Rejects any field whose `component` is missing/null/unapproved or whose `order` is explicit `null`/non-integer. -/
theorem rejects_null_component_or_order (bp : BlueprintInput) (f : FieldSpec)
    (hCount : bp.fields.length ≤ maxBlueprintFields)
    (hMem : f ∈ bp.fields)
    (hBad : f.component = .missingOrNull ∨
            (∀ name, f.component = .string name → approvedComponents.contains name = false) ∨
            f.order = .nullValue ∨
            f.order = .invalidType) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; right; right; right; left
  unfold validateFields
  have hnotgt : ¬ (bp.fields.length > maxBlueprintFields) := Nat.not_lt_of_ge hCount
  simp only [hnotgt, ↓reduceIte]
  apply flatMap_ne_nil_of_mem validateField bp.fields f hMem
  unfold validateField
  rcases hBad with hComp | hCompName | hOrder | hOrder
  · simp [hComp]
  · cases hc : f.component with
    | missingOrNull => simp
    | string s =>
        have hBadName := hCompName s hc
        dsimp only
        rw [hBadName]
        simp
  · simp [hOrder]
  · simp [hOrder]

/-- Rejects `tool-family` rules outside the canonical 13 `tool-family` IDs. -/
theorem rejects_unknown_tool_family (bp : BlueprintInput) (r : RuleSpec)
    (hCount : bp.rules.length ≤ maxBlueprintRules)
    (hMem : r ∈ bp.rules)
    (hKind : r.kind = .toolFamily)
    (hBadFam : canonicalToolFamilies.contains r.value = false) :
    (validateBlueprint bp).ok = false := by
  apply validate_fails_of_errors
  right; right; right; right; right; right; right
  unfold validateRules
  have hnotgt : ¬ (bp.rules.length > maxBlueprintRules) := Nat.not_lt_of_ge hCount
  simp only [hnotgt, ↓reduceIte]
  apply flatMap_ne_nil_of_mem validateRule bp.rules r hMem
  unfold validateRule
  rw [hKind]
  cases hEmpty : (r.value == "")
  · simp only [Bool.false_or]
    rw [hBadFam]
    simp
  · simp

/-- Combined closed-world rejection theorem across all blueprint validation families. -/
theorem closed_rejects (bp : BlueprintInput) :
    ((∃ p ∈ bp.parts, bp.parts.length ≤ maxBlueprintParts ∧ approvedParts.contains p.part = false) ∨
     (∃ p ∈ bp.parts, bp.parts.length ≤ maxBlueprintParts ∧
        (p.x < 0 ∨ p.x > maxPartCoord ∨ p.y < 0 ∨ p.y > maxPartCoord ∨
         p.w < 1 ∨ p.w > maxPartSize ∨ p.h < 1 ∨ p.h > maxPartSize)) ∨
     (∃ k ∈ bp.topLevelKeys, topLevelAllowedProperties.contains k = false) ∨
     (∃ px, bp.pixel = some px ∧ (px.w = 0 ∨ px.h = 0 ∨ px.w > maxPixelDimension ∨ px.h > maxPixelDimension)) ∨
     (approvedAnchors.contains bp.placement.anchor = false) ∨
     (bp.placement.w < 1 ∨ bp.placement.w > maxPlacementSpan ∨ bp.placement.h < 1 ∨ bp.placement.h > maxPlacementSpan) ∨
     (∃ f ∈ bp.fields, bp.fields.length ≤ maxBlueprintFields ∧
        (f.component = .missingOrNull ∨ f.order = .nullValue ∨ f.order = .invalidType)) ∨
     (∃ r ∈ bp.rules, bp.rules.length ≤ maxBlueprintRules ∧ r.kind = .toolFamily ∧
        canonicalToolFamilies.contains r.value = false)) →
    (validateBlueprint bp).ok = false := by
  rintro (⟨p, hp, hlen, hunk⟩ | ⟨p, hp, hlen, hbd⟩ | ⟨k, hk, hunk⟩ | ⟨px, hpx, hbig⟩ |
          hanch | hpl | ⟨f, hf, hflen, hfbad⟩ | ⟨r, hr, hrlen, hrkind, hrbad⟩)
  · exact rejects_unknown_part bp p hlen hp hunk
  · exact rejects_invalid_part_bounds bp p hlen hp hbd
  · exact rejects_unknown_field bp k hk hunk
  · exact rejects_oversize_pixel bp px hpx hbig
  · exact rejects_unknown_anchor bp hanch
  · exact rejects_invalid_placement_size bp hpl
  · exact rejects_null_component_or_order bp f hflen hf (by
      rcases hfbad with h | h | h
      · exact Or.inl h
      · exact Or.inr (Or.inr (Or.inl h))
      · exact Or.inr (Or.inr (Or.inr h)))
  · exact rejects_unknown_tool_family bp r hrlen hr hrkind hrbad

/-- H2: Whenever validation fails (`ok = false`), `renderBlueprint` emits ZERO draw calls. -/
theorem reject_never_drawn (bp : BlueprintInput) (hFail : (validateBlueprint bp).ok = false) :
    drawCallsOf (renderBlueprint bp) = [] := by
  unfold renderBlueprint
  simp only [hFail]
  cases (validateBlueprint bp).errors <;> rfl

/-- §6.5 Data-not-code boundary: closed schema property allowlist contains ZERO executable fields,
    and any input carrying an executable field is always rejected. -/
theorem no_code_field :
    (∀ f ∈ topLevelAllowedProperties, f ∉ executableFieldNames) ∧
    (∀ (bp : BlueprintInput) (f : String), f ∈ executableFieldNames → f ∈ bp.topLevelKeys →
      (validateBlueprint bp).ok = false) := by
  constructor
  · decide
  · intro bp f hf hmem
    apply rejects_unknown_field bp f hmem
    have hDisjoint : ∀ x ∈ executableFieldNames, topLevelAllowedProperties.contains x = false := by
      decide
    exact hDisjoint f hf

/-- Canonical tool-family allowlist has all 13 first-class tool families. -/
theorem canonical_tool_families_count :
    canonicalToolFamilies.length = 13 := by
  decide

private def sampleValidBp : BlueprintInput :=
  { topLevelKeys := ["schema", "id", "kind", "name", "parts", "placement"]
    schema := "longe.expedition.blueprint/v1"
    kind := some .building
    parts := [{ part := "wall/stone", x := 0, y := 0, w := 2, h := 2 }]
    pixel := none
    placement := { anchor := "plaza", w := 2, h := 2 } }

/-- `decide` counterexamples for placement dimension bounds (`1 ≤ w, h ≤ 32`). -/
theorem placement_size_bounds_counterexamples_decide :
    (validateBlueprint { sampleValidBp with placement := { anchor := "plaza", w := 0, h := 2 } }).ok = false ∧
    (validateBlueprint { sampleValidBp with placement := { anchor := "plaza", w := 33, h := 2 } }).ok = false ∧
    (validateBlueprint { sampleValidBp with placement := { anchor := "plaza", w := 2, h := 0 } }).ok = false ∧
    (validateBlueprint { sampleValidBp with placement := { anchor := "plaza", w := 2, h := 33 } }).ok = false ∧
    (validateBlueprint { sampleValidBp with placement := { anchor := "plaza", w := 32, h := 32 } }).ok = true := by
  decide

/-- `decide` counterexamples for part coordinate (`0 ≤ x, y ≤ 64`) and span (`1 ≤ w, h ≤ 64`) bounds. -/
theorem part_bounds_counterexamples_decide :
    (validateBlueprint { sampleValidBp with parts := [{ part := "wall/stone", x := -1, y := 0, w := 2, h := 2 }] }).ok = false ∧
    (validateBlueprint { sampleValidBp with parts := [{ part := "wall/stone", x := 65, y := 0, w := 2, h := 2 }] }).ok = false ∧
    (validateBlueprint { sampleValidBp with parts := [{ part := "wall/stone", x := 0, y := 0, w := 0, h := 2 }] }).ok = false ∧
    (validateBlueprint { sampleValidBp with parts := [{ part := "wall/stone", x := 0, y := 0, w := 2, h := 65 }] }).ok = false ∧
    (validateBlueprint { sampleValidBp with parts := [{ part := "wall/stone", x := 64, y := 64, w := 64, h := 64 }] }).ok = true := by
  decide

/-- `decide` counterexamples for non-null `component` / `order` and canonical 13 `tool-family` IDs. -/
theorem field_and_rule_allowlist_counterexamples_decide :
    (validateBlueprint { sampleValidBp with fields := [{ component := .missingOrNull, order := .omitted }] }).ok = false ∧
    (validateBlueprint { sampleValidBp with fields := [{ component := .string "html", order := .omitted }] }).ok = false ∧
    (validateBlueprint { sampleValidBp with fields := [{ component := .string "number", order := .nullValue }] }).ok = false ∧
    (validateBlueprint { sampleValidBp with fields := [{ component := .string "number", order := .intVal 1 }] }).ok = true ∧
    (validateBlueprint { sampleValidBp with rules := [{ kind := .toolFamily, value := "exec" }] }).ok = false ∧
    canonicalToolFamilies.all (fun fam =>
      (validateBlueprint { sampleValidBp with rules := [{ kind := .toolFamily, value := fam }] }).ok) = true := by
  decide

end LongeFormal.Expedition.Blueprint
