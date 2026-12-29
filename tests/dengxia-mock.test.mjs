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
