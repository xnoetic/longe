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
const textDecoder = new TextDecoder()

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

function createId(prefix) {
  const bytes = crypto.getRandomValues(new Uint8Array(12))
  return `${prefix}-${toHex(bytes)}`
}

function createHex32() {
  return toHex(crypto.getRandomValues(new Uint8Array(16)))
}

// =============================================================================
// Application State & UI Controller
// =============================================================================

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
  pendingApproval: null,
  streamingText: '',
  committedSeq: 0,
  streamEpoch: 0,
  deltaSeq: 0,
  transport: null, // 'ws' | 'ndjson' | null
  streamAbort: null,
  ws: null,
  inFlight: false,
  outcomeUnknown: null, // { sessionId, requestId, operation, input, payloadSha256 }
  fragmentPair: null,
}

const $ = id => document.getElementById(id)

function setPhase(phase) {
  state.phase = phase
  $('app').dataset.state = phase
}

function showNotice(text) {
  const el = $('statusNotice')
  if (!text) { el.hidden = true; el.textContent = ''; return }
  el.textContent = text
  el.hidden = false
}

function showGate(title, desc, { alertText = '', showPairForm = false, showActions = false } = {}) {
  $('gateView').hidden = false
  $('workbenchView').hidden = true
  $('gateHeading').textContent = title
  $('gateDesc').textContent = desc
  const alertEl = $('gateAlert')
  alertEl.textContent = alertText
  alertEl.hidden = !alertText
  $('pairForm').hidden = !showPairForm
  $('gateActions').hidden = !showActions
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

async function apiJson(path, { method = 'GET', body = null, auth = false } = {}) {
  const headers = {}
  if (body !== null) headers['Content-Type'] = 'application/json'
  if (auth) {
    await ensureFreshToken()
    headers.Authorization = `Bearer ${state.sessionToken}`
  }
  const res = await fetch(path, {
    method,
    headers,
    body: body !== null ? JSON.stringify(body) : undefined,
    credentials: 'omit',
    cache: 'no-store',
  })
  const text = await res.text()
  let data = null
  try { data = text ? JSON.parse(text) : null } catch { /* ignore */ }
  if (!res.ok) {
    const code = data?.code || `HTTP_${res.status}`
    const err = new Error(data?.detail || code)
    err.code = code
    err.status = res.status
    throw err
  }
  return data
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
      for (let i = 0; i < 60 && fin.status === 'awaitingConfirm'; i++) {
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
        alertText: err.message || String(err),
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
  showGate('正在验证主机身份…', '正在通过 P-256 挑战-应答核验主机长期身份与本设备凭据…')
  try {
    await authenticateOnce()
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
    if (state.projects.length > 0 && !state.activeWorkspaceId) {
      await selectProject(state.projects[0].workspaceId)
    }
  } catch (err) {
    state.sessionToken = null
    if (err.code === 'HOST_IDENTITY_MISMATCH') {
      setPhase('identity_mismatch')
      showGate('主机身份不匹配（已阻断）', '远端主机的长期身份公钥与本浏览器此前配对记录不一致。为防止主机掉包，未发送设备签名或工作台数据。', {
        alertText: err.message,
        showActions: true,
      })
    } else if (err.code === 'REMOTE_DEVICE_REVOKED') {
      setPhase('revoked')
      showGate('本设备已被主机吊销', '该配对凭证已永久失效。如需继续使用，请在主机端重新生成配对码并重新配对。', {
        alertText: 'REMOTE_DEVICE_REVOKED',
        showActions: true,
      })
    } else {
      setPhase('offline')
      showGate('无法连接远程主机', '请确认主机守护进程正在运行且网络可达。', {
        alertText: err.message || String(err),
        showActions: true,
      })
    }
  }
}

function renderHostChrome() {
  const hv = state.hostView
  if (!hv) return
  $('hostTitle').textContent = hv.hostName || state.origin
  $('sideHfp').textContent = (hv.hfp || '').slice(0, 16) + '…'
  $('sideGen').textContent = `代次 ${hv.sessionGen}`

  const roleBadge = $('roleBadge')
  roleBadge.textContent = hv.role === 'operator' ? `操作者 · 上限 ${hv.maxMode}` : '仅查看 (viewer)'
  roleBadge.className = 'rwPill' + (hv.role === 'operator' ? '' : ' subtle')
  roleBadge.hidden = false

  const untrusted = hv.tlsMode === 'untrusted'
  $('untrustedBanner').hidden = !untrusted
  if (untrusted) $('untrustedHfp').textContent = `hfp=${hv.hfp}`

  $('newSessionBtn').hidden = hv.role !== 'operator'
  $('composer').hidden = hv.role !== 'operator'
  $('accessModeWrap').hidden = hv.role !== 'operator'

  const modeSelect = $('accessModeSelect')
  const capRank = { plan: 0, ask: 1, acceptEdits: 2, full: 3 }[hv.maxMode] ?? 1
  for (const opt of modeSelect.options) {
    const r = { plan: 0, ask: 1, acceptEdits: 2, full: 3 }[opt.value] ?? 1
    opt.disabled = r > capRank
  }
}

function renderProjects() {
  const el = $('projectList')
  el.textContent = ''
  if (!state.projects.length) {
    const p = document.createElement('p')
    p.className = 'rwMuted'
    p.textContent = '主机暂无向本设备开放的已授权项目。'
    el.append(p)
    return
  }
  for (const proj of state.projects) {
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.className = 'rwListItem'
    btn.setAttribute('role', 'option')
    btn.setAttribute('aria-selected', String(proj.workspaceId === state.activeWorkspaceId))
    const title = document.createElement('span')
    title.textContent = proj.name || proj.workspaceId
    const meta = document.createElement('span')
    meta.className = 'rwMuted'
    meta.textContent = proj.status === 'Present' ? '就绪' : proj.status
    btn.append(title, meta)
    btn.onclick = () => selectProject(proj.workspaceId)
    el.append(btn)
  }
}

async function selectProject(workspaceId) {
  state.activeWorkspaceId = workspaceId
  renderProjects()
  const reply = await apiJson('/remote/v1/workbench/query', {
    method: 'POST',
    auth: true,
    body: { operation: 'list', input: {} },
  })
  const all = Array.isArray(reply?.sessions) ? reply.sessions : []
  state.sessions = all.filter(s => !workspaceId || s.workspaceId === workspaceId || s.workspace === workspaceId)
  renderSessions()
  if (state.sessions.length > 0) {
    await selectSession(state.sessions[0].session || state.sessions[0].id)
  } else {
    state.activeSessionId = null
    state.snapshot = null
    renderTranscript()
  }
}

function renderSessions() {
  const el = $('sessionList')
  el.textContent = ''
  if (!state.sessions.length) {
    const p = document.createElement('p')
    p.className = 'rwMuted'
    p.textContent = '该项目下暂无可见会话。'
    el.append(p)
    return
  }
  for (const s of state.sessions) {
    const sid = s.session || s.id
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.className = 'rwListItem'
    btn.setAttribute('role', 'option')
    btn.setAttribute('aria-selected', String(sid === state.activeSessionId))
    const title = document.createElement('span')
    title.textContent = s.title || `会话 ${sid.slice(0, 8)}`
    btn.append(title)
    btn.onclick = () => selectSession(sid)
    el.append(btn)
  }
}

async function selectSession(sessionId) {
  stopActiveStream()
  state.activeSessionId = sessionId
  state.streamingText = ''
  state.committedSeq = 0
  state.streamEpoch = 0
  state.deltaSeq = 0
  renderSessions()
  await refreshActiveSession()
  startStreamForSession(sessionId)
}

async function refreshActiveSession() {
  if (!state.activeSessionId) return
  const [snap, pending] = await Promise.all([
    apiJson('/remote/v1/workbench/query', {
      method: 'POST',
      auth: true,
      body: { operation: 'snapshot', input: { session: state.activeSessionId, after: 0 } },
    }),
    apiJson(`/remote/v1/workbench/pending?sessionId=${encodeURIComponent(state.activeSessionId)}`, { auth: true })
      .catch(() => ({ pending: null })),
  ])
  state.snapshot = snap
  state.committedSeq = Number(snap?.committedSeq ?? snap?.seq ?? state.committedSeq ?? 0)
  state.pendingApproval = pending?.pending || null
  renderSessionHeader()
  renderApprovalCard()
  renderTranscript()
}

function renderSessionHeader() {
  const snap = state.snapshot
  if (!snap) {
    $('sessionTitle').textContent = '请选择或新建会话'
    $('sessionMeta').textContent = ''
    $('modeBadge').hidden = true
    $('fullBanner').hidden = true
    $('clampBanner').hidden = true
    $('stopTurnBtn').hidden = true
    return
  }
  $('sessionTitle').textContent = snap.title || `会话 ${state.activeSessionId.slice(0, 8)}`
  const eff = snap.effectiveAccessMode || snap.access || snap.accessMode || 'ask'
  const stored = snap.access || snap.accessMode || eff
  $('sessionMeta').textContent = `会话档位 ${stored} · 有效档位 ${eff}`
  const modeBadge = $('modeBadge')
  modeBadge.textContent = `有效档位：${eff}`
  modeBadge.className = 'rwPill' + (eff === 'full' ? ' danger' : '')
  modeBadge.hidden = false
  $('fullBanner').hidden = eff !== 'full'

  const clampBanner = $('clampBanner')
  if (snap.clampReason) {
    $('clampText').textContent = `${snap.clampReason}${snap.clampDeviceName ? `（来源设备：${snap.clampDeviceName}）` : ''}`
    clampBanner.hidden = false
  } else {
    clampBanner.hidden = true
  }

  if (state.hostView?.role === 'operator') {
    $('accessModeSelect').value = stored
    const running = Boolean(snap.running || snap.task || snap.activeTaskId)
    $('stopTurnBtn').hidden = !running
    $('steerBtn').hidden = !running
  }
}

function renderApprovalCard() {
  const host = $('approvalHost')
  host.textContent = ''
  const p = state.pendingApproval
  if (!p) {
    host.hidden = true
    return
  }
  host.hidden = false
  const card = document.createElement('div')
  card.className = 'rwApprovalCard'
  const h3 = document.createElement('h3')
  h3.textContent = `待审批：${p.kind}`
  const summary = document.createElement('p')
  summary.textContent = p.summary || p.target || '请核对完整摘要后决定批准或拒绝。'
  const hash = document.createElement('div')
  hash.className = 'rwApprovalHash'
  const expectedSeq = p.expectedSeq ?? p.seq ?? 0
  hash.textContent = `payloadSha256: ${p.payloadSha256} · seq=${expectedSeq}`
  const actions = document.createElement('div')
  actions.className = 'rwFormActions'
  const rejectBtn = document.createElement('button')
  rejectBtn.type = 'button'
  rejectBtn.className = 'rwBtn secondary'
  rejectBtn.textContent = '拒绝'
  rejectBtn.onclick = () => submitApproval(p, false)
  actions.append(rejectBtn)
  if (state.hostView?.role === 'operator' && p.remoteApprovable !== false) {
    const approveBtn = document.createElement('button')
    approveBtn.type = 'button'
    approveBtn.className = 'rwBtn primary'
    approveBtn.textContent = '核对并批准'
    approveBtn.onclick = () => submitApproval(p, true)
    actions.append(approveBtn)
  }
  card.append(h3, summary, hash, actions)
  host.append(card)
}

async function submitApproval(pending, approve) {
  if (state.inFlight) return
  state.inFlight = true
  try {
    await apiJson('/remote/v1/workbench/approve', {
      method: 'POST',
      auth: true,
      body: {
        requestId: createId('apr'),
        sessionId: state.activeSessionId,
        taskId: pending.taskId,
        decisionId: pending.decisionId,
        expectedKind: pending.kind,
        expectedSeq: pending.expectedSeq ?? pending.seq ?? 0,
        payloadSha256: pending.payloadSha256,
        approve,
      },
    })
    showNotice(approve ? '已批准该待审项。' : '已拒绝该待审项。')
    await refreshActiveSession()
  } catch (err) {
    showNotice(`审批未生效：${err.code || err.message}`)
    await refreshActiveSession().catch(() => {})
  } finally {
    state.inFlight = false
  }
}

function renderTranscript() {
  const box = $('transcript')
  box.textContent = ''
  const snap = state.snapshot
  if (!snap) {
    const p = document.createElement('p')
    p.className = 'rwEmpty'
    p.textContent = '选择一个已授权项目和会话即可查看进展或发送指令。'
    box.append(p)
    return
  }
  const turns = Array.isArray(snap.turns) ? snap.turns : (Array.isArray(snap.messages) ? snap.messages : [])
  for (const item of turns) {
    const role = item.role || item.kind || 'assistant'
    const div = document.createElement('article')
    div.className = 'rwMsg ' + (role === 'user' ? 'user' : 'assistant')
    const head = document.createElement('div')
    head.className = 'rwMsgHead'
    const who = document.createElement('span')
    who.textContent = role === 'user' ? '用户' : 'Longe Agent'
    head.append(who)
    const body = document.createElement('div')
    body.textContent = item.text || item.content || ''
    div.append(head, body)
    box.append(div)
  }
  if (state.streamingText) {
    const div = document.createElement('article')
    div.className = 'rwMsg assistant'
    const head = document.createElement('div')
    head.className = 'rwMsgHead'
    head.textContent = 'Longe Agent（输出中…）'
    const body = document.createElement('div')
    body.textContent = state.streamingText
    div.append(head, body)
    box.append(div)
  }
}

function stopActiveStream() {
  if (state.streamAbort) {
    state.streamAbort.abort()
    state.streamAbort = null
  }
  if (state.ws) {
    try { state.ws.close() } catch { /* ignore */ }
    state.ws = null
  }
  state.transport = null
  $('transportBadge').hidden = true
}

function handleStreamFrame(frame) {
  if (!frame || typeof frame !== 'object') return
  if (frame.op === 'revoked') {
    stopActiveStream()
    state.sessionToken = null
    setPhase('revoked')
    showGate('本设备已被主机吊销', frame.reason || '连接已被主机立即切断。', {
      alertText: frame.code || 'REMOTE_DEVICE_REVOKED',
      showActions: true,
    })
    return
  }
  if (frame.op === 'turn.delta') {
    if (frame.resync && typeof frame.accumulatedText === 'string') {
      // Idempotent replacement on sliding-window resync (zero duplicate text!)
      state.streamingText = frame.accumulatedText
    } else if (typeof frame.delta === 'string') {
      if (frame.streamEpoch !== state.streamEpoch) {
        state.streamEpoch = frame.streamEpoch || 0
        state.deltaSeq = 0
        state.streamingText = ''
      }
      if ((frame.deltaSeq || 0) > state.deltaSeq) {
        state.streamingText += frame.delta
        state.deltaSeq = frame.deltaSeq
      }
    }
    renderTranscript()
    return
  }
  if (frame.op === 'event' || frame.op === 'decisionResolved' || frame.op === 'pending') {
    if (typeof frame.committedSeq === 'number' && frame.committedSeq > state.committedSeq) {
      state.committedSeq = frame.committedSeq
    }
    if (frame.op === 'decisionResolved') state.pendingApproval = null
    state.streamingText = ''
    refreshActiveSession().catch(() => {})
    return
  }
  if (frame.op === 'notice' && frame.notice?.message) {
    showNotice(frame.notice.message)
  }
}

function startStreamForSession(sessionId) {
  stopActiveStream()
  const badge = $('transportBadge')
  const wsUrl = state.origin.replace(/^https:/, 'wss:') + '/remote/v1/stream'
  let opened = false
  let switched = false
  const fallback = () => {
    if (switched || state.activeSessionId !== sessionId) return
    switched = true
    startEventsFallback(sessionId)
  }
  try {
    const ws = new WebSocket(wsUrl)
    state.ws = ws
    const openTimer = setTimeout(() => {
      if (!opened) {
        try { ws.close() } catch { /* ignore */ }
        fallback()
      }
    }, 3500)
    ws.onopen = async () => {
      try {
        await ensureFreshToken()
        opened = true
        clearTimeout(openTimer)
        state.transport = 'ws'
        badge.textContent = '通道：WSS'
        badge.hidden = false
        ws.send(JSON.stringify({ op: 'hello', sessionToken: state.sessionToken }))
        ws.send(JSON.stringify({
          op: 'subscribe',
          sessionId,
          afterCommittedSeq: state.committedSeq,
          lastStreamEpoch: state.streamEpoch,
          lastDeltaSeq: state.deltaSeq,
        }))
      } catch {
        fallback()
      }
    }
    ws.onmessage = ev => {
      try { handleStreamFrame(JSON.parse(ev.data)) } catch { /* ignore */ }
    }
    ws.onerror = () => {
      clearTimeout(openTimer)
      if (!opened) fallback()
    }
    ws.onclose = () => {
      clearTimeout(openTimer)
      if (!opened) fallback()
    }
  } catch {
    fallback()
  }
}

async function startEventsFallback(sessionId) {
  if (state.activeSessionId !== sessionId) return
  const ac = new AbortController()
  state.streamAbort = ac
  state.transport = 'ndjson'
  const badge = $('transportBadge')
  badge.textContent = '通道：HTTPS 流'
  badge.hidden = false
  try {
    await ensureFreshToken()
    const res = await fetch('/remote/v1/events', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Authorization: `Bearer ${state.sessionToken}`,
      },
      body: JSON.stringify({
        subscriptions: [{
          sessionId,
          afterCommittedSeq: state.committedSeq,
          lastStreamEpoch: state.streamEpoch,
          lastDeltaSeq: state.deltaSeq,
        }],
      }),
      credentials: 'omit',
      cache: 'no-store',
      signal: ac.signal,
    })
    if (!res.ok || !res.body) return
    const reader = res.body.getReader()
    let buf = ''
    while (!ac.signal.aborted) {
      const { done, value } = await reader.read()
      if (done) break
      buf += textDecoder.decode(value, { stream: true })
      const lines = buf.split('\n')
      buf = lines.pop() || ''
      for (const line of lines) {
        const trimmed = line.trim()
        if (!trimmed) continue
        try { handleStreamFrame(JSON.parse(trimmed)) } catch { /* ignore */ }
      }
    }
  } catch { /* aborted or offline */ }
}

function renderOutcomeBanner() {
  const banner = $('outcomeBanner')
  const unk = state.outcomeUnknown
  if (!unk) {
    banner.hidden = true
    return
  }
  banner.hidden = false
  $('outcomeText').textContent = `原请求号 ${unk.requestId}，绝不自动换号重发。请先核对主机是否已受理。`
  $('resendSameBtn').hidden = false
  $('voidPendingBtn').hidden = false
}

async function submitCommand(operation, input, { reuseRequestId = null, confirmed = false } = {}) {
  if (state.inFlight) return
  state.inFlight = true
  const requestId = reuseRequestId || createId('req')
  const payloadSha256 = toHex(await sha256Bytes(textEncoder.encode(JSON.stringify({ operation, input }))))
  const pendingMeta = { sessionId: state.activeSessionId, requestId, operation, input, payloadSha256 }
  try {
    await apiJson('/remote/v1/workbench/command', {
      method: 'POST',
      auth: true,
      body: { operation, input, requestId, confirmed },
    })
    state.outcomeUnknown = null
    renderOutcomeBanner()
    await refreshActiveSession()
  } catch (err) {
    if (!err.status) {
      // Network error -> OutcomeUnknown (never auto-retry with new requestId!)
      state.outcomeUnknown = pendingMeta
      renderOutcomeBanner()
    } else {
      showNotice(`请求未完成：${err.code || err.message}`)
    }
  } finally {
    state.inFlight = false
  }
}

async function reconcileOutcomeUnknown() {
  const unk = state.outcomeUnknown
  if (!unk) return
  try {
    const res = await apiJson('/remote/v1/workbench/query', {
      method: 'POST',
      auth: true,
      body: { operation: 'lookup', input: { session: unk.sessionId, request: unk.requestId } },
    })
    if (res && (res.found || res.state === 'accepted' || res.state === 'done')) {
      state.outcomeUnknown = null
      renderOutcomeBanner()
      showNotice('已核对：主机已受理原请求，已接回执行流。')
      await refreshActiveSession()
    } else {
      showNotice('主机暂未查到原请求记录（可能仍在途）；可选择沿用原号重发，或先作废原号。')
    }
  } catch (err) {
    showNotice(`核对失败：${err.message}`)
  }
}

function wireEvents() {
  $('themeBtn').onclick = () => {
    const dark = document.documentElement.dataset.theme === 'dark'
    document.documentElement.dataset.theme = dark ? 'light' : 'dark'
    $('themeBtn').textContent = dark ? '深色' : '浅色'
  }

  $('toggleSidebarBtn').onclick = () => {
    const sb = $('sidebar')
    const open = sb.classList.toggle('open')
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

  const forget = async () => {
    const ok = await confirmModal('清除本机配对密钥？', '清除后本浏览器保存的不可导出设备私钥将删除，下次连接需要重新配对。')
    if (!ok) return
    stopActiveStream()
    state.sessionToken = null
    state.hostRecord = null
    await deleteStoredHost(state.origin)
    setPhase('unpaired')
    showGate('重新配对远程主机', '请输入主机端新生成的一次性配对码与主机指纹 (hfp)。', { showPairForm: true })
  }
  $('forgetHostBtn').onclick = forget
  $('forgetPairedBtn').onclick = forget

  $('logoutBtn').onclick = async () => {
    stopActiveStream()
    if (state.sessionToken) {
      await apiJson('/remote/v1/auth/logout', { method: 'POST', auth: true, body: {} }).catch(() => {})
    }
    state.sessionToken = null
    showGate('已断开当前连接会话', '本机设备配对密钥仍安全保留，随时可免重配重新连接。', { showActions: true })
  }

  $('refreshBtn').onclick = async () => {
    const projReply = await apiJson('/remote/v1/projects', { auth: true })
    state.projects = projReply?.projects || []
    renderProjects()
    if (state.activeWorkspaceId) await selectProject(state.activeWorkspaceId)
  }

  $('newSessionBtn').onclick = async () => {
    if (!state.activeWorkspaceId) return
    const sid = createHex32()
    await apiJson('/remote/v1/workbench/command', {
      method: 'POST',
      auth: true,
      body: {
        operation: 'create',
        input: { session: sid, workspaceId: state.activeWorkspaceId },
        requestId: createHex32(),
      },
    })
    await selectProject(state.activeWorkspaceId)
    await selectSession(sid)
  }

  $('accessModeSelect').onchange = async ev => {
    const nextMode = ev.target.value
    if (!state.activeSessionId) return
    const widening = nextMode === 'acceptEdits' || nextMode === 'full'
    if (widening) {
      const ok = await confirmModal(
        `切换会话权限到「${nextMode}」？`,
        nextMode === 'full'
          ? '警告：切换到「完全访问 (full)」后，后续文件修改与命令无需逐次审批即可执行，并会立即放行新档位覆盖的待审项。'
          : '切换到「允许编辑 (acceptEdits)」后，工作区文件写入将自动放行。',
      )
      if (!ok) {
        renderSessionHeader()
        return
      }
    }
    await submitCommand('access', {
      session: state.activeSessionId,
      mode: nextMode,
      expected: state.committedSeq,
    }, { confirmed: widening })
  }

  $('stopTurnBtn').onclick = () => {
    if (state.activeSessionId) {
      submitCommand('stop', { session: state.activeSessionId, task: state.snapshot?.task || undefined })
    }
  }

  $('composer').onsubmit = async ev => {
    ev.preventDefault()
    const text = $('promptInput').value.trim()
    if (!text || !state.activeSessionId) return
    $('promptInput').value = ''
    const reqId = createHex32()
    const snap = state.snapshot || {}
    await apiJson('/remote/v1/workbench/command', {
      method: 'POST',
      auth: true,
      body: { operation: 'draft', input: { session: state.activeSessionId, version: Number(snap.draftVersion || 0), text } },
    })
    await refreshActiveSession()
    const latest = state.snapshot || {}
    await submitCommand('submit', {
      session: state.activeSessionId,
      request: reqId,
      expected: Number(latest.seq || 0),
      draftVersion: Number(latest.draftVersion || 0),
      revision: latest.revision || '',
      model: state.hostView?.availableModels?.[0] || 'practice',
      text,
      write: false,
    }, { reuseRequestId: reqId })
  }

  $('steerBtn').onclick = async () => {
    const text = $('promptInput').value.trim()
    if (!text || !state.activeSessionId) return
    $('promptInput').value = ''
    const reqId = createHex32()
    const snap = state.snapshot || {}
    await apiJson('/remote/v1/workbench/command', {
      method: 'POST',
      auth: true,
      body: { operation: 'draft', input: { session: state.activeSessionId, version: Number(snap.draftVersion || 0), text } },
    })
    await refreshActiveSession()
    const latest = state.snapshot || {}
    await submitCommand('steer', {
      session: state.activeSessionId,
      task: latest.task || '',
      request: reqId,
      draftVersion: Number(latest.draftVersion || 0),
      revision: latest.revision || '',
      text,
    }, { reuseRequestId: reqId })
  }

  $('reconcileBtn').onclick = () => reconcileOutcomeUnknown()
  $('resendSameBtn').onclick = async () => {
    const unk = state.outcomeUnknown
    if (!unk) return
    await submitCommand(unk.operation, unk.input, { reuseRequestId: unk.requestId })
  }
  $('voidPendingBtn').onclick = async () => {
    const unk = state.outcomeUnknown
    if (!unk) return
    await submitCommand('void', { session: unk.sessionId, request: unk.requestId })
    state.outcomeUnknown = null
    renderOutcomeBanner()
  }
}

async function boot() {
  wireEvents()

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
