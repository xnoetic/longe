import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import {
  BUILTIN_KINDS,
  createReferenceRegistry,
  parseReferenceUri,
  parseInlineReferences,
  stripLocalCorrelationFields
} from '../web/references.js'

// #228, Host R-51, A-102. Shared JSON parity vector suite matching C# ReferenceProtocolTests.
const fixture = JSON.parse(readFileSync(new URL('../contracts/reference-parser-vectors.json', import.meta.url), 'utf8'))
const extended = createReferenceRegistry(fixture.extensions)

test('R-51 / A-102: built-in 7 kinds and immutable extension registry', () => {
  assert.deepEqual(
    BUILTIN_KINDS.map(k => k.kind),
    ['session', 'message', 'file', 'project', 'memory', 'rearview', 'app']
  )
  assert.equal(BUILTIN_KINDS.find(k => k.kind === 'rearview')?.publicOnly, true)
  assert.throws(() => createReferenceRegistry([{ kind: 'rearview', publicOnly: false }]))
})

test('R-51 / A-102: URI cases match shared parity vectors', () => {
  for (const c of fixture.uriCases) {
    const reg = c.useExtensions ? extended : undefined
    const res = parseReferenceUri(c.input, reg)
    assert.equal(res.ok, c.ok, `${c.name}: expected ok=${c.ok}, got ok=${res.ok}, err=${res.error}`)
    if (c.ok) {
      assert.equal(res.reference.kind, c.kind, c.name)
      assert.equal(res.reference.id, c.id, c.name)
      assert.equal(res.reference.slotId, c.slotId, c.name)
      assert.equal(res.reference.itemId, c.itemId ?? null, c.name)
    } else {
      assert.equal(res.error, c.error, c.name)
    }
  }
})

test('R-51 / A-102: inline token cases match shared parity vectors', () => {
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
    }
    assert.equal(res.rejected.length, c.rejected.length, `${c.name}: rejected count`)
    for (let i = 0; i < c.rejected.length; i++) {
      assert.equal(res.rejected[i].error, c.rejected[i].error, `${c.name}: rejected[${i}]`)
    }
    assert.deepEqual(res.uniqueUris, c.uniqueUris, `${c.name}: uniqueUris`)
  }
})

test('R-51: label length counts Unicode code points without splitting surrogate pairs', () => {
  const ok = parseInlineReferences(`@[${'🔖'.repeat(200)}](longe://memory/m1)`)
  const bad = parseInlineReferences(`@[${'🔖'.repeat(201)}](longe://memory/m1)`)
  assert.equal(ok.tokens.length, 1)
  assert.equal(ok.rejected.length, 0)
  assert.equal(bad.tokens.length, 0)
  assert.equal(bad.rejected[0].error, 'LABEL_TOO_LONG')
})

test('R-51 / #225: rearview strips local correlation columns', () => {
  const stripped = stripLocalCorrelationFields({
    bucket: '2026-12-25T10',
    kind: 'wiring',
    code: 'OK',
    receipt: 'ok',
    sessionId: 'secret-session',
    operationId: 'secret-op'
  })
  assert.deepEqual(stripped, {
    bucket: '2026-12-25T10',
    kind: 'wiring',
    code: 'OK',
    receipt: 'ok'
  })
})
