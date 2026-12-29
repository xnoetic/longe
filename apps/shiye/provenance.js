// M15 #339 Part 1, M15-14, Shiye R-17, R-18.
// Zero-dependency pure JS mirror of formal/Formal/ManuscriptProvenance.lean.
// Compatible with:
//   1. build/PrepareBundledApp inline concat inside a strict <script> in opaque null-origin srcdoc
//   2. Node.js offline vector replay tests (tests/shiye-provenance.test.mjs)
const PROVENANCE_HUMAN = 'human'
const PROVENANCE_MODEL_EDITED = 'model_edited'
const PROVENANCE_MODEL = 'model'

const PROVENANCE_LABELS = Object.freeze({
  human: '人写',
  model: '模型写',
  model_edited: '模型写经人修改'
})

const PROVENANCE_LONG_LABELS = Object.freeze({
  human: '人写的',
  model: '模型写的',
  model_edited: '模型写经人修改'
})

const COVER_COLORS = Object.freeze([
  { id: 'qingliu', label: '青琉', swatch: 'oklch(0.47 0.11 205)' },
  { id: 'zhusha', label: '朱砂', swatch: 'oklch(0.47 0.16 26)' },
  { id: 'mosong', label: '墨松', swatch: 'oklch(0.42 0.08 155)' },
  { id: 'zheshi', label: '赭石', swatch: 'oklch(0.50 0.10 55)' },
  { id: 'ganqing', label: '绀青', swatch: 'oklch(0.39 0.11 255)' },
  { id: 'suxuan', label: '素宣', swatch: 'oklch(0.62 0.02 85)' }
])

function normalizeProvenance(p) {
  if (p === PROVENANCE_HUMAN || p === PROVENANCE_MODEL_EDITED || p === PROVENANCE_MODEL) return p
  throw new Error('Unknown provenance: ' + String(p))
}

function provenanceRank(p) {
  const norm = normalizeProvenance(p)
  if (norm === PROVENANCE_MODEL) return 2
  if (norm === PROVENANCE_MODEL_EDITED) return 1
  return 0
}

function hasModelInvolvement(p) {
  return normalizeProvenance(p) !== PROVENANCE_HUMAN
}

function mergeProvenance(a, b) {
  const na = normalizeProvenance(a)
  const nb = normalizeProvenance(b)
  return provenanceRank(na) >= provenanceRank(nb) ? na : nb
}

function splitProvenance(p) {
  const norm = normalizeProvenance(p)
  return [norm, norm]
}

function onUserEdit(p, changed) {
  const norm = normalizeProvenance(p)
  if (!changed) return norm
  if (norm === PROVENANCE_MODEL) return PROVENANCE_MODEL_EDITED
  return norm
}

function onUserNew(_isPaste) {
  return PROVENANCE_HUMAN
}

function onUserPasteInto(p, nonEmpty) {
  return onUserEdit(p, !!nonEmpty)
}

function onModelInsert(decision) {
  return decision === 'accepted' ? PROVENANCE_MODEL : null
}

function onModelEdit(p, decision, changed) {
  const norm = normalizeProvenance(p)
  if (decision !== 'accepted' || !changed) return { provenance: norm, mutated: false }
  if (norm === PROVENANCE_HUMAN) return { provenance: PROVENANCE_MODEL_EDITED, mutated: true }
  return { provenance: norm, mutated: true }
}

function mergeVolumeDiffCard(sameTurn, sameContainer, sameItem, existingPending, baseDigestMatches, mergedWithinSize) {
  if (!mergedWithinSize) return 'deny_size_limit'
  if (sameTurn && sameContainer && sameItem && existingPending && baseDigestMatches) return 'merge_into_existing_card'
  return 'create_new_card'
}

function provenanceLabel(p) {
  return PROVENANCE_LABELS[p] || PROVENANCE_LABELS.human
}

function provenanceLongLabel(p) {
  return PROVENANCE_LONG_LABELS[p] || PROVENANCE_LONG_LABELS.human
}

function coverColorInfo(id) {
  return COVER_COLORS.find(c => c.id === id) || COVER_COLORS[0]
}

function splitCanonicalParagraphs(body) {
  const text = String(body ?? '')
  return text.length === 0 ? [] : text.split('\n\n')
}

function joinCanonicalParagraphs(parts) {
  return (parts || []).join('\n\n')
}

const ShiyeProvenance = Object.freeze({
  HUMAN: PROVENANCE_HUMAN,
  MODEL: PROVENANCE_MODEL,
  MODEL_EDITED: PROVENANCE_MODEL_EDITED,
  LABELS: PROVENANCE_LABELS,
  LONG_LABELS: PROVENANCE_LONG_LABELS,
  COVER_COLORS,
  provenanceRank,
  hasModelInvolvement,
  mergeProvenance,
  splitProvenance,
  onUserEdit,
  onUserNew,
  onUserPasteInto,
  onModelInsert,
  onModelEdit,
  mergeVolumeDiffCard,
  provenanceLabel,
  provenanceLongLabel,
  coverColorInfo,
  splitCanonicalParagraphs,
  joinCanonicalParagraphs
})

if (typeof globalThis !== 'undefined') {
  globalThis.ShiyeProvenance = ShiyeProvenance
}
if (typeof module === 'object' && module && module.exports) {
  module.exports = ShiyeProvenance
}
