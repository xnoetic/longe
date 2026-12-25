// #226: Offline Node unit tests for ThreadStateLedger and srcdoc/classic-script compatibility.
import assert from 'node:assert/strict'
import { readFileSync, readdirSync } from 'node:fs'
import { createRequire } from 'node:module'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { test } from 'node:test'
import vm from 'node:vm'

const root = join(dirname(fileURLToPath(import.meta.url)), '../..')
const ledgerPath = join(root, 'apps/workbench/thread-state-ledger.js')
const require = createRequire(import.meta.url)
const { createThreadStateLedger } = require(ledgerPath)

function makeClock(start = 100) {
  let t = start
  return {
    now: () => t,
    advance: (ms) => { t += ms }
  }
}

function stripComments(source) {
  return source
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .replace(/(^|[^:])\/\/.*$/gm, '$1')
}

test('no BroadcastChannel in apps/workbench and no Date.now in thread-state-ledger.js', () => {
  const dir = join(root, 'apps/workbench')
  for (const name of readdirSync(dir)) {
    if (!name.endsWith('.js') && !name.endsWith('.html')) continue
    const raw = readFileSync(join(dir, name), 'utf8')
    const code = name.endsWith('.js') ? stripComments(raw) : raw
    assert.equal(/\bnew\s+BroadcastChannel\b|\bBroadcastChannel\s*\(/.test(code), false, `${name} must not call BroadcastChannel`)
    assert.equal(/<\/script/i.test(name === 'index.html' ? '' : raw), false, `${name} must stay inline-concat safe`)
  }
  const ledgerCode = stripComments(readFileSync(ledgerPath, 'utf8'))
  assert.equal(/\bDate\.now\s*\(/.test(ledgerCode), false, 'ledger must use performance.now(), never Date.now()')
})

test('compatible with PrepareBundledApp strict inline concat and Worker classic script loading', () => {
  const src = readFileSync(ledgerPath, 'utf8')
  const ctx = { performance: { now: () => 42 }, globalThis: null }
  ctx.globalThis = ctx
  vm.runInNewContext(`'use strict'\n${src}\n`, ctx)
  assert.equal(typeof ctx.createThreadStateLedger, 'function')
  assert.equal(typeof ctx.globalThis.createThreadStateLedger, 'function')
  const ledger = ctx.createThreadStateLedger()
  ledger.upsertPending('req-1', { text: 'hello' })
  assert.equal(ledger.getOrderedEntries().length, 1)
  // #235: Worker embedded workbench MUST consume the exact shared source (zero drift).
  const workerLedgerPath = join(root, 'runtime/worker/Longe.Worker/wwwroot/workbench/thread-state-ledger.js')
  assert.equal(readFileSync(workerLedgerPath, 'utf8'), src, 'Worker copy of thread-state-ledger.js must stay byte-identical')
})

test('stale snapshot does not swallow live or newer entries (monotonic performance.now + tie-breaker)', () => {
  const clock = makeClock(10)
  const ledger = createThreadStateLedger({ now: clock.now })
  const staleFetch = ledger.beginSnapshotFetch({ eventEpoch: 1 })
  // Live streaming writes inside the SAME millisecond — tie-breaker breaks the tie!
  ledger.writeLiveDelta('stream chunk', { key: 'live-1', afterSeq: 1 })
  ledger.upsertPending('req-2', { text: 'optimistic' })
  ledger.acceptPending('req-2', 2, { text: 'accepted' }, 1)

  const out = ledger.applySnapshot([{ seq: 1, text: 'old' }], {
    startedAt: staleFetch.startedAt,
    authoritative: true,
    eventEpoch: 1,
    headEventSeq: 2
  })
  assert.deepEqual(out.map(x => x.seq), [1, 2])
  assert.equal(ledger.getLiveState().active, true)
  assert.equal(ledger.getLiveState().text, 'stream chunk')
  assert.ok(ledger.getDebugStats().staleRemovalsPrevented >= 1)
})

test('seq and eventEpoch deduplication keeps single ordered row', () => {
  const clock = makeClock(50)
  const ledger = createThreadStateLedger({ now: clock.now })
  ledger.applySnapshot([
    { seq: 2, text: 'b' },
    { seq: 1, text: 'a' }
  ], { eventEpoch: 1, headEventSeq: 2 })
  ledger.applySnapshot([
    { seq: 2, text: 'b-updated' },
    { seq: 3, text: 'c' }
  ], { eventEpoch: 1, headEventSeq: 3 })
  const out = ledger.getOrderedEntries()
  assert.deepEqual(out.map(x => x.seq), [1, 2, 3])
  assert.equal(out[1].data.text, 'b-updated')
  assert.deepEqual(ledger.parseCursor('7:42'), { epoch: 7, seq: 42 })
})

test('tombstone blocks resurrection from late snapshots', () => {
  const clock = makeClock(100)
  const ledger = createThreadStateLedger({ now: clock.now })
  ledger.applySnapshot([{ seq: 1, text: 'keep' }, { seq: 2, text: 'gone' }], { eventEpoch: 1, headEventSeq: 2 })
  ledger.addTombstone(2, 1)
  const out = ledger.applySnapshot([{ seq: 1, text: 'keep' }, { seq: 2, text: 'zombie' }], { eventEpoch: 1, headEventSeq: 2 })
  assert.deepEqual(out.map(x => x.seq), [1])
  assert.ok(ledger.getDebugStats().tombstoneBlocks >= 1)
})

test('empty snapshot without reason=reset and patchOnly never wipe existing entries', () => {
  const clock = makeClock(100)
  const ledger = createThreadStateLedger({ now: clock.now })
  ledger.applySnapshot([{ seq: 1, text: 'alive' }], { eventEpoch: 1, headEventSeq: 1 })
  ledger.writeLiveDelta('typing', { key: 'l1' })

  assert.equal(ledger.applySnapshot([], { eventEpoch: 1 }).length, 1)
  assert.equal(ledger.getLiveState().active, true)
  assert.equal(ledger.applySnapshot([{ seq: 99, text: 'nope' }], { patchOnly: true }).length, 1)
  assert.equal(ledger.getDebugStats().emptyResetIgnored, 1)
  assert.equal(ledger.getDebugStats().patchOnlyIgnored, 1)

  const cleared = ledger.applySnapshot([], { reason: 'reset', eventEpoch: 2 })
  assert.equal(cleared.length, 0)
  assert.equal(ledger.getLiveState().active, false)
  assert.equal(ledger.getCursor().epoch, 2)
})

test('sendKey preserves rowKey from pending to accepted and handles failures honestly', () => {
  const clock = makeClock(100)
  const ledger = createThreadStateLedger({ now: clock.now })
  const p = ledger.upsertPending('req-abc', { text: 'draft msg' })
  assert.equal(p.status, 'pending')
  assert.equal(p.rowKey, 'req-abc')

  const unsureRes = ledger.reconcilePendingFailure('req-abc', 'unsure')
  assert.equal(unsureRes.action, 'verify_banner')
  assert.equal(ledger.getBySendKey('req-abc').status, 'unsure')

  const accepted = ledger.acceptPending('req-abc', 10, { text: 'draft msg' }, 1)
  assert.equal(accepted.rowKey, 'req-abc')
  assert.equal(accepted.status, 'accepted')
  assert.equal(accepted.seq, 10)
  assert.ok(ledger.getDebugStats().domReuses >= 1)

  ledger.upsertPending('req-paused', { text: 'keep me' })
  const refused = ledger.reconcilePendingFailure('req-paused', 'STORAGE_PAUSED')
  assert.equal(refused.action, 'restore_draft')
  assert.equal(refused.data.text, 'keep me')
  assert.equal(ledger.getBySendKey('req-paused'), null)
})

test('pendingReplacement protects entry during bounded TTL and expires cleanly', () => {
  const clock = makeClock(1000)
  const ledger = createThreadStateLedger({ now: clock.now })
  ledger.applySnapshot([{ seq: 1, text: 'one' }, { seq: 2, text: 'old-two' }], { eventEpoch: 1, headEventSeq: 2 })
  const rec2 = ledger.getBySeq(2, 1)
  ledger.registerReplacement(rec2.rowKey, 'new-two', 500, 'regenerate')

  clock.advance(200)
  const fetchDuring = ledger.beginSnapshotFetch({ eventEpoch: 1 })
  const protectedOut = ledger.applySnapshot([{ seq: 1, text: 'one' }], {
    startedAt: fetchDuring.startedAt,
    authoritative: true,
    eventEpoch: 1,
    headEventSeq: 2
  })
  assert.deepEqual(protectedOut.map(x => x.seq), [1, 2])
  assert.ok(ledger.getDebugStats().replacementProtected >= 1)

  clock.advance(400) // past 500ms TTL
  const fetchAfter = ledger.beginSnapshotFetch({ eventEpoch: 1 })
  const expiredOut = ledger.applySnapshot([{ seq: 1, text: 'one' }], {
    startedAt: fetchAfter.startedAt,
    authoritative: true,
    eventEpoch: 1,
    headEventSeq: 2
  })
  assert.deepEqual(expiredOut.map(x => x.seq), [1])
})
