import { mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { crc32, deflateRawSync } from 'node:zlib'

// S-2, S-8 of semantics/whiteboard. Files to drag onto a board, in a new temporary folder. All of it is made up. The
// browser tests of the whiteboard take their Office files from here too.

// ---- Office files, written by hand ----

export function zip(entries, change = {}) {
  const bodies = [], index = []
  let at = 0
  for (const [name, content] of Object.entries(entries)) {
    const title = Buffer.from(name), plain = Buffer.from(content), packed = deflateRawSync(plain), size = change.size ?? plain.length
    const facts = Buffer.alloc(26)
    facts.writeUInt16LE(20, 0); facts.writeUInt16LE(0x0800, 2); facts.writeUInt16LE(8, 4)
    facts.writeUInt32LE(crc32(plain), 10); facts.writeUInt32LE(change.packed ?? packed.length, 14); facts.writeUInt32LE(size, 18); facts.writeUInt16LE(title.length, 22)
    bodies.push(Buffer.from('PK\x03\x04', 'latin1'), facts, title, packed)
    const tail = Buffer.alloc(14)
    tail.writeUInt32LE(at, 10)
    index.push(Buffer.from('PK\x01\x02\x14\x00', 'latin1'), facts, tail, title)
    at += 30 + title.length + packed.length
  }
  const list = Buffer.concat(index), end = Buffer.alloc(18), count = Object.keys(entries).length
  end.writeUInt16LE(count, 4); end.writeUInt16LE(count, 6); end.writeUInt32LE(list.length, 8); end.writeUInt32LE(at, 12)
  return Buffer.concat([...bodies, list, Buffer.from('PK\x05\x06', 'latin1'), end])
}
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAFgwJ/lYyY5wAAAABJRU5ErkJggg==', 'base64')
const OFFICE = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
const relations = targets => `<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">${Object.entries(targets).map(([id, [type, target, outside]]) => `<Relationship Id="${id}" Type="${OFFICE}/${type}" Target="${target}"${outside ? ' TargetMode="External"' : ''}/>`).join('')}</Relationships>`

export const word = body => ({ 'word/document.xml': `<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="${OFFICE}" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><w:body>${body}</w:body></w:document>` })
export const line = (text, before = '') => `<w:p>${before}<w:r><w:t>${text}</w:t></w:r></w:p>`
const cell = text => `<w:tc>${line(text)}</w:tc>`
export const document = () => zip({
  ...word(line('读书会安排', '<w:pPr><w:pStyle w:val="Heading1"/></w:pPr>') + '<w:p><w:r><w:rPr><w:b/></w:rPr><w:t>先定</w:t></w:r><w:r><w:t>日子</w:t></w:r></w:p>' +
    '<w:p><w:hyperlink r:id="out"><w:r><w:t>报名地址</w:t></w:r></w:hyperlink></w:p>' + ['借场地', '贴海报'].map(text => line(text, '<w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr></w:pPr>')).join('') +
    `<w:tbl><w:tr>${cell('地方')}${cell('能坐')}</w:tr><w:tr>${cell('活动室')}${cell('20 人')}</w:tr></w:tbl><w:p><w:r><w:drawing><a:blip r:embed="shown"/></w:drawing></w:r><w:r><w:drawing><a:blip r:embed="odd"/></w:drawing></w:r></w:p>`),
  'word/_rels/document.xml.rels': relations({ out: ['hyperlink', 'https://example.invalid/', true], shown: ['image', 'media/a.png'], odd: ['image', 'media/b.emf'] }),
  'word/numbering.xml': '<w:numbering xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:abstractNum w:abstractNumId="0"><w:lvl w:ilvl="0"><w:numFmt w:val="bullet"/></w:lvl></w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num></w:numbering>',
  'word/media/a.png': PNG, 'word/media/b.emf': 'not shown'
})

const SHEETS = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
export const words = (at, text) => `<c r="${at}" t="inlineStr"><is><t>${text}</t></is></c>`
export const workbook = (sheets, early = false) => zip({
  'xl/workbook.xml': `<workbook xmlns="${SHEETS}" xmlns:r="${OFFICE}"><workbookPr date1904="${early ? 1 : 0}"/><sheets>${sheets.map(([name, , hidden], n) => `<sheet name="${name}" sheetId="${n + 1}" r:id="s${n}"${hidden ? ' state="hidden"' : ''}/>`).join('')}</sheets></workbook>`,
  'xl/_rels/workbook.xml.rels': relations(Object.fromEntries(sheets.map((_, n) => ['s' + n, ['worksheet', `worksheets/sheet${n}.xml`]]))),
  'xl/styles.xml': `<styleSheet xmlns="${SHEETS}"><cellXfs count="5"><xf numFmtId="0"/><xf numFmtId="14"/><xf numFmtId="9"/><xf numFmtId="22"/><xf numFmtId="20"/></cellXfs></styleSheet>`,
  ...Object.fromEntries(sheets.map(([, rows], n) => [`xl/worksheets/sheet${n}.xml`, `<worksheet xmlns="${SHEETS}"><sheetData>${rows}</sheetData></worksheet>`]))
})

const SLIDES = `xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="${OFFICE}"`
const shape = (type, text) => `<p:sp><p:nvSpPr><p:cNvPr id="1" name="x"/><p:cNvSpPr/><p:nvPr><p:ph type="${type}"/></p:nvPr></p:nvSpPr><p:txBody><a:bodyPr/><a:p><a:r><a:t>${text}</a:t></a:r></a:p></p:txBody></p:sp>`
const slide = (title, body) => `<p:sld ${SLIDES}><p:cSld><p:spTree>${shape('title', title)}${shape('body', body)}</p:spTree></p:cSld></p:sld>`
export const slides = () => zip({
  'ppt/presentation.xml': `<p:presentation ${SLIDES}><p:sldIdLst><p:sldId id="256" r:id="b"/><p:sldId id="257" r:id="a"/></p:sldIdLst></p:presentation>`,
  'ppt/_rels/presentation.xml.rels': relations({ a: ['slide', 'slides/slide1.xml'], b: ['slide', 'slides/slide2.xml'] }),
  'ppt/slides/slide1.xml': slide('后讲的', '怎么报名'), 'ppt/slides/slide2.xml': slide('先讲的', '为什么办'),
  'ppt/slides/_rels/slide1.xml.rels': relations({ n: ['notesSlide', '../notesSlides/notesSlide1.xml'] }),
  'ppt/notesSlides/notesSlide1.xml': `<p:notes ${SLIDES}><p:cSld><p:spTree>${shape('body', '记得放报名表')}</p:spTree></p:cSld></p:notes>`
})

// ---- A board from elsewhere ----

const item = (id, kind, x, y, more) => ({ id, kind, x, y, w: 264, h: 0, title: '', body: '', color: '', ...more })
const board = { name: '旧书交换日', board: {
  frames: [{ id: 'f1', x: -32, y: -88, w: 980, h: 400, title: '先想清楚', note: '写在前面的一句说明', color: 'green' }, { id: 'f2', x: -32, y: 360, w: 1420, h: 420, title: '再排下去', note: '', color: 'amber' }],
  cards: [
    item('a', 'card', 0, 100, { title: '办一次旧书交换', status: 'discussing', owner: '组织者' }),
    item('b', 'card', 328, 0, { title: '在哪儿办', body: '活动室能借到吗？', status: 'open', parentId: 'a' }),
    item('c', 'card', 328, 140, { title: '一人带几本', parentId: 'a', status: 'confirmed', decision: { text: '最多五本', by: '组织者', at: '2027-01-04' } }),
    item('d', 'note', 660, 0, { body: '- [x] 借推车\n- [ ] 写海报', color: 'amber', w: 240 }),
    item('e', 'text', 660, 140, { title: '先到先选', style: 'heading' }),
    item('g', 'flow', 660, 220, { title: '下雨就改到室内', shape: 'decision', w: 200 }),
    item('h', 'table', 0, 460, { title: '地方', cols: ['地方', '能坐'], rows: [['活动室', '20 人'], ['小广场', '不限']], w: 320 }),
    item('i', 'todo', 360, 460, { title: '要做的事', items: [{ id: 't1', text: '问活动室哪天空着', done: false, due: '2027-01-08', owner: '联络人' }, { id: 't2', text: '建一个群', done: true }], w: 320 }),
    item('j', 'timeline', 720, 460, { title: '那几天', items: [{ id: 'l1', date: '1 月 8 日', title: '定下地方', status: 'done' }, { id: 'l2', date: '1 月 16 日', title: '交换日', status: 'todo' }], w: 300 }),
    item('k', 'gantt', 1060, 460, { title: '排期', items: [{ id: 'g1', title: '收书', start: '2027-01-09', end: '2027-01-15', percent: 20, status: 'doing' }], w: 300 }),
    // This version does not know it. The page leaves it out and says so.
    item('z', 'hologram', 0, 700, { title: '认不出的一项' })
  ],
  edges: [{ id: 'e1', from: 'b', to: 'g', label: '借不到', color: '' }]
} }

// What the page says when one is put down, or what 「打开看看」 shows of it.
const samples = {
  '安排.docx': { content: document, shows: '借场地' },
  '名单.xlsx': { content: () => workbook([['一月', `<row r="1">${words('A1', '日子')}</row><row r="2"><c r="A2" s="1"><v>46388</v></c></row>`]]), shows: '2027-01-01' },
  '介绍.pptx': { content: slides, shows: '记得放报名表' },
  '场地.csv': { content: () => '地方,能坐\n活动室,20 人\n', shows: '活动室' },
  '网页.html': { content: () => '<!doctype html><meta charset="utf-8"><h1>一页网页</h1><script>document.body.textContent = "脚本跑了"</script><img src="https://example.invalid/a.png">', shows: '网页里的脚本不运行，外面的图片不显示。' },
  '旧格式.doc': { content: () => 'old', refused: '是旧格式。在 Office 里另存为 .docx 再放进来。' },
  '半份.docx': { content: () => document().subarray(0, 400), refused: '「半份.docx」：' },
  '程序.bin': { content: () => Buffer.from([0, 1, 2, 0, 255, 254, 0, 3]), refused: '思维白板打不开「程序.bin」。' },
  '旧书交换日.json': { content: () => JSON.stringify(board, null, 2), opens: '旧书交换日', says: '有 1 项没有带进来' }
}

export function whiteboardSeed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-whiteboard-'))
  try {
    return { folder, installed: 0, samples: Object.entries(samples).map(([sample, { content, ...expect }]) => {
      writeFileSync(join(folder, sample), content(), { flag: 'wx', mode: 0o600 })
      return { sample, file: join(folder, sample), ...expect }
    }) }
  } catch (error) {
    rmSync(folder, { recursive: true, force: true })
    throw error
  }
}
