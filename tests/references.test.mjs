import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import {
  BUILTIN_KINDS,
  DEFAULT_REGISTRY,
  DENGXIA_PACKAGE_ID,
  GITHUB_PACKAGE_ID,
  STANDARD_REGISTRY,
  createDengxiaKind,
  createGitHubKind,
  createReferenceRegistry,
  createStandardRegistry,
  matchesReferenceOwner,
  parseReferenceUri,
  parseInlineReferences,
  stripLocalCorrelationFields
} from '../web/references.js'

// #228, #334, Host R-56, R-87, A-102, A-142. Shared JSON parity vector suite + Lean formal vector replay in JS.
const fixture = JSON.parse(readFileSync(new URL('../contracts/reference-parser-vectors.json', import.meta.url), 'utf8'))
const formalVectors = JSON.parse(readFileSync(new URL('../formal/vectors/references-vectors.json', import.meta.url), 'utf8'))
const extended = createReferenceRegistry(fixture.extensions)

test('R-56 / A-102: built-in 7 kinds and immutable extension registry', () => {
  assert.deepEqual(
    BUILTIN_KINDS.map(k => k.kind),
    ['session', 'message', 'file', 'project', 'memory', 'rearview', 'app']
  )
  assert.equal(BUILTIN_KINDS.find(k => k.kind === 'rearview')?.publicOnly, true)
  assert.throws(() => createReferenceRegistry([{ kind: 'rearview', publicOnly: false }]))
})

test('R-56 / R-87 / A-102 / A-142: URI cases match shared parity vectors', () => {
  for (const c of fixture.uriCases) {
    const reg = c.useExtensions ? extended : undefined
    const res = parseReferenceUri(c.input, reg)
    assert.equal(res.ok, c.ok, `${c.name}: expected ok=${c.ok}, got ok=${res.ok}, err=${res.error}`)
    if (c.ok) {
      assert.equal(res.reference.kind, c.kind, c.name)
      assert.equal(res.reference.id, c.id, c.name)
      assert.equal(res.reference.slotId, c.slotId, c.name)
      assert.equal(res.reference.itemId, c.itemId ?? null, c.name)
      assert.deepEqual(res.reference.span, c.span ?? null, c.name)
    } else {
      assert.equal(res.error, c.error, c.name)
    }
  }
})

test('R-56 / R-87 / A-102 / A-142: inline token cases match shared parity vectors', () => {
  for (const c of fixture.inlineCases) {
    const reg = c.useExtensions ? extended : undefined
    const res = parseInlineReferences(c.input, reg)
    assert.equal(res.tokens.length, c.tokens.length, `${c.name}: token count`)
    for (let i = 0; i < c.tokens.length; i++) {
      assert.equal(res.tokens[i].label, c.tokens[i].label, `${c.name}: label[${i}]`)
      assert.equal(res.tokens[i].reference.raw, c.tokens[i].uri, `${c.name}: uri[${i}]`)
      assert.equal(res.tokens[i].reference.kind, c.tokens[i].kind, `${c.name}: kind[${i}]`)
      assert.equal(res.tokens[i].reference.id, c.tokens[i].id, `${c.name}: id[${i}]`)
      assert.equal(res.tokens[i].reference.slotId, c.tokens[i].slotId, `${c.name}: slotId[${i}]`)
      if ('itemId' in c.tokens[i]) {
        assert.equal(res.tokens[i].reference.itemId, c.tokens[i].itemId, `${c.name}: itemId[${i}]`)
      }
      if ('span' in c.tokens[i]) {
        assert.deepEqual(res.tokens[i].reference.span, c.tokens[i].span, `${c.name}: span[${i}]`)
      }
    }
    assert.equal(res.rejected.length, c.rejected.length, `${c.name}: rejected count`)
    for (let i = 0; i < c.rejected.length; i++) {
      assert.equal(res.rejected[i].error, c.rejected[i].error, `${c.name}: rejected[${i}]`)
    }
    assert.deepEqual(res.uniqueUris, c.uniqueUris, `${c.name}: uniqueUris`)
  }
})

test('R-87 / A-142: JS parser and ownership check replay every Lean parse_uri and owner vector', () => {
  const parseVectors = formalVectors.vectors.filter(v => v.op === 'parse_uri')
  const ownerVectors = formalVectors.vectors.filter(v => v.op === 'owner')
  assert.ok(parseVectors.length >= 38, `expected >= 38 Lean parse_uri vectors, got ${parseVectors.length}`)
  assert.ok(ownerVectors.length >= 10, `expected >= 10 Lean owner vectors, got ${ownerVectors.length}`)

  for (const v of parseVectors) {
    const reg = v.useExtensions ? STANDARD_REGISTRY : DEFAULT_REGISTRY
    const res = parseReferenceUri(v.raw, reg)
    assert.equal(res.ok, v.expected.ok, `${v.name}: expected ok=${v.expected.ok}, got ok=${res.ok}, err=${res.error}`)
    if (v.expected.ok) {
      assert.equal(res.reference.kind, v.expected.kind, v.name)
      assert.equal(res.reference.id, v.expected.id, v.name)
      assert.equal(res.reference.slotId, v.expected.slotId, v.name)
      assert.equal(res.reference.itemId, v.expected.itemId, v.name)
      assert.deepEqual(res.reference.span, v.expected.span, v.name)
    } else {
      assert.equal(res.error, v.expected.error, v.name)
    }
  }

  for (const v of ownerVectors) {
    const matched = matchesReferenceOwner(v.binding, v.providerPackageId, v.providerFingerprint)
    const expectedMatched = v.expected.status !== 'missing'
    assert.equal(matched, expectedMatched, `${v.name}: owner match mismatch`)
  }

  // Standard registry binds dengxia strictly to ai.dengxia.reader + non-empty fingerprint (fail closed by default).
  const fp = 'a'.repeat(64)
  const bound = createStandardRegistry({ dengxiaPublisherFingerprint: fp })
  const spec = bound.get('dengxia')
  assert.equal(spec.owner.packageId, DENGXIA_PACKAGE_ID)
  assert.equal(matchesReferenceOwner(spec, DENGXIA_PACKAGE_ID, fp), true)
  assert.equal(matchesReferenceOwner(spec, DENGXIA_PACKAGE_ID, 'b'.repeat(64)), false)
  assert.equal(matchesReferenceOwner(spec, 'dev.fake.dengxia', fp), false)
  assert.equal(matchesReferenceOwner(createDengxiaKind(''), DENGXIA_PACKAGE_ID, fp), false)

  // M19 #441 (Host R-116, Workbench R-77): github pointer 5-segment URI & official publisher fingerprint binding.
  const ghFp = 'c'.repeat(64)
  const ghReg = createStandardRegistry({ dengxiaPublisherFingerprint: fp, githubPublisherFingerprint: ghFp })
  const ghSpec = ghReg.get('github')
  assert.equal(ghSpec.owner.packageId, GITHUB_PACKAGE_ID)
  assert.equal(matchesReferenceOwner(ghSpec, GITHUB_PACKAGE_ID, ghFp), true)
  assert.equal(matchesReferenceOwner(ghSpec, GITHUB_PACKAGE_ID, 'd'.repeat(64)), false)
  assert.equal(matchesReferenceOwner(ghSpec, 'dev.fake.github', ghFp), false)
  assert.equal(matchesReferenceOwner(createGitHubKind(''), GITHUB_PACKAGE_ID, ghFp), false)

  const prParsed = parseReferenceUri('longe://github/xnoetic/longe/pull/441', ghReg)
  assert.equal(prParsed.ok, true)
  assert.equal(prParsed.reference.kind, 'github')
  assert.equal(prParsed.reference.id, 'xnoetic/longe')
  assert.equal(prParsed.reference.itemId, 'pull/441')

  const issueParsed = parseReferenceUri('longe://github/xnoetic/longe/issues/433', ghReg)
  assert.equal(issueParsed.ok, true)
  assert.equal(issueParsed.reference.id, 'xnoetic/longe')
  assert.equal(issueParsed.reference.itemId, 'issues/433')

  for (const badUri of [
    'longe://github/xnoetic/longe/commits/123',
    'longe://github/xnoetic/longe/pull/0',
    'longe://github/xnoetic/longe/pull/abc',
    'longe://github/../longe/pull/1',
    'longe://github/xnoetic/longe/pull'
  ]) {
    const r = parseReferenceUri(badUri, ghReg)
    assert.equal(r.ok, false, `expected invalid github URI to fail: ${badUri}`)
  }
})

test('R-56: label length counts Unicode code points without splitting surrogate pairs', () => {
  const ok = parseInlineReferences(`@[${'🔖'.repeat(200)}](longe://memory/m1)`)
  const bad = parseInlineReferences(`@[${'🔖'.repeat(201)}](longe://memory/m1)`)
  assert.equal(ok.tokens.length, 1)
  assert.equal(ok.rejected.length, 0)
  assert.equal(bad.tokens.length, 0)
  assert.equal(bad.rejected[0].error, 'LABEL_TOO_LONG')
})

test('R-56 / #225: rearview strips local correlation columns', () => {
  const stripped = stripLocalCorrelationFields({
    minute: '2026-12-25T10:40Z',
    id: 'abcdef012345',
    chain: 'app_wire->reference',
    mark: '✓',
    sessionId: 'secret-session',
    operationId: 'secret-op'
  })
  assert.deepEqual(stripped, {
    minute: '2026-12-25T10:40Z',
    id: 'abcdef012345',
    chain: 'app_wire->reference',
    mark: '✓'
  })
})
