#!/usr/bin/env node
// M15 #334 & #336. Local mock Dengxia HTTP server using purely synthetic books.
// Serves /open/v1/* endpoints (books, volume fragments, code-point text excerpts, paged search, style, guide, me, echo, timeout)
// plus local-only control endpoints under /__mock/* (visibility, volume-text, mode, state, reset).
// Usage: node tests/applications/dengxia-mock/server.mjs [port]

import { createHash, randomBytes } from 'node:crypto'
import http from 'node:http'
import { fileURLToPath } from 'node:url'
import {
  MALICIOUS_FRAGMENT_PAYLOAD,
  SYNTHETIC_STYLE_CSS,
  buildVolume,
  codePointLength,
  createSyntheticCorpus,
  sliceCodePoints
} from './corpus.mjs'
import {
  MAX_REQUEST_BYTES,
  checkWorkVolume,
  createWorksStore,
  getFormatSpec
} from './works.mjs'

function sendJson(res, status, payload, extraHeaders = {}) {
  const body = JSON.stringify(payload)
  res.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Cache-Control': 'no-store',
    ...extraHeaders
  })
  res.end(body)
}

function readBody(req, maxBytes = 256 * 1024) {
  return new Promise((resolve, reject) => {
    const chunks = []
    let size = 0
    req.on('data', chunk => {
      size += chunk.length
      if (size > maxBytes) {
        reject(new Error('BODY_TOO_LARGE'))
        req.destroy()
        return
      }
      chunks.push(chunk)
    })
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')))
    req.on('error', reject)
  })
}

function parsePartsParam(partsParam) {
  if (!partsParam || typeof partsParam !== 'string') return null
  const items = partsParam.split(',').map(s => s.trim()).filter(Boolean)
  if (!items.length || items.length > 32) return null
  const out = []
  for (const item of items) {
    const m = /^(0|[1-9][0-9]{0,8})-(0|[1-9][0-9]{0,8})$/.exec(item)
    if (!m) return null
    const start = Number(m[1])
    const end = Number(m[2])
    if (start >= end) return null
    out.push({ start, end })
  }
  return out
}

function parseSearchCursor(cursor) {
  if (!cursor) return { volIdx: 0, minCp: 0 }
  const m = /^(0|[1-9][0-9]{0,5}):(0|[1-9][0-9]{0,8})$/.exec(cursor)
  if (!m) return null
  return { volIdx: Number(m[1]), minCp: Number(m[2]) }
}

function advanceToCodePoint(str, targetCp) {
  let utf16 = 0
  let cp = 0
  while (cp < targetCp && utf16 < str.length) {
    const code = str.charCodeAt(utf16)
    const step = code >= 0xd800 && code <= 0xdbff && utf16 + 1 < str.length &&
      str.charCodeAt(utf16 + 1) >= 0xdc00 && str.charCodeAt(utf16 + 1) <= 0xdfff ? 2 : 1
    utf16 += step
    cp++
  }
  return { utf16, cp, reached: cp === targetCp }
}

function advanceUtf16To(str, targetUtf16, state) {
  while (state.utf16 < targetUtf16 && state.utf16 < str.length) {
    const code = str.charCodeAt(state.utf16)
    const step = code >= 0xd800 && code <= 0xdbff && state.utf16 + 1 < str.length &&
      str.charCodeAt(state.utf16 + 1) >= 0xdc00 && str.charCodeAt(state.utf16 + 1) <= 0xdfff ? 2 : 1
    state.utf16 += step
    state.cp++
  }
}

function bumpContentVersion(prev, bookId, volId) {
  const m = /-rev([0-9]+)$/.exec(String(prev || ''))
  if (m) return String(prev).slice(0, m.index) + `-rev${Number(m[1]) + 1}`
  return `sha256:${bookId}-${volId}-rev2`
}

export function startMockDengxiaServer(options = {}) {
  const port = options.port ?? 0
  const validToken = options.validToken ?? 'mock-dengxia-token'
  const readOnlyToken = options.readOnlyToken ?? 'mock-dengxia-read-only'
  const enableMockOidc = Boolean(options.enableMockOidc)
  const oidcSubject = options.oidcSubject ?? 'u-dengxia-1'
  const oidcName = options.oidcName ?? '灯下试排样例用户'
  let boundOrigin = ''
  let books = createSyntheticCorpus()
  const hiddenBooks = new Set(options.hiddenBooks || [])
  const heldWaiters = []
  const checkWindow = []
  const oidcCodes = new Map()
  const oidcChains = new Map()
  const oidcAccessTokens = new Map()
  const worksStore = createWorksStore({ groups: options.workGroups })
  const state = {
    mode: options.mode ?? 'normal', // 'normal' | 'malicious' | 'timeout' | 'unavailable'
    timeoutMs: options.timeoutMs ?? 36000,
    checkRateLimit: options.checkRateLimit ?? 60,
    requestCount: 0,
    checkRequestCount: 0,
    requests: []
  }

  const sha256B64Url = v => createHash('sha256').update(v, 'ascii').digest('base64url')
  const randTok = prefix => `${prefix}_${randomBytes(12).toString('hex')}`

  function resolveAuth(req) {
    const auth = req.headers.authorization || ''
    if (!auth.startsWith('Bearer ')) return null
    const raw = auth.slice(7).trim()
    if (!raw) return null
    if (raw === validToken) {
      return { token: raw, scopes: ['dengxia:read', 'dengxia:marks', 'dengxia:works'], sub: 'mock-reader-1', name: '研习读者（本机样例）' }
    }
    if (raw === readOnlyToken) {
      return { token: raw, scopes: ['dengxia:read'], sub: 'mock-readonly-1', name: '只读读者（本机样例）' }
    }
    if (enableMockOidc && oidcAccessTokens.has(raw)) {
      const info = oidcAccessTokens.get(raw)
      return { token: raw, scopes: info.scopes, sub: info.sub, name: info.name, aud: info.aud, clientId: info.clientId }
    }
    if (typeof options.validateToken === 'function') {
      return options.validateToken(raw) || null
    }
    return null
  }

  function isAuthenticated(req) {
    return resolveAuth(req) !== null
  }

  function isBookVisible(book, authed) {
    if (hiddenBooks.has(book.id)) return false
    if (book.visibility === 'group' && !authed) return false
    return true
  }

  function summarizeBook(book) {
    return {
      id: book.id,
      title: book.title,
      edition: book.edition,
      author: book.author,
      visibility: book.visibility,
      group: book.group,
      volumes: book.volumes.map(v => ({
        id: v.id,
        title: v.title,
        contentVersion: v.contentVersion,
        contentDigest: v.contentDigest,
        codePointLength: v.codePointLength
      }))
    }
  }

  function updateVolumeText(bookId, volumeId, patch = {}) {
    const book = books.find(b => b.id === bookId)
    if (!book) return null
    const idx = book.volumes.findIndex(v => v.id === volumeId)
    if (idx < 0) return null
    const cur = book.volumes[idx]
    let nextText = cur.plainText
    if (typeof patch.text === 'string') {
      nextText = patch.text
    } else if (typeof patch.appendText === 'string') {
      const base = cur.plainText.endsWith('\n') ? cur.plainText : cur.plainText + '\n'
      nextText = base + patch.appendText
    } else if (Array.isArray(patch.replace) && patch.replace.length === 2 &&
      typeof patch.replace[0] === 'string' && typeof patch.replace[1] === 'string') {
      nextText = cur.plainText.replace(patch.replace[0], patch.replace[1])
    } else {
      return null
    }
    const rawLines = nextText.replace(/\r\n/g, '\n').split('\n')
    if (rawLines.length > 1 && rawLines[rawLines.length - 1] === '') rawLines.pop()
    const nextVersion = typeof patch.contentVersion === 'string' && patch.contentVersion.trim()
      ? patch.contentVersion.trim()
      : bumpContentVersion(cur.contentVersion, bookId, volumeId)
    const rebuilt = buildVolume({
      id: cur.id,
      title: cur.title,
      contentVersion: nextVersion,
      heading: cur.heading || cur.title,
      blocks: rawLines.map(line => ({ kind: 'plain', text: line }))
    })
    book.volumes[idx] = rebuilt
    return rebuilt
  }

  function releaseAllHolds() {
    while (heldWaiters.length) {
      const item = heldWaiters.shift()
      try { item.release() } catch {}
    }
  }

  const pendingTimers = new Set()

  const server = http.createServer(async (req, res) => {
    const url = new URL(req.url || '/', 'http://127.0.0.1')
    const pathname = url.pathname
    const authed = isAuthenticated(req)
    if (typeof options.onRequest === 'function' && !pathname.startsWith('/__mock/')) {
      options.onRequest({
        method: req.method,
        pathname,
        authorization: req.headers.authorization || null,
        cookie: req.headers.cookie || null
      })
    }

    // Mock control plane (never under /open/v1/, unreachable from sandboxed apps).
    if (pathname.startsWith('/__mock/')) {
      if (pathname === '/__mock/state' && req.method === 'GET') {
        return sendJson(res, 200, {
          mode: state.mode,
          timeoutMs: state.timeoutMs,
          checkRateLimit: state.checkRateLimit,
          hiddenBooks: [...hiddenBooks],
          requestCount: state.requestCount,
          checkRequestCount: state.checkRequestCount,
          recentRequests: state.requests.slice(-20)
        })
      }
      if (pathname === '/__mock/check-limit' && req.method === 'POST') {
        try {
          const body = JSON.parse(await readBody(req) || '{}')
          if (!Number.isInteger(body.limit) || body.limit < 1 || body.limit > 10000) {
            return sendJson(res, 400, { error: 'invalid_limit' })
          }
          state.checkRateLimit = body.limit
          if (body.resetWindow) checkWindow.length = 0
          return sendJson(res, 200, { ok: true, checkRateLimit: state.checkRateLimit })
        } catch {
          return sendJson(res, 400, { error: 'bad_json' })
        }
      }
      if (pathname === '/__mock/reset' && req.method === 'POST') {
        releaseAllHolds()
        books = createSyntheticCorpus()
        hiddenBooks.clear()
        checkWindow.length = 0
        worksStore.reset()
        state.mode = 'normal'
        state.timeoutMs = options.timeoutMs ?? 36000
        state.checkRateLimit = options.checkRateLimit ?? 60
        state.requestCount = 0
        state.checkRequestCount = 0
        state.requests.length = 0
        return sendJson(res, 200, { ok: true })
      }
      if (pathname === '/__mock/works-state' && req.method === 'GET') {
        return sendJson(res, 200, worksStore.getState())
      }
      if (pathname === '/__mock/works-fault' && req.method === 'POST') {
        try {
          const body = JSON.parse(await readBody(req) || '{}')
          worksStore.setFaults(body)
          return sendJson(res, 200, { ok: true, faults: worksStore.getState().faults })
        } catch {
          return sendJson(res, 400, { error: 'bad_json' })
        }
      }
      if (pathname === '/__mock/works-config' && req.method === 'POST') {
        try {
          const body = JSON.parse(await readBody(req) || '{}')
          worksStore.configure(body)
          return sendJson(res, 200, { ok: true, groups: worksStore.getState().groups })
        } catch {
          return sendJson(res, 400, { error: 'bad_json' })
        }
      }
      if (pathname === '/__mock/visibility' && req.method === 'POST') {
        try {
          const body = JSON.parse(await readBody(req) || '{}')
          if (!body.bookId || !books.some(b => b.id === body.bookId)) {
            return sendJson(res, 404, { error: 'unknown_book' })
          }
          if (body.visible === false) hiddenBooks.add(body.bookId)
          else hiddenBooks.delete(body.bookId)
          return sendJson(res, 200, { ok: true, bookId: body.bookId, visible: !hiddenBooks.has(body.bookId) })
        } catch {
          return sendJson(res, 400, { error: 'bad_json' })
        }
      }
      if (pathname === '/__mock/volume-text' && req.method === 'POST') {
        try {
          const body = JSON.parse(await readBody(req) || '{}')
          const updated = updateVolumeText(body.bookId, body.volumeId, body)
          if (!updated) return sendJson(res, 400, { error: 'invalid_volume_update' })
          return sendJson(res, 200, {
            ok: true,
            bookId: body.bookId,
            volumeId: updated.id,
            contentVersion: updated.contentVersion,
            contentDigest: updated.contentDigest,
            codePointLength: updated.codePointLength
          })
        } catch {
          return sendJson(res, 400, { error: 'bad_json' })
        }
      }
      if (pathname === '/__mock/mode' && req.method === 'POST') {
        try {
          const body = JSON.parse(await readBody(req) || '{}')
          if (!['normal', 'malicious', 'timeout', 'unavailable'].includes(body.mode)) {
            return sendJson(res, 400, { error: 'invalid_mode' })
          }
          state.mode = body.mode
          if (Number.isInteger(body.timeoutMs) && body.timeoutMs >= 50) {
            state.timeoutMs = body.timeoutMs
          }
          return sendJson(res, 200, { ok: true, mode: state.mode, timeoutMs: state.timeoutMs })
        } catch {
          return sendJson(res, 400, { error: 'bad_json' })
        }
      }
      return sendJson(res, 404, { error: 'unknown_mock_route' })
    }

    // Optional local OIDC/OAuth2 + PKCE mock IdP for real Chromium account login E2E (#339).
    if (enableMockOidc) {
      const issuerOrigin = options.oidcIssuer || boundOrigin
      if (pathname === '/.well-known/openid-configuration' && req.method === 'GET') {
        return sendJson(res, 200, {
          issuer: issuerOrigin,
          authorization_endpoint: `${issuerOrigin}/authorize`,
          token_endpoint: `${issuerOrigin}/token`,
          revocation_endpoint: `${issuerOrigin}/revoke`,
          userinfo_endpoint: `${issuerOrigin}/userinfo`
        })
      }
      if (pathname === '/authorize' && req.method === 'GET') {
        const clientId = url.searchParams.get('client_id') || ''
        const redirectUri = url.searchParams.get('redirect_uri') || ''
        const oauthState = url.searchParams.get('state') || ''
        const challenge = url.searchParams.get('code_challenge') || ''
        const method = url.searchParams.get('code_challenge_method') || ''
        const scopes = (url.searchParams.get('scope') || '').split(/\s+/).filter(Boolean)
        const resources = url.searchParams.getAll('resource').filter(Boolean)
        if (method !== 'S256' || !challenge || !clientId || !redirectUri) {
          return sendJson(res, 400, { error: 'invalid_request' })
        }
        const code = randTok('dxcode')
        oidcCodes.set(code, { clientId, redirectUri, challenge, scopes, resources, used: false })
        const sep = redirectUri.includes('?') ? '&' : '?'
        res.writeHead(302, { Location: `${redirectUri}${sep}code=${encodeURIComponent(code)}&state=${encodeURIComponent(oauthState)}` })
        return res.end()
      }
      if (pathname === '/token' && req.method === 'POST') {
        const form = new URLSearchParams(await readBody(req))
        const grantType = form.get('grant_type') || ''
        const clientId = form.get('client_id') || ''
        if (grantType === 'authorization_code') {
          const code = form.get('code') || ''
          const redirectUri = form.get('redirect_uri') || ''
          const verifier = form.get('code_verifier') || ''
          const resource = form.get('resource') || ''
          const stored = oidcCodes.get(code)
          if (!stored || stored.used || stored.clientId !== clientId || stored.redirectUri !== redirectUri ||
              sha256B64Url(verifier) !== stored.challenge) {
            return sendJson(res, 400, { error: 'invalid_grant' })
          }
          stored.used = true
          const rt = randTok('dxrt')
          const aud = resource || stored.resources[0] || issuerOrigin
          const at = randTok('dxat')
          const chain = {
            clientId,
            approvedResources: new Set(stored.resources),
            approvedScopes: new Set(stored.scopes),
            currentRt: rt,
            usedRts: new Set(),
            revoked: false
          }
          oidcChains.set(rt, chain)
          oidcAccessTokens.set(at, { clientId, aud, scopes: stored.scopes, sub: oidcSubject, name: oidcName })
          return sendJson(res, 200, {
            access_token: at,
            token_type: 'Bearer',
            expires_in: 300,
            refresh_token: rt,
            scope: stored.scopes.join(' ')
          })
        }
        if (grantType === 'refresh_token') {
          const rt = form.get('refresh_token') || ''
          const resource = form.get('resource') || ''
          const reqScopes = (form.get('scope') || '').split(/\s+/).filter(Boolean)
          const chain = oidcChains.get(rt)
          if (!chain || chain.revoked || chain.usedRts.has(rt) || chain.currentRt !== rt || chain.clientId !== clientId) {
            if (chain) chain.revoked = true
            return sendJson(res, 400, { error: 'invalid_grant' })
          }
          if (resource && !chain.approvedResources.has(resource)) {
            return sendJson(res, 400, { error: 'invalid_target' })
          }
          if (reqScopes.some(s => !chain.approvedScopes.has(s))) {
            return sendJson(res, 400, { error: 'invalid_scope' })
          }
          chain.usedRts.add(rt)
          const nextRt = randTok('dxrt')
          chain.currentRt = nextRt
          oidcChains.set(nextRt, chain)
          const at = randTok('dxat')
          oidcAccessTokens.set(at, { clientId, aud: resource, scopes: reqScopes, sub: oidcSubject, name: oidcName })
          return sendJson(res, 200, {
            access_token: at,
            token_type: 'Bearer',
            expires_in: 300,
            refresh_token: nextRt,
            scope: reqScopes.join(' ')
          })
        }
        return sendJson(res, 400, { error: 'unsupported_grant_type' })
      }
      if (pathname === '/revoke' && req.method === 'POST') {
        const form = new URLSearchParams(await readBody(req))
        const chain = oidcChains.get(form.get('token') || '')
        if (chain && chain.clientId === form.get('client_id')) chain.revoked = true
        return sendJson(res, 200, { revoked: true })
      }
      if (pathname === '/userinfo' && req.method === 'GET') {
        const authInfo = resolveAuth(req)
        if (!authInfo) return sendJson(res, 401, { error: 'unauthorized' })
        return sendJson(res, 200, { sub: authInfo.sub, name: authInfo.name })
      }
    }

    // Record /open/v1/* traffic
    state.requestCount++
    state.requests.push({
      method: req.method,
      pathname,
      query: Object.fromEntries(url.searchParams.entries()),
      authenticated: authed,
      hasCookie: Boolean(req.headers.cookie)
    })
    if (state.requests.length > 100) state.requests.shift()

    // Optional deterministic in-process hold hook for testing in-flight revocation races.
    const holdIdx = heldWaiters.findIndex(w => !w.matched && w.predicate({ method: req.method, pathname, query: url.searchParams }))
    if (holdIdx >= 0) {
      const waiter = heldWaiters[holdIdx]
      waiter.matched = true
      waiter.onEntered({ method: req.method, pathname, query: Object.fromEntries(url.searchParams.entries()) })
      await waiter.gate
      if (res.writableEnded || res.destroyed) return
    }

    if (pathname === '/open/v1/timeout' || state.mode === 'timeout') {
      const delay = Number(url.searchParams.get('ms')) || state.timeoutMs
      const timer = setTimeout(() => {
        pendingTimers.delete(timer)
        if (!res.writableEnded) {
          sendJson(res, 200, { delayed: true, delayMs: delay })
        }
      }, delay)
      pendingTimers.add(timer)
      req.on('close', () => {
        clearTimeout(timer)
        pendingTimers.delete(timer)
      })
      return
    }

    if (state.mode === 'unavailable') return sendJson(res, 503, { error: 'unavailable' })

    if (pathname === '/open/v1/echo') {
      let body = ''
      try { body = await readBody(req) } catch { return sendJson(res, 413, { error: 'too_large' }) }
      return sendJson(res, 200, {
        ok: true,
        method: req.method,
        pathname,
        query: Object.fromEntries(url.searchParams.entries()),
        authenticated: authed,
        receivedCookie: req.headers.cookie || null,
        receivedHeaders: Object.keys(req.headers).sort(),
        body
      })
    }

    if (pathname === '/open/v1/style' && req.method === 'GET') {
      return sendJson(res, 200, { version: 'mock-style-1', css: SYNTHETIC_STYLE_CSS })
    }

    // M15 #339. Manuscript format specification (matches Dengxia OpenWorks.cs GET /open/v1/format — unauthenticated).
    if (pathname === '/open/v1/format' && req.method === 'GET') {
      return sendJson(res, 200, getFormatSpec())
    }

    // M15 #339. Manuscript volume typeset check (matches Dengxia OpenWorks.cs POST /open/v1/works/check).
    if (pathname === '/open/v1/works/check' && req.method === 'POST') {
      state.checkRequestCount++
      const authInfo = resolveAuth(req)
      if (!authInfo) {
        return sendJson(res, 401, { error: 'unauthorized', message: '需要提供访问令牌' }, { 'WWW-Authenticate': 'Bearer' })
      }
      if (!Array.isArray(authInfo.scopes) || !authInfo.scopes.includes('dengxia:works')) {
        return sendJson(res, 403, { error: 'insufficient_scope', message: '当前令牌未授予 dengxia:works 范围' })
      }
      const now = Date.now()
      while (checkWindow.length > 0 && now - checkWindow[0] >= 60_000) checkWindow.shift()
      if (checkWindow.length >= state.checkRateLimit) {
        return sendJson(res, 429, { error: 'rate_limited', message: '试排频率超过上限，请稍后再试' }, { 'Retry-After': '60' })
      }
      checkWindow.push(now)

      let rawBody = ''
      try {
        rawBody = await readBody(req, MAX_REQUEST_BYTES)
      } catch {
        return sendJson(res, 413, { error: 'payload_too_large', message: '请求体超过上限' })
      }
      if (rawBody.includes('\0') || rawBody.includes('\\u0000')) {
        return sendJson(res, 400, { error: 'invalid_request', message: '请求内容包含非法空字符' })
      }
      let body
      try {
        body = JSON.parse(rawBody || 'null')
      } catch {
        return sendJson(res, 400, { error: 'invalid_request', message: 'JSON 格式不对' })
      }
      if (!body || typeof body !== 'object') {
        return sendJson(res, 400, { error: 'invalid_request', message: '请求体不能为空' })
      }
      if (body.script !== undefined && body.script !== null && !['hans', 'hant', 'zh-Hans', 'zh-Hant'].includes(body.script)) {
        return sendJson(res, 400, { error: 'invalid_script', message: 'script 只接受 hans 或 hant' })
      }
      const checked = checkWorkVolume({
        volume: body.volume,
        title: body.title,
        markdown: body.markdown,
        script: body.script === 'hant' || body.script === 'zh-Hant' ? 'zh-Hant' : 'zh-Hans',
        page: body.page
      })
      if (checked.preview && state.mode === 'malicious') {
        checked.preview = {
          ...checked.preview,
          html: checked.preview.html + '\n' + MALICIOUS_FRAGMENT_PAYLOAD
        }
      }
      return sendJson(res, 200, checked)
    }

    // M15 #340. Full OpenWorks.cs protocol endpoints under /open/v1/works* and /open/v1/w*.
    const requireWorksAuth = () => {
      const authInfo = resolveAuth(req)
      if (!authInfo) {
        sendJson(res, 401, { error: 'unauthorized', message: '需要提供访问令牌' }, { 'WWW-Authenticate': 'Bearer' })
        return null
      }
      if (!Array.isArray(authInfo.scopes) || !authInfo.scopes.includes('dengxia:works')) {
        sendJson(res, 403, { error: 'insufficient_scope', message: '当前令牌未授予 dengxia:works 范围' })
        return null
      }
      return authInfo
    }

    const readJsonBody = async () => {
      let rawBody = ''
      try {
        rawBody = await readBody(req, MAX_REQUEST_BYTES)
      } catch {
        sendJson(res, 413, { error: 'payload_too_large', message: '请求体超过上限' })
        return undefined
      }
      if (!rawBody) return {}
      try {
        return JSON.parse(rawBody)
      } catch {
        sendJson(res, 400, { error: 'invalid_request', message: 'JSON 格式不对' })
        return undefined
      }
    }

    if (pathname === '/open/v1/works/groups' && req.method === 'GET') {
      const authInfo = requireWorksAuth()
      if (!authInfo) return
      return sendJson(res, 200, worksStore.listGroups())
    }

    if (pathname === '/open/v1/works' && req.method === 'GET') {
      const authInfo = requireWorksAuth()
      if (!authInfo) return
      return sendJson(res, 200, worksStore.listWorks(authInfo.sub))
    }

    if (pathname === '/open/v1/works' && req.method === 'POST') {
      const authInfo = requireWorksAuth()
      if (!authInfo) return
      const body = await readJsonBody()
      if (body === undefined) return
      if (worksStore.consumeFault('dropBeforeCreate')) {
        req.socket.destroy()
        return
      }
      const out = worksStore.createWork(authInfo.sub, body)
      if (worksStore.consumeFault('dropAfterCreate')) {
        req.socket.destroy()
        return
      }
      return sendJson(res, out.status, out.body)
    }

    const workSegs = pathname.split('/').filter(Boolean)
    if (workSegs[0] === 'open' && workSegs[1] === 'v1' && workSegs[2] === 'works' && workSegs.length >= 4) {
      const workId = workSegs[3]
      if (workSegs.length === 4 && req.method === 'GET') {
        const authInfo = requireWorksAuth()
        if (!authInfo) return
        const detail = worksStore.getWork(authInfo.sub, workId)
        return detail ? sendJson(res, 200, detail) : sendJson(res, 404, { error: 'not_found' })
      }
      if (workSegs.length === 5 && workSegs[4] === 'versions' && req.method === 'POST') {
        const authInfo = requireWorksAuth()
        if (!authInfo) return
        const body = await readJsonBody()
        if (body === undefined) return
        if (worksStore.consumeFault('dropBeforeCreate')) {
          req.socket.destroy()
          return
        }
        const out = worksStore.createVersion(authInfo.sub, workId, body)
        if (worksStore.consumeFault('dropAfterCreate')) {
          req.socket.destroy()
          return
        }
        return sendJson(res, out.status, out.body)
      }
      if (workSegs.length === 5 && workSegs[4] === 'groups' && req.method === 'PUT') {
        const authInfo = requireWorksAuth()
        if (!authInfo) return
        const body = await readJsonBody()
        if (body === undefined) return
        const out = worksStore.changeGroups(authInfo.sub, workId, body)
        return sendJson(res, out.status, out.body)
      }
      if (workSegs.length === 5 && workSegs[4] === 'withdraw' && req.method === 'POST') {
        const authInfo = requireWorksAuth()
        if (!authInfo) return
        const out = worksStore.withdrawWork(authInfo.sub, workId)
        return sendJson(res, out.status, out.body)
      }
      if (workSegs.length === 8 && workSegs[4] === 'versions' && workSegs[6] === 'volumes' && req.method === 'PUT') {
        const authInfo = requireWorksAuth()
        if (!authInfo) return
        const verNum = Number(workSegs[5])
        if (!Number.isInteger(verNum) || verNum < 1) return sendJson(res, 400, { error: 'invalid_version' })
        const body = await readJsonBody()
        if (body === undefined) return
        const out = worksStore.uploadVolume(authInfo.sub, workId, verNum, workSegs[7], body)
        return sendJson(res, out.status, out.body)
      }
      if (workSegs.length === 7 && workSegs[4] === 'versions' && workSegs[6] === 'finish' && req.method === 'POST') {
        const authInfo = requireWorksAuth()
        if (!authInfo) return
        const verNum = Number(workSegs[5])
        if (!Number.isInteger(verNum) || verNum < 1) return sendJson(res, 400, { error: 'invalid_version' })
        const out = worksStore.finishVersion(authInfo.sub, workId, verNum)
        if (worksStore.consumeFault('dropAfterFinish')) {
          req.socket.destroy()
          return
        }
        return sendJson(res, out.status, out.body)
      }
      if (workSegs.length === 7 && workSegs[4] === 'versions' && workSegs[6] === 'publish' && req.method === 'POST') {
        const authInfo = requireWorksAuth()
        if (!authInfo) return
        const verNum = Number(workSegs[5])
        if (!Number.isInteger(verNum) || verNum < 1) return sendJson(res, 400, { error: 'invalid_version' })
        const body = await readJsonBody()
        if (body === undefined) return
        const failStatus = worksStore.consumeFault('failPublishHttp')
        if (Number.isInteger(failStatus) && failStatus >= 400) {
          return sendJson(res, failStatus, { error: 'publish_failed', message: '模拟上架失败' })
        }
        if (worksStore.consumeFault('dropBeforePublish')) {
          req.socket.destroy()
          return
        }
        const out = worksStore.publishVersion(authInfo.sub, workId, verNum, body)
        if (worksStore.consumeFault('dropAfterPublish')) {
          req.socket.destroy()
          return
        }
        return sendJson(res, out.status, out.body)
      }
      if (workSegs.length === 7 && workSegs[4] === 'versions' && workSegs[6] === 'recall' && req.method === 'POST') {
        const authInfo = requireWorksAuth()
        if (!authInfo) return
        const verNum = Number(workSegs[5])
        if (!Number.isInteger(verNum) || verNum < 1) return sendJson(res, 400, { error: 'invalid_version' })
        const out = worksStore.recallVersion(authInfo.sub, workId, verNum)
        return sendJson(res, out.status, out.body)
      }
    }

    if (pathname === '/open/v1/w' && req.method === 'GET') {
      const memberGroups = authed ? worksStore.getState().groups.map(g => g.id) : []
      return sendJson(res, 200, worksStore.listReadableWorks(memberGroups))
    }
    if (workSegs[0] === 'open' && workSegs[1] === 'v1' && workSegs[2] === 'w' && workSegs.length === 4 && req.method === 'GET') {
      const memberGroups = authed ? worksStore.getState().groups.map(g => g.id) : []
      const found = worksStore.getReadableWork(workSegs[3], memberGroups)
      return found ? sendJson(res, 200, found) : sendJson(res, 404, { error: 'not_found' })
    }

    if (pathname === '/open/v1/me' && req.method === 'GET') {
      if (!authed) return sendJson(res, 401, { error: 'unauthorized' })
      return sendJson(res, 200, {
        authenticated: true,
        user: { id: 'mock-reader-1', name: '研习读者（本机样例）' },
        groups: ['yanxi']
      })
    }

    if (pathname === '/open/v1/books' && req.method === 'GET') {
      const visible = books.filter(b => isBookVisible(b, authed)).map(summarizeBook)
      return sendJson(res, 200, { books: visible })
    }

    if (pathname === '/open/v1/find' && req.method === 'GET') {
      const q = (url.searchParams.get('q') || '').trim()
      const bookFilter = (url.searchParams.get('book') || '').trim()
      const rawLimit = url.searchParams.get('limit')
      const rawCursor = (url.searchParams.get('cursor') || '').trim()
      if (!q) return sendJson(res, 400, { error: 'missing_query' })
      let limit = 50
      if (rawLimit !== null && rawLimit !== '') {
        if (!/^[1-9][0-9]{0,2}$/.test(rawLimit)) return sendJson(res, 400, { error: 'invalid_limit' })
        limit = Math.min(50, Math.max(1, Number(rawLimit)))
      }
      const parsedCursor = parseSearchCursor(rawCursor)
      if (!parsedCursor) return sendJson(res, 400, { error: 'invalid_cursor' })

      let targetBooks
      if (bookFilter) {
        const book = books.find(b => b.id === bookFilter)
        if (!book || !isBookVisible(book, authed)) {
          return sendJson(res, 404, { error: 'not_found' })
        }
        targetBooks = [book]
      } else {
        targetBooks = books.filter(b => isBookVisible(b, authed))
      }

      const hits = []
      let nextCursor = null
      const qLen = codePointLength(q)

      outer:
      for (const book of targetBooks) {
        for (let volIdx = 0; volIdx < book.volumes.length; volIdx++) {
          if (bookFilter && volIdx < parsedCursor.volIdx) continue
          const vol = book.volumes[volIdx]
          const text = vol.plainText
          const minCp = bookFilter && volIdx === parsedCursor.volIdx ? parsedCursor.minCp : 0
          const startPos = advanceToCodePoint(text, minCp)
          if (!startPos.reached) continue
          const cursorState = { utf16: startPos.utf16, cp: startPos.cp }
          let fromUtf16 = startPos.utf16

          while (fromUtf16 < text.length) {
            const idx = text.indexOf(q, fromUtf16)
            if (idx < 0) break
            // Never align a match in the middle of a surrogate pair.
            if (idx > 0 && text.charCodeAt(idx) >= 0xdc00 && text.charCodeAt(idx) <= 0xdfff &&
              text.charCodeAt(idx - 1) >= 0xd800 && text.charCodeAt(idx - 1) <= 0xdbff) {
              fromUtf16 = idx + 1
              continue
            }
            advanceUtf16To(text, idx, cursorState)
            const startCp = cursorState.cp
            if (hits.length >= limit) {
              if (bookFilter) nextCursor = `${volIdx}:${startCp}`
              break outer
            }
            const endUtf16 = Math.min(text.length, idx + q.length)
            advanceUtf16To(text, endUtf16, cursorState)
            const endCp = Math.max(startCp + qLen, cursorState.cp)
            const snippetStart = Math.max(0, startCp - 12)
            const snippetEnd = Math.min(vol.codePointLength, endCp + 16)
            hits.push({
              bookId: book.id,
              bookTitle: book.title,
              edition: book.edition,
              visibility: book.visibility,
              volumeId: vol.id,
              volumeTitle: vol.title,
              contentVersion: vol.contentVersion,
              contentDigest: vol.contentDigest,
              start: startCp,
              end: endCp,
              snippet: sliceCodePoints(text, snippetStart, snippetEnd).replaceAll('\n', ' '),
              pointer: `longe://dengxia/${book.id}/${vol.id}:${startCp}-${endCp}`
            })
            fromUtf16 = endUtf16
          }
        }
      }
      return sendJson(res, 200, { query: q, hits, nextCursor })
    }

    // /open/v1/books/{book}...
    const segs = pathname.split('/').filter(Boolean)
    if (segs[0] === 'open' && segs[1] === 'v1' && segs[2] === 'books' && segs.length >= 4 && req.method === 'GET') {
      const book = books.find(b => b.id === segs[3])
      if (!book || !isBookVisible(book, authed)) {
        return sendJson(res, 404, { error: 'not_found' })
      }
      if (segs.length === 4) {
        return sendJson(res, 200, summarizeBook(book))
      }
      if (segs.length === 5 && segs[4] === 'guide') {
        return sendJson(res, 200, { bookId: book.id, title: book.title, guide: book.guide })
      }
      const vol = book.volumes.find(v => v.id === segs[4])
      if (!vol) return sendJson(res, 404, { error: 'volume_not_found' })
      if (segs.length === 5) {
        const html = state.mode === 'malicious'
          ? vol.html + '\n' + MALICIOUS_FRAGMENT_PAYLOAD
          : vol.html
        return sendJson(res, 200, {
          bookId: book.id,
          bookTitle: book.title,
          edition: book.edition,
          visibility: book.visibility,
          volumeId: vol.id,
          volumeTitle: vol.title,
          contentVersion: vol.contentVersion,
          contentDigest: vol.contentDigest,
          codePointLength: vol.codePointLength,
          html
        })
      }
      if (segs.length === 6 && segs[5] === 'text') {
        const partsParam = url.searchParams.get('parts')
        const ranges = parsePartsParam(partsParam)
        if (!ranges) return sendJson(res, 400, { error: 'invalid_parts' })
        const parts = ranges.map(({ start, end }) => ({
          start,
          end,
          text: sliceCodePoints(vol.plainText, start, end),
          pointer: `longe://dengxia/${book.id}/${vol.id}:${start}-${end}`
        }))
        return sendJson(res, 200, {
          bookId: book.id,
          bookTitle: book.title,
          visibility: book.visibility,
          volumeId: vol.id,
          volumeTitle: vol.title,
          contentVersion: vol.contentVersion,
          contentDigest: vol.contentDigest,
          codePointLength: vol.codePointLength,
          parts
        })
      }
    }

    return sendJson(res, 404, { error: 'not_found', pathname })
  })

  return new Promise((resolve, reject) => {
    server.once('error', reject)
    server.listen(port, '127.0.0.1', () => {
      const addr = server.address()
      const boundPort = typeof addr === 'object' && addr ? addr.port : port
      const origin = `http://127.0.0.1:${boundPort}`
      boundOrigin = origin
      resolve({
        port: boundPort,
        origin,
        validToken,
        readOnlyToken,
        setBookVisibility(bookId, visible) {
          if (visible) hiddenBooks.delete(bookId)
          else hiddenBooks.add(bookId)
        },
        setCheckRateLimit(limit, resetWindow = false) {
          state.checkRateLimit = limit
          if (resetWindow) checkWindow.length = 0
        },
        resetCheckRateWindow() {
          checkWindow.length = 0
        },
        updateVolumeText,
        getVolume(bookId, volumeId) {
          const b = books.find(x => x.id === bookId)
          const v = b?.volumes.find(x => x.id === volumeId)
          return v ? { ...v } : null
        },
        holdNext(predicate = () => true) {
          let onEntered, release
          const entered = new Promise(r => { onEntered = r })
          const gate = new Promise(r => { release = r })
          const entry = { predicate, matched: false, onEntered, gate, release }
          heldWaiters.push(entry)
          return {
            entered,
            release() {
              const i = heldWaiters.indexOf(entry)
              if (i >= 0) heldWaiters.splice(i, 1)
              release()
            }
          }
        },
        setMode(mode, timeoutMs) {
          state.mode = mode
          if (Number.isInteger(timeoutMs) && timeoutMs >= 50) state.timeoutMs = timeoutMs
        },
        setWorksFaults(patch) {
          worksStore.setFaults(patch)
        },
        configureWorks(patch) {
          worksStore.configure(patch)
        },
        getWorksState() {
          return worksStore.getState()
        },
        reset() {
          releaseAllHolds()
          books = createSyntheticCorpus()
          hiddenBooks.clear()
          checkWindow.length = 0
          worksStore.reset()
          state.mode = 'normal'
          state.timeoutMs = options.timeoutMs ?? 36000
          state.checkRateLimit = options.checkRateLimit ?? 60
          state.requestCount = 0
          state.checkRequestCount = 0
          state.requests.length = 0
        },
        getState() {
          return {
            mode: state.mode,
            timeoutMs: state.timeoutMs,
            checkRateLimit: state.checkRateLimit,
            hiddenBooks: [...hiddenBooks],
            requestCount: state.requestCount,
            checkRequestCount: state.checkRequestCount,
            requests: [...state.requests]
          }
        },
        close() {
          releaseAllHolds()
          for (const t of pendingTimers) clearTimeout(t)
          pendingTimers.clear()
          return new Promise(done => server.close(() => done()))
        }
      })
    })
  })
}

const isMain = process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]
if (isMain) {
  const port = Number(process.argv[2] || 17420)
  const srv = await startMockDengxiaServer({ port })
  process.stdout.write(JSON.stringify({ ready: true, origin: srv.origin, port: srv.port }) + '\n')
  const shutdown = async () => {
    await srv.close()
    process.exit(0)
  }
  process.on('SIGINT', shutdown)
  process.on('SIGTERM', shutdown)
}
