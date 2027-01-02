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

// ---- M19 #439 (GitHub R-10, D-144). Separate strict DOM whitelist sanitizer for GitHub Markdown/HTML ----
// Keeps Dengxia ALLOWED_TAGS / sanitizeFragment completely untouched.
// Rebuilds clean DOM from scratch: strips scripts, styles, SVG/MathML, iframes, forms, all on*/style/class/href/src;
// folds <a> into a safe button carrying full hostname + validated https:// data-external-url (never auto-navigates);
// folds <img> into a text placeholder (zero automatic external image requests / zero tracking pixels).

export const GITHUB_ALLOWED_TAGS = Object.freeze(new Set([
  'p', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
  'ul', 'ol', 'li', 'blockquote', 'pre', 'code',
  'table', 'thead', 'tbody', 'tr', 'th', 'td',
  'del', 's', 'strong', 'b', 'em', 'i', 'br', 'hr',
  'span', 'div'
]))

export const GITHUB_DROP_SUBTREE_TAGS = Object.freeze(new Set([
  'script', 'style', 'iframe', 'frame', 'frameset', 'object', 'embed', 'applet',
  'svg', 'math', 'template', 'noscript', 'form', 'input', 'textarea', 'select',
  'option', 'optgroup', 'link', 'meta', 'base', 'audio', 'video', 'source',
  'track', 'picture', 'canvas', 'portal', 'dialog', 'title', 'head'
]))

export const GITHUB_FRAGMENT_WHITELIST = Object.freeze({
  allowedTags: GITHUB_ALLOWED_TAGS,
  dropSubtreeTags: GITHUB_DROP_SUBTREE_TAGS
})

/**
 * Validates an external GitHub URL strictly: https:// only, no userinfo, no non-default port,
 * no control characters, and valid hostname. Rejects javascript:, data:, vbscript:, http:, file:, etc.
 */
export function normalizeSafeExternalUrl(raw) {
  if (typeof raw !== 'string') return null
  const trimmed = raw.trim()
  if (!trimmed || trimmed.length > 2048 || /[\u0000-\u001f\u007f]/.test(trimmed)) return null
  try {
    const parsed = new URL(trimmed)
    if (parsed.protocol !== 'https:') return null
    if (parsed.username || parsed.password || parsed.port) return null
    const host = parsed.hostname.toLowerCase()
    if (!host || !host.includes('.') || host === 'localhost') return null
    return { href: parsed.href, host }
  } catch {
    return null
  }
}

/**
 * M19 #439 (GitHub R-10). Sanitize untrusted GitHub HTML into a clean DocumentFragment.
 * Never sets innerHTML on live DOM; strips all scripts, inline styles, event handlers, and active tags;
 * converts links into safe buttons exposing full hostname and images into non-loading text placeholders.
 */
export function sanitizeGitHubFragment(rawHtml, doc = globalThis.document, Parser = globalThis.DOMParser) {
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
      if (GITHUB_DROP_SUBTREE_TAGS.has(tag)) continue

      if (tag === 'a') {
        const safe = normalizeSafeExternalUrl(child.getAttribute?.('href') || '')
        const label = String(child.textContent || '').trim()
        if (safe) {
          const btn = doc.createElement('button')
          btn.setAttribute('type', 'button')
          btn.setAttribute('class', 'gh-ext-link')
          btn.setAttribute('data-external-url', safe.href)
          btn.setAttribute('data-external-host', safe.host)
          const text = label && label !== safe.href ? `${label}（${safe.host}）` : `${safe.host}（外链）`
          btn.appendChild(doc.createTextNode(text))
          targetParent.appendChild(btn)
        } else if (label) {
          targetParent.appendChild(doc.createTextNode(label))
        }
        continue
      }

      if (tag === 'img') {
        const safe = normalizeSafeExternalUrl(child.getAttribute?.('src') || '')
        const alt = String(child.getAttribute?.('alt') || '').replace(/[\u0000-\u001f\u007f]/g, '').trim()
        const placeholder = doc.createElement('span')
        placeholder.setAttribute('class', 'gh-ext-img')
        if (safe) {
          placeholder.setAttribute('data-external-url', safe.href)
          placeholder.setAttribute('data-external-host', safe.host)
        }
        const caption = alt ? `[外部图片：${alt}${safe ? ' · ' + safe.host : ''}]` : `[外部图片${safe ? ' · ' + safe.host : '（已拦截）'}]`
        placeholder.appendChild(doc.createTextNode(caption))
        targetParent.appendChild(placeholder)
        continue
      }

      if (!GITHUB_ALLOWED_TAGS.has(tag)) {
        walk(child, targetParent)
        continue
      }

      const clean = doc.createElement(tag)
      if (child.attributes) {
        for (const attr of child.attributes) {
          const name = String(attr.name || '').toLowerCase()
          if (name.startsWith('on') || FORBIDDEN_ATTRS.has(name) || name === 'class' || name === 'id') continue
          if ((tag === 'td' || tag === 'th') && (name === 'colspan' || name === 'rowspan') && SAFE_SPAN.test(attr.value)) {
            clean.setAttribute(name, attr.value)
          } else if (name === 'lang' && SAFE_LANG.test(String(attr.value || '').trim())) {
            clean.setAttribute('lang', String(attr.value).trim())
          } else if (name === 'dir') {
            const lower = String(attr.value || '').trim().toLowerCase()
            if (SAFE_DIRS.has(lower)) clean.setAttribute('dir', lower)
          }
        }
      }
      walk(child, clean)
      targetParent.appendChild(clean)
    }
  }

  if (parsed?.body) walk(parsed.body, frag)
  return frag
}

export function sanitizeGitHubFragmentHtml(rawHtml, doc = globalThis.document, Parser = globalThis.DOMParser) {
  const host = doc.createElement('div')
  host.appendChild(sanitizeGitHubFragment(rawHtml, doc, Parser))
  return host.innerHTML
}

function escapeHtml(text) {
  return String(text ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
}

function formatInlineMarkdown(line) {
  // Handle inline code first so code spans are never interpreted as markdown or HTML.
  const parts = String(line ?? '').split(/(`[^`\n]+`)/g)
  return parts.map((part, idx) => {
    if (idx % 2 === 1 && part.length >= 2) {
      return `<code>${escapeHtml(part.slice(1, -1))}</code>`
    }
    let s = escapeHtml(part)
    // Images ![alt](url) -> folded through sanitizer
    s = s.replace(/!\[([^\]]*)\]\(([^)\s]+)\)/g, (_, alt, url) => `<img alt="${alt}" src="${url}">`)
    // Links [text](url) -> folded through sanitizer
    s = s.replace(/\[([^\]]+)\]\(([^)\s]+)\)/g, (_, text, url) => `<a href="${url}">${text}</a>`)
    s = s.replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>')
    s = s.replace(/~~([^~\n]+)~~/g, '<del>$1</del>')
    s = s.replace(/(^|[^*])\*([^*\n]+)\*/g, '$1<em>$2</em>')
    return s
  }).join('')
}

/**
 * Converts untrusted GitHub Markdown to HTML and ALWAYS passes the result through sanitizeGitHubFragment.
 */
export function renderGitHubMarkdown(markdown, doc = globalThis.document, Parser = globalThis.DOMParser) {
  const lines = String(markdown ?? '').replace(/\r\n?/g, '\n').split('\n')
  const out = []
  let i = 0
  while (i < lines.length) {
    const line = lines[i]
    if (/^\s*```/.test(line)) {
      const codeLines = []
      i++
      while (i < lines.length && !/^\s*```/.test(lines[i])) {
        codeLines.push(lines[i])
        i++
      }
      if (i < lines.length) i++
      out.push(`<pre><code>${escapeHtml(codeLines.join('\n'))}</code></pre>`)
      continue
    }
    if (!line.trim()) { i++; continue }
    const heading = /^(#{1,6})\s+(.+)$/.exec(line)
    if (heading) {
      const lvl = heading[1].length
      out.push(`<h${lvl}>${formatInlineMarkdown(heading[2])}</h${lvl}>`)
      i++
      continue
    }
    if (/^\s*([-*_])\1{2,}\s*$/.test(line)) {
      out.push('<hr>')
      i++
      continue
    }
    if (/^\s*>\s?/.test(line)) {
      const quoteLines = []
      while (i < lines.length && /^\s*>\s?/.test(lines[i])) {
        quoteLines.push(formatInlineMarkdown(lines[i].replace(/^\s*>\s?/, '')))
        i++
      }
      out.push(`<blockquote><p>${quoteLines.join('<br>')}</p></blockquote>`)
      continue
    }
    if (/^\s*[-*+]\s+/.test(line)) {
      const items = []
      while (i < lines.length && /^\s*[-*+]\s+/.test(lines[i])) {
        items.push(`<li>${formatInlineMarkdown(lines[i].replace(/^\s*[-*+]\s+/, ''))}</li>`)
        i++
      }
      out.push(`<ul>${items.join('')}</ul>`)
      continue
    }
    if (/^\s*\d+\.\s+/.test(line)) {
      const items = []
      while (i < lines.length && /^\s*\d+\.\s+/.test(lines[i])) {
        items.push(`<li>${formatInlineMarkdown(lines[i].replace(/^\s*\d+\.\s+/, ''))}</li>`)
        i++
      }
      out.push(`<ol>${items.join('')}</ol>`)
      continue
    }
    if (line.includes('|') && i + 1 < lines.length && /^\s*\|?[\s:-]+\|[\s|:-]*$/.test(lines[i + 1])) {
      const parseCells = row => row.trim().replace(/^\|/, '').replace(/\|$/, '').split('|').map(c => c.trim())
      const headCells = parseCells(line).map(c => `<th>${formatInlineMarkdown(c)}</th>`).join('')
      i += 2
      const bodyRows = []
      while (i < lines.length && lines[i].includes('|') && lines[i].trim()) {
        bodyRows.push(`<tr>${parseCells(lines[i]).map(c => `<td>${formatInlineMarkdown(c)}</td>`).join('')}</tr>`)
        i++
      }
      out.push(`<table><thead><tr>${headCells}</tr></thead><tbody>${bodyRows.join('')}</tbody></table>`)
      continue
    }
    const para = []
    while (i < lines.length && lines[i].trim() && !/^\s*(```|#{1,6}\s|>\s?|[-*+]\s|\d+\.\s)/.test(lines[i])) {
      para.push(formatInlineMarkdown(lines[i]))
      i++
    }
    out.push(`<p>${para.join('<br>')}</p>`)
  }
  return sanitizeGitHubFragment(out.join('\n'), doc, Parser)
}
