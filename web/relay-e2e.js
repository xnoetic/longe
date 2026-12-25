// relayE2E/v1 (D-104, #244) — Browser native ES module WebCrypto implementation.
// Uses only SubtleCrypto, crypto.getRandomValues and CompressionStream/DecompressionStream('deflate-raw').
// Zero external dependencies; zero custom cryptography.

export const RELAY_VERSION = 0x01
export const MSG_HI_INIT = 0x01
export const MSG_HI_RESP = 0x02
export const MSG_OK_INIT = 0x03
export const MSG_FRAME_DATA = 0x10
export const MSG_CONTROL_NOTICE = 0x20

export const DIRECTION_I2R = 0x01
export const DIRECTION_R2I = 0x02

export const FLAG_COMPRESSED = 0x01
export const FLAG_CONTROL_AUTH = 0x02
export const RESERVED_FLAG_MASK = 0xFC

export const NOTICE_REPLACED = 0x01
export const NOTICE_REVOKED = 0x02

export const MIN_PAIRING_CODE_BYTES = 16 // >= 128-bit entropy (D-104, R-1)
export const DEFAULT_PAIRING_CODE_BYTES = 32
export const MAX_PAIRING_CODE_BYTES = 64
export const ROUTING_TOKEN_BYTES = 16
export const PUBLIC_KEY_BYTES = 65
export const NONCE_BYTES = 16
export const CONFIRM_TAG_BYTES = 32
export const AEAD_KEY_BYTES = 32
export const AEAD_IV_BYTES = 12
export const AEAD_TAG_BYTES = 16
export const FRAME_HEADER_BYTES = 12
export const HI_INIT_BYTES = 2 + PUBLIC_KEY_BYTES + NONCE_BYTES // 83
export const HI_RESP_BYTES = 2 + PUBLIC_KEY_BYTES + NONCE_BYTES + CONFIRM_TAG_BYTES // 115
export const OK_INIT_BYTES = 2 + CONFIRM_TAG_BYTES // 34
export const CONTROL_NOTICE_BYTES = 3 + NONCE_BYTES + CONFIRM_TAG_BYTES // 51

export const MAX_FRAME_SEQ = 0xFFFFFFFFn // 2^32 - 1 ceiling (R-4)
export const COMPRESSION_THRESHOLD_BYTES = 1024
export const DEFAULT_MAX_CIPHERTEXT_BYTES = 1024 * 1024 // 1 MiB (R-6)
export const DEFAULT_MAX_DECOMPRESSED_BYTES = 4 * 1024 * 1024 // 4 MiB (R-6)

const encoder = new TextEncoder()
const decoder = new TextDecoder()

const ROUTING_SALT = encoder.encode('longe-relay-e2e/v1/routing')
const TRANSCRIPT_LABEL = encoder.encode('longe-relay-e2e/v1/transcript')
const TRANSCRIPT_FULL_LABEL = encoder.encode('longe-relay-e2e/v1/transcript-full')
const INFO_KEY_I2R = encoder.encode('longe-relay-e2e/v1/k_i2r')
const INFO_KEY_R2I = encoder.encode('longe-relay-e2e/v1/k_r2i')
const INFO_CONFIRM_R = encoder.encode('longe-relay-e2e/v1/confirm_r')
const INFO_CONFIRM_I = encoder.encode('longe-relay-e2e/v1/confirm_i')
const REVOCATION_SALT = encoder.encode('longe-relay-e2e/v1/revocation')
const REVOCATION_INFO = encoder.encode('pairing-replaced')
const REVOCATION_PROOF_LABEL = encoder.encode('longe-relay-e2e/v1/pairing-replaced')
const IV_PREFIX_I2R = new Uint8Array([0x49, 0x32, 0x52, 0x01]) // "I2R\x01"
const IV_PREFIX_R2I = new Uint8Array([0x52, 0x32, 0x49, 0x02]) // "R2I\x02"

const CROCKFORD = '0123456789ABCDEFGHJKMNPQRSTVWXYZ'
const B64URL_RE = /^[A-Za-z0-9\-_]+$/
const CROCKFORD_RE = /^[0-9A-HJKMNP-TV-Z]+$/

export const RELAY_ERRORS = Object.freeze({
  INVALID_PAIRING_CODE: 'INVALID_PAIRING_CODE',
  LOW_ENTROPY_PAIRING_CODE: 'LOW_ENTROPY_PAIRING_CODE',
  HANDSHAKE_FAILED: 'HANDSHAKE_FAILED',
  CONFIRMATION_MISMATCH: 'CONFIRMATION_MISMATCH',
  FRAME_INVALID: 'FRAME_INVALID',
  FRAME_OUT_OF_ORDER: 'FRAME_OUT_OF_ORDER',
  FRAME_INTEGRITY_FAILED: 'FRAME_INTEGRITY_FAILED',
  REKEY_REQUIRED: 'REKEY_REQUIRED',
  COMPRESSION_FORBIDDEN_ON_AUTH_FRAME: 'COMPRESSION_FORBIDDEN_ON_AUTH_FRAME',
  CIPHERTEXT_LIMIT_EXCEEDED: 'CIPHERTEXT_LIMIT_EXCEEDED',
  DECOMPRESSION_LIMIT_EXCEEDED: 'DECOMPRESSION_LIMIT_EXCEEDED',
  INVALID_REVOCATION_PROOF: 'INVALID_REVOCATION_PROOF',
  SESSION_CLOSED: 'SESSION_CLOSED'
})

export class RelayE2EError extends Error {
  constructor(code, message) {
    super(message)
    this.name = 'RelayE2EError'
    this.code = code
  }
}

function subtle() {
  const s = globalThis.crypto?.subtle
  if (!s) throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'WebCrypto SubtleCrypto is unavailable.')
  return s
}

function concat(...parts) {
  let total = 0
  for (const p of parts) total += p.byteLength
  const out = new Uint8Array(total)
  let off = 0
  for (const p of parts) {
    out.set(p, off)
    off += p.byteLength
  }
  return out
}

export function constantTimeEqual(a, b) {
  if (a.byteLength !== b.byteLength) return false
  let diff = 0
  for (let i = 0; i < a.byteLength; i++) diff |= a[i] ^ b[i]
  return diff === 0
}

export function bytesToHex(bytes) {
  let s = ''
  for (let i = 0; i < bytes.byteLength; i++) s += bytes[i].toString(16).padStart(2, '0')
  return s
}

export function hexToBytes(hex) {
  if (typeof hex !== 'string' || hex.length % 2 !== 0 || !/^[0-9a-fA-F]*$/.test(hex)) {
    throw new RelayE2EError(RELAY_ERRORS.FRAME_INVALID, 'Invalid hex string.')
  }
  const out = new Uint8Array(hex.length / 2)
  for (let i = 0; i < out.byteLength; i++) out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16)
  return out
}

function zero(buf) {
  if (buf && typeof buf.fill === 'function') buf.fill(0)
}

export function encodeBase64Url(bytes) {
  let bin = ''
  for (let i = 0; i < bytes.byteLength; i++) bin += String.fromCharCode(bytes[i])
  return btoa(bin).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}

export function decodeBase64UrlStrict(text) {
  if (typeof text !== 'string' || text.length === 0 || text.includes('=') || !B64URL_RE.test(text)) {
    throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Invalid base64url encoding.')
  }
  const rem = text.length % 4
  if (rem === 1) throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Invalid base64url length.')
  const padded = text.replace(/-/g, '+').replace(/_/g, '/') + (rem === 0 ? '' : '='.repeat(4 - rem))
  let bin
  try {
    bin = atob(padded)
  } catch {
    throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Malformed base64url pairing code.')
  }
  const bytes = new Uint8Array(bin.length)
  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i)
  if (encodeBase64Url(bytes) !== text) {
    zero(bytes)
    throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Non-canonical base64url pairing code.')
  }
  ensureEntropyBytes(bytes)
  return bytes
}

export function encodeCrockfordBase32(bytes) {
  if (bytes.byteLength === 0) return ''
  let buffer = 0
  let bits = 0
  let out = ''
  for (let i = 0; i < bytes.byteLength; i++) {
    buffer = (buffer << 8) | bytes[i]
    bits += 8
    while (bits >= 5) {
      bits -= 5
      out += CROCKFORD[(buffer >> bits) & 0x1F]
    }
  }
  if (bits > 0) out += CROCKFORD[(buffer << (5 - bits)) & 0x1F]
  return out
}

function tryDecodeCrockfordBase32Strict(text) {
  const clean = text.replace(/-/g, '').toUpperCase()
  if (!clean.length || !CROCKFORD_RE.test(clean)) return null
  const out = []
  let buffer = 0
  let bits = 0
  for (let i = 0; i < clean.length; i++) {
    const val = CROCKFORD.indexOf(clean[i])
    if (val < 0) return null
    buffer = (buffer << 5) | val
    bits += 5
    if (bits >= 8) {
      bits -= 8
      out.push((buffer >> bits) & 0xFF)
    }
  }
  if (bits >= 5 || (bits > 0 && (buffer & ((1 << bits) - 1)) !== 0)) return null
  const bytes = new Uint8Array(out)
  if (encodeCrockfordBase32(bytes) !== clean) {
    zero(bytes)
    return null
  }
  return bytes
}

function ensureEntropyBytes(bytes) {
  if (bytes.byteLength < MIN_PAIRING_CODE_BYTES) {
    zero(bytes)
    throw new RelayE2EError(RELAY_ERRORS.LOW_ENTROPY_PAIRING_CODE, 'Pairing code must carry >= 128-bit entropy.')
  }
  if (bytes.byteLength > MAX_PAIRING_CODE_BYTES) {
    zero(bytes)
    throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Pairing code exceeds maximum length.')
  }
}

export function generatePairingCode(byteLength = DEFAULT_PAIRING_CODE_BYTES, { base32 = false } = {}) {
  if (!Number.isInteger(byteLength) || byteLength < MIN_PAIRING_CODE_BYTES || byteLength > MAX_PAIRING_CODE_BYTES) {
    throw new RelayE2EError(RELAY_ERRORS.LOW_ENTROPY_PAIRING_CODE, 'Pairing code entropy must be 16..64 bytes.')
  }
  const bytes = globalThis.crypto.getRandomValues(new Uint8Array(byteLength))
  try {
    return base32 ? encodeCrockfordBase32(bytes) : encodeBase64Url(bytes)
  } finally {
    zero(bytes)
  }
}

export function decodePairingCode(code) {
  if (typeof code !== 'string' || code.length === 0 || code.length > 140) {
    throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Pairing code is empty or too long.')
  }
  if (code.includes('-')) {
    const parts = code.split('-')
    const isB32WithSep = parts.length > 1 && parts.every(p => p.length > 0 && CROCKFORD_RE.test(p.toUpperCase())) &&
      parts.reduce((n, p) => n + p.length, 0) >= 26 && !/[a-z_]/.test(code)
    if (isB32WithSep) {
      const b32 = tryDecodeCrockfordBase32Strict(code)
      if (!b32) throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Invalid Crockford Base32 pairing code.')
      ensureEntropyBytes(b32)
      return b32
    }
  }
  if (B64URL_RE.test(code)) {
    const hasB64Only = /[a-z_\-]/.test(code)
    if (!hasB64Only && CROCKFORD_RE.test(code) && (code.length === 26 || code.length === 52)) {
      const b32 = tryDecodeCrockfordBase32Strict(code)
      if (!b32) throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Invalid Crockford Base32 pairing code.')
      ensureEntropyBytes(b32)
      return b32
    }
    return decodeBase64UrlStrict(code)
  }
  const stripped = code.replace(/-/g, '').toUpperCase()
  if (CROCKFORD_RE.test(stripped)) {
    const b32 = tryDecodeCrockfordBase32Strict(code)
    if (!b32) throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Invalid Crockford Base32 pairing code.')
    ensureEntropyBytes(b32)
    return b32
  }
  throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Pairing code contains invalid characters.')
}

export function buildPairingFragment(code) {
  const raw = decodePairingCode(code)
  zero(raw)
  return '#pair=' + code
}

export function parsePairingFragment(urlOrHash) {
  if (typeof urlOrHash !== 'string' || !urlOrHash.length) {
    throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Missing pairing fragment.')
  }
  const hashIndex = urlOrHash.indexOf('#')
  if (hashIndex < 0) {
    throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Pairing code must be passed in URL fragment (#pair=...).')
  }
  const fragment = urlOrHash.slice(hashIndex + 1)
  let found = null
  for (const part of fragment.split('&')) {
    if (part.startsWith('pair=')) {
      if (found !== null) {
        throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Duplicate pair parameter in fragment.')
      }
      found = part.slice(5)
    }
  }
  if (!found) throw new RelayE2EError(RELAY_ERRORS.INVALID_PAIRING_CODE, 'Missing pair value in URL fragment.')
  const raw = decodePairingCode(found)
  zero(raw)
  return found
}

async function hmacSha256(keyBytes, data) {
  const key = await subtle().importKey('raw', keyBytes, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign'])
  return new Uint8Array(await subtle().sign('HMAC', key, data))
}

async function hkdfDeriveBytes(ikm, salt, info, length) {
  const baseKey = await subtle().importKey('raw', ikm, 'HKDF', false, ['deriveBits'])
  return new Uint8Array(await subtle().deriveBits({ name: 'HKDF', hash: 'SHA-256', salt, info }, baseKey, length * 8))
}

async function sha256(data) {
  return new Uint8Array(await subtle().digest('SHA-256', data))
}

export async function deriveRoutingToken(pairingCodeOrBytes) {
  const raw = typeof pairingCodeOrBytes === 'string' ? decodePairingCode(pairingCodeOrBytes) : new Uint8Array(pairingCodeOrBytes)
  try {
    ensureEntropyBytes(raw)
    return await hkdfDeriveBytes(raw, ROUTING_SALT, new Uint8Array(0), ROUTING_TOKEN_BYTES)
  } finally {
    zero(raw)
  }
}

export async function deriveRoutingTokenHex(pairingCodeOrBytes) {
  return bytesToHex(await deriveRoutingToken(pairingCodeOrBytes))
}

export async function deriveRevocationKey(pairingCodeOrBytes) {
  const raw = typeof pairingCodeOrBytes === 'string' ? decodePairingCode(pairingCodeOrBytes) : new Uint8Array(pairingCodeOrBytes)
  try {
    ensureEntropyBytes(raw)
    return await hkdfDeriveBytes(raw, REVOCATION_SALT, REVOCATION_INFO, CONFIRM_TAG_BYTES)
  } finally {
    zero(raw)
  }
}

async function importPrivateKeyFromRawD(dBytes, epkBytes) {
  if (epkBytes.byteLength !== PUBLIC_KEY_BYTES || epkBytes[0] !== 0x04) {
    throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Invalid P-256 public key.')
  }
  const jwk = {
    kty: 'EC',
    crv: 'P-256',
    x: encodeBase64Url(epkBytes.subarray(1, 33)),
    y: encodeBase64Url(epkBytes.subarray(33, 65)),
    d: encodeBase64Url(dBytes)
  }
  return subtle().importKey('jwk', jwk, { name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits'])
}

async function importPeerPublicKey(epkBytes) {
  if (epkBytes.byteLength !== PUBLIC_KEY_BYTES || epkBytes[0] !== 0x04) {
    throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Peer public key must be 65-byte uncompressed P-256 point.')
  }
  try {
    return await subtle().importKey('raw', epkBytes, { name: 'ECDH', namedCurve: 'P-256' }, false, [])
  } catch {
    throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Invalid P-256 peer public key.')
  }
}

function writeUInt64BE(buf, offset, value) {
  let v = BigInt(value)
  for (let i = 7; i >= 0; i--) {
    buf[offset + i] = Number(v & 0xFFn)
    v >>= 8n
  }
}

function readUInt64BE(buf, offset) {
  let v = 0n
  for (let i = 0; i < 8; i++) v = (v << 8n) | BigInt(buf[offset + i])
  return v
}

async function computeTranscriptHi(hiInit, epkR, nonceR) {
  return sha256(concat(TRANSCRIPT_LABEL, hiInit, new Uint8Array([MSG_HI_RESP, RELAY_VERSION]), epkR, nonceR))
}

async function deriveSessionKeys(privateKey, peerEpk, pairingCodeBytes, hiInit, epkR, nonceR) {
  ensureEntropyBytes(new Uint8Array(pairingCodeBytes))
  let dhShared = null
  let ikm = null
  let prk = null
  let confirmR = null
  let confirmI = null
  try {
    const peerKey = await importPeerPublicKey(peerEpk)
    dhShared = new Uint8Array(await subtle().deriveBits({ name: 'ECDH', public: peerKey }, privateKey, 256))
    const transcriptHi = await computeTranscriptHi(hiInit, epkR, nonceR)
    const lenPrefix = new Uint8Array(2)
    lenPrefix[0] = (pairingCodeBytes.byteLength >> 8) & 0xFF
    lenPrefix[1] = pairingCodeBytes.byteLength & 0xFF
    ikm = concat(dhShared, lenPrefix, pairingCodeBytes)

    // RFC 5869 HKDF-Extract = HMAC-SHA256(salt, ikm)
    prk = await hmacSha256(transcriptHi, ikm)
    const kI2R = await hkdfDeriveFromPrk(prk, INFO_KEY_I2R, AEAD_KEY_BYTES)
    const kR2I = await hkdfDeriveFromPrk(prk, INFO_KEY_R2I, AEAD_KEY_BYTES)
    if (constantTimeEqual(kI2R, kR2I)) {
      zero(kI2R); zero(kR2I)
      throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Directional keys must be distinct.')
    }
    confirmR = await hkdfDeriveFromPrk(prk, INFO_CONFIRM_R, CONFIRM_TAG_BYTES)
    confirmI = await hkdfDeriveFromPrk(prk, INFO_CONFIRM_I, CONFIRM_TAG_BYTES)
    const cr = await hmacSha256(confirmR, transcriptHi)
    const ci = await hmacSha256(confirmI, concat(transcriptHi, cr))
    const transcriptFull = await sha256(concat(TRANSCRIPT_FULL_LABEL, transcriptHi, cr, ci))
    return { kI2R, kR2I, transcriptHi, transcriptFull, cr, ci }
  } catch (err) {
    if (err instanceof RelayE2EError) throw err
    throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'ECDH key agreement failed.')
  } finally {
    zero(dhShared); zero(ikm); zero(prk); zero(confirmR); zero(confirmI)
  }
}

async function hkdfDeriveFromPrk(prk, info, length) {
  // Single block (<= 32 bytes) RFC 5869 HKDF-Expand: T(1) = HMAC-SHA256(PRK, info || 0x01)
  if (length > 32) throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Unsupported expand length.')
  const full = await hmacSha256(prk, concat(info, new Uint8Array([0x01])))
  try {
    return full.slice(0, length)
  } finally {
    zero(full)
  }
}

async function computeRevocationProof(reasonByte, responderNonce, transcriptFull, revocationKey) {
  return hmacSha256(revocationKey, concat(REVOCATION_PROOF_LABEL, new Uint8Array([reasonByte]), responderNonce, transcriptFull))
}

async function compressRawDeflate(bytes) {
  const cs = new CompressionStream('deflate-raw')
  const writer = cs.writable.getWriter()
  const writePromise = writer.write(bytes).then(() => writer.close())
  const chunks = []
  const reader = cs.readable.getReader()
  while (true) {
    const { done, value } = await reader.read()
    if (done) break
    chunks.push(value)
  }
  await writePromise
  return concat(...chunks)
}

async function decompressRawDeflateBounded(compressed, maxBytes) {
  const ds = new DecompressionStream('deflate-raw')
  const writer = ds.writable.getWriter()
  // Do not let writer block if reader cancels early on bomb payload.
  const writePromise = writer.write(compressed).then(() => writer.close()).catch(() => {})
  const reader = ds.readable.getReader()
  const chunks = []
  let total = 0
  try {
    while (true) {
      const { done, value } = await reader.read()
      if (done) break
      total += value.byteLength
      if (total > maxBytes) {
        await reader.cancel('DECOMPRESSION_LIMIT_EXCEEDED').catch(() => {})
        throw new RelayE2EError(
          RELAY_ERRORS.DECOMPRESSION_LIMIT_EXCEEDED,
          `Decompressed frame exceeded hard limit of ${maxBytes} bytes.`
        )
      }
      chunks.push(value)
    }
    await writePromise
    return concat(...chunks)
  } catch (err) {
    if (err instanceof RelayE2EError) throw err
    await reader.cancel().catch(() => {})
    throw new RelayE2EError(RELAY_ERRORS.FRAME_INVALID, 'Corrupt deflated frame.')
  }
}

function buildIv(prefix, seq) {
  const iv = new Uint8Array(AEAD_IV_BYTES)
  iv.set(prefix, 0)
  writeUInt64BE(iv, 4, seq)
  return iv
}

export class RelayE2ESession {
  #role
  #sendDir
  #recvDir
  #sendPrefix
  #recvPrefix
  #sendCryptoKey
  #recvCryptoKey
  #revocationKey
  #initiatorNonce
  #responderNonce
  #transcriptHi
  #transcriptFull
  #maxCiphertextBytes
  #maxDecompressedBytes
  #nextSendSeq = 0n
  #nextRecvSeq = 0n
  #noticeConsumed = false
  #closed = false
  #closeReason = 'none'

  constructor({
    role,
    sendCryptoKey,
    recvCryptoKey,
    revocationKey,
    initiatorNonce,
    responderNonce,
    transcriptHi,
    transcriptFull,
    maxCiphertextBytes = DEFAULT_MAX_CIPHERTEXT_BYTES,
    maxDecompressedBytes = DEFAULT_MAX_DECOMPRESSED_BYTES
  }) {
    this.#role = role
    this.#sendDir = role === 'initiator' ? DIRECTION_I2R : DIRECTION_R2I
    this.#recvDir = role === 'initiator' ? DIRECTION_R2I : DIRECTION_I2R
    this.#sendPrefix = role === 'initiator' ? IV_PREFIX_I2R : IV_PREFIX_R2I
    this.#recvPrefix = role === 'initiator' ? IV_PREFIX_R2I : IV_PREFIX_I2R
    this.#sendCryptoKey = sendCryptoKey
    this.#recvCryptoKey = recvCryptoKey
    this.#revocationKey = new Uint8Array(revocationKey)
    this.#initiatorNonce = new Uint8Array(initiatorNonce)
    this.#responderNonce = new Uint8Array(responderNonce)
    this.#transcriptHi = new Uint8Array(transcriptHi)
    this.#transcriptFull = new Uint8Array(transcriptFull)
    this.#maxCiphertextBytes = maxCiphertextBytes
    this.#maxDecompressedBytes = maxDecompressedBytes
  }

  get role() { return this.#role }
  get isClosed() { return this.#closed }
  get closeReason() { return this.#closeReason }
  get nextSendSeq() { return this.#nextSendSeq }
  get nextRecvSeq() { return this.#nextRecvSeq }
  get initiatorNonce() { return new Uint8Array(this.#initiatorNonce) }
  get responderNonce() { return new Uint8Array(this.#responderNonce) }
  get transcriptHi() { return new Uint8Array(this.#transcriptHi) }
  get transcriptFull() { return new Uint8Array(this.#transcriptFull) }

  _setCountersForTest(sendSeq, recvSeq) {
    this.#nextSendSeq = BigInt(sendSeq)
    this.#nextRecvSeq = BigInt(recvSeq)
  }

  #failClosed(reason) {
    this.#closed = true
    this.#closeReason = reason
    this.#sendCryptoKey = null
    this.#recvCryptoKey = null
    zero(this.#revocationKey)
  }

  async encrypt(plaintext, { controlAuth = false, allowCompression = true, compressionThresholdBytes = COMPRESSION_THRESHOLD_BYTES, _forceCompress = false } = {}) {
    if (this.#closed) throw new RelayE2EError(RELAY_ERRORS.SESSION_CLOSED, 'Session is closed.')
    if (this.#nextSendSeq >= MAX_FRAME_SEQ) {
      this.#failClosed('rekey_required')
      throw new RelayE2EError(RELAY_ERRORS.REKEY_REQUIRED, 'Frame sequence ceiling (2^32 - 1) reached; re-handshake required.')
    }
    const raw = plaintext instanceof Uint8Array ? plaintext : encoder.encode(plaintext)
    if (raw.byteLength > this.#maxDecompressedBytes) {
      throw new RelayE2EError(RELAY_ERRORS.DECOMPRESSION_LIMIT_EXCEEDED, 'Plaintext exceeds frame limit.')
    }
    if (controlAuth && _forceCompress) {
      throw new RelayE2EError(RELAY_ERRORS.COMPRESSION_FORBIDDEN_ON_AUTH_FRAME, 'Control/auth frames must never be compressed.')
    }

    let flags = 0
    let body = raw
    if (controlAuth) {
      flags |= FLAG_CONTROL_AUTH
    } else if (allowCompression && (_forceCompress || raw.byteLength >= compressionThresholdBytes)) {
      const compressed = await compressRawDeflate(raw)
      if (_forceCompress || compressed.byteLength < raw.byteLength) {
        flags |= FLAG_COMPRESSED
        body = compressed
      }
    }

    if (body.byteLength + AEAD_TAG_BYTES > this.#maxCiphertextBytes) {
      throw new RelayE2EError(RELAY_ERRORS.CIPHERTEXT_LIMIT_EXCEEDED, 'Encrypted frame exceeds maximum ciphertext size.')
    }

    const seq = this.#nextSendSeq
    const header = new Uint8Array(FRAME_HEADER_BYTES)
    header[0] = MSG_FRAME_DATA
    header[1] = RELAY_VERSION
    header[2] = this.#sendDir
    header[3] = flags
    writeUInt64BE(header, 4, seq)

    const iv = buildIv(this.#sendPrefix, seq)
    const cipherAndTag = new Uint8Array(await subtle().encrypt(
      { name: 'AES-GCM', iv, additionalData: header, tagLength: AEAD_TAG_BYTES * 8 },
      this.#sendCryptoKey,
      body
    ))
    this.#nextSendSeq = seq + 1n
    return concat(header, cipherAndTag)
  }

  async decrypt(wireFrame) {
    if (this.#closed) throw new RelayE2EError(RELAY_ERRORS.SESSION_CLOSED, 'Session is closed.')
    const frame = wireFrame instanceof Uint8Array ? wireFrame : new Uint8Array(wireFrame)
    if (frame.byteLength < FRAME_HEADER_BYTES + AEAD_TAG_BYTES) {
      this.#failClosed('protocol_failure')
      throw new RelayE2EError(RELAY_ERRORS.FRAME_INVALID, 'Truncated encrypted frame.')
    }
    const cipherAndTagLen = frame.byteLength - FRAME_HEADER_BYTES
    if (cipherAndTagLen > this.#maxCiphertextBytes) {
      this.#failClosed('protocol_failure')
      throw new RelayE2EError(RELAY_ERRORS.CIPHERTEXT_LIMIT_EXCEEDED, 'Encrypted frame exceeds maximum ciphertext bytes.')
    }
    const header = frame.subarray(0, FRAME_HEADER_BYTES)
    if (header[0] !== MSG_FRAME_DATA || header[1] !== RELAY_VERSION || header[2] !== this.#recvDir) {
      this.#failClosed('protocol_failure')
      throw new RelayE2EError(RELAY_ERRORS.FRAME_INVALID, 'Unexpected frame header, version, or direction.')
    }
    const flags = header[3]
    if ((flags & RESERVED_FLAG_MASK) !== 0) {
      this.#failClosed('protocol_failure')
      throw new RelayE2EError(RELAY_ERRORS.FRAME_INVALID, 'Reserved frame flag bit set.')
    }
    const compressed = (flags & FLAG_COMPRESSED) !== 0
    const controlAuth = (flags & FLAG_CONTROL_AUTH) !== 0
    if (compressed && controlAuth) {
      this.#failClosed('protocol_failure')
      throw new RelayE2EError(RELAY_ERRORS.COMPRESSION_FORBIDDEN_ON_AUTH_FRAME, 'Control/auth frame with compression flag rejected.')
    }
    const seq = readUInt64BE(header, 4)
    if (seq >= MAX_FRAME_SEQ) {
      this.#failClosed('rekey_required')
      throw new RelayE2EError(RELAY_ERRORS.REKEY_REQUIRED, 'Peer frame sequence reached ceiling (2^32 - 1).')
    }
    if (seq !== this.#nextRecvSeq) {
      this.#failClosed('protocol_failure')
      throw new RelayE2EError(RELAY_ERRORS.FRAME_OUT_OF_ORDER, `Expected frame seq ${this.#nextRecvSeq}, got ${seq}.`)
    }
    const iv = buildIv(this.#recvPrefix, seq)
    let plain
    try {
      plain = new Uint8Array(await subtle().decrypt(
        { name: 'AES-GCM', iv, additionalData: header, tagLength: AEAD_TAG_BYTES * 8 },
        this.#recvCryptoKey,
        frame.subarray(FRAME_HEADER_BYTES)
      ))
    } catch {
      this.#failClosed('protocol_failure')
      throw new RelayE2EError(RELAY_ERRORS.FRAME_INTEGRITY_FAILED, 'Frame authentication failed.')
    }

    let payload
    if (compressed) {
      try {
        payload = await decompressRawDeflateBounded(plain, this.#maxDecompressedBytes)
      } catch (err) {
        zero(plain)
        this.#failClosed('protocol_failure')
        throw err
      }
      zero(plain)
    } else if (plain.byteLength > this.#maxDecompressedBytes) {
      zero(plain)
      this.#failClosed('protocol_failure')
      throw new RelayE2EError(RELAY_ERRORS.DECOMPRESSION_LIMIT_EXCEEDED, 'Plaintext frame exceeds maximum decoded size.')
    } else {
      payload = plain
    }
    this.#nextRecvSeq = seq + 1n
    return { payload, controlAuth, compressed, sequence: seq }
  }

  async createControlNotice(reasonByte, overrideRevocationKey = null) {
    if (reasonByte !== NOTICE_REPLACED && reasonByte !== NOTICE_REVOKED) {
      throw new RelayE2EError(RELAY_ERRORS.INVALID_REVOCATION_PROOF, 'Unsupported control notice reason.')
    }
    const key = overrideRevocationKey ?? this.#revocationKey
    if (key.byteLength < MIN_PAIRING_CODE_BYTES) {
      throw new RelayE2EError(RELAY_ERRORS.LOW_ENTROPY_PAIRING_CODE, 'Revocation key must be >= 16 bytes.')
    }
    const proof = await computeRevocationProof(reasonByte, this.#responderNonce, this.#transcriptFull, key)
    return concat(new Uint8Array([MSG_CONTROL_NOTICE, RELAY_VERSION, reasonByte]), this.#responderNonce, proof)
  }

  async handleControlNotice(noticeBytes, overrideRevocationKey = null) {
    if (this.#closed) throw new RelayE2EError(RELAY_ERRORS.SESSION_CLOSED, 'Session is already closed.')
    if (this.#noticeConsumed) throw new RelayE2EError(RELAY_ERRORS.INVALID_REVOCATION_PROOF, 'Control notice already consumed.')
    const notice = noticeBytes instanceof Uint8Array ? noticeBytes : new Uint8Array(noticeBytes)
    if (notice.byteLength !== CONTROL_NOTICE_BYTES || notice[0] !== MSG_CONTROL_NOTICE || notice[1] !== RELAY_VERSION) {
      throw new RelayE2EError(RELAY_ERRORS.INVALID_REVOCATION_PROOF, 'Malformed control notice.')
    }
    const reasonByte = notice[2]
    if (reasonByte !== NOTICE_REPLACED && reasonByte !== NOTICE_REVOKED) {
      throw new RelayE2EError(RELAY_ERRORS.INVALID_REVOCATION_PROOF, 'Unknown control notice reason.')
    }
    const nonceWire = notice.subarray(3, 3 + NONCE_BYTES)
    const proofWire = notice.subarray(3 + NONCE_BYTES, CONTROL_NOTICE_BYTES)
    if (!constantTimeEqual(nonceWire, this.#responderNonce)) {
      throw new RelayE2EError(RELAY_ERRORS.INVALID_REVOCATION_PROOF, 'Control notice nonce does not match live session.')
    }
    const key = overrideRevocationKey ?? this.#revocationKey
    const expected = await computeRevocationProof(reasonByte, this.#responderNonce, this.#transcriptFull, key)
    if (!constantTimeEqual(expected, proofWire)) {
      throw new RelayE2EError(RELAY_ERRORS.INVALID_REVOCATION_PROOF, 'Control notice HMAC verification failed.')
    }
    this.#noticeConsumed = true
    const reason = reasonByte === NOTICE_REPLACED ? 'replaced' : 'revoked'
    this.#failClosed(reason)
    return reason
  }

  close(reason = 'local_close') {
    if (!this.#closed) this.#failClosed(reason)
  }
}

export async function createInitiatorHandshake(pairingCode, { _privateKeyD = null, _publicKeyEpk = null, _nonce = null } = {}) {
  const pairingBytes = decodePairingCode(pairingCode)
  let privKey
  let epkI
  if (_privateKeyD && _publicKeyEpk) {
    privKey = await importPrivateKeyFromRawD(_privateKeyD, _publicKeyEpk)
    epkI = new Uint8Array(_publicKeyEpk)
  } else {
    const pair = await subtle().generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits'])
    privKey = pair.privateKey
    epkI = new Uint8Array(await subtle().exportKey('raw', pair.publicKey))
  }
  const nonceI = _nonce ? new Uint8Array(_nonce) : globalThis.crypto.getRandomValues(new Uint8Array(NONCE_BYTES))
  const hiInit = concat(new Uint8Array([MSG_HI_INIT, RELAY_VERSION]), epkI, nonceI)
  let consumed = false

  return {
    createHello() {
      return new Uint8Array(hiInit)
    },
    async acceptResponderHello(hiRespBytes, { maxCiphertextBytes = DEFAULT_MAX_CIPHERTEXT_BYTES, maxDecompressedBytes = DEFAULT_MAX_DECOMPRESSED_BYTES, revocationKey = null } = {}) {
      if (consumed) throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Handshake already completed.')
      consumed = true
      try {
        const hiResp = hiRespBytes instanceof Uint8Array ? hiRespBytes : new Uint8Array(hiRespBytes)
        if (hiResp.byteLength !== HI_RESP_BYTES || hiResp[0] !== MSG_HI_RESP || hiResp[1] !== RELAY_VERSION) {
          throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Malformed HI_RESP message.')
        }
        const epkR = hiResp.subarray(2, 2 + PUBLIC_KEY_BYTES)
        const nonceR = hiResp.subarray(2 + PUBLIC_KEY_BYTES, 2 + PUBLIC_KEY_BYTES + NONCE_BYTES)
        const crWire = hiResp.subarray(2 + PUBLIC_KEY_BYTES + NONCE_BYTES, HI_RESP_BYTES)
        const derived = await deriveSessionKeys(privKey, epkR, pairingBytes, hiInit, epkR, nonceR)
        try {
          if (!constantTimeEqual(derived.cr, crWire)) {
            throw new RelayE2EError(RELAY_ERRORS.CONFIRMATION_MISMATCH, 'Responder confirmation tag mismatch.')
          }
          const okMessage = concat(new Uint8Array([MSG_OK_INIT, RELAY_VERSION]), derived.ci)
          const sendCryptoKey = await subtle().importKey('raw', derived.kI2R, 'AES-GCM', false, ['encrypt'])
          const recvCryptoKey = await subtle().importKey('raw', derived.kR2I, 'AES-GCM', false, ['decrypt'])
          const revokeKey = revocationKey ? new Uint8Array(revocationKey) : await deriveRevocationKey(pairingBytes)
          const session = new RelayE2ESession({
            role: 'initiator',
            sendCryptoKey,
            recvCryptoKey,
            revocationKey: revokeKey,
            initiatorNonce: nonceI,
            responderNonce: nonceR,
            transcriptHi: derived.transcriptHi,
            transcriptFull: derived.transcriptFull,
            maxCiphertextBytes,
            maxDecompressedBytes
          })
          return { okMessage, session }
        } finally {
          zero(derived.kI2R); zero(derived.kR2I)
        }
      } finally {
        privKey = null
        zero(pairingBytes)
      }
    }
  }
}

export async function createResponderHandshake(pairingCode, { _privateKeyD = null, _publicKeyEpk = null, _nonce = null } = {}) {
  const pairingBytes = decodePairingCode(pairingCode)
  let privKey
  let epkR
  if (_privateKeyD && _publicKeyEpk) {
    privKey = await importPrivateKeyFromRawD(_privateKeyD, _publicKeyEpk)
    epkR = new Uint8Array(_publicKeyEpk)
  } else {
    const pair = await subtle().generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits'])
    privKey = pair.privateKey
    epkR = new Uint8Array(await subtle().exportKey('raw', pair.publicKey))
  }
  const nonceR = _nonce ? new Uint8Array(_nonce) : globalThis.crypto.getRandomValues(new Uint8Array(NONCE_BYTES))
  let responded = false
  let completed = false
  let pending = null
  let peerNonceI = null

  return {
    async acceptInitiatorHello(hiInitBytes) {
      if (responded) throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Responder hello already emitted.')
      responded = true
      const hiInit = hiInitBytes instanceof Uint8Array ? hiInitBytes : new Uint8Array(hiInitBytes)
      if (hiInit.byteLength !== HI_INIT_BYTES || hiInit[0] !== MSG_HI_INIT || hiInit[1] !== RELAY_VERSION) {
        zero(pairingBytes)
        throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Malformed HI_INIT message.')
      }
      const epkI = hiInit.subarray(2, 2 + PUBLIC_KEY_BYTES)
      peerNonceI = new Uint8Array(hiInit.subarray(2 + PUBLIC_KEY_BYTES, HI_INIT_BYTES))
      try {
        pending = await deriveSessionKeys(privKey, epkI, pairingBytes, hiInit, epkR, nonceR)
        return concat(new Uint8Array([MSG_HI_RESP, RELAY_VERSION]), epkR, nonceR, pending.cr)
      } catch (err) {
        zero(pairingBytes)
        throw err
      }
    },
    async acceptInitiatorOk(okInitBytes, { maxCiphertextBytes = DEFAULT_MAX_CIPHERTEXT_BYTES, maxDecompressedBytes = DEFAULT_MAX_DECOMPRESSED_BYTES, revocationKey = null } = {}) {
      if (!responded || completed || !pending) throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Unexpected OK_INIT state.')
      completed = true
      try {
        const ok = okInitBytes instanceof Uint8Array ? okInitBytes : new Uint8Array(okInitBytes)
        if (ok.byteLength !== OK_INIT_BYTES || ok[0] !== MSG_OK_INIT || ok[1] !== RELAY_VERSION) {
          throw new RelayE2EError(RELAY_ERRORS.HANDSHAKE_FAILED, 'Malformed OK_INIT message.')
        }
        const ciWire = ok.subarray(2, OK_INIT_BYTES)
        if (!constantTimeEqual(pending.ci, ciWire)) {
          throw new RelayE2EError(RELAY_ERRORS.CONFIRMATION_MISMATCH, 'Initiator confirmation tag mismatch.')
        }
        const sendCryptoKey = await subtle().importKey('raw', pending.kR2I, 'AES-GCM', false, ['encrypt'])
        const recvCryptoKey = await subtle().importKey('raw', pending.kI2R, 'AES-GCM', false, ['decrypt'])
        const revokeKey = revocationKey ? new Uint8Array(revocationKey) : await deriveRevocationKey(pairingBytes)
        return new RelayE2ESession({
          role: 'responder',
          sendCryptoKey,
          recvCryptoKey,
          revocationKey: revokeKey,
          initiatorNonce: peerNonceI,
          responderNonce: nonceR,
          transcriptHi: pending.transcriptHi,
          transcriptFull: pending.transcriptFull,
          maxCiphertextBytes,
          maxDecompressedBytes
        })
      } finally {
        if (pending) { zero(pending.kI2R); zero(pending.kR2I) }
        pending = null
        privKey = null
        zero(pairingBytes)
      }
    }
  }
}

export function encodeTunnelMessage(message) {
  return encoder.encode(JSON.stringify(message))
}

export function decodeTunnelMessage(bytes) {
  return JSON.parse(decoder.decode(bytes))
}

export async function encryptAuthMessage(session, message) {
  return session.encrypt(encodeTunnelMessage(message), { controlAuth: true, allowCompression: false })
}

const SENSITIVE_HEADERS = new Set(['authorization', 'cookie', 'set-cookie', 'x-longe-token', 'x-api-key'])

export async function encryptBusinessMessage(session, message, { allowCompression = true } = {}) {
  const hasSensitive = message.headers && Object.keys(message.headers).some(k => SENSITIVE_HEADERS.has(k.toLowerCase()))
  return session.encrypt(encodeTunnelMessage(message), {
    controlAuth: Boolean(hasSensitive),
    allowCompression: allowCompression && !hasSensitive
  })
}
