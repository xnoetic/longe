#!/usr/bin/env node
// M15 #334 & #336. Local mock Dengxia HTTP server using purely synthetic books.
// Serves /open/v1/* endpoints (books, volume fragments, code-point text excerpts, paged search, style, guide, me, echo, timeout)
// plus local-only control endpoints under /__mock/* (visibility, volume-text, mode, state, reset).
// Usage: node tests/applications/dengxia-mock/server.mjs [port]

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
  let books = createSyntheticCorpus()
  const hiddenBooks = new Set(options.hiddenBooks || [])
  const heldWaiters = []
  const state = {
    mode: options.mode ?? 'normal', // 'normal' | 'malicious' | 'timeout' | 'unavailable'
    timeoutMs: options.timeoutMs ?? 36000,
    requestCount: 0,
    requests: []
  }

  function isAuthenticated(req) {
    const auth = req.headers.authorization || ''
    return auth === `Bearer ${validToken}`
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

    // Mock control plane (never under /open/v1/, unreachable from sandboxed apps).
    if (pathname.startsWith('/__mock/')) {
      if (pathname === '/__mock/state' && req.method === 'GET') {
        return sendJson(res, 200, {
          mode: state.mode,
          timeoutMs: state.timeoutMs,
          hiddenBooks: [...hiddenBooks],
          requestCount: state.requestCount,
          recentRequests: state.requests.slice(-20)
        })
      }
      if (pathname === '/__mock/reset' && req.method === 'POST') {
        releaseAllHolds()
        books = createSyntheticCorpus()
        hiddenBooks.clear()
        state.mode = 'normal'
        state.timeoutMs = options.timeoutMs ?? 36000
        state.requestCount = 0
        state.requests.length = 0
        return sendJson(res, 200, { ok: true })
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
      resolve({
        port: boundPort,
        origin,
        validToken,
        setBookVisibility(bookId, visible) {
          if (visible) hiddenBooks.delete(bookId)
          else hiddenBooks.add(bookId)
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
        reset() {
          releaseAllHolds()
          books = createSyntheticCorpus()
          hiddenBooks.clear()
          state.mode = 'normal'
          state.timeoutMs = options.timeoutMs ?? 36000
          state.requestCount = 0
          state.requests.length = 0
        },
        getState() {
          return {
            mode: state.mode,
            timeoutMs: state.timeoutMs,
            hiddenBooks: [...hiddenBooks],
            requestCount: state.requestCount,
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
