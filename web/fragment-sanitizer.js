// M15 #334 (R-88, T-97, A-144). Zero-dependency pure-JS DOM whitelist fragment sanitizer.
// Aligns with #329 item 1 whitelist (tests/applications/fragment-probe/probe.html & docs/local-package.md).
// Parses untrusted HTML fragments with DOMParser('text/html') and rebuilds clean nodes from scratch:
// drops scripts, styles, iframes, objects, embeds, SVG/MathML, forms, media/images, all on* handlers,
// inline style (including url(...)), srcdoc, javascript:/data: URLs, and unlisted attributes/classes.
// Safe to import directly from Host/workbench (including future #339 preview) or bundle into signed .longe apps.

export const ALLOWED_TAGS = Object.freeze(new Set([
  'h2', 'h3', 'h4', 'section', 'p', 'span', 'b', 'strong', 'i', 'small', 'mark', 'br',
  'sup', 'sub', 'ruby', 'rt', 'rp', 'details', 'summary',
  'table', 'thead', 'tbody', 'tr', 'th', 'td',
  'figure', 'figcaption', 'div', 'button'
]))

export const DROP_SUBTREE_TAGS = Object.freeze(new Set([
  'script', 'style', 'iframe', 'frame', 'frameset', 'object', 'embed', 'applet',
  'svg', 'math', 'template', 'noscript', 'form', 'input', 'textarea', 'select',
  'option', 'optgroup', 'link', 'meta', 'base', 'audio', 'video', 'source',
  'track', 'img', 'picture', 'canvas', 'portal', 'dialog', 'title', 'head'
]))

export const ALLOWED_CLASSES = Object.freeze(new Set([
  'verse', 'note', 'comment', 'aside-note', 'note-body',
  'inote', 'inote-raw', 'inote-pin', 'elision', 'missing-leaf', 'pair',
  'case', 'pillars', 'pillar', 'when', 'luck', 'status',
  'lit', 'asked', 'cited',
  'text', 'classical', 'novel', 'modern', 'poetry', 'drama',
  'tb-band', 'tb-card', 'tb-think', 'tb-method', 'tb-lab', 'tb-example', 'tb-vocab', 'tb-exercise',
  'tb-head', 'tb-head-plain', 'tb-tag', 'tb-title', 'tb-alert', 'alert-lead', 'tb-subhead', 'subhead-lead',
  'sec-num', 'sec-no', 'sec-sep', 'sec-title',
  'poem', 'poem-modern', 'poem-lead', 'chapter-end',
  'stanza', 'stanza-label', 'stanza-line',
  'drama-cue', 'drama-line', 'is-verse', 'drama-aria', 'drama-speaker',
  'quote-cite', 'quote-raw',
  'entry', 'item', 'item-titled', 'item-no', 'lead', 'b-item', 'b-mark',
  'q-item', 'q-no', 'choice', 'choice-no', 'step', 'step-lead',
  'dialogue', 'speaker', 'foreign', 'word', 'vocab-list', 'vocab-word', 'vocab-gap',
  'fig-caption', 'table-caption', 'table-note', 'compact',
  'gloss', 'gloss-body', 'fold-label',
  'math', 'math-inline', 'math-block', 'math-display', 'math-raw', 'math-render',
  'fnref', 'fnref-side', 'fnref-raw', 'fnref-attached', 'fnref-standalone', 'fnref-pin', 'fnref-pill',
  'fn-section', 'fn-section-toggle', 'fn-section-body', 'fn-standalone-wrap', 'fn-def-block'
]))

export const ALLOWED_ATTRS_BY_TAG = Object.freeze({
  '*': Object.freeze(new Set(['class', 'lang', 'dir', 'title', 'role', 'aria-label', 'aria-expanded', 'aria-pressed', 'aria-live', 'aria-hidden'])),
  h2: Object.freeze(new Set(['id'])),
  h3: Object.freeze(new Set(['id'])),
  h4: Object.freeze(new Set(['id'])),
  div: Object.freeze(new Set(['data-at', 'data-fnlayer', 'data-fn-section', 'data-fn-count'])),
  p: Object.freeze(new Set(['data-at', 'data-author', 'data-tone', 'data-fnlayer'])),
  td: Object.freeze(new Set(['data-at', 'colspan', 'rowspan'])),
  th: Object.freeze(new Set(['colspan', 'rowspan'])),
  span: Object.freeze(new Set(['data-nid', 'data-nlen', 'data-fnid', 'data-fnlayer', 'data-tone', 'data-ui', 'data-tex'])),
  figure: Object.freeze(new Set(['data-case-at'])),
  details: Object.freeze(new Set(['open'])),
  button: Object.freeze(new Set(['type', 'disabled', 'data-ui', 'data-kind', 'data-mark', 'data-label']))
})

export const FRAGMENT_WHITELIST = Object.freeze({
  allowedTags: ALLOWED_TAGS,
  dropSubtreeTags: DROP_SUBTREE_TAGS,
  allowedClasses: ALLOWED_CLASSES,
  allowedAttrsByTag: ALLOWED_ATTRS_BY_TAG
})

const SAFE_ID = /^[A-Za-z0-9._:-]{1,128}$/
const SAFE_INT = /^-?[0-9]{1,10}$/
const SAFE_TOKEN = /^[A-Za-z0-9_-]{1,40}$/
const SAFE_SPAN = /^[1-9][0-9]?$/
const SAFE_LANG = /^[A-Za-z]{2,8}(?:-[A-Za-z0-9]{1,8})*$/
const SAFE_DIRS = new Set(['ltr', 'rtl', 'auto'])
const SAFE_BOOL = new Set(['true', 'false'])
const SAFE_LIVE = new Set(['off', 'polite', 'assertive'])
const SAFE_ROLES = new Set(['note'])
const UNSAFE_TEXT_URL = /url\s*\(|javascript:|data:/i
const FORBIDDEN_ATTRS = new Set([
  'style', 'srcdoc', 'src', 'href', 'xlink:href', 'action', 'formaction',
  'poster', 'background', 'srcset', 'ping', 'dynsrc', 'lowsrc', 'usemap', 'longdesc'
])

function isAllowedAttrValue(tag, name, val) {
  if (typeof val !== 'string') return null
  if (name === 'class') {
    const kept = val.split(/\s+/).filter(c => ALLOWED_CLASSES.has(c))
    return kept.length ? kept.join(' ') : null
  }
  if (name === 'id' || name === 'data-fnid') return SAFE_ID.test(val) ? val : null
  if (name === 'data-at' || name === 'data-case-at' || name === 'data-nlen' || name === 'data-fn-count') {
    return SAFE_INT.test(val) ? val : null
  }
  if (name === 'data-author' || name === 'data-tone' || name === 'data-nid' || name === 'data-kind' || name === 'data-fnlayer') {
    return SAFE_TOKEN.test(val) ? val : null
  }
  if (name === 'data-ui' || name === 'data-fn-section') return val === '1' ? '1' : null
  if (name === 'open' && tag === 'details') return ''
  if (name === 'type' && tag === 'button') return 'button'
  if (name === 'disabled' && tag === 'button') return ''
  if (name === 'colspan' || name === 'rowspan') return SAFE_SPAN.test(val) ? val : null
  if (name === 'lang') return SAFE_LANG.test(val.trim()) ? val.trim() : null
  if (name === 'dir') {
    const lower = val.trim().toLowerCase()
    return SAFE_DIRS.has(lower) ? lower : null
  }
  if (name === 'role') {
    const lower = val.trim().toLowerCase()
    return SAFE_ROLES.has(lower) ? lower : null
  }
  if (name === 'aria-expanded' || name === 'aria-pressed' || name === 'aria-hidden') {
    const lower = val.trim().toLowerCase()
    return SAFE_BOOL.has(lower) ? lower : null
  }
  if (name === 'aria-live') {
    const lower = val.trim().toLowerCase()
    return SAFE_LIVE.has(lower) ? lower : null
  }
  if (name === 'data-mark' || name === 'data-label' || name === 'data-tex') {
    const clean = val.replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/g, '')
    if (!clean || clean.length > 512 || UNSAFE_TEXT_URL.test(clean)) return null
    return clean
  }
  if (name === 'title' || name === 'aria-label') {
    return val.replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/g, '')
  }
  return null
}

/**
 * R-88 / T-97. Sanitize an untrusted remote HTML fragment into a newly constructed DocumentFragment.
 * Never sets innerHTML on the live page; relies on DOMParser + node-by-node whitelist reconstruction.
 */
export function sanitizeFragment(rawHtml, doc = globalThis.document, Parser = globalThis.DOMParser) {
  if (!doc || typeof Parser !== 'function') {
    throw new Error('FRAGMENT_SANITIZER_REQUIRES_DOM')
  }
  const parser = new Parser()
  const parsed = parser.parseFromString(String(rawHtml ?? ''), 'text/html')
  const frag = doc.createDocumentFragment()
  const TEXT_NODE = 3
  const ELEMENT_NODE = 1

  function walk(sourceNode, targetParent) {
    for (const child of sourceNode.childNodes) {
      if (child.nodeType === TEXT_NODE) {
        targetParent.appendChild(doc.createTextNode(child.nodeValue || ''))
        continue
      }
      if (child.nodeType !== ELEMENT_NODE) continue
      const tag = String(child.localName || child.nodeName || '').toLowerCase()
      if (DROP_SUBTREE_TAGS.has(tag)) continue
      if (!ALLOWED_TAGS.has(tag)) {
        // Unlisted container/inline tag (e.g. <a>): unwrap safe text descendants, discard tag & href/events.
        walk(child, targetParent)
        continue
      }
      const clean = doc.createElement(tag)
      const common = ALLOWED_ATTRS_BY_TAG['*']
      const extra = Object.hasOwn(ALLOWED_ATTRS_BY_TAG, tag) ? ALLOWED_ATTRS_BY_TAG[tag] : null
      for (const attr of child.attributes) {
        const name = String(attr.name || '').toLowerCase()
        if (name.startsWith('on') || FORBIDDEN_ATTRS.has(name)) continue
        if (!common.has(name) && !(extra && extra.has(name))) continue
        const normalized = isAllowedAttrValue(tag, name, attr.value)
        if (normalized !== null) clean.setAttribute(name, normalized)
      }
      if (tag === 'button') {
        clean.setAttribute('type', 'button')
        clean.setAttribute('disabled', '')
      }
      walk(child, clean)
      targetParent.appendChild(clean)
    }
  }

  if (parsed?.body) walk(parsed.body, frag)
  return frag
}

/**
 * Convenience helper returning clean serialized HTML after DOM whitelist reconstruction.
 */
export function sanitizeFragmentHtml(rawHtml, doc = globalThis.document, Parser = globalThis.DOMParser) {
  const host = doc.createElement('div')
  host.appendChild(sanitizeFragment(rawHtml, doc, Parser))
  return host.innerHTML
}
