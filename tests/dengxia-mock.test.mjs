import assert from 'node:assert/strict'
import test from 'node:test'
import { LONG_VOLUME_HIT_COUNT, LONG_VOLUME_NEEDLE, sha256Hex } from './applications/dengxia-mock/corpus.mjs'
import { startMockDengxiaServer } from './applications/dengxia-mock/server.mjs'

// M15 #334 (S-83, A-145). Unit verification for local fake Dengxia HTTP server.
test('dengxia-mock serves 3 synthetic books (2 same-title, 1 group-only), excerpts, search, dynamic hiding, echo, malicious mode and timeout', async () => {
  const srv = await startMockDengxiaServer({ timeoutMs: 120 })
  try {
    const getJson = async (path, headers = {}) => {
      const res = await fetch(srv.origin + path, { headers })
      return { status: res.status, data: await res.json() }
    }

    // Guest sees 2 public books with identical title "山林考略" and distinct IDs; group-only book is hidden.
    const guestBooks = await getJson('/open/v1/books')
    assert.equal(guestBooks.status, 200)
    assert.deepEqual(guestBooks.data.books.map(b => b.id), ['shanlin-jia', 'shanlin-yi'])
    assert.equal(guestBooks.data.books[0].title, '山林考略')
    assert.equal(guestBooks.data.books[1].title, '山林考略')
    assert.equal(guestBooks.data.books[0].volumes.length, 2)

    // Guest cannot read or search group-only book.
    const hiddenRead = await getJson('/open/v1/books/qunzu-miben/v1')
    assert.equal(hiddenRead.status, 404)
    const guestSearchSecret = await getJson('/open/v1/find?q=QUNZU-SECRET-ALPHA-8821')
    assert.equal(guestSearchSecret.status, 200)
    assert.equal(guestSearchSecret.data.hits.length, 0)
    assert.equal((await getJson('/open/v1/find?q=QUNZU&book=qunzu-miben')).status, 404)

    // Authenticated member sees all 3 books and can read + search group-only book.
    const authHeader = { Authorization: `Bearer ${srv.validToken}` }
    const memberBooks = await getJson('/open/v1/books', authHeader)
    assert.equal(memberBooks.status, 200)
    assert.deepEqual(memberBooks.data.books.map(b => b.id), ['shanlin-jia', 'shanlin-yi', 'qunzu-miben'])
    const memberRead = await getJson('/open/v1/books/qunzu-miben/v1', authHeader)
    assert.equal(memberRead.status, 200)
    assert.equal(memberRead.data.visibility, 'group')
    assert.ok(memberRead.data.html.includes('QUNZU-SECRET-ALPHA-8821'))
    const memberSearch = await getJson('/open/v1/find?q=QUNZU-SECRET-ALPHA-8821', authHeader)
    assert.equal(memberSearch.data.hits.length, 1)
    assert.equal(memberSearch.data.hits[0].bookId, 'qunzu-miben')
    assert.ok(memberSearch.data.hits[0].pointer.startsWith('longe://dengxia/qunzu-miben/v1:'))

    // Code-point text excerpt aligns with search coordinates and preserves 4-byte surrogate code points.
    const findSurrogate = await getJson('/open/v1/find?q=𠀀字')
    assert.equal(findSurrogate.data.hits.length, 1)
    const hit = findSurrogate.data.hits[0]
    const excerpt = await getJson(`/open/v1/books/${hit.bookId}/${hit.volumeId}/text?parts=${hit.start}-${hit.end}`)
    assert.equal(excerpt.status, 200)
    assert.equal(excerpt.data.parts[0].text, '𠀀字')
    assert.equal(excerpt.data.parts[0].pointer, hit.pointer)

    // Invalid ranges rejected with 400.
    const badRange = await getJson('/open/v1/books/shanlin-jia/v1/text?parts=10-5')
    assert.equal(badRange.status, 400)

    // Dynamic visibility toggle hides shanlin-jia from list, read, text, and search.
    const hideRes = await fetch(srv.origin + '/__mock/visibility', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ bookId: 'shanlin-jia', visible: false })
    })
    assert.equal(hideRes.status, 200)
    assert.equal((await getJson('/open/v1/books/shanlin-jia/v1')).status, 404)
    assert.equal((await getJson('/open/v1/find?q=SHANLIN-JIA-V1')).data.hits.length, 0)
    assert.equal((await getJson('/open/v1/find?q=SHANLIN-JIA-V1&book=shanlin-jia')).status, 404)
    // Same-title shanlin-yi remains unaffected.
    assert.equal((await getJson('/open/v1/books/shanlin-yi/v1')).status, 200)
    assert.equal((await getJson('/open/v1/find?q=SHANLIN-YI-V1')).data.hits.length, 1)

    // Restore visibility & verify malicious mode injects script/event/style payloads.
    srv.setBookVisibility('shanlin-jia', true)
    srv.setMode('malicious')
    const malFrag = await getJson('/open/v1/books/shanlin-jia/v1')
    assert.equal(malFrag.status, 200)
    assert.ok(malFrag.data.html.includes('<script>'))
    assert.ok(malFrag.data.html.includes('onerror='))
    assert.ok(malFrag.data.html.includes('javascript:'))

    // Echo & timeout modes.
    srv.setMode('normal')
    const echo = await getJson('/open/v1/echo?tag=ok')
    assert.equal(echo.status, 200)
    assert.equal(echo.data.query.tag, 'ok')

    const t0 = Date.now()
    const slow = await getJson('/open/v1/timeout?ms=120')
    assert.equal(slow.status, 200)
    assert.equal(slow.data.delayed, true)
    assert.ok(Date.now() - t0 >= 100)
  } finally {
    await srv.close()
  }
})

// M15 #336. Long >64 KiB synthetic volume with CJK Extension B surrogate pairs, paged search, and runtime volume-text mutation.
test('dengxia-mock provides >70 KiB volume with extension CJK surrogate pairs, cursor-paged search (>20 hits), and runtime text mutation', async () => {
  const srv = await startMockDengxiaServer()
  try {
    const getJson = async path => {
      const res = await fetch(srv.origin + path)
      return { status: res.status, data: await res.json() }
    }

    // 1. shanlin-jia/v2 exceeds 70 KiB UTF-8, contains CJK Extension B non-BMP surrogate pairs, and matches SHA-256 contentDigest.
    const v2 = srv.getVolume('shanlin-jia', 'v2')
    assert.ok(v2)
    const utf8Size = Buffer.byteLength(v2.plainText, 'utf8')
    assert.ok(utf8Size > 70 * 1024, `expected v2 > 70 KiB UTF-8, got ${utf8Size} bytes`)
    assert.ok(Buffer.byteLength(v2.html, 'utf8') < 512 * 1024, 'v2 HTML must stay well under 1 MiB network cap')
    assert.ok(v2.plainText.includes('𠀁') && v2.plainText.includes('𪚥'), 'v2 must contain non-BMP extension CJK characters')
    assert.equal(v2.contentDigest, sha256Hex(v2.plainText))

    // 2. Cursor-paged search returns 20 + 5 = 25 hits with valid code-point ranges & rejects invalid cursors.
    const p1 = await getJson(`/open/v1/find?q=${encodeURIComponent(LONG_VOLUME_NEEDLE)}&book=shanlin-jia&limit=20`)
    assert.equal(p1.status, 200)
    assert.equal(p1.data.hits.length, 20)
    assert.equal(typeof p1.data.nextCursor, 'string')
    const p2 = await getJson(`/open/v1/find?q=${encodeURIComponent(LONG_VOLUME_NEEDLE)}&book=shanlin-jia&limit=20&cursor=${encodeURIComponent(p1.data.nextCursor)}`)
    assert.equal(p2.status, 200)
    assert.equal(p2.data.hits.length, LONG_VOLUME_HIT_COUNT - 20)
    assert.equal(p2.data.nextCursor, null)
    const allHits = [...p1.data.hits, ...p2.data.hits]
    assert.equal(allHits.length, LONG_VOLUME_HIT_COUNT)
    for (const h of [allHits[0], allHits[19], allHits[24]]) {
      const ex = await getJson(`/open/v1/books/shanlin-jia/${h.volumeId}/text?parts=${h.start}-${h.end}`)
      assert.equal(ex.status, 200)
      assert.equal(ex.data.parts[0].text, LONG_VOLUME_NEEDLE)
      assert.equal(ex.data.contentDigest, v2.contentDigest)
    }
    assert.equal((await getJson('/open/v1/find?q=松&book=shanlin-jia&cursor=bad')).status, 400)

    // 3. Runtime volume-text mutation via /__mock/volume-text changes contentVersion & contentDigest; /__mock/reset restores original.
    const editRes = await fetch(srv.origin + '/__mock/volume-text', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ bookId: 'shanlin-jia', volumeId: 'v2', appendText: '动态修订末段：RUNTIME_MUTATION_CANARY' })
    })
    assert.equal(editRes.status, 200)
    const edited = await editRes.json()
    assert.equal(edited.ok, true)
    assert.notEqual(edited.contentDigest, v2.contentDigest)
    assert.notEqual(edited.contentVersion, v2.contentVersion)
    assert.ok(edited.codePointLength > v2.codePointLength)

    const v2After = srv.getVolume('shanlin-jia', 'v2')
    assert.equal(v2After.contentDigest, edited.contentDigest)
    assert.equal(v2After.contentDigest, sha256Hex(v2After.plainText))

    const resetRes = await fetch(srv.origin + '/__mock/reset', { method: 'POST' })
    assert.equal(resetRes.status, 200)
    assert.equal(srv.getVolume('shanlin-jia', 'v2').contentDigest, v2.contentDigest)
  } finally {
    await srv.close()
  }
})

// M15 #339 Part 2. Format spec, works/check scope/auth/rate-limit, 3-issue detection, verbatim reading/preview parity & malicious preview injection.
test('dengxia-mock serves /open/v1/format and /open/v1/works/check aligned with Dengxia OpenWorks.cs', async () => {
  const srv = await startMockDengxiaServer({ checkRateLimit: 5 })
  try {
    // 1. GET /open/v1/format needs no auth and returns version, markdown, palettes, subjects, limits, notice.
    const fmtRes = await fetch(srv.origin + '/open/v1/format')
    assert.equal(fmtRes.status, 200)
    const fmt = await fmtRes.json()
    assert.match(fmt.version, /^[a-f0-9]{12}$/)
    assert.ok(fmt.markdown.includes('# 读者书稿文本格式说明'))
    assert.equal(fmt.palettes.length, 6)
    assert.equal(fmt.limits.maxRequestBytes, 1024 * 1024)
    assert.equal(fmt.notice.statements.length, 2)

    const postCheck = async (body, headers = {}) => {
      const res = await fetch(srv.origin + '/open/v1/works/check', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', ...headers },
        body: JSON.stringify(body)
      })
      return { status: res.status, data: await res.json() }
    }

    // 2. Auth & dengxia:works scope enforcement.
    assert.equal((await postCheck({ volume: '01', title: '测试', markdown: '# 测试 卷一\n\n正文。' })).status, 401)
    const ro = await postCheck(
      { volume: '01', title: '测试', markdown: '# 测试 卷一\n\n正文。' },
      { Authorization: `Bearer ${srv.readOnlyToken}` }
    )
    assert.equal(ro.status, 403)
    assert.equal(ro.data.error, 'insufficient_scope')

    const auth = { Authorization: `Bearer ${srv.validToken}` }

    // 3. Three representative Dengxia format issues detected with exact lines & codes.
    const bad1 = await postCheck({ volume: '01', title: '松风札记', markdown: '# 松风札记 卷一\n\n这里用了**加粗**标记。' }, auth)
    assert.equal(bad1.status, 200)
    assert.equal(bad1.data.ok, false)
    assert.equal(bad1.data.issues.length, 1)
    assert.equal(bad1.data.issues[0].code, 'unsupported_syntax')

    const bad2 = await postCheck({ volume: '02', title: '松风札记', markdown: '# 松风札记 卷二\n\n#### 四级标题\n\n正文。' }, auth)
    assert.equal(bad2.data.ok, false)
    assert.equal(bad2.data.issues[0].code, 'heading_too_deep')

    const bad3 = await postCheck({ volume: '03', title: '松风札记', markdown: '# 松风札记 卷三\n\n夹注（少了右括号。' }, auth)
    assert.equal(bad3.data.ok, false)
    assert.equal(bad3.data.issues[0].code, 'unmatched_paren')

    // 4. Clean check passes and preview paragraph matches reading fragment verbatim (A-67 against mock service).
    const readFrag = await (await fetch(srv.origin + '/open/v1/books/shanlin-jia/v1')).json()
    const clean = await postCheck({
      volume: '01',
      title: '山林考略',
      markdown: '# 山林考略 卷一\n\n> 晨雾起于松岗，清泉落于石涧，行者记其草木时序。\n\n原注：甲本独有哨兵标记 SHANLIN-JIA-V1，用于区分同名乙本。'
    }, auth)
    assert.equal(clean.status, 200)
    assert.equal(clean.data.ok, true)
    assert.equal(clean.data.issues.length, 0)
    assert.equal(clean.data.formatVersion, fmt.version)
    assert.ok(readFrag.html.includes('原注：</b>甲本独有哨兵标记 SHANLIN-JIA-V1，用于区分同名乙本。'))
    assert.ok(clean.data.preview.html.includes('原注：</b>甲本独有哨兵标记 SHANLIN-JIA-V1，用于区分同名乙本。'))

    // 5. Malicious mode injects script/event payloads into preview.html for sanitizer testing.
    srv.setMode('malicious')
    const mal = await postCheck({ volume: '01', title: '山林考略', markdown: '# 山林考略 卷一\n\n清风入竹林。' }, auth)
    assert.equal(mal.status, 200)
    assert.ok(mal.data.preview.html.includes('<script>'))

    // 6. Rate limit enforces 429 on the 6th call within 1 minute (limit = 5).
    srv.setMode('normal')
    const limited = await postCheck({ volume: '01', title: '山林考略', markdown: '# 山林考略 卷一\n\n超频测试。' }, auth)
    assert.equal(limited.status, 429)
    assert.equal(limited.data.error, 'rate_limited')
  } finally {
    await srv.close()
  }
})

// M15 #340. Full OpenWorks.cs publish protocol parity in dengxia-mock: live groups (no directLive leak),
// idempotent POST /open/v1/works & POST /versions, volume upload + digest verification, finish, publish (live vs review),
// recall, changeGroups, withdraw, /open/v1/w visibility, and deterministic fault-injection hooks.
test('dengxia-mock implements full OpenWorks.cs publish lifecycle, idempotency, visibility and fault hooks (#340)', async () => {
  const srv = await startMockDengxiaServer()
  try {
    const auth = { Authorization: `Bearer ${srv.validToken}`, 'Content-Type': 'application/json' }
    const roAuth = { Authorization: `Bearer ${srv.readOnlyToken}`, 'Content-Type': 'application/json' }
    const reqJson = async (method, path, body, headers = auth) => {
      const res = await fetch(srv.origin + path, {
        method,
        headers,
        body: body === undefined ? undefined : JSON.stringify(body)
      })
      return { status: res.status, data: await res.json().catch(() => ({})) }
    }

    // 1. Groups endpoint enforces auth + dengxia:works scope and NEVER leaks directLive.
    assert.equal((await reqJson('GET', '/open/v1/works/groups', undefined, {})).status, 401)
    assert.equal((await reqJson('GET', '/open/v1/works/groups', undefined, roAuth)).status, 403)
    const grpRes = await reqJson('GET', '/open/v1/works/groups')
    assert.equal(grpRes.status, 200)
    assert.equal(grpRes.data.groups.length, 2)
    assert.equal('directLive' in grpRes.data.groups[0], false)

    // 2. Create work -> idempotent repeat on same clientKey produces zero duplicate works/versions.
    const volBody = '# 松风清话 第一卷\n\n晨露微凉，竹影横斜。'
    const crypto = await import('node:crypto')
    const volDigest = crypto.createHash('sha256').update(volBody, 'utf8').digest('hex')
    const createPayload = {
      clientKey: '11111111-1111-4111-8111-111111111111',
      title: '松风清话',
      byline: '青衣客',
      about: '一卷合成测试书稿',
      subject: '',
      palette: 'mo',
      original: 'zh-Hans',
      notesInline: false,
      model: { used: true, volumes: ['01'], human_edited: false, totalParagraphs: 1, modelParagraphs: 1, modelRatio: 1 },
      references: [],
      volumes: [{ volume: '01', title: '第一卷', digest: volDigest }]
    }
    const c1 = await reqJson('POST', '/open/v1/works', createPayload)
    assert.equal(c1.status, 200)
    assert.equal(c1.data.state, 'uploading')
    assert.equal((await reqJson('POST', '/open/v1/works', { ...createPayload, subject: '笔记' })).data.error, 'invalid_subject')
    assert.equal((await reqJson('POST', '/open/v1/works', { ...createPayload, clientKey: 'not-a-guid' })).data.error, 'invalid_client_key')
    assert.equal('clientKey' in (await reqJson('GET', '/open/v1/works')).data.works[0], false)
    assert.equal(c1.data.version, 1)
    assert.deepEqual(c1.data.missing, ['01'])
    const workId = c1.data.work
    const c1Repeat = await reqJson('POST', '/open/v1/works', createPayload)
    assert.equal(c1Repeat.status, 200)
    assert.equal(c1Repeat.data.work, workId)
    assert.equal(c1Repeat.data.version, 1)
    assert.equal(srv.getWorksState().works.length, 1)

    // 3. Upload volume (rejects digest mismatch, accepts exact match) + finish -> ready.
    const badUp = await reqJson('PUT', `/open/v1/works/${workId}/versions/1/volumes/01`, { body: volBody + '改' })
    assert.equal(badUp.status, 422)
    assert.equal(badUp.data.error, 'digest_mismatch')
    const okUp = await reqJson('PUT', `/open/v1/works/${workId}/versions/1/volumes/01`, { body: volBody })
    assert.equal(okUp.status, 200)
    const fin = await reqJson('POST', `/open/v1/works/${workId}/versions/1/finish`, {})
    assert.equal(fin.status, 200)
    assert.equal(fin.data.state, 'ready')

    // 4. Publish requires confirmOriginal + confirmNoAdvice; group 2 enters review; recall returns to ready; group 1 goes live!
    const noAck = await reqJson('POST', `/open/v1/works/${workId}/versions/1/publish`, {
      groups: [1], digest: c1.data.digest, confirmOriginal: false, confirmNoAdvice: true
    })
    assert.equal(noAck.status, 400)
    const revPub = await reqJson('POST', `/open/v1/works/${workId}/versions/1/publish`, {
      groups: [2], digest: c1.data.digest, confirmOriginal: true, confirmNoAdvice: true
    })
    assert.equal(revPub.status, 200)
    assert.equal(revPub.data.state, 'review')
    const rec = await reqJson('POST', `/open/v1/works/${workId}/versions/1/recall`, {})
    assert.equal(rec.status, 200)
    assert.equal(rec.data.state, 'ready')
    const livePub = await reqJson('POST', `/open/v1/works/${workId}/versions/1/publish`, {
      groups: [1], digest: c1.data.digest, confirmOriginal: true, confirmNoAdvice: true
    })
    assert.equal(livePub.status, 200)
    assert.equal(livePub.data.state, 'live')

    // Readable via /open/v1/w/{work} when live.
    const wLive = await reqJson('GET', `/open/v1/w/${workId}`)
    assert.equal(wLive.status, 200)
    assert.equal(wLive.data.id, workId)

    // 5. Same-digest POST /versions is idempotent (no version 2 created!).
    const dupVer = await reqJson('POST', `/open/v1/works/${workId}/versions`, createPayload)
    assert.equal(dupVer.status, 200)
    assert.equal(dupVer.data.version, 1)
    assert.equal(srv.getWorksState().works[0].versions.length, 1)

    // 6. Change groups & withdraw -> /open/v1/w/{work} returns 404 after withdraw.
    const cg = await reqJson('PUT', `/open/v1/works/${workId}/groups`, { groups: [1, 2] })
    assert.equal(cg.status, 200)
    assert.deepEqual(cg.data.groups, [1, 2])
    const wdr = await reqJson('POST', `/open/v1/works/${workId}/withdraw`, {})
    assert.equal(wdr.status, 200)
    assert.equal(wdr.data.state, 'withdrawn')
    const wGone = await reqJson('GET', `/open/v1/w/${workId}`)
    assert.equal(wGone.status, 404)

    assert.equal((await reqJson('PUT', `/open/v1/works/${workId}/groups`, { groups: [1] })).status, 409)
    assert.equal((await reqJson('POST', `/open/v1/works/${workId}/withdraw`, {})).status, 409)

    // 6b. A new version must build on the latest digest; versions are listed newest first.
    const v2 = { ...createPayload, title: '松风清话', byline: '青衣客二' }
    assert.equal((await reqJson('POST', `/open/v1/works/${workId}/versions`, { ...v2, base: '0'.repeat(64) })).data.error, 'conflict')
    assert.equal((await reqJson('POST', `/open/v1/works/${workId}/versions`, { ...v2, base: c1.data.digest })).data.version, 2)
    assert.deepEqual((await reqJson('GET', `/open/v1/works/${workId}`)).data.versions.map(v => v.version), [2, 1])

    // 7. Fault hook dropAfterCreate writes on server then resets socket (one-shot).
    srv.setWorksFaults({ dropAfterCreate: true })
    await assert.rejects(() => reqJson('POST', '/open/v1/works', { ...createPayload, clientKey: '22222222-2222-4222-8222-222222222222' }))
    assert.equal(srv.getWorksState().works.length, 2)
  } finally {
    await srv.close()
  }
})
