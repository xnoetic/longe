import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import {
  ALLOWED_ATTRS_BY_TAG,
  ALLOWED_CLASSES,
  ALLOWED_TAGS,
  DROP_SUBTREE_TAGS,
  FRAGMENT_WHITELIST,
  sanitizeFragment
} from '../web/fragment-sanitizer.js'

// M15 #334 (R-88, T-97, A-144). Zero-dependency unit tests for web/fragment-sanitizer.js whitelist invariants
// and exact source parity with tests/applications/dengxia-reader/reader.html.
// Real Chromium DOMParser execution tests live in tests/browser/fragment-sanitizer.test.mjs.

test('R-88 / T-97: fragment whitelist strictly excludes active, media, form, style, and link elements', () => {
  assert.ok(ALLOWED_TAGS.has('p'))
  assert.ok(ALLOWED_TAGS.has('table'))
  assert.ok(ALLOWED_TAGS.has('mark'))
  assert.ok(ALLOWED_TAGS.has('button'))
  for (const forbidden of ['script', 'style', 'iframe', 'svg', 'math', 'form', 'input', 'img', 'a', 'object', 'embed']) {
    assert.equal(ALLOWED_TAGS.has(forbidden), false, `allowedTags must not contain <${forbidden}>`)
  }
  for (const dropped of ['script', 'style', 'iframe', 'svg', 'math', 'form', 'input', 'img', 'object', 'embed', 'template']) {
    assert.equal(DROP_SUBTREE_TAGS.has(dropped), true, `dropSubtreeTags must drop <${dropped}>`)
  }
  const allAllowedAttrs = new Set(
    Object.values(ALLOWED_ATTRS_BY_TAG).flatMap(set => [...set])
  )
  for (const badAttr of ['style', 'href', 'src', 'srcdoc', 'onclick', 'onerror', 'onload', 'action', 'formaction']) {
    assert.equal(allAllowedAttrs.has(badAttr), false, `allowedAttrsByTag must not allow ${badAttr}`)
  }
  assert.ok(ALLOWED_CLASSES.has('verse'))
  assert.ok(ALLOWED_CLASSES.has('note'))
  assert.ok(ALLOWED_CLASSES.has('inote'))
  assert.ok(ALLOWED_CLASSES.has('cited'))
  // D-143: Suban note typography semantic tags & classes are whitelisted without relaxing active/URL blocks.
  for (const tag of ['h4', 'section', 'strong', 'ruby', 'rt', 'rp', 'details', 'summary']) {
    assert.ok(ALLOWED_TAGS.has(tag), `allowedTags should include Suban tag <${tag}>`)
  }
  for (const cls of ['tb-band', 'tb-think', 'stanza', 'drama-line', 'gloss', 'fnref', 'fnref-pin', 'fn-section']) {
    assert.ok(ALLOWED_CLASSES.has(cls), `allowedClasses should include Suban class ${cls}`)
  }
  assert.equal(FRAGMENT_WHITELIST.allowedTags, ALLOWED_TAGS)
  assert.throws(() => sanitizeFragment('<p>x</p>', null, null), /FRAGMENT_SANITIZER_REQUIRES_DOM/)
})

test('R-88: minimal reader app embeds the shared fragment sanitizer whitelist without drift', () => {
  const readerHtml = readFileSync(new URL('./applications/dengxia-reader/reader.html', import.meta.url), 'utf8')
  const embedded = /\/\/ === BEGIN SHARED FRAGMENT SANITIZER[\s\S]*?\/\/ === END SHARED FRAGMENT SANITIZER ===/.exec(readerHtml)
  assert.ok(embedded, 'reader.html must contain the shared fragment sanitizer section')
  for (const tag of ALLOWED_TAGS) {
    assert.ok(embedded[0].includes(`'${tag}'`), `embedded sanitizer missing allowed tag ${tag}`)
  }
  for (const tag of ['script', 'style', 'iframe', 'form', 'svg', 'math', 'img']) {
    assert.ok(embedded[0].includes(`'${tag}'`), `embedded sanitizer missing drop tag ${tag}`)
  }
  assert.ok(!readerHtml.includes('.innerHTML'), 'reader.html must never assign innerHTML')
})
