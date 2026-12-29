// M15 #339 Part 1, M15-14, Shiye R-17 / R-18.
// Exhaustive Node.js replay of formal/vectors/manuscript-provenance-vectors.json
// against the real shared browser module apps/shiye/provenance.js.
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { test } from 'node:test'
import vm from 'node:vm'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const provPath = join(root, 'apps/shiye/provenance.js')
const vectorsPath = join(root, 'formal/vectors/manuscript-provenance-vectors.json')
const require = createRequire(import.meta.url)
const prov = require(provPath)

const vectors = JSON.parse(readFileSync(vectorsPath, 'utf8')).vectors
assert.equal(vectors.length, 128)
assert.equal(new Set(vectors.map(v => `${v.op}/${v.name}`)).size, 128)

test('apps/shiye/provenance.js is strict inline-concat safe for PrepareBundledApp', () => {
  const src = readFileSync(provPath, 'utf8')
  assert.equal(/<\/script/i.test(src), false)
  assert.equal(/<\/style/i.test(src), false)
  const ctx = { globalThis: null }
  ctx.globalThis = ctx
  vm.runInNewContext(`'use strict'\n${src}\n`, ctx)
  assert.equal(typeof ctx.ShiyeProvenance?.mergeProvenance, 'function')
  assert.equal(ctx.ShiyeProvenance.mergeProvenance('human', 'model'), 'model')
  assert.deepEqual(Array.from(ctx.ShiyeProvenance.splitProvenance('model_edited')), ['model_edited', 'model_edited'])
})

test('R-17 / R-18 canonical paragraph split & join is a lossless bijection', () => {
  for (const sample of ['', '单段', '第一段\n\n第二段', '甲\n乙\n\n丙', '甲\n\n\n乙', '\n\n']) {
    const parts = prov.splitCanonicalParagraphs(sample)
    assert.equal(prov.joinCanonicalParagraphs(parts), sample)
  }
})

for (const v of vectors) {
  test(`R-17/R-18 replay ${v.op}/${v.name}`, () => {
    switch (v.op) {
      case 'merge':
        assert.equal(prov.mergeProvenance(v.a, v.b), v.expected)
        break
      case 'split':
        assert.deepEqual(prov.splitProvenance(v.provenance), v.expected)
        break
      case 'onUserEdit':
        assert.equal(prov.onUserEdit(v.provenance, v.changed), v.expected)
        break
      case 'onUserNew':
        assert.equal(prov.onUserNew(v.isPaste), v.expected)
        break
      case 'onUserPasteInto':
        assert.equal(prov.onUserPasteInto(v.provenance, v.nonEmpty), v.expected)
        break
      case 'onModelInsert':
        assert.equal(prov.onModelInsert(v.decision), v.expected)
        break
      case 'onModelEdit':
        assert.deepEqual(prov.onModelEdit(v.provenance, v.decision, v.changed), v.expected)
        break
      case 'hasModelInvolvement':
        assert.equal(prov.hasModelInvolvement(v.provenance), v.expected)
        break
      case 'mergeVolumeDiffCard':
        assert.equal(
          prov.mergeVolumeDiffCard(
            v.sameTurn, v.sameContainer, v.sameItem,
            v.existingPending, v.baseDigestMatches, v.mergedWithinSize),
          v.expected)
        break
      default:
        assert.fail(`Unexpected op: ${v.op}`)
    }
  })
}
