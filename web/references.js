// #228, #334, Host R-56, R-87, T-67, T-68, T-95, T-96.
// Zero-IO pure JS URI syntax, extension kind registry, publisher-fingerprint ownership matching,
// and inline token parser. Strict parity with ReferenceProtocol.cs and formal/Formal/References.lean.

export const SCHEME = 'longe://'
export const MAX_KIND_LENGTH = 32
export const MAX_SEGMENT_LENGTH = 128
export const MAX_LABEL_LENGTH = 200
export const MAX_SPAN_DIGITS = 9
export const MAX_CARD_CHARS = 600
export const MAX_CURRENT_TURN_CARDS = 24
export const MAX_PRIOR_TURN_CARDS = 16
export const MISSING_PLACEHOLDER = '(MISSING)'
export const PROVIDER_STOPPED_CODE = 'PROVIDER_STOPPED'

export const REARVIEW_PUBLIC_FIELDS = Object.freeze(['minute', 'id', 'chain', 'mark'])
export const DENGXIA_PACKAGE_ID = 'ai.dengxia.reader'
export const GITHUB_PACKAGE_ID = 'ai.longe.github'

export const BUILTIN_KINDS = Object.freeze([
  Object.freeze({
    kind: 'session',
    label: '会话',
    prefix: 'longe://session/',
    scope: 'session',
    modelHint: '会话指针；用 resolve 按需读取授权摘要。slotId 仅定位同 sessionId 内逻辑轮次。',
    builtIn: true,
    publicOnly: false,
    allowItemPath: false,
    requireItemPath: false,
    allowSpanSuffix: false,
    owner: null,
    usesResourceGrant: false
  }),
  Object.freeze({
    kind: 'message',
    label: '消息',
    prefix: 'longe://message/',
    scope: 'session',
    modelHint: '消息指针；用 resolve 按需读取授权正文。',
    builtIn: true,
    publicOnly: false,
    allowItemPath: false,
    requireItemPath: false,
    allowSpanSuffix: false,
    owner: null,
    usesResourceGrant: false
  }),
  Object.freeze({
    kind: 'file',
    label: '文件',
    prefix: 'longe://file/',
    scope: 'project',
    modelHint: '项目文件指针；仅限当前已授权项目范围。',
    builtIn: true,
    publicOnly: false,
    allowItemPath: false,
    requireItemPath: false,
    allowSpanSuffix: false,
    owner: null,
    usesResourceGrant: false
  }),
  Object.freeze({
    kind: 'project',
    label: '项目',
    prefix: 'longe://project/',
    scope: 'project',
    modelHint: '项目指针；用 resolve 按需读取项目范围与元信息。',
    builtIn: true,
    publicOnly: false,
    allowItemPath: false,
    requireItemPath: false,
    allowSpanSuffix: false,
    owner: null,
    usesResourceGrant: false
  }),
  Object.freeze({
    kind: 'memory',
    label: '记忆',
    prefix: 'longe://memory/',
    scope: 'project',
    modelHint: '记忆条目指针；渲染与解析均受 EffectiveMaxSensitivity 水位限制。',
    builtIn: true,
    publicOnly: false,
    allowItemPath: false,
    requireItemPath: false,
    allowSpanSuffix: false,
    owner: null,
    usesResourceGrant: false
  }),
  Object.freeze({
    kind: 'rearview',
    label: '足迹',
    prefix: 'longe://rearview/',
    scope: 'global',
    modelHint: '倒后镜公开记录；强制仅暴露公开四列（minute/id/chain/mark），不含本地关联列。',
    builtIn: true,
    publicOnly: true,
    allowItemPath: false,
    requireItemPath: false,
    allowSpanSuffix: false,
    owner: null,
    usesResourceGrant: false
  }),
  Object.freeze({
    kind: 'app',
    label: '应用',
    prefix: 'longe://app/',
    scope: 'global',
    modelHint: '已安装应用指针；按当前接线与代次实时鉴权。',
    builtIn: true,
    publicOnly: false,
    allowItemPath: false,
    requireItemPath: false,
    allowSpanSuffix: false,
    owner: null,
    usesResourceGrant: false
  })
])

export function isValidKindSyntax(kind) {
  if (typeof kind !== 'string' || kind.length === 0 || kind.length > MAX_KIND_LENGTH) return false
  const first = kind.charCodeAt(0)
  if (first < 97 || first > 122) return false
  for (let i = 1; i < kind.length; i++) {
    const c = kind.charCodeAt(i)
    if (!((c >= 97 && c <= 122) || (c >= 48 && c <= 57) || c === 45)) return false
  }
  return true
}

function isSegmentChar(ch) {
  const c = ch.charCodeAt(0)
  return (c >= 65 && c <= 90) || (c >= 97 && c <= 122) || (c >= 48 && c <= 57) ||
    ch === '.' || ch === '_' || ch === ':' || ch === '-'
}

function hasControlChar(text) {
  for (let i = 0; i < text.length; i++) {
    const c = text.charCodeAt(i)
    if (c < 0x20 || c === 0x7f) return true
  }
  return false
}

function hasForbiddenUriChar(rest) {
  for (let i = 0; i < rest.length; i++) {
    const ch = rest[i]
    if (ch === '?' || ch === '#' || ch === '\\' || ch === '%' || ch === '@' || /\s/.test(ch)) return true
  }
  return false
}

function validateIdSegment(segment) {
  if (segment.length === 0) return 'EMPTY_SEGMENT'
  if (segment === '.' || segment === '..') return 'PATH_TRAVERSAL'
  if (segment.length > MAX_SEGMENT_LENGTH) return 'INVALID_ID'
  for (let i = 0; i < segment.length; i++) {
    if (!isSegmentChar(segment[i])) return 'FORBIDDEN_CHAR'
  }
  return null
}

function parseCanonicalNat(text) {
  if (typeof text !== 'string' || text.length === 0 || text.length > MAX_SPAN_DIGITS) return null
  if (text.length > 1 && text[0] === '0') return null
  let acc = 0
  for (let i = 0; i < text.length; i++) {
    const c = text.charCodeAt(i)
    if (c < 48 || c > 57) return null
    acc = acc * 10 + (c - 48)
  }
  return acc
}

// R-87. Mirror of Formal.References.parseSpanSuffix: split at the LAST colon; half-open [start, end) with start < end.
export function parseSpanSuffix(segment) {
  const lastColon = segment.lastIndexOf(':')
  if (lastColon < 0) return { error: null, volume: segment, span: null }
  const vol = segment.slice(0, lastColon)
  const rangeStr = segment.slice(lastColon + 1)
  if (vol.length === 0) return { error: 'INVALID_RANGE', volume: '', span: null }
  if (vol === '.' || vol === '..') return { error: 'PATH_TRAVERSAL', volume: '', span: null }
  const bounds = rangeStr.split('-')
  if (bounds.length !== 2) return { error: 'INVALID_RANGE', volume: '', span: null }
  const start = parseCanonicalNat(bounds[0])
  const end = parseCanonicalNat(bounds[1])
  if (start === null || end === null || start >= end) {
    return { error: 'INVALID_RANGE', volume: '', span: null }
  }
  return { error: null, volume: vol, span: Object.freeze({ start, end }) }
}

function countCodePoints(text) {
  let count = 0
  for (let i = 0; i < text.length; i++) {
    count++
    const code = text.charCodeAt(i)
    if (code >= 0xd800 && code <= 0xdbff && i + 1 < text.length) {
      const next = text.charCodeAt(i + 1)
      if (next >= 0xdc00 && next <= 0xdfff) i++
    }
  }
  return count
}

function isPrecededByOddBackslashes(text, index) {
  let count = 0
  for (let pos = index - 1; pos >= 0 && text[pos] === '\\'; pos--) count++
  return (count & 1) === 1
}

function freezeOwner(owner) {
  if (!owner) return null
  return Object.freeze({
    packageId: String(owner.packageId ?? ''),
    publisherFingerprint: String(owner.publisherFingerprint ?? ''),
    displayName: String(owner.displayName ?? '')
  })
}

/**
 * R-87. Mirror of Formal.References.ownerMatches.
 * Fails closed when owner binding has an empty packageId or publisherFingerprint.
 */
export function matchesReferenceOwner(specOrOwner, providerPackageId, providerFingerprint) {
  const owner = specOrOwner && Object.hasOwn(specOrOwner, 'owner') ? specOrOwner.owner : specOrOwner
  if (!owner) return true
  if (!owner.packageId || !owner.publisherFingerprint) return false
  return providerPackageId === owner.packageId && providerFingerprint === owner.publisherFingerprint
}

export function createReferenceRegistry(extensions = []) {
  const map = new Map()
  for (const spec of BUILTIN_KINDS) map.set(spec.kind, spec)
  for (const ext of extensions) {
    if (!ext || !isValidKindSyntax(ext.kind)) {
      throw new Error(`Invalid reference extension kind: '${ext?.kind}'`)
    }
    const existing = map.get(ext.kind)
    if (existing?.builtIn) {
      throw new Error(`Built-in reference kind cannot be overridden: '${ext.kind}'`)
    }
    map.set(ext.kind, Object.freeze({
      kind: ext.kind,
      label: String(ext.label ?? ext.kind),
      prefix: `longe://${ext.kind}/`,
      scope: ext.scope ?? 'project',
      modelHint: String(ext.modelHint ?? ''),
      builtIn: false,
      publicOnly: Boolean(ext.publicOnly),
      allowItemPath: Boolean(ext.allowItemPath),
      requireItemPath: Boolean(ext.requireItemPath),
      allowSpanSuffix: Boolean(ext.allowSpanSuffix),
      owner: freezeOwner(ext.owner),
      usesResourceGrant: Boolean(ext.usesResourceGrant)
    }))
  }
  return Object.freeze({
    all: () => [...map.values()],
    get: kind => map.get(kind) ?? null,
    has: kind => map.has(kind)
  })
}

export const NOTE_KIND = Object.freeze({
  kind: 'note',
  label: '笔记',
  scope: 'session',
  modelHint: '授权单本笔记指针；longe://note/<bookId>/<noteId>（可带 :<起>-<止> 码点范围，左闭右开）仅在已授权本会话内按实时授权与纯页面状态解析，严禁脑补未打开内容。',
  allowItemPath: true,
  requireItemPath: false,
  allowSpanSuffix: true,
  owner: null,
  usesResourceGrant: true
})

export function createDengxiaKind(publisherFingerprint = '') {
  return Object.freeze({
    kind: 'dengxia',
    label: '灯下',
    scope: 'session',
    modelHint: '灯下书目指针；longe://dengxia/<书>/<卷> 或 longe://dengxia/<书>/<卷>:<起>-<止>（Unicode 码点左闭右开），仅包 ID 为 ai.dengxia.reader 且发布者指纹匹配的应用可解析。',
    allowItemPath: true,
    requireItemPath: true,
    allowSpanSuffix: true,
    owner: Object.freeze({
      packageId: DENGXIA_PACKAGE_ID,
      publisherFingerprint: String(publisherFingerprint ?? ''),
      displayName: '灯下'
    }),
    usesResourceGrant: true
  })
}

export const DENGXIA_KIND = createDengxiaKind('')

export function createGitHubKind(publisherFingerprint = '') {
  return Object.freeze({
    kind: 'github',
    label: 'GitHub',
    scope: 'session',
    modelHint: 'GitHub PR/Issue 指针；longe://github/<owner>/<repo>/pull/<n> 或 issues/<n>，仅官方随附 ai.longe.github（发布者指纹匹配）可解析与打开。',
    allowItemPath: true,
    requireItemPath: true,
    allowSpanSuffix: false,
    owner: Object.freeze({
      packageId: GITHUB_PACKAGE_ID,
      publisherFingerprint: String(publisherFingerprint ?? ''),
      displayName: 'GitHub'
    }),
    usesResourceGrant: false
  })
}

export const GITHUB_KIND = createGitHubKind('')
export const DEFAULT_REGISTRY = createReferenceRegistry()
export const NOTE_REGISTRY = createReferenceRegistry([NOTE_KIND])

export function createStandardRegistry({ dengxiaPublisherFingerprint = '', githubPublisherFingerprint = '' } = {}) {
  return createReferenceRegistry([
    NOTE_KIND,
    createDengxiaKind(dengxiaPublisherFingerprint),
    createGitHubKind(githubPublisherFingerprint)
  ])
}

export const STANDARD_REGISTRY = createStandardRegistry()

export function parseReferenceUri(raw, registry = DEFAULT_REGISTRY) {
  if (typeof raw !== 'string' || raw.length === 0) {
    return { ok: false, reference: null, error: 'EMPTY' }
  }
  if (hasControlChar(raw)) {
    return { ok: false, reference: null, error: 'CONTROL_CHAR' }
  }
  if (!raw.startsWith(SCHEME)) {
    return { ok: false, reference: null, error: 'INVALID_SCHEME' }
  }
  const rest = raw.slice(SCHEME.length)
  if (rest.length === 0) {
    return { ok: false, reference: null, error: 'EMPTY_SEGMENT' }
  }
  if (hasForbiddenUriChar(rest)) {
    return { ok: false, reference: null, error: 'FORBIDDEN_CHAR' }
  }
  const parts = rest.split('/')
  for (const part of parts) {
    if (part.length === 0) return { ok: false, reference: null, error: 'EMPTY_SEGMENT' }
  }
  if (parts.length !== 2 && parts.length !== 3 && parts.length !== 4 && parts.length !== 5) {
    return { ok: false, reference: null, error: 'INVALID_PATH' }
  }
  const kind = parts[0]
  if (!isValidKindSyntax(kind)) {
    return { ok: false, reference: null, error: 'INVALID_KIND' }
  }
  const spec = registry.get(kind)
  if (!spec) {
    return { ok: false, reference: null, error: 'UNKNOWN_KIND' }
  }

  // R-115: longe://github/<owner>/<repo>/(pull|issues)/<n>
  if (kind === 'github') {
    if (parts.length !== 5) return { ok: false, reference: null, error: 'INVALID_PATH' }
    const ownerErr = validateIdSegment(parts[1])
    if (ownerErr) return { ok: false, reference: null, error: ownerErr }
    const repoErr = validateIdSegment(parts[2])
    if (repoErr) return { ok: false, reference: null, error: repoErr }
    if (parts[3] !== 'pull' && parts[3] !== 'issues') return { ok: false, reference: null, error: 'INVALID_PATH' }
    const num = parseCanonicalNat(parts[4])
    if (num === null || num <= 0) return { ok: false, reference: null, error: 'INVALID_ID' }
    return {
      ok: true,
      reference: {
        raw, kind, id: `${parts[1]}/${parts[2]}`, slotId: null, itemId: `${parts[3]}/${num}`, span: null,
        isSlotAddress: false, isItemAddress: true, hasSpan: false
      },
      error: null
    }
  }
  if (parts.length === 5) {
    return { ok: false, reference: null, error: 'INVALID_PATH' }
  }
  const idError = validateIdSegment(parts[1])
  if (idError) return { ok: false, reference: null, error: idError }

  if (parts.length === 3) {
    if (!spec.allowItemPath) {
      return { ok: false, reference: null, error: 'INVALID_PATH' }
    }
    const itemError = validateIdSegment(parts[2])
    if (itemError) return { ok: false, reference: null, error: itemError }
    if (spec.allowSpanSuffix) {
      const { error, volume, span } = parseSpanSuffix(parts[2])
      if (error) return { ok: false, reference: null, error }
      return {
        ok: true,
        reference: {
          raw, kind, id: parts[1], slotId: null, itemId: volume, span,
          isSlotAddress: false, isItemAddress: true, hasSpan: span !== null
        },
        error: null
      }
    }
    return {
      ok: true,
      reference: {
        raw, kind, id: parts[1], slotId: null, itemId: parts[2], span: null,
        isSlotAddress: false, isItemAddress: true, hasSpan: false
      },
      error: null
    }
  }

  if (parts.length === 4) {
    if (kind !== 'session' || parts[2] !== 'slot') {
      return { ok: false, reference: null, error: 'INVALID_PATH' }
    }
    const slotError = validateIdSegment(parts[3])
    if (slotError) return { ok: false, reference: null, error: slotError }
    return {
      ok: true,
      reference: {
        raw, kind, id: parts[1], slotId: parts[3], itemId: null, span: null,
        isSlotAddress: true, isItemAddress: false, hasSpan: false
      },
      error: null
    }
  }
  if (spec.requireItemPath) {
    return { ok: false, reference: null, error: 'INVALID_PATH' }
  }
  return {
    ok: true,
    reference: {
      raw, kind, id: parts[1], slotId: null, itemId: null, span: null,
      isSlotAddress: false, isItemAddress: false, hasSpan: false
    },
    error: null
  }
}

export function parseInlineReferences(text, registry = DEFAULT_REGISTRY) {
  if (typeof text !== 'string' || text.length === 0) {
    return { tokens: [], rejected: [], uniqueUris: [] }
  }
  const tokens = []
  const rejected = []
  const uniqueUris = []
  const seen = new Set()

  let i = 0
  while (i < text.length) {
    if (text[i] !== '@' || i + 1 >= text.length || text[i + 1] !== '[' ||
        isPrecededByOddBackslashes(text, i)) {
      i++
      continue
    }

    let label = ''
    let j = i + 2
    let labelError = null
    let closedLabel = false

    while (j < text.length) {
      const ch = text[j]
      if (ch === '\\') {
        if (j + 1 >= text.length) {
          labelError = 'UNCLOSED_TOKEN'
          break
        }
        const next = text[j + 1]
        if (next === '\\' || next === '[' || next === ']') {
          label += next
          j += 2
          continue
        }
        labelError = 'FORBIDDEN_CHAR'
        j += 2
        break
      }
      const code = ch.charCodeAt(0)
      if (code < 0x20 || code === 0x7f) {
        labelError = 'UNESCAPED_CONTROL'
        break
      }
      if (ch === '[') {
        labelError = 'FORBIDDEN_CHAR'
        break
      }
      if (ch === ']') {
        closedLabel = true
        break
      }
      label += ch
      j++
    }

    if (labelError !== null) {
      if (j < text.length && text[j] === '\n') j++
      const end = Math.min(text.length, Math.max(j, i + 2))
      rejected.push({ raw: text.slice(i, end), error: labelError, start: i, length: end - i })
      i = end
      continue
    }
    if (!closedLabel) {
      rejected.push({ raw: text.slice(i), error: 'UNCLOSED_TOKEN', start: i, length: text.length - i })
      break
    }
    if (j + 1 >= text.length || text[j + 1] !== '(') {
      i = j + 1
      continue
    }

    let k = j + 2
    let closeParen = -1
    while (k < text.length) {
      const c = text[k]
      if (c === ')') {
        closeParen = k
        break
      }
      if (c === '\n' || c === '\r') break
      k++
    }
    if (closeParen < 0) {
      rejected.push({ raw: text.slice(i, k), error: 'UNCLOSED_TOKEN', start: i, length: k - i })
      i = k
      continue
    }

    const rawToken = text.slice(i, closeParen + 1)
    const uriText = text.slice(j + 2, closeParen)

    if (label.trim().length === 0) {
      rejected.push({ raw: rawToken, error: 'EMPTY_LABEL', start: i, length: rawToken.length })
      i = closeParen + 1
      continue
    }
    if (countCodePoints(label) > MAX_LABEL_LENGTH) {
      rejected.push({ raw: rawToken, error: 'LABEL_TOO_LONG', start: i, length: rawToken.length })
      i = closeParen + 1
      continue
    }
    const parsed = parseReferenceUri(uriText, registry)
    if (!parsed.ok || !parsed.reference) {
      rejected.push({ raw: rawToken, error: parsed.error ?? 'INVALID_PATH', start: i, length: rawToken.length })
      i = closeParen + 1
      continue
    }
    tokens.push({ raw: rawToken, label, reference: parsed.reference, start: i, length: rawToken.length })
    if (!seen.has(parsed.reference.raw)) {
      seen.add(parsed.reference.raw)
      uniqueUris.push(parsed.reference.raw)
    }
    i = closeParen + 1
  }

  return { tokens, rejected, uniqueUris }
}

export function extractReferencedUris(text, registry = DEFAULT_REGISTRY) {
  return parseInlineReferences(text, registry).uniqueUris
}

export function stripLocalCorrelationFields(fields) {
  const out = {}
  if (!fields || typeof fields !== 'object') return out
  for (const key of REARVIEW_PUBLIC_FIELDS) {
    if (Object.hasOwn(fields, key) && fields[key] != null) out[key] = String(fields[key])
  }
  return out
}
