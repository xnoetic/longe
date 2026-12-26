import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import {
  DIRECTION_I2R,
  FLAG_COMPRESSED,
  FLAG_CONTROL_AUTH,
  FRAME_HEADER_BYTES,
  MAX_FRAME_SEQ,
  MSG_FRAME_DATA,
  NOTICE_REPLACED,
  NOTICE_REVOKED,
  RELAY_ERRORS,
  RELAY_VERSION,
  buildPairingFragment,
  bytesToHex,
  createInitiatorHandshake,
  createResponderHandshake,
  decodePairingCode,
  deriveRevocationKey,
  deriveRoutingTokenHex,
  generatePairingCode,
  encryptBusinessMessage,
  encodeCrockfordBase32,
  encodeBase64Url,
  hexToBytes,
  parsePairingFragment
} from '../../web/relay-e2e.js'

const here = dirname(fileURLToPath(import.meta.url))
const vectors = JSON.parse(readFileSync(join(here, 'relay-e2e-vectors.json'), 'utf8'))

test('A-1/A-2/A-3/A-5/A-8: WebCrypto matches .NET byte-for-byte shared vectors', async t => {
  assert.equal(vectors.protocol, 'longe-relay-e2e/v1')
  const { pairing, handshake, frames, notices } = vectors
  const rawPairing = hexToBytes(pairing.rawHex)

  assert.deepEqual(decodePairingCode(pairing.base64url), rawPairing)
  assert.deepEqual(decodePairingCode(pairing.crockfordBase32), rawPairing)
  assert.equal(await deriveRoutingTokenHex(pairing.base64url), pairing.routingTokenHex)
  assert.equal(await deriveRoutingTokenHex(pairing.crockfordBase32), pairing.routingTokenHex)
  assert.equal(buildPairingFragment(pairing.base64url), pairing.fragment)
  assert.equal(parsePairingFragment(pairing.fragment), pairing.base64url)
  assert.equal(bytesToHex(await deriveRevocationKey(rawPairing)), pairing.derivedRevocationKeyHex)

  for (const bad of pairing.invalidCodes) {
    assert.throws(() => decodePairingCode(bad), err => err.code === RELAY_ERRORS.INVALID_PAIRING_CODE || err.code === RELAY_ERRORS.LOW_ENTROPY_PAIRING_CODE)
  }
  for (const badFrag of pairing.invalidFragments) {
    assert.throws(() => parsePairingFragment(badFrag), err => err.code === RELAY_ERRORS.INVALID_PAIRING_CODE || err.code === RELAY_ERRORS.LOW_ENTROPY_PAIRING_CODE)
  }

  // Inject deterministic entropy in this test only. Production handshakes have no
  // caller-supplied private key, nonce or mutable frame counter.
  const roles = ['initiator', 'responder']
  const nonces = roles.map(role => hexToBytes(handshake[role + 'Nonce']))
  const generator = t.mock.method(crypto.subtle, 'generateKey', async (algorithm, extractable, usages) => {
    const role = roles.shift()
    const point = hexToBytes(handshake[role + 'Epk'])
    const jwk = { kty: 'EC', crv: 'P-256', x: encodeBase64Url(point.subarray(1, 33)),
      y: encodeBase64Url(point.subarray(33)), d: encodeBase64Url(hexToBytes(handshake[role + 'D'])) }
    return {
      privateKey: await crypto.subtle.importKey('jwk', jwk, algorithm, extractable, usages),
      publicKey: await crypto.subtle.importKey('raw', point, algorithm, true, [])
    }
  })
  const random = t.mock.method(crypto, 'getRandomValues', bytes => { bytes.set(nonces.shift()); return bytes })
  const initHs = await createInitiatorHandshake(pairing.base64url)
  const respHs = await createResponderHandshake(pairing.base64url)
  generator.mock.restore()
  random.mock.restore()

  const hiInit = initHs.createHello()
  assert.equal(bytesToHex(hiInit), handshake.hiInit)
  const hiResp = await respHs.acceptInitiatorHello(hiInit)
  assert.equal(bytesToHex(hiResp), handshake.hiResp)
  const { okMessage, session: initSession } = await initHs.acceptResponderHello(hiResp)
  assert.equal(bytesToHex(okMessage), handshake.okInit)
  const respSession = await respHs.acceptInitiatorOk(okMessage)

  assert.equal(bytesToHex(initSession.transcriptHi), handshake.transcriptHi)
  assert.equal(bytesToHex(initSession.transcriptFull), handshake.transcriptFull)
  assert.deepEqual(initSession.transcriptFull, respSession.transcriptFull)

  // Decrypt every .NET-generated frame byte-for-byte in WebCrypto
  for (const f of frames) {
    const receiver = f.direction === 'i2r' ? respSession : initSession
    const dec = await receiver.decrypt(hexToBytes(f.wireHex))
    assert.equal(bytesToHex(dec.payload), f.plaintextHex, f.name)
    assert.equal(dec.controlAuth, f.controlAuth, f.name)
    assert.equal(dec.compressed, f.compressed, f.name)
    assert.equal(dec.sequence, BigInt(f.seq), f.name)
  }

  // Exact notice vectors
  assert.equal(bytesToHex(await respSession.createControlNotice(NOTICE_REPLACED)), notices.replacedDerived)
  assert.equal(bytesToHex(await respSession.createControlNotice(NOTICE_REVOKED)), notices.revokedDerived)
  const indepKey = hexToBytes(pairing.independentRevocationKeyHex)
  assert.equal(bytesToHex(await respSession.createControlNotice(NOTICE_REVOKED, indepKey)), notices.revokedIndependent)

  assert.equal(await initSession.handleControlNotice(hexToBytes(notices.replacedDerived)), 'replaced')
  assert.equal(initSession.isClosed, true)
})

test('A-1/A-4: pairing entropy floor and mismatched/forged handshake tags fail closed', async () => {
  const c1 = generatePairingCode(16)
  const c2 = generatePairingCode(16)
  assert.equal(c1.length, 22)
  assert.equal(generatePairingCode(16, { base32: true }).length, 26)
  assert.throws(() => generatePairingCode(15), err => err.code === RELAY_ERRORS.LOW_ENTROPY_PAIRING_CODE)

  const i = await createInitiatorHandshake(c1)
  const r = await createResponderHandshake(c2)
  const hr = await r.acceptInitiatorHello(i.createHello())
  await assert.rejects(() => i.acceptResponderHello(hr), err => err.code === RELAY_ERRORS.CONFIRMATION_MISMATCH)

  const i2 = await createInitiatorHandshake(c1)
  const r2 = await createResponderHandshake(c1)
  const hr2 = await r2.acceptInitiatorHello(i2.createHello())
  const { okMessage } = await i2.acceptResponderHello(hr2)
  okMessage[okMessage.length - 1] ^= 0x01
  await assert.rejects(() => r2.acceptInitiatorOk(okMessage), err => err.code === RELAY_ERRORS.CONFIRMATION_MISMATCH)
})

async function establishPair(opts = {}) {
  const code = generatePairingCode(16)
  const i = await createInitiatorHandshake(code)
  const r = await createResponderHandshake(code)
  const hr = await r.acceptInitiatorHello(i.createHello())
  const { okMessage, session: initS } = await i.acceptResponderHello(hr, opts)
  const respS = await r.acceptInitiatorOk(okMessage, opts)
  return { initS, respS, code }
}

test('A-5/A-6: replay, skip, tamper, wrong direction, truncation and 2^32-1 ceiling fail closed', async () => {
  {
    const { initS, respS } = await establishPair()
    const f0 = await initS.encrypt('first')
    const f1 = await initS.encrypt('second')
    assert.equal(new TextDecoder().decode((await respS.decrypt(f0)).payload), 'first')
    await assert.rejects(() => respS.decrypt(f0), err => err.code === RELAY_ERRORS.FRAME_OUT_OF_ORDER)
    assert.equal(respS.isClosed, true)
    await assert.rejects(() => respS.decrypt(f1), err => err.code === RELAY_ERRORS.SESSION_CLOSED)
  }

  {
    const { initS, respS } = await establishPair()
    await initS.encrypt('skip0')
    const f1 = await initS.encrypt('skip1')
    await assert.rejects(() => respS.decrypt(f1), err => err.code === RELAY_ERRORS.FRAME_OUT_OF_ORDER)
    assert.equal(respS.isClosed, true)
  }

  {
    const { initS, respS } = await establishPair()
    const f0 = await initS.encrypt('tamper-me')
    f0[12] ^= 0x01
    await assert.rejects(() => respS.decrypt(f0), err => err.code === RELAY_ERRORS.FRAME_INTEGRITY_FAILED)
    assert.equal(respS.isClosed, true)
  }

  {
    const { initS, respS } = await establishPair()
    const f0 = await initS.encrypt('aad-tamper')
    f0[3] |= 0x04
    await assert.rejects(() => respS.decrypt(f0), err => err.code === RELAY_ERRORS.FRAME_INVALID)
    assert.equal(respS.isClosed, true)
  }

  {
    const { initS } = await establishPair()
    const f0 = await initS.encrypt('reflect')
    await assert.rejects(() => initS.decrypt(f0), err => err.code === RELAY_ERRORS.FRAME_INVALID)
    assert.equal(initS.isClosed, true)
  }

  {
    assert.equal(MAX_FRAME_SEQ, 0xffff_ffffn)
    await assert.rejects(establishPair({ maxFrames: MAX_FRAME_SEQ + 1n }), RangeError)
    const { initS, respS } = await establishPair({ maxFrames: 1n })
    const last = await initS.encrypt('final')
    assert.equal(new TextDecoder().decode((await respS.decrypt(last)).payload), 'final')
    await assert.rejects(() => initS.encrypt('overflow'), err => err.code === RELAY_ERRORS.REKEY_REQUIRED)
    assert.equal(initS.isClosed, true)
  }
})

test('A-7: CRIME/BREACH control-auth compression prohibition and bomb limits', async () => {
  {
    const { initS, respS } = await establishPair()
    await assert.rejects(
      () => initS.encrypt('Authorization: Bearer secret', { controlAuth: true, _forceCompress: true }),
      err => err.code === RELAY_ERRORS.COMPRESSION_FORBIDDEN_ON_AUTH_FRAME
    )
    const f = await initS.encrypt('Authorization: Bearer secret', { controlAuth: true, allowCompression: true })
    assert.equal(f[3], FLAG_CONTROL_AUTH)
    f[3] |= FLAG_COMPRESSED
    await assert.rejects(() => respS.decrypt(f), err => err.code === RELAY_ERRORS.COMPRESSION_FORBIDDEN_ON_AUTH_FRAME)
    assert.equal(respS.isClosed, true)
  }

  {
    const { respS } = await establishPair({ maxCiphertextBytes: 128 })
    const big = new Uint8Array(FRAME_HEADER_BYTES + 129)
    big[0] = MSG_FRAME_DATA
    big[1] = RELAY_VERSION
    big[2] = DIRECTION_I2R
    await assert.rejects(() => respS.decrypt(big), err => err.code === RELAY_ERRORS.CIPHERTEXT_LIMIT_EXCEEDED)
    assert.equal(respS.isClosed, true)
  }

  {
    const code = generatePairingCode(16)
    const ih = await createInitiatorHandshake(code)
    const rh = await createResponderHandshake(code)
    const hr = await rh.acceptInitiatorHello(ih.createHello())
    const { okMessage, session: iBig } = await ih.acceptResponderHello(hr, { maxDecompressedBytes: 256 * 1024 })
    const rTight = await rh.acceptInitiatorOk(okMessage, { maxDecompressedBytes: 2048 })
    const bomb = new Uint8Array(128 * 1024)
    const wire = await iBig.encrypt(bomb, { allowCompression: true, _forceCompress: true })
    assert.ok(wire.byteLength < 1024)
    await assert.rejects(() => rTight.decrypt(wire), err => err.code === RELAY_ERRORS.DECOMPRESSION_LIMIT_EXCEEDED)
    assert.equal(rTight.isClosed, true)
  }
})

test('A-8: replayed replacement proof from old session is ignored and keeps new session healthy', async () => {
  const { initS: oldInit, respS: oldResp, code } = await establishPair()
  const ni = await createInitiatorHandshake(code)
  const nr = await createResponderHandshake(code)
  const nhr = await nr.acceptInitiatorHello(ni.createHello())
  const { okMessage: nok, session: newInit } = await ni.acceptResponderHello(nhr)
  const newResp = await nr.acceptInitiatorOk(nok)

  const oldNotice = await oldResp.createControlNotice(NOTICE_REPLACED)
  await assert.rejects(() => newInit.handleControlNotice(oldNotice), err => err.code === RELAY_ERRORS.INVALID_REVOCATION_PROOF)
  assert.equal(newInit.isClosed, false)

  const alive = await newResp.encrypt('alive')
  assert.equal(new TextDecoder().decode((await newInit.decrypt(alive)).payload), 'alive')

  assert.equal(await oldInit.handleControlNotice(oldNotice), 'replaced')
  assert.equal(oldInit.isClosed, true)
  await assert.rejects(() => oldInit.handleControlNotice(oldNotice), err => err.code === RELAY_ERRORS.SESSION_CLOSED)
})


test('A-5: asynchronous frames stay ordered in both directions and stop on close', async () => {
  const { initS, respS } = await establishPair()
  const inputs = ['x'.repeat(4096), 'two', 'three', 'four']
  const frames = await Promise.all(inputs.map(text => initS.encrypt(text)))
  const results = await Promise.all(frames.map(frame => respS.decrypt(frame)))
  assert.deepEqual(results.map(x => x.sequence), [0n, 1n, 2n, 3n])
  assert.deepEqual(results.map(x => new TextDecoder().decode(x.payload)), inputs)
  const final = await initS.encrypt('last')
  const pending = respS.decrypt(final)
  respS.close()
  await assert.rejects(pending, { code: RELAY_ERRORS.SESSION_CLOSED })
  const send = initS.encrypt('x'.repeat(4096))
  initS.close()
  await assert.rejects(send, { code: RELAY_ERRORS.SESSION_CLOSED })
})

test('A-7: the business codec keeps credentials out of compression and enforces hard limits', async () => {
  const { initS, respS } = await establishPair()
  for (const extra of [{ token: 'synthetic' }, { type: 'auth' }, { headers: { 'X-Longe-Client': 'synthetic' } },
    { headers: { 'Proxy-Authorization': 'synthetic' } }, { headers: { 'x-API-key': 'synthetic' } }]) {
    const frame = await encryptBusinessMessage(initS, { type: 'http_req', chunk: 'z'.repeat(4096), ...extra })
    assert.equal(frame[3], FLAG_CONTROL_AUTH)
    assert.equal((await respS.decrypt(frame)).compressed, false)
  }
  await assert.rejects(establishPair({ maxCiphertextBytes: NaN }), RangeError)
  await assert.rejects(establishPair({ maxDecompressedBytes: 4 * 1024 * 1024 + 1 }), RangeError)
})

test('A-8: control notices are single use even with simultaneous delivery', async () => {
  const { initS, respS } = await establishPair()
  const notice = await initS.createControlNotice(NOTICE_REVOKED)
  const outcomes = await Promise.allSettled([respS.handleControlNotice(notice), respS.handleControlNotice(notice)])
  assert.equal(outcomes.filter(x => x.status === 'fulfilled').length, 1)
  await assert.rejects(respS.createControlNotice(NOTICE_REVOKED), { code: RELAY_ERRORS.SESSION_CLOSED })
  await assert.rejects(establishPair({ revocationKey: new Uint8Array(8) }), { code: RELAY_ERRORS.LOW_ENTROPY_PAIRING_CODE })
})

test('A-1: every supported pairing byte length round trips in both encodings', () => {
  for (let size = 16; size <= 64; size++) {
    const bytes = Uint8Array.from({ length: size }, (_, i) => i * 7 + 5)
    assert.deepEqual(decodePairingCode(encodeCrockfordBase32(bytes)), bytes)
    assert.deepEqual(decodePairingCode(encodeBase64Url(bytes)), bytes)
  }
})
