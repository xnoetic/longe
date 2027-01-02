// M18 (#429, D-141, Host R-105..R-109, Workbench R-73..R-75).
// Zero-install browser workbench client for Path B (Public HTTPS) and Path C (Untrusted Self-Signed).
// Security invariants enforced strictly in browser:
// 1) Requires window.isSecureContext && crypto.subtle && indexedDB (refuses downgrade);
// 2) Immediately scrubs #pair=... from URL via history.replaceState;
// 3) Generates P-256 ECDSA device private key with extractable: false and stores CryptoKey in IndexedDB;
// 4) Keeps 15-minute sessionToken STRICTLY in JS memory (never localStorage / sessionStorage / cookie / IndexedDB);
// 5) Verifies hostPub SPKI sha256 === expected hfp and hostSig BEFORE signing any challenge or sending any payload;
// 6) Multiplexes WebSocket (/remote/v1/stream) with automatic fallback to HTTPS NDJSON (/remote/v1/events) using
//    three-cursor catchup (committedSeq, streamEpoch, deltaSeq) and OutcomeUnknown reconciliation without silent retry.

const DB_NAME = 'longe-remote-v1'
const DB_STORE = 'hosts'
const DB_VERSION = 1

const textEncoder = new TextEncoder()

const PAIR_HELLO_SALT = textEncoder.encode('longe-daemon/v1/pair-hello')
const PAIR_HANDSHAKE_SALT = textEncoder.encode('longe-daemon/v1/pair-handshake')
const CROCKFORD = '0123456789ABCDEFGHJKMNPQRSTVWXYZ'

function concatBytes(...arrays) {
  let total = 0
  for (const a of arrays) total += a.length
  const out = new Uint8Array(total)
  let off = 0
  for (const a of arrays) {
    out.set(a, off)
    off += a.length
  }
  return out
}

function encodeCanonical(parts) {
  let total = 0
  for (const p of parts) total += 4 + p.length
  const out = new Uint8Array(total)
  const view = new DataView(out.buffer)
  let off = 0
  for (const p of parts) {
    view.setInt32(off, p.length, false)
    off += 4
    out.set(p, off)
    off += p.length
  }
  return out
}

function encodeCanonicalUtf8(...fields) {
  return encodeCanonical(fields.map(f => textEncoder.encode(String(f))))
}

function toBase64(bytes) {
  let bin = ''
  for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i])
  return btoa(bin)
}

function fromBase64(b64) {
  const bin = atob(b64)
  const out = new Uint8Array(bin.length)
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i)
  return out
}

function toHex(bytes) {
  return Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('')
}

function constantTimeEquals(a, b) {
  if (a.length !== b.length) return false
  let diff = 0
  for (let i = 0; i < a.length; i++) diff |= a[i] ^ b[i]
  return diff === 0
}

function decodeCrockfordBase32(raw) {
  const clean = raw.toUpperCase().replace(/-/g, '')
  let bits = 0
  let value = 0
  const out = []
  for (const ch of clean) {
    const idx = CROCKFORD.indexOf(ch)
    if (idx < 0) throw new Error('配对码包含非法 Base32 字符。')
    value = (value << 5) | idx
    bits += 5
    if (bits >= 8) {
      bits -= 8
      out.push((value >>> bits) & 0xff)
    }
  }
  return new Uint8Array(out)
}

function decodeBase64Url(raw) {
  const norm = raw.replace(/-/g, '+').replace(/_/g, '/')
  const pad = norm.length % 4 === 0 ? '' : '='.repeat(4 - (norm.length % 4))
  return fromBase64(norm + pad)
}

export function decodePairingCode(raw) {
  const s = String(raw || '').trim()
  if (!s) throw new Error('配对码不能为空。')
  const looksGroupedB32 = /^[0-9A-Za-z]{4}(-[0-9A-Za-z]{4})+$/.test(s) && /^[0-9A-HJKMNP-TV-Z-]+$/i.test(s)
  if (looksGroupedB32) return decodeCrockfordBase32(s)
  const upperNoDash = s.toUpperCase().replace(/-/g, '')
  if (s.length >= 26 && /^[0-9A-HJKMNP-TV-Z]+$/.test(s)) {
    return decodeCrockfordBase32(upperNoDash)
  }
  if (/^[A-Za-z0-9_-]+$/.test(s)) return decodeBase64Url(s)
  if (/^[0-9A-HJKMNP-TV-Z-]+$/i.test(s)) return decodeCrockfordBase32(upperNoDash)
  throw new Error('配对码格式无效。')
}

async function sha256Bytes(data) {
  return new Uint8Array(await crypto.subtle.digest('SHA-256', data))
}

async function hkdfSha256(ikm, salt, info, lengthBytes = 32) {
  const key = await crypto.subtle.importKey('raw', ikm, 'HKDF', false, ['deriveBits'])
  const bits = await crypto.subtle.deriveBits(
    { name: 'HKDF', hash: 'SHA-256', salt, info },
    key,
    lengthBytes * 8,
  )
  return new Uint8Array(bits)
}

async function hmacSha256(keyBytes, data) {
  const key = await crypto.subtle.importKey(
    'raw', keyBytes, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign'],
  )
  return new Uint8Array(await crypto.subtle.sign('HMAC', key, data))
}

async function verifyEcdsaP256(spkiBase64, data, sigBase64) {
  try {
    const spki = fromBase64(spkiBase64)
    const sig = fromBase64(sigBase64)
    if (sig.length !== 64) return false
    const pubKey = await crypto.subtle.importKey(
      'spki', spki, { name: 'ECDSA', namedCurve: 'P-256' }, false, ['verify'],
    )
    return await crypto.subtle.verify(
      { name: 'ECDSA', hash: 'SHA-256' }, pubKey, sig, data,
    )
  } catch {
    return false
  }
}

async function aesGcmEncrypt(keyBytes, plaintext, aad) {
  const nonce = crypto.getRandomValues(new Uint8Array(12))
  const key = await crypto.subtle.importKey('raw', keyBytes, { name: 'AES-GCM' }, false, ['encrypt'])
  const ctWithTag = new Uint8Array(await crypto.subtle.encrypt(
    { name: 'AES-GCM', iv: nonce, additionalData: aad, tagLength: 128 },
    key,
    plaintext,
  ))
  return { nonce, ciphertext: ctWithTag }
}

function openDb() {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(DB_NAME, DB_VERSION)
    req.onupgradeneeded = () => {
      const db = req.result
      if (!db.objectStoreNames.contains(DB_STORE)) {
        db.createObjectStore(DB_STORE, { keyPath: 'origin' })
      }
    }
    req.onsuccess = () => resolve(req.result)
    req.onerror = () => reject(req.error || new Error('无法打开 IndexedDB。'))
  })
}

async function loadStoredHost(origin) {
  const db = await openDb()
  try {
    return await new Promise((resolve, reject) => {
      const tx = db.transaction(DB_STORE, 'readonly')
      const req = tx.objectStore(DB_STORE).get(origin)
      req.onsuccess = () => resolve(req.result || null)
      req.onerror = () => reject(req.error)
    })
  } finally {
    db.close()
  }
}

async function saveStoredHost(record) {
  const db = await openDb()
  try {
    await new Promise((resolve, reject) => {
      const tx = db.transaction(DB_STORE, 'readwrite')
      tx.objectStore(DB_STORE).put(record)
      tx.oncomplete = () => resolve()
      tx.onerror = () => reject(tx.error)
    })
  } finally {
    db.close()
  }
}

async function deleteStoredHost(origin) {
  const db = await openDb()
  try {
    await new Promise((resolve, reject) => {
      const tx = db.transaction(DB_STORE, 'readwrite')
      tx.objectStore(DB_STORE).delete(origin)
      tx.oncomplete = () => resolve()
      tx.onerror = () => reject(tx.error)
    })
  } finally {
    db.close()
  }
}

function parseAndScrubFragment() {
  const hash = window.location.hash || ''
  if (!hash || !hash.includes('pair=')) return null
  const raw = hash.startsWith('#') ? hash.slice(1) : hash
  // Immediately scrub sensitive pairing fragment from URL and browser history!
  try {
    window.history.replaceState(null, '', window.location.pathname + window.location.search)
  } catch { /* ignore */ }
  const params = new URLSearchParams(raw)
  const code = params.get('pair') || ''
  const hfp = (params.get('hfp') || '').trim().toLowerCase()
  const tls = (params.get('tls') || '').trim().toLowerCase()
  return { code, hfp, tls }
}

function normalizedOrigin() {
  return window.location.origin.toLowerCase()
}

function createHex32() {
  return toHex(crypto.getRandomValues(new Uint8Array(16)))
}

// =============================================================================
// Application State & UI Controller
// =============================================================================

// Path A: the same page served by this computer's own Host. The Host holds the device key and the remote token
// and forwards each call, so nothing below ever pairs or signs in this mode.
const bridgeHostId = window.location.pathname === '/remote-workbench'
  ? new URLSearchParams(window.location.search).get('host') : null
let localSession = null // MEMORY ONLY, handed over by the Longe window that opened this page.

const state = {
  phase: 'checking', // checking | unsupported | unpaired | pairing | awaiting_confirm | authenticating | ready | identity_mismatch | revoked | offline
  origin: normalizedOrigin(),
  hostRecord: null, // persisted in IndexedDB (privateKey is non-extractable CryptoKey)
  sessionToken: null, // MEMORY ONLY — never written to any Web Storage / cookie / IndexedDB
  tokenExpiresAt: 0,
  hostView: null,
  projects: [],
  activeWorkspaceId: null,
  sessions: [],
  activeSessionId: null,
  snapshot: null,
  entries: new Map(), // seq -> journal entry of the active session
  historyThrough: 0,
  pendingApproval: null,
  turnView: null,
  streamingText: '',
  streamEpoch: 0,
  deltaSeq: 0,
  transport: null, // 'ws' | 'ndjson' | null
  stream: null, // { abort, sessionId } of the loop that owns the connection
  inFlight: false,
  outcomeUnknown: null, // { sessionId, requestId, operation, input, confirmed }
  fragmentPair: null,
}

const $ = id => document.getElementById(id)
const el = (tag, text, cls) => {
  const n = document.createElement(tag)
  if (text !== undefined && text !== null) n.textContent = text
  if (cls) n.className = cls
  return n
}
const sleep = (ms, signal) => new Promise(resolve => {
  const timer = setTimeout(resolve, ms)
  signal?.addEventListener('abort', () => { clearTimeout(timer); resolve() }, { once: true })
})
const isOperator = () => state.hostView?.role === 'operator'

const MODE_RANK = { plan: 0, ask: 1, acceptEdits: 2, full: 3 }
const MODE_LABEL = {
  plan: '只做计划', ask: '逐次确认', acceptEdits: '允许编辑', full: '完全访问',
}
const KIND_LABEL = {
  fileWrite: '修改文件', fileCreate: '新建文件', command: '运行命令', projectPlan: '计划契约',
  projectPlanAmend: '修订计划', networkOnce: '单次联网', networkSession: '本会话联网',
  liupei: '约定卡', taskBoard: '任务板', resourceWrite: '写入资源',
}
const REMOTE_APPROVABLE = new Set(['fileWrite', 'fileCreate', 'command', 'projectPlan', 'projectPlanAmend', 'networkOnce'])
const ERROR_TEXT = {
  REMOTE_ROLE_FORBIDDEN: '本设备是查看设备，不能发送指令或审批。',
  REMOTE_CAPABILITY_FORBIDDEN: '这项操作不允许从本设备执行，请回到主机处理。',
  REMOTE_SANDBOX_RELAX_FORBIDDEN: '放宽沙箱只能由上限为「完全访问」的设备批准。',
  REMOTE_CONFIRMATION_REQUIRED: '缺少确认信息，未执行。',
  REMOTE_EXECUTOR_RESTRICTED: '这个会话由主机上的外部执行者负责，远程只能查看。',
  REMOTE_CONTENT_FORBIDDEN: '这项内容不对远程设备开放。',
  REMOTE_WORKSPACE_FORBIDDEN: '本设备没有这个项目的访问权限。',
  REMOTE_ACCESS_DISABLED: '主机已关闭远程访问。',
  STALE: '会话内容已经变化，请重试。',
  STALE_DECISION: '该待审项已经变化或已被处理。',
  CONFLICT: '会话内容已经变化，请重试。',
  BUSY: '上一回合还在进行。',
  MODEL: '主机没有可用的模型，请先在主机上设置。',
  READ_ONLY: '这个会话是只读的。',
  OFFLINE: '主机当前无法连接。',
  UNAVAILABLE: '主机暂时无法处理，请稍后重试。',
  PAIR_UNAVAILABLE: '配对码无效、已过期或已被使用，请在主机上重新生成。',
}
const explain = err => ERROR_TEXT[err?.code] || (err?.code ? `请求未完成（${err.code}）。` : err?.message || String(err))

function setPhase(phase) {
  state.phase = phase
  $('app').dataset.state = phase
}

function showNotice(text) {
  const n = $('statusNotice')
  n.textContent = text || ''
  n.hidden = !text
}

function showGate(title, desc, { alertText = '', showPairForm = false, showActions = false } = {}) {
  $('gateView').hidden = false
  showNotice('')
  $('workbenchView').hidden = true
  $('gateHeading').textContent = title
  $('gateDesc').textContent = desc
  const alertEl = $('gateAlert')
  alertEl.textContent = alertText
  alertEl.hidden = !alertText
  $('pairForm').hidden = !showPairForm
  $('gateActions').hidden = !showActions
  $('forgetHostBtn').hidden = Boolean(bridgeHostId)
  $('logoutBtn').hidden = true
}

function showWorkbench() {
  $('gateView').hidden = true
  $('workbenchView').hidden = false
  $('logoutBtn').hidden = false
}

function confirmModal(title, body) {
  const dlg = $('confirmDialog')
  $('confirmTitle').textContent = title
  $('confirmBody').textContent = body
  return new Promise(resolve => {
    const cleanup = ans => {
      $('confirmOkBtn').onclick = null
      $('confirmCancelBtn').onclick = null
      dlg.oncancel = null
      if (dlg.open) dlg.close()
      resolve(ans)
    }
    $('confirmOkBtn').onclick = () => cleanup(true)
    $('confirmCancelBtn').onclick = () => cleanup(false)
    dlg.oncancel = () => cleanup(false)
    dlg.showModal()
  })
}

const REQUEST_TIMEOUT = 20_000

/** Where a /remote/v1 call goes, and which credential it carries. */
function target(path, method) {
  if (!bridgeHostId) return { url: path, method }
  const base = `/api/remote-bridge/hosts/${encodeURIComponent(bridgeHostId)}`
  if (path === '/remote/v1/host') return { url: `${base}/connect`, method: 'POST', body: {} }
  return { url: base + path.replace('/remote/v1/workbench', '').replace('/remote/v1', ''), method }
}

function credentials() {
  return bridgeHostId
    ? { Authorization: `Bearer ${localSession}`, 'X-Longe-Client': 'ui' }
    : { Authorization: `Bearer ${state.sessionToken}` }
}

function failure(status, data) {
  const code = data?.code || `HTTP_${status}`
  const err = new Error(data?.detail || code)
  err.code = code
  err.status = status
  return err
}

async function apiJson(path, { method = 'GET', body = null, auth = false } = {}) {
  for (let attempt = 0; ; attempt++) {
    if (auth && !bridgeHostId) await ensureFreshToken(attempt > 0)
    const to = target(path, method)
    const payload = body ?? to.body ?? null
    const headers = auth ? credentials() : {}
    if (payload !== null) headers['Content-Type'] = 'application/json'
    const res = await fetch(to.url, {
      method: to.method,
      headers,
      body: payload !== null ? JSON.stringify(payload) : undefined,
      credentials: 'omit',
      cache: 'no-store',
      redirect: 'error',
      signal: AbortSignal.timeout(REQUEST_TIMEOUT),
    })
    const text = await res.text()
    let data = null
    try { data = text ? JSON.parse(text) : null } catch { /* reported below */ }
    if (res.ok) return data
    const err = failure(res.status, data)
    // The host turned the call away before running it, so signing in again and repeating it is safe.
    if (auth && !bridgeHostId && err.code === 'REMOTE_SESSION_STALE' && attempt === 0) continue
    if (auth && blocked(err)) { /* the gate explains it */ }
    throw err
  }
}

const query = (operation, input) => apiJson('/remote/v1/workbench/query', {
  method: 'POST', auth: true, body: { operation, input },
})

/** Ends the workbench when this device may no longer use the host. Returns whether it did. */
function blocked(err) {
  const gates = {
    REMOTE_DEVICE_REVOKED: ['revoked', '本设备已被主机吊销', '该配对凭证已永久失效。如需继续使用，请在主机端重新生成配对码并重新配对。'],
    REMOTE_ACCESS_DISABLED: ['offline', '主机已关闭远程访问', '请在主机上重新开启远程守护后再连接。'],
    HOST_IDENTITY_MISMATCH: ['identity_mismatch', '主机身份不匹配（已阻断）', '远端主机的长期身份公钥与此前配对记录不一致。为防止主机掉包，未发送设备签名或工作台数据。'],
    UNAUTHORIZED: bridgeHostId && ['offline', '本机连接已结束', '请从 Longe 设置中的远程主机列表重新打开。'],
  }
  const gate = gates[err?.code]
  if (!gate) return false
  stopStream()
  state.sessionToken = null
  setPhase(gate[0])
  showGate(gate[1], gate[2], { alertText: err.code, showActions: true })
  return true
}

async function performPairing({ codeRaw, hfpRaw, deviceName }) {
  if (state.inFlight) return
  state.inFlight = true
  setPhase('pairing')
  $('pairSubmitBtn').disabled = true
  try {
    const hfp = hfpRaw.trim().toLowerCase()
    if (!/^[0-9a-f]{64}$/.test(hfp)) {
      throw new Error('主机指纹 hfp 必须为 64 位小写十六进制 SHA-256。')
    }
    const codeBytes = decodePairingCode(codeRaw)
    const tlsBinding = `origin:${state.origin}`

    // Ephemeral P-256 ECDH for pairing handshake
    const ecdhPair = await crypto.subtle.generateKey(
      { name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits'],
    )
    const epkC = new Uint8Array(await crypto.subtle.exportKey('raw', ecdhPair.publicKey))
    const nC = crypto.getRandomValues(new Uint8Array(32))
    const helloKey = await hkdfSha256(codeBytes, PAIR_HELLO_SALT, new Uint8Array(0), 32)
    const helloInput = encodeCanonical([
      textEncoder.encode('longe-daemon/v1/pair-hello'),
      epkC,
      nC,
      textEncoder.encode(hfp),
      textEncoder.encode(tlsBinding),
    ])
    const helloMac = await hmacSha256(helloKey, helloInput)

    const hello = await apiJson('/remote/v1/pair/hello', {
      method: 'POST',
      body: { epkC: toBase64(epkC), nc: toBase64(nC), helloMac: toBase64(helloMac) },
    })

    // CRITICAL: Verify hostPub SPKI sha256 === hfp, confirmH, and hostSig BEFORE generating/sending device key!
    const hostPubBytes = fromBase64(hello.hostPub)
    const actualHfp = toHex(await sha256Bytes(hostPubBytes))
    if (actualHfp !== hfp) {
      throw Object.assign(new Error('远端主机公钥指纹与配对信息不匹配，已阻断连接。'), { code: 'HOST_IDENTITY_MISMATCH' })
    }

    const epkH = fromBase64(hello.epkH)
    const nH = fromBase64(hello.nh)
    const hostPeerKey = await crypto.subtle.importKey(
      'raw', epkH, { name: 'ECDH', namedCurve: 'P-256' }, false, [],
    )
    const shared = new Uint8Array(await crypto.subtle.deriveBits(
      { name: 'ECDH', public: hostPeerKey }, ecdhPair.privateKey, 256,
    ))
    const transcriptHash = await sha256Bytes(encodeCanonical([
      textEncoder.encode('longe-daemon/v1/pair-transcript'),
      textEncoder.encode(hello.hostId),
      textEncoder.encode(hfp),
      textEncoder.encode(hello.tlsMode),
      textEncoder.encode(tlsBinding),
      epkC,
      nC,
      epkH,
      nH,
    ]))

    const ikm = concatBytes(shared, codeBytes)
    const confirmHKey = await hkdfSha256(ikm, PAIR_HANDSHAKE_SALT, encodeCanonical([textEncoder.encode('confirm_h'), transcriptHash]), 32)
    const confirmCKey = await hkdfSha256(ikm, PAIR_HANDSHAKE_SALT, encodeCanonical([textEncoder.encode('confirm_c'), transcriptHash]), 32)
    const aeadKey = await hkdfSha256(ikm, PAIR_HANDSHAKE_SALT, encodeCanonical([textEncoder.encode('aead'), transcriptHash]), 32)
    const expectedConfirmH = await hmacSha256(confirmHKey, transcriptHash)
    if (!constantTimeEquals(expectedConfirmH, fromBase64(hello.confirmH))) {
      throw Object.assign(new Error('远端配对确认标签校验失败。'), { code: 'HOST_IDENTITY_MISMATCH' })
    }
    const hostSigInput = encodeCanonical([textEncoder.encode('longe-daemon-pair-hello/v1'), transcriptHash])
    const hostSigOk = await verifyEcdsaP256(hello.hostPub, hostSigInput, hello.hostSig)
    if (!hostSigOk) {
      throw Object.assign(new Error('远端主机身份签名校验失败。'), { code: 'HOST_IDENTITY_MISMATCH' })
    }

    // Generate long-term NON-EXTRACTABLE device key (extractable: false) for IndexedDB storage!
    const deviceKeyPair = await crypto.subtle.generateKey(
      { name: 'ECDSA', namedCurve: 'P-256' },
      false,
      ['sign', 'verify'],
    )
    const devicePubSpki = new Uint8Array(await crypto.subtle.exportKey('spki', deviceKeyPair.publicKey))
    const popInput = encodeCanonical([
      textEncoder.encode('longe-daemon-pop/v1'),
      textEncoder.encode(hello.hostId),
      textEncoder.encode(hfp),
      transcriptHash,
    ])
    const popSig = new Uint8Array(await crypto.subtle.sign(
      { name: 'ECDSA', hash: 'SHA-256' }, deviceKeyPair.privateKey, popInput,
    ))

    const envelopeBytes = textEncoder.encode(JSON.stringify({
      deviceName: deviceName || '浏览器工作台',
      devicePubSpkiBase64: toBase64(devicePubSpki),
      popSig: toBase64(popSig),
    }))
    const confirmC = await hmacSha256(confirmCKey, transcriptHash)
    const { nonce, ciphertext } = await aesGcmEncrypt(aeadKey, envelopeBytes, transcriptHash)
    const finishBody = {
      confirmC: toBase64(confirmC),
      nonce: toBase64(nonce),
      ciphertext: toBase64(ciphertext),
    }

    let fin = await apiJson('/remote/v1/pair/finish', { method: 'POST', body: finishBody })
    if (fin.status === 'awaitingConfirm') {
      setPhase('awaiting_confirm')
      showGate('等待主机端确认', '请在主机本机界面或终端确认本次配对请求…')
      for (let i = 0; i < 400 && fin.status === 'awaitingConfirm'; i++) {
        await new Promise(r => setTimeout(r, 1500))
        fin = await apiJson('/remote/v1/pair/finish', { method: 'POST', body: finishBody })
      }
    }
    if (fin.status !== 'completed' || !fin.deviceId) {
      throw new Error('配对未完成，请重试或重新生成配对码。')
    }

    const record = {
      origin: state.origin,
      hostId: hello.hostId,
      hostPub: hello.hostPub,
      hfp,
      tlsMode: fin.tlsMode || hello.tlsMode,
      deviceId: fin.deviceId,
      deviceName: deviceName || '浏览器工作台',
      role: fin.role || 'viewer',
      maxMode: fin.maxMode || 'ask',
      sessionGen: fin.sessionGen || 1,
      privateKey: deviceKeyPair.privateKey, // extractable: false CryptoKey!
      publicKey: deviceKeyPair.publicKey,
      pairedAt: new Date().toISOString(),
    }
    await saveStoredHost(record)
    state.hostRecord = record
    await authenticateAndBoot()
  } catch (err) {
    if (err.code === 'HOST_IDENTITY_MISMATCH') {
      setPhase('identity_mismatch')
      showGate('主机身份校验失败', '远端主机公钥指纹或签名与配对信息不符，已立即阻断连接且未发送设备凭据。', {
        alertText: err.message,
        showPairForm: true,
      })
    } else {
      setPhase('unpaired')
      showGate('配对失败', '请核对一次性配对码与主机指纹后重试。', {
        alertText: explain(err),
        showPairForm: true,
      })
    }
  } finally {
    state.inFlight = false
    $('pairSubmitBtn').disabled = false
  }
}

async function authenticateOnce() {
  const rec = state.hostRecord
  if (!rec) throw new Error('未找到配对记录。')
  const tlsBinding = `origin:${state.origin}`
  const ch = await apiJson('/remote/v1/auth/challenge', {
    method: 'POST',
    body: { deviceId: rec.deviceId },
  })

  // CRITICAL: Verify hostId, tlsMode, and hostSig BEFORE invoking non-extractable device privateKey!
  const hostTranscript = encodeCanonicalUtf8(
    'longe-daemon-host-auth/v1',
    ch.hostId,
    rec.deviceId,
    String(ch.sessionGen),
    ch.challengeId,
    ch.challengeNonce,
    tlsBinding,
  )
  const hostSigOk = ch.hostId === rec.hostId &&
    ch.tlsMode === rec.tlsMode &&
    await verifyEcdsaP256(rec.hostPub, hostTranscript, ch.hostSig)
  if (!hostSigOk) {
    throw Object.assign(new Error('主机身份签名校验失败（疑似主机被替换或已重装），已硬阻断连接。'), {
      code: 'HOST_IDENTITY_MISMATCH',
    })
  }

  const clientNonce = toBase64(crypto.getRandomValues(new Uint8Array(24)))
  const devTranscript = encodeCanonicalUtf8(
    'longe-daemon-device-auth/v1',
    ch.hostId,
    rec.deviceId,
    String(ch.sessionGen),
    ch.challengeId,
    ch.challengeNonce,
    clientNonce,
    tlsBinding,
  )
  const devSig = new Uint8Array(await crypto.subtle.sign(
    { name: 'ECDSA', hash: 'SHA-256' }, rec.privateKey, devTranscript,
  ))

  const verified = await apiJson('/remote/v1/auth/verify', {
    method: 'POST',
    body: {
      challengeId: ch.challengeId,
      deviceId: rec.deviceId,
      sessionGen: ch.sessionGen,
      clientNonce,
      deviceSig: toBase64(devSig),
    },
  })

  // MEMORY ONLY! Never store sessionToken in localStorage / sessionStorage / cookie / IndexedDB.
  state.sessionToken = verified.sessionToken
  state.tokenExpiresAt = Date.parse(verified.expiresAtUtc) || (Date.now() + 14 * 60 * 1000)
  return verified
}

async function ensureFreshToken(force = false) {
  if (!force && state.sessionToken && Date.now() < state.tokenExpiresAt - 30_000) return
  await authenticateOnce()
}

async function authenticateAndBoot() {
  setPhase('authenticating')
  showNotice('')
  showGate('正在验证主机身份…', bridgeHostId
    ? '正在由本机 Longe 核验远程主机身份…'
    : '正在通过 P-256 挑战-应答核验主机长期身份与本设备凭据…')
  try {
    if (!bridgeHostId) await authenticateOnce()
    const [hostView, projReply] = await Promise.all([
      apiJson('/remote/v1/host', { auth: true }),
      apiJson('/remote/v1/projects', { auth: true }),
    ])
    state.hostView = hostView
    state.projects = projReply?.projects || []
    setPhase('ready')
    showWorkbench()
    renderHostChrome()
    renderProjects()
    const first = state.projects.find(p => p.workspaceId === state.activeWorkspaceId) || state.projects[0]
    if (first) await selectProject(first.workspaceId, state.activeSessionId)
  } catch (err) {
    state.sessionToken = null
    if (blocked(err) || state.phase === 'ready') {
      if (state.phase === 'ready') showNotice(explain(err))
      return
    }
    setPhase('offline')
    showGate('无法连接远程主机', '请确认主机守护进程正在运行且网络可达。', {
      alertText: explain(err),
      showActions: true,
    })
  }
}

function renderHostChrome() {
  const hv = state.hostView
  if (!hv) return
  $('hostTitle').textContent = hv.hostName || state.origin
  $('sideHfp').textContent = (hv.hfp || '').slice(0, 16) + '…'
  $('sideGen').textContent = `代次 ${hv.sessionGen}`
  $('forgetPairedBtn').hidden = Boolean(bridgeHostId)

  const roleBadge = $('roleBadge')
  roleBadge.textContent = isOperator() ? `操作者 · 上限 ${MODE_LABEL[hv.maxMode] || hv.maxMode}` : '仅查看'
  roleBadge.className = 'rwPill' + (isOperator() ? '' : ' subtle')
  roleBadge.hidden = false

  const untrusted = !bridgeHostId && hv.tlsMode === 'untrusted'
  $('untrustedBanner').hidden = !untrusted
  if (untrusted) $('untrustedHfp').textContent = `hfp=${hv.hfp}`

  $('newSessionBtn').hidden = !isOperator()
  const capRank = MODE_RANK[hv.maxMode] ?? 1
  for (const opt of $('accessModeSelect').options) opt.disabled = (MODE_RANK[opt.value] ?? 1) > capRank
}

function listItem(label, meta, selected, onClick) {
  const btn = el('button', null, 'rwListItem')
  btn.type = 'button'
  btn.setAttribute('role', 'option')
  btn.setAttribute('aria-selected', String(selected))
  btn.append(el('span', label))
  if (meta) btn.append(el('span', meta, 'rwMuted'))
  btn.onclick = () => guarded(onClick)
  return btn
}

/** A click that fails says so instead of disappearing into the console. */
async function guarded(action) {
  try {
    return await action()
  } catch (err) {
    if (state.phase === 'ready') showNotice(explain(err))
    return undefined
  }
}

function renderProjects() {
  const box = $('projectList')
  box.replaceChildren(...state.projects.map(p => listItem(
    p.name || p.workspaceId, String(p.status).toLowerCase() === 'present' ? '就绪' : '目录不可用',
    p.workspaceId === state.activeWorkspaceId, () => selectProject(p.workspaceId))))
  if (!state.projects.length) box.append(el('p', '主机暂无向本设备开放的已授权项目。', 'rwMuted'))
}

async function loadSessions() {
  const reply = await query('list', {})
  state.sessions = (reply?.sessions || []).filter(s =>
    !s.archived && (s.workspace === state.activeWorkspaceId || s.parentWorkspace === state.activeWorkspaceId))
  renderSessions()
}

async function selectProject(workspaceId, preferSession = null) {
  state.activeWorkspaceId = workspaceId
  renderProjects()
  await loadSessions()
  const next = state.sessions.find(s => s.session === preferSession) || state.sessions[0]
  if (next) await selectSession(next.session)
  else {
    stopStream()
    clearSession(null)
    renderSession()
  }
}

function renderSessions() {
  const box = $('sessionList')
  box.replaceChildren(...state.sessions.map(s => listItem(
    s.title || `会话 ${s.session.slice(0, 8)}`, s.pending ? '等待处理' : s.busy ? '进行中' : '',
    s.session === state.activeSessionId, async () => {
      $('sidebar').classList.remove('open')
      $('toggleSidebarBtn').setAttribute('aria-expanded', 'false')
      await selectSession(s.session)
    })))
  if (!state.sessions.length) box.append(el('p', '该项目下暂无可见会话。', 'rwMuted'))
}

function clearSession(sessionId) {
  state.activeSessionId = sessionId
  state.snapshot = null
  state.entries = new Map()
  state.historyThrough = 0
  state.pendingApproval = null
  state.turnView = null
  state.streamingText = ''
  state.streamEpoch = 0
  state.deltaSeq = 0
}

async function selectSession(sessionId) {
  stopStream()
  clearSession(sessionId)
  renderSessions()
  await refreshActiveSession()
  if (state.activeSessionId === sessionId) startStream(sessionId)
}

let refreshing = null
let refreshAgain = false

/** Bursts of events ask for one more read when the current one ends, not for one read each. */
function refreshActiveSession() {
  if (refreshing) {
    refreshAgain = true
    return refreshing
  }
  refreshing = (async () => {
    try {
      do {
        refreshAgain = false
        await readSession()
      } while (refreshAgain)
    } finally {
      refreshing = null
    }
  })()
  return refreshing
}

async function readSession() {
  const sessionId = state.activeSessionId
  if (!sessionId) return
  const reply = await apiJson(`/remote/v1/workbench/pending?sessionId=${encodeURIComponent(sessionId)}`, { auth: true })
  let snap
  // History comes in pages. Each read continues where the last one ended.
  while (true) {
    snap = await query('snapshot', { session: sessionId, after: state.historyThrough })
    if (state.activeSessionId !== sessionId) { refreshAgain = Boolean(state.activeSessionId); return }
    for (const entry of snap.history || []) state.entries.set(entry.seq, entry)
    const before = state.historyThrough
    state.historyThrough = Math.max(before, Number(snap.through || 0))
    if (state.historyThrough >= snap.seq || state.historyThrough === before) break
  }
  state.snapshot = snap
  state.pendingApproval = reply?.pending || null
  state.turnView = reply?.turn || null
  if (!snap.busy) state.streamingText = ''
  renderSession()
}

function renderSession() {
  renderSessionHeader()
  renderApprovalCard()
  renderAskCard()
  renderTranscript()
}

function renderSessionHeader() {
  const snap = state.snapshot
  const canWrite = Boolean(snap && isOperator() && !snap.readOnly && !snap.archived)
  $('composer').hidden = !canWrite
  $('accessModeWrap').hidden = !canWrite
  $('stopTurnBtn').hidden = !(snap?.busy && snap.task && isOperator())
  $('steerBtn').hidden = !(canWrite && snap.busy)
  $('sendBtn').hidden = !(canWrite && !snap.busy)
  if (!snap) {
    $('sessionTitle').textContent = '请选择或新建会话'
    $('sessionMeta').textContent = ''
    $('modeBadge').hidden = true
    $('fullBanner').hidden = true
    $('clampBanner').hidden = true
    return
  }
  $('sessionTitle').textContent = snap.title || `会话 ${snap.session.slice(0, 8)}`
  const stored = state.turnView?.storedMode || snap.access || 'ask'
  const eff = state.turnView?.effectiveAccessMode || stored
  $('sessionMeta').textContent = [
    snap.label || snap.model, `会话档位 ${MODE_LABEL[stored] || stored}`,
    snap.busy ? (snap.pending ? '等待处理' : '进行中') : snap.readOnly ? '只读' : '空闲',
  ].filter(Boolean).join(' · ')
  const modeBadge = $('modeBadge')
  modeBadge.textContent = `有效档位：${MODE_LABEL[eff] || eff}`
  modeBadge.className = 'rwPill' + (eff === 'full' ? ' danger' : '')
  modeBadge.hidden = false
  $('fullBanner').hidden = eff !== 'full'
  $('clampBanner').hidden = !state.turnView?.clampReason
  if (state.turnView?.clampReason) {
    $('clampText').textContent = `本回合由远程设备${state.turnView.sourceDeviceName ? `「${state.turnView.sourceDeviceName}」` : ''}介入，按设备上限以「${MODE_LABEL[eff] || eff}」执行。`
  }
  if (document.activeElement !== $('accessModeSelect')) $('accessModeSelect').value = stored
  $('composerHint').textContent = snap.busy ? '回合进行中，可以插话。' : ''
}

function field(label, value, mono = false) {
  const row = el('div', null, 'rwApprovalField')
  row.append(el('span', label, 'rwMuted'), el('span', value, mono ? 'rwMono' : ''))
  return row
}

function listField(label, values) {
  return values?.length ? [field(label, values.join('\n'), true)] : []
}

function textBlock(label, text) {
  const box = el('details', null, 'rwDiff')
  box.open = true
  box.append(el('summary', label), el('pre', text === '' ? '（空）' : text, 'rwMono'))
  return box
}

function planFields(draft) {
  return [
    field('目标', draft.goal),
    ...listField('完成标准', draft.criteria),
    ...listField('计划改动的文件', draft.plannedFiles),
    ...listField('验证命令', draft.verifyCommands),
    ...listField('不在范围内', draft.outOfScope),
  ]
}

function renderApprovalCard() {
  const host = $('approvalHost')
  const p = state.pendingApproval
  // Keep the card the reader is in the middle of when nothing about it changed.
  const key = p ? `${p.decisionId}:${p.expectedSeq}:${p.payloadSha256}` : ''
  if (host.dataset.key === key) return
  host.dataset.key = key
  host.replaceChildren()
  host.hidden = !p
  if (!p) return

  const card = el('div', null, 'rwApprovalCard')
  card.append(el('h3', `待审批：${KIND_LABEL[p.kind] || p.kind}`), el('p', p.summary))
  if (p.targetPath) card.append(field('文件', p.targetPath, true))
  if (p.command) card.append(field('命令', p.command, true))
  if (p.workdir) card.append(field('工作目录', p.workdir, true))
  if (p.networkTarget) card.append(field('联网目标', p.networkTarget, true))
  if (p.continueInBackground) card.append(field('运行方式', '批准后转到后台继续运行'))
  if (p.escalationReason) card.append(field('请求放宽沙箱', p.escalationReason))
  const plan = state.snapshot?.pendingProjectPlan || state.snapshot?.pendingProjectPlanAmend
  if (plan?.draft && p.planDigest) card.append(...planFields(plan.draft))
  if (typeof p.before === 'string' && p.kind === 'fileWrite') card.append(textBlock('改动前', p.before))
  if (typeof p.after === 'string') card.append(textBlock(p.kind === 'fileCreate' ? '新文件内容' : '改动后', p.after))
  card.append(el('div', `摘要 ${p.payloadSha256.slice(0, 16)}… · 序号 ${p.expectedSeq}`, 'rwApprovalHash'))

  const cap = MODE_RANK[state.hostView?.maxMode] ?? 1
  const localOnly = p.contentTruncated ? '改动太长，这里只显示开头，请回到主机批准。'
    : !REMOTE_APPROVABLE.has(p.kind) ? '这类请求只能在主机上批准。'
      : (p.sandboxRelax || p.continueInBackground) && cap < MODE_RANK.full ? '这项请求超出本设备的权限上限，请回到主机批准。' : ''
  if (!isOperator()) card.append(el('p', '本设备仅可查看，请在主机或操作设备上处理。', 'rwMuted'))
  else {
    if (localOnly) card.append(el('p', localOnly, 'rwMuted'))
    const actions = el('div', null, 'rwFormActions')
    let mode = null
    if (p.kind === 'projectPlan' && !localOnly) {
      const wrap = el('label', null, 'rwModeWrap')
      mode = el('select')
      for (const m of ['ask', 'acceptEdits', 'full'].filter(m => MODE_RANK[m] <= cap)) {
        const opt = el('option', MODE_LABEL[m])
        opt.value = m
        mode.append(opt)
      }
      wrap.append(el('span', '按此档位执行'), mode)
      actions.append(wrap)
    }
    const reject = el('button', '拒绝', 'rwBtn secondary')
    reject.type = 'button'
    reject.onclick = () => submitApproval(p, false)
    actions.append(reject)
    if (!localOnly) {
      const approve = el('button', '批准', 'rwBtn primary')
      approve.type = 'button'
      approve.onclick = () => submitApproval(p, true, mode?.value)
      actions.append(approve)
    }
    card.append(actions)
  }
  host.append(card)
}

async function submitApproval(pending, approve, mode) {
  if (state.inFlight) return
  const risky = approve && (pending.sandboxRelax || mode === 'full' || mode === 'acceptEdits')
  if (risky && !await confirmModal(
    pending.sandboxRelax ? '批准放宽沙箱？' : `按「${MODE_LABEL[mode]}」执行计划？`,
    pending.sandboxRelax ? `该操作将在沙箱限制之外执行：${pending.command || pending.summary}`
      : '执行期间，该档位覆盖的改动不再逐次询问。')) return
  state.inFlight = true
  try {
    await apiJson('/remote/v1/workbench/approve', {
      method: 'POST',
      auth: true,
      body: {
        requestId: createHex32(),
        sessionId: pending.sessionId,
        taskId: pending.taskId,
        decisionId: pending.decisionId,
        expectedKind: pending.kind,
        expectedSeq: pending.expectedSeq,
        payloadSha256: pending.payloadSha256,
        approve,
        confirmed: Boolean(risky),
        ...(mode ? { mode } : {}),
      },
    })
    showNotice(approve ? '已批准。' : '已拒绝。')
  } catch (err) {
    if (state.phase !== 'ready') return
    // A repeat of the same decision is answered with what was decided, so the reader may simply press again.
    showNotice(err.status ? explain(err) : '没有收到主机的答复。卡片若还在，可以再按一次，不会重复执行。')
  } finally {
    state.inFlight = false
  }
  await guarded(refreshActiveSession)
}

function renderAskCard() {
  const host = $('askHost')
  const ask = state.snapshot?.ask
  const key = ask?.decision || ''
  if (host.dataset.key === key) return
  host.dataset.key = key
  host.replaceChildren()
  host.hidden = !ask
  if (!ask) return
  const form = el('form', null, 'rwApprovalCard')
  form.append(el('h3', '需要你回答'))
  if (ask.lead) form.append(el('p', ask.lead))
  const readers = ask.questions.map((q, qi) => {
    const set = el('fieldset', null, 'rwAsk')
    set.append(el('legend', q.question))
    const boxes = (q.options || []).map(o => {
      const line = el('label')
      const input = el('input')
      input.type = q.multiple ? 'checkbox' : 'radio'
      input.name = `q${qi}`
      line.append(input, el('span', o.detail ? `${o.label}：${o.detail}` : o.label))
      set.append(line)
      return input
    })
    const text = el('input')
    text.type = 'text'
    text.placeholder = boxes.length ? '或补充说明' : '你的回答'
    text.setAttribute('aria-label', `${q.question} ${text.placeholder}`)
    set.append(text)
    form.append(set)
    return () => ({
      choices: boxes.flatMap((b, i) => b.checked ? [i] : []),
      ...(text.value.trim() ? { text: text.value.trim() } : {}),
    })
  })
  if (isOperator()) {
    const actions = el('div', null, 'rwFormActions')
    const send = el('button', '提交回答', 'rwBtn primary')
    actions.append(send)
    form.append(actions)
  }
  form.onsubmit = ev => {
    ev.preventDefault()
    const answers = readers.map(read => read())
    if (answers.some(a => !a.choices.length && !a.text)) return showNotice('请先回答每一个问题。')
    submitCommand('answer', { session: state.activeSessionId, task: state.snapshot.task, decision: ask.decision, answers })
  }
  host.append(form)
}

const USER_KINDS = new Set(['accepted', 'steerAccepted', 'answered'])
const QUIET_KINDS = new Set(['draft', 'read', 'unread', 'created', 'running', 'runtimeContext', 'title', 'route', 'agent', 'project', 'steerDelivered', 'omitted', 'erased'])

function message(cls, who, text) {
  const div = el('article', null, `rwMsg ${cls}`)
  const head = el('div', null, 'rwMsgHead')
  head.append(el('span', who))
  div.append(head, el('div', text, 'rwMsgBody'))
  return div
}

const rendered = new Map() // seq -> node, so an open tool result stays open while new ones arrive
let renderedSession = null
let liveNode = null

function renderTranscript() {
  const box = $('transcript')
  const atEnd = box.scrollHeight - box.scrollTop - box.clientHeight < 80
  if (renderedSession !== state.activeSessionId) {
    renderedSession = state.activeSessionId
    rendered.clear()
    liveNode = null
    box.replaceChildren()
  }
  if (!state.snapshot) {
    box.replaceChildren(el('p', '选择一个已授权项目和会话即可查看进展或发送指令。', 'rwEmpty'))
    return
  }
  box.querySelector('.rwEmpty')?.remove()
  let previous = ''
  for (const [seq, { item }] of state.entries) {
    const text = item.text || ''
    const repeated = text === previous
    previous = text
    if (rendered.has(seq)) continue
    let node = null
    // A call and its approval are two records with the same line. Messages are never folded.
    const folded = repeated && item.kind !== 'answer' && !USER_KINDS.has(item.kind)
    if (text && !folded && !QUIET_KINDS.has(item.kind)) {
      if (USER_KINDS.has(item.kind)) node = message('user', '用户', text)
      else if (item.kind === 'answer') node = message('assistant', 'Longe', text)
      else {
        // The device and decision numbers of the audit line stay in the full text.
        const first = text.split('\n', 1)[0].replace(/ \[dev-[^\]]*\]/g, '').slice(0, 120)
        if (first === text) node = el('p', text, 'rwEvent')
        else {
          node = el('details', null, 'rwEvent')
          node.append(el('summary', first), el('pre', text, 'rwMono'))
        }
      }
      box.insertBefore(node, liveNode)
    }
    rendered.set(seq, node)
  }
  if (state.streamingText) {
    if (!liveNode) {
      liveNode = message('assistant', 'Longe（输出中…）', '')
      liveNode.id = 'liveMessage'
      box.append(liveNode)
    }
    liveNode.lastChild.textContent = state.streamingText
  } else if (liveNode) {
    liveNode.remove()
    liveNode = null
  }
  if (!box.childNodes.length) box.append(el('p', '还没有消息。', 'rwEmpty'))
  if (atEnd) box.scrollTop = box.scrollHeight
}

// -----------------------------------------------------------------------------
// Live events: one loop per open session. It reconnects with its cursors until the session is left.
// -----------------------------------------------------------------------------

function setTransport(kind, label) {
  state.transport = kind
  $('transportBadge').textContent = label
  $('transportBadge').hidden = !label
}

function stopStream() {
  state.stream?.abort.abort()
  state.stream = null
  setTransport(null, '')
}

function startStream(sessionId) {
  stopStream()
  const stream = { abort: new AbortController(), sessionId }
  state.stream = stream
  runStream(stream).catch(err => { if (state.stream === stream) showNotice(explain(err)) })
}

async function runStream(stream) {
  const signal = stream.abort.signal
  let useWs = !bridgeHostId
  let wait = 500
  while (!signal.aborted) {
    const started = Date.now()
    try {
      if (useWs) {
        // Some networks drop WebSocket. The HTTPS stream carries the same frames.
        if (!await runWebSocket(stream)) useWs = false
      } else await runEvents(stream)
    } catch (err) {
      if (signal.aborted || blocked(err)) return
      if (err.code === 'REMOTE_SESSION_STALE') state.sessionToken = null
    }
    if (signal.aborted) return
    if (Date.now() - started > 10_000) wait = 500
    setTransport(null, '正在重新连接…')
    await sleep(wait, signal)
    wait = Math.min(wait * 2, 15_000)
    if (signal.aborted) return
    try {
      await refreshActiveSession()
    } catch (err) {
      if (blocked(err)) return
    }
  }
}

const subscription = sessionId => ({
  sessionId,
  afterCommittedSeq: state.historyThrough,
  lastStreamEpoch: state.streamEpoch,
  lastDeltaSeq: state.deltaSeq,
})

/** Resolves when the connection ends: true when the host had answered, false when it never opened. */
async function runWebSocket(stream) {
  const signal = stream.abort.signal
  await ensureFreshToken()
  return new Promise((resolve, reject) => {
    let opened = false
    let failed = null
    let renew = null
    const ws = new WebSocket(state.origin.replace(/^https:/, 'wss:') + '/remote/v1/stream')
    const close = () => { try { ws.close() } catch { /* already closed */ } }
    const openTimer = setTimeout(close, 4000)
    const scheduleRenewal = () => {
      renew = setTimeout(async () => {
        try {
          await ensureFreshToken(true)
          ws.send(JSON.stringify({ op: 'reauth', sessionToken: state.sessionToken }))
          scheduleRenewal()
        } catch (err) {
          failed = err
          close()
        }
      }, Math.max(5_000, state.tokenExpiresAt - Date.now() - 60_000))
    }
    signal.addEventListener('abort', close, { once: true })
    ws.onopen = () => ws.send(JSON.stringify({ op: 'hello', sessionToken: state.sessionToken }))
    ws.onmessage = ev => {
      let frame
      try { frame = JSON.parse(ev.data) } catch { return }
      if (frame.op === 'hello_ok') {
        opened = true
        clearTimeout(openTimer)
        setTransport('ws', '通道：WSS')
        ws.send(JSON.stringify({ op: 'subscribe', ...subscription(stream.sessionId) }))
        scheduleRenewal()
        return
      }
      const err = handleStreamFrame(stream, frame)
      if (err) { failed = err; close() }
    }
    ws.onclose = () => {
      clearTimeout(openTimer)
      clearTimeout(renew)
      if (failed) reject(failed)
      else resolve(opened)
    }
  })
}

async function runEvents(stream) {
  if (!bridgeHostId) await ensureFreshToken()
  const to = target('/remote/v1/events', 'POST')
  const res = await fetch(to.url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', ...credentials() },
    body: JSON.stringify({ subscriptions: [subscription(stream.sessionId)] }),
    credentials: 'omit',
    cache: 'no-store',
    signal: stream.abort.signal,
  })
  if (!res.ok) throw failure(res.status, await res.json().catch(() => null))
  setTransport('ndjson', '通道：HTTPS 流')
  const reader = res.body.getReader()
  const decoder = new TextDecoder()
  let buf = ''
  while (true) {
    const { done, value } = await reader.read()
    if (done) return
    buf += decoder.decode(value, { stream: true })
    const lines = buf.split('\n')
    buf = lines.pop()
    for (const line of lines) {
      if (!line.trim()) continue
      let frame
      try { frame = JSON.parse(line) } catch { continue }
      const err = handleStreamFrame(stream, frame)
      if (err) {
        reader.cancel().catch(() => {})
        throw err
      }
    }
  }
}

const SETTLES_TEXT = new Set(['answer', 'failed', 'stopped', 'interrupt'])

/** Applies one frame. Returns an error when the frame ends the connection. */
function handleStreamFrame(stream, frame) {
  if (!frame || state.stream !== stream) return null
  if (frame.op === 'error') {
    if (frame.code === 'FRAME_LIMIT_EXCEEDED') {
      guarded(refreshActiveSession)
      return null
    }
    return Object.assign(new Error(frame.reason || frame.code), { code: frame.code })
  }
  if (frame.op === 'notice') {
    if (frame.notice?.message) showNotice(frame.notice.message)
    return null
  }
  if (frame.sessionId !== stream.sessionId) return null
  if (frame.op === 'turn.delta') {
    const epoch = frame.streamEpoch || 0
    const seq = frame.deltaSeq || 0
    if (frame.resync && typeof frame.accumulatedText === 'string') {
      // The full text so far replaces what is shown, and later deltas continue from its position.
      state.streamEpoch = epoch
      state.deltaSeq = seq
      state.streamingText = frame.accumulatedText
    } else {
      if (epoch < state.streamEpoch) return null
      if (epoch > state.streamEpoch) {
        state.streamEpoch = epoch
        state.deltaSeq = 0
        state.streamingText = ''
      }
      if (seq <= state.deltaSeq) return null
      state.deltaSeq = seq
      state.streamingText += frame.delta || ''
    }
    renderTranscript()
    return null
  }
  if (frame.op === 'journal.event' || frame.op === 'decisionResolved') {
    guarded(async () => {
      await refreshActiveSession()
      if (SETTLES_TEXT.has(frame.kind) && state.activeSessionId === stream.sessionId) {
        state.streamingText = ''
        renderTranscript()
      }
      if (SETTLES_TEXT.has(frame.kind) || frame.kind === 'accepted') await loadSessions()
    })
  }
  return null
}

// -----------------------------------------------------------------------------
// Commands. A lost answer never turns into a new request number.
// -----------------------------------------------------------------------------

const OPERATION_LABEL = {
  submit: '发送', steer: '插话', stop: '停止', access: '切换档位', answer: '回答', void: '作废', create: '新建会话',
}

function renderOutcomeBanner() {
  const unk = state.outcomeUnknown
  $('outcomeBanner').hidden = !unk
  if (!unk) return
  $('outcomeText').textContent = `「${OPERATION_LABEL[unk.operation] || unk.operation}」没有收到主机的答复，不会自动换号重发。请先核对主机是否已受理。`
  $('reconcileBtn').hidden = !unk.input.request
  $('resendSameBtn').hidden = false
  $('voidPendingBtn').hidden = unk.operation !== 'submit'
}

/** Returns whether the host accepted the command. */
async function submitCommand(operation, input, { requestId = createHex32(), confirmed = false, onRefused = null } = {}) {
  if (state.inFlight) return false
  state.inFlight = true
  try {
    await apiJson('/remote/v1/workbench/command', {
      method: 'POST', auth: true, body: { operation, input, requestId, confirmed },
    })
    state.outcomeUnknown = null
  } catch (err) {
    if (state.phase !== 'ready') return false
    if (!err.status) state.outcomeUnknown = { sessionId: input.session, requestId, operation, input, confirmed }
    else {
      if (state.outcomeUnknown?.requestId === requestId) state.outcomeUnknown = null
      if (!onRefused?.(err)) showNotice(explain(err))
    }
    return false
  } finally {
    state.inFlight = false
    renderOutcomeBanner()
  }
  await guarded(refreshActiveSession)
  return true
}

async function reconcileOutcomeUnknown() {
  const unk = state.outcomeUnknown
  if (!unk?.input.request) return
  const res = await query('lookup', { session: unk.sessionId, request: unk.input.request })
  if (res?.state && res.state !== 'missing') {
    state.outcomeUnknown = null
    renderOutcomeBanner()
    if ($('promptInput').value.trim() === unk.input.text) $('promptInput').value = ''
    showNotice(res.state === 'void' ? '主机已作废该请求。' : '主机已受理原请求。')
    await refreshActiveSession()
  } else showNotice('主机没有这条请求的记录。可以沿用原号重发，或作废它。')
}

/** Saves the text as the session draft, then sends it. The box keeps the text until the host has accepted it. */
async function sendPrompt(steer) {
  const text = $('promptInput').value.trim()
  const sessionId = state.activeSessionId
  if (!text || !sessionId || state.inFlight) return
  if (state.outcomeUnknown) return showNotice('请先处理上一条没有答复的请求。')
  $('sendBtn').disabled = $('steerBtn').disabled = true
  try {
    let ok = false
    // The host also records things of its own, such as the end of the last turn. It refuses a message written
    // against the older state without running it, so the message is sent again against the newer one.
    for (let attempt = 0; attempt < 3 && !ok; attempt++) {
      let moved = false
      const onRefused = err => {
        moved = attempt < 2 && (err.code === 'STALE' || err.code === 'CONFLICT')
        return moved
      }
      await refreshActiveSession()
      if (state.activeSessionId !== sessionId) return
      try {
        await apiJson('/remote/v1/workbench/command', {
          method: 'POST', auth: true,
          body: { operation: 'draft', input: { session: sessionId, version: state.snapshot.draftVersion, text } },
        })
      } catch (err) {
        if (!onRefused(err)) throw err
        continue
      }
      await refreshActiveSession()
      if (state.activeSessionId !== sessionId) return
      const snap = state.snapshot
      const requestId = createHex32()
      const common = { session: sessionId, request: requestId, draftVersion: snap.draftVersion, revision: snap.revision, text }
      ok = steer
        ? await submitCommand('steer', { ...common, task: snap.task }, { requestId, onRefused })
        : await submitCommand('submit', { ...common, expected: snap.seq, model: snap.model }, { requestId, onRefused })
      if (!moved) break
    }
    if (ok && $('promptInput').value.trim() === text) $('promptInput').value = ''
  } finally {
    $('sendBtn').disabled = $('steerBtn').disabled = false
  }
}

function wireEvents() {
  $('themeBtn').onclick = () => {
    const dark = document.documentElement.dataset.theme === 'dark'
    document.documentElement.dataset.theme = dark ? 'light' : 'dark'
    $('themeBtn').textContent = dark ? '深色' : '浅色'
  }

  $('toggleSidebarBtn').onclick = () => {
    const open = $('sidebar').classList.toggle('open')
    $('toggleSidebarBtn').setAttribute('aria-expanded', String(open))
  }

  $('pairForm').onsubmit = async ev => {
    ev.preventDefault()
    await performPairing({
      codeRaw: $('pairCodeInput').value,
      hfpRaw: $('hfpInput').value,
      deviceName: $('deviceNameInput').value.trim(),
    })
  }

  $('retryAuthBtn').onclick = () => authenticateAndBoot()

  const forget = () => guarded(async () => {
    const ok = await confirmModal('清除本机配对密钥？', '清除后本浏览器保存的不可导出设备私钥将删除，下次连接需要重新配对。')
    if (!ok) return
    stopStream()
    state.sessionToken = null
    state.hostRecord = null
    await deleteStoredHost(state.origin)
    setPhase('unpaired')
    showGate('重新配对远程主机', '请输入主机端新生成的一次性配对码与主机指纹 (hfp)。', { showPairForm: true })
  })
  $('forgetHostBtn').onclick = forget
  $('forgetPairedBtn').onclick = forget

  $('logoutBtn').onclick = async () => {
    stopStream()
    if (!bridgeHostId && state.sessionToken) {
      await apiJson('/remote/v1/auth/logout', { method: 'POST', auth: true, body: {} }).catch(() => {})
    }
    state.sessionToken = null
    setPhase('offline')
    showGate('已断开当前连接会话', '配对密钥仍安全保留，随时可免重配重新连接。', { showActions: true })
  }

  $('refreshBtn').onclick = () => guarded(async () => {
    const projReply = await apiJson('/remote/v1/projects', { auth: true })
    state.projects = projReply?.projects || []
    renderProjects()
    if (state.activeWorkspaceId) await selectProject(state.activeWorkspaceId, state.activeSessionId)
  })

  $('newSessionBtn').onclick = () => guarded(async () => {
    if (!state.activeWorkspaceId) return
    const sid = createHex32()
    await apiJson('/remote/v1/workbench/command', {
      method: 'POST', auth: true,
      body: { operation: 'create', input: { session: sid, workspaceId: state.activeWorkspaceId }, requestId: createHex32() },
    })
    await selectProject(state.activeWorkspaceId, sid)
  })

  $('accessModeSelect').onchange = ev => guarded(async () => {
    const mode = ev.target.value
    ev.target.blur()
    if (!state.snapshot) return
    const widening = mode === 'acceptEdits' || mode === 'full'
    if (widening && !await confirmModal(
      `切换会话权限到「${MODE_LABEL[mode]}」？`,
      mode === 'full'
        ? '警告：切换后文件修改与命令无需逐次审批即可执行，并会立即放行新档位覆盖的待审项。'
        : '切换后，工作区文件写入将自动放行。',
    )) return renderSessionHeader()
    await submitCommand('access', { session: state.activeSessionId, mode, expected: state.snapshot.seq }, { confirmed: widening })
    renderSessionHeader()
  })

  $('stopTurnBtn').onclick = () => {
    if (state.snapshot?.task) submitCommand('stop', { session: state.activeSessionId, task: state.snapshot.task })
  }

  $('composer').onsubmit = ev => {
    ev.preventDefault()
    guarded(() => sendPrompt(Boolean(state.snapshot?.busy)))
  }
  $('steerBtn').onclick = () => guarded(() => sendPrompt(true))
  $('promptInput').onkeydown = ev => {
    if (ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey) && !ev.isComposing) {
      ev.preventDefault()
      $('composer').requestSubmit()
    }
  }

  $('reconcileBtn').onclick = () => guarded(reconcileOutcomeUnknown)
  $('resendSameBtn').onclick = () => {
    const unk = state.outcomeUnknown
    if (unk) submitCommand(unk.operation, unk.input, { requestId: unk.requestId, confirmed: unk.confirmed })
  }
  $('voidPendingBtn').onclick = () => guarded(async () => {
    const unk = state.outcomeUnknown
    if (!unk) return
    await apiJson('/remote/v1/workbench/command', {
      method: 'POST', auth: true, body: { operation: 'void', input: unk.input, requestId: createHex32() },
    })
    // The host answers with what became of the number: retired now, or accepted before.
    await reconcileOutcomeUnknown()
  })
}

/** The Longe window that opened this page lends its local session. It is asked again after a reload. */
function requestLocalSession() {
  return new Promise(resolve => {
    if (!window.opener) return resolve(null)
    const timer = setTimeout(() => done(null), 3000)
    const done = value => {
      clearTimeout(timer)
      window.removeEventListener('message', onMessage)
      resolve(value)
    }
    const onMessage = ev => {
      if (ev.origin === window.location.origin && ev.source === window.opener &&
          typeof ev.data?.longeRemoteSession === 'string') done(ev.data.longeRemoteSession)
    }
    window.addEventListener('message', onMessage)
    window.opener.postMessage({ longeRemote: 'session' }, window.location.origin)
  })
}

async function boot() {
  wireEvents()

  // Expose minimal read-only diagnostics handle for automated testing without exposing sessionToken or privateKey!
  window.__longeRemoteClient = {
    getPhase: () => state.phase,
    getOrigin: () => state.origin,
    getTransport: () => state.transport,
    hasPairedHost: () => Boolean(state.hostRecord),
    getPairedHostMeta: () => state.hostRecord ? {
      hostId: state.hostRecord.hostId,
      hfp: state.hostRecord.hfp,
      deviceId: state.hostRecord.deviceId,
      tlsMode: state.hostRecord.tlsMode,
      role: state.hostRecord.role,
      maxMode: state.hostRecord.maxMode,
    } : null,
  }

  if (window.location.pathname === '/remote-workbench') {
    localSession = bridgeHostId ? await requestLocalSession() : null
    if (!localSession) {
      setPhase('offline')
      showGate('请从 Longe 设置中打开', '在 Longe 的「设置 → 应用管理 → 远程主机直连」中选择一台主机，再打开它的工作台。')
      return
    }
    await authenticateAndBoot()
    return
  }

  // Strict secure context & WebCrypto / IndexedDB guard — never silently downgrade.
  if (!window.isSecureContext || !globalThis.crypto?.subtle || !globalThis.indexedDB) {
    setPhase('unsupported')
    showGate(
      '浏览器环境不支持安全直连',
      '远程工作台要求 HTTPS 安全上下文、WebCrypto 与 IndexedDB，禁止降级到明文 HTTP 或可导出密钥。',
      { alertText: '请使用受支持的现代浏览器通过 HTTPS 访问，或改用 Longe 桌面客户端直连。' },
    )
    return
  }

  // Always parse and immediately scrub #pair=... before any async work.
  state.fragmentPair = parseAndScrubFragment()

  try {
    state.hostRecord = await loadStoredHost(state.origin)
  } catch (err) {
    setPhase('unsupported')
    showGate('无法访问浏览器安全存储', 'IndexedDB 不可用（可能处于受限隐私模式）。', { alertText: String(err) })
    return
  }

  if (state.fragmentPair?.code && state.fragmentPair?.hfp) {
    $('pairCodeInput').value = state.fragmentPair.code
    $('hfpInput').value = state.fragmentPair.hfp
    if (state.fragmentPair.tls === 'untrusted') {
      $('untrustedBanner').hidden = false
      $('untrustedHfp').textContent = `hfp=${state.fragmentPair.hfp}`
    }
    await performPairing({
      codeRaw: state.fragmentPair.code,
      hfpRaw: state.fragmentPair.hfp,
      deviceName: '浏览器工作台',
    })
    return
  }

  if (state.hostRecord) {
    await authenticateAndBoot()
    return
  }

  setPhase('unpaired')
  showGate('首次配对远程主机', '请从主机端复制一次性配对链接打开，或在下方输入一次性配对码与主机指纹 (hfp)。', {
    showPairForm: true,
  })
}

boot()
