import assert from 'node:assert/strict'
import { after, before, test } from 'node:test'
import { chromium } from 'playwright-core'
import { document, line, slides, word, words, workbook, zip } from '../../tools/lg/whiteboard.mjs'
import { POLICY, chrome, source } from './whiteboard-harness.mjs'

// Whiteboard S-2, R-6, R-7 / A-2, A-10 (D-128). What 「打开看看」 makes of a file, with the page's own modules in a page
// that has the policy of a Longe application. The files are made here and hold nothing real.
let browser, page
const asked = [], errors = []
before(async () => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  page = await browser.newPage()
  page.on('pageerror', error => errors.push(error.message))
  page.on('request', request => asked.push(request.url()))
  // From an address of its own: Chrome fails on a blocked way out of a frame when the page around it is about:blank.
  await page.route('http://whiteboard.invalid/', route => route.fulfill({ contentType: 'text/html; charset=utf-8', headers: { 'Content-Security-Policy': POLICY },
    body: `<!doctype html><body><div id="say"></div><div id="tip"></div><main id="here"></main>
      <script>${source('dom.js')}\n${source('markdown.js')}\n${source('office.js')}\nwindow.previewFile = previewFile</script></body>` }))
  await page.goto('http://whiteboard.invalid/')
})
after(() => browser?.close())

const look = (name, bytes) => page.evaluate(async ([name, data]) => {
  try {
    const { view, note = '' } = await window.previewFile(name, Uint8Array.from(atob(data), char => char.charCodeAt(0)))
    document.querySelector('#here').replaceChildren(view)
    await new Promise(done => setTimeout(done, 150))
    return { text: view.textContent, html: view.outerHTML, tag: view.tagName, note }
  } catch (error) { return { error: error.message } }
}, [name, Buffer.from(bytes).toString('base64')])

test('a Word document shows its headings, lists, table and picture', async () => {
  const seen = await look('安排.docx', document())
  assert.match(seen.html, /<h1[^>]*>读书会安排<\/h1>/)
  assert.match(seen.html, /<ul><li>借场地<\/li><li>贴海报<\/li><\/ul>/)
  assert.match(seen.html, /font-weight: ?700/)
  assert.deepEqual([(seen.html.match(/<td/g) || []).length, (seen.html.match(/<img src="data:image\/png/g) || []).length], [4, 1])
  assert.match(seen.note, /共 2 张图片，显示了 1 张/)
  // An address in a document is only text.
  assert.ok(seen.text.includes('报名地址') && !seen.html.includes('example.invalid') && !seen.html.includes('href'))
})

test('R-7: a nested list returns to the same outer list', async () => {
  const point = (name, level) => line(name, `<w:pPr><w:numPr><w:ilvl w:val="${level}"/><w:numId w:val="1"/></w:numPr></w:pPr>`)
  const data = zip(word(point('准备', 0) + point('借场地', 1) + point('开始', 0)))
  const seen = await look('步骤.docx', data)
  assert.ok(seen.html.includes('<ul><li>准备<ul><li>借场地</li></ul></li><li>开始</li></ul>'), seen.html)
})

test('R-7: workbook values retain long numbers, small percentages and midnight', async () => {
  const sheet = '<row r="1"><c r="A1"><v>1234567890123</v></c><c r="B1" s="2"><v>0.0000123</v></c><c r="C1" s="4"><v>0</v></c></row>'
  await look('数值.xlsx', workbook([['一月', sheet]]))
  assert.deepEqual(await page.locator('#here td').allTextContents(), ['1234567890123', '0.00123%', '00:00'])
})

test('a workbook shows dates, times, percentages and its visible sheets', async () => {
  const first = `<row r="1">${words('A1', '日子')}${words('B1', '到场')}</row><row r="2"><c r="A2" s="1"><v>46388</v></c><c r="B2" s="2"><v>0.25</v></c></row>
    <row r="3"><c r="A3" s="3"><v>46387.9999999</v></c><c r="B3" s="4"><v>0.7083333</v></c></row>`
  const seen = await look('名单.xlsx', workbook([['一月', first], ['二月', `<row r="1">${words('A1', '第二张')}</row>`], ['底稿', `<row r="1">${words('A1', '不给看的')}</row>`, true]]))
  assert.match(seen.text, /2027-01-01/)
  assert.match(seen.text, /25%/)
  // The last moment of a day stays in that day, and a rounded fraction still is five o'clock.
  assert.ok(seen.text.includes('2026-12-31 23:59') && seen.text.includes('17:00'), seen.text)
  assert.ok(!seen.text.includes('不给看的') && /隐藏/.test(seen.note), seen.note)
  await page.getByRole('tab', { name: '二月' }).click()
  assert.match(await page.locator('#here').innerText(), /第二张/)
  // Files from old Macs count from 1904.
  assert.match((await look('旧.xlsx', workbook([['甲', '<row r="1"><c r="A1" s="1"><v>1</v></c></row>']], true))).text, /1904-01-02/)
})

test('slides come in the order of the presentation, with their notes', async () => {
  const { text } = await look('介绍.pptx', slides())
  assert.ok(text.indexOf('先讲的') >= 0 && text.indexOf('先讲的') < text.indexOf('后讲的'), text)
  assert.match(text, /备注：记得放报名表/)
})

test('text files: separators, quotes and old encodings', async () => {
  await look('型号.csv', '屏幕 15";2\r\n"带""引号";3')
  assert.deepEqual(await page.locator('#here td').allTextContents(), ['屏幕 15"', '2', '带"引号', '3'])
  await look('引号.csv', '名称,"甲;乙;丙"\n北京,上海')
  assert.deepEqual(await page.locator('#here td').allTextContents(), ['名称', '甲;乙;丙', '北京', '上海'])
  const commas = await look('数据.csv', '名称,说明\n"甲,乙","第一行\n第二行"\n')
  assert.ok(commas.text.includes('甲,乙') && commas.text.includes('第一行\n第二行'))
  assert.equal((await look('分号.csv', 'a;b;c\n1;2;3\n')).html.match(/<td/g).length, 6)
  assert.equal((await look('旧.txt', Buffer.from([0xD6, 0xD0, 0xCE, 0xC4]))).text, '中文')
  assert.equal((await look('宽.txt', Buffer.concat([Buffer.from([0xFF, 0xFE]), Buffer.from('你好', 'utf16le')]))).text, '你好')
  assert.match((await look('长.csv', Array.from({ length: 600 }, (_, n) => `${n},x`).join('\n'))).note, /共 600 行，?.*500/)
  assert.ok((await look('假.txt', 'abc\0def')).error)
})

test('nothing in a file becomes a tag, a script or a request', async () => {
  const evil = '<img src=x onerror="window.hit=1"><script>window.hit=1</script>', quoted = evil.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('"', '&quot;')
  for (const [name, bytes] of [['a.csv', `"${evil.replaceAll('"', '""')}",b\n`], ['a.txt', evil], ['a.md', `# ${evil}\n\n[点这里](javascript:window.hit=1) ![图](https://example.invalid/a.png)`],
    ['a.docx', zip(word(line(quoted)))], ['a.xlsx', workbook([['甲', `<row r="1">${words('A1', quoted)}</row>`]])]]) {
    const seen = await look(name, bytes)
    assert.ok(!seen.error && seen.text.includes('<img src=x'), `${name}: ${seen.error || seen.text.slice(0, 80)}`)
    assert.equal(await page.locator('#here img, #here script, #here [onerror], #here a[href^="javascript"]').count(), 0, name)
  }
  const web = await look('页面.html', `<!doctype html><meta http-equiv="refresh" content="0;url=https://example.invalid/out"><link rel="stylesheet" href="https://example.invalid/a.css"><img src="https://example.invalid/b.png"><script>parent.hit=1</script><h1>网页</h1>
    <p><a href="https://example.invalid/same">同一格打开</a></p><p><a href="https://example.invalid/new" target="_blank">另开一页</a></p>
    <form action="https://example.invalid/form"><button>交出去</button></form>`)
  assert.equal(web.tag, 'IFRAME')
  assert.match(web.html, /sandbox=""/)
  assert.match(web.note, /脚本不运行/)
  // Each way out is tried; after one of them the frame may be empty, so the page is shown again for the next.
  for (const way of ['另开一页', '交出去', '同一格打开']) {
    await page.frameLocator('#here iframe').getByText(way).click()
    await page.waitForTimeout(300)
  }
  assert.equal(browser.contexts().flatMap(one => one.pages()).length, 1)
  assert.equal(await page.evaluate(() => window.hit), undefined)
  assert.deepEqual(asked.filter(url => !/^(data:|about:|http:\/\/whiteboard\.invalid\/$)/.test(url)), [])
  assert.deepEqual(errors, [])
})

test('a broken or swollen archive says why in words', async () => {
  const whole = document(), reasons = [
    await look('不是.xlsx', 'this is no archive'), await look('半份.docx', whole.subarray(0, whole.length >> 1)),
    await look('说谎.docx', zip(word(line('x')), { size: 0xFFFFFF00, packed: 0xFFFFFF00 })),
    await look('太多.docx', zip(Object.fromEntries(Array.from({ length: 4001 }, (_, n) => [`f${n}`, 'x'])))),
    await look('撑大.docx', zip({ 'word/document.xml': Buffer.alloc(31 << 20, 32) }))]
  for (const { error } of reasons) assert.match(error || '', /[一-鿿]/)
})
