#!/usr/bin/env node
// 文风检查：参照 ASD-STE100 与简化技术中文的原则，统计 content/ 下文档的句长、段长与填充词。
// 默认只报告、不阻断构建；改写文字时用 --base 核对事实没有丢（代码、数字、链接、图片、标题都要保留）。
//
// 用法（在 docs-site/ 下运行）：
//   node scripts/prose-lint.mjs [文件…]                     报告指标（默认 content/ 下全部 .md）
//   node scripts/prose-lint.mjs --list [文件…]              逐条列出超长句、填充词等的位置（文件:行）
//   node scripts/prose-lint.mjs --base <git 版本> [文件…]   另与该版本逐文件比对保真项；有丢失时退出码 1
//   node scripts/prose-lint.mjs --strict …                   指标超限也以退出码 1 结束
//
// 计数单位：一个汉字算 1；一个英文单词、数字串或一段行内代码各算 1；标点和空白不计。
// 限值：有序列表的每一步 ≤ 35，其余叙述句 ≤ 45；每段 ≤ 6 句；每句「的」≤ 2 个；列表不以「等」收尾。
import { execFileSync } from 'node:child_process'
import fs from 'node:fs'
import path from 'node:path'

const LIMIT_STEP = 35
const LIMIT_DESC = 45
const LIMIT_PARA = 6
const FILLER = [
  '赋能', '综上所述', '总而言之', '毋庸置疑', '不言而喻', '众所周知', '值得一提的是', '需要注意的是',
  '彻底', '极致', '全面', '真正', '无缝', '一站式', '抓手', '打通', '重磅', '颠覆',
  '领先', '业界', '首创', '完美', '强大', '极其', '非常', '大幅', '显著', '终极', '堪称',
]
// 「进行 + 动词」改成直接用动词：进行校验 → 校验
const JINXING = /进行(?!中)(?=[一-鿿])/g

const args = process.argv.slice(2)
const opt = { list: false, strict: false, base: null }
const files = []
for (let i = 0; i < args.length; i++) {
  const a = args[i]
  if (a === '--list') opt.list = true
  else if (a === '--strict') opt.strict = true
  else if (a === '--base') opt.base = args[++i]
  else files.push(a)
}
const root = process.cwd()
const targets = files.length ? files : walk(path.join(root, 'content')).filter(f => f.endsWith('.md'))

function walk(dir) {
  return fs.readdirSync(dir, { withFileTypes: true }).flatMap(d =>
    d.isDirectory() ? walk(path.join(dir, d.name)) : [path.join(dir, d.name)]).sort()
}

// ---------- Markdown 拆解（够用即可：front matter、代码块、标题、表格、列表、段落） ----------
function parse(src) {
  const out = { front: '', fences: [], headings: [], images: [], links: [], codes: [], numbers: [], tables: [], units: [] }
  let body = src
  const fm = /^---\n[\s\S]*?\n---\n/.exec(src)
  if (fm) { out.front = fm[0]; body = src.slice(fm[0].length) }
  const lineOffset = fm ? fm[0].split('\n').length - 1 : 0
  const lines = body.split('\n')
  let i = 0
  const blocks = [] // { kind, lines: [{ text, no }] }
  while (i < lines.length) {
    const line = lines[i]
    if (/^\s*```/.test(line)) {
      const start = i
      i++
      while (i < lines.length && !/^\s*```/.test(lines[i])) i++
      out.fences.push(lines.slice(start, i + 1).join('\n'))
      i++
      continue
    }
    if (!line.trim()) { i++; continue }
    if (/^#{1,6}\s/.test(line)) { out.headings.push(line.trim()); i++; continue }
    const start = i
    const kind = /^\s*\|/.test(line) ? 'table' : /^\s*>/.test(line) ? 'quote'
      : /^\s*(\d+[.)]|[-*+])\s/.test(line) ? 'list' : 'para'
    const block = { kind, lines: [] }
    while (i < lines.length && lines[i].trim() && !/^\s*```/.test(lines[i]) && !/^#{1,6}\s/.test(lines[i])) {
      if (kind !== 'table' && /^\s*\|/.test(lines[i]) && i > start) break
      block.lines.push({ text: lines[i], no: i + 1 + lineOffset })
      i++
    }
    blocks.push(block)
  }

  for (const b of blocks) {
    const raw = b.lines.map(l => l.text).join('\n')
    for (const m of raw.matchAll(/!\[[^\]]*\]\([^)]*\)/g)) out.images.push(m[0])
    for (const m of raw.matchAll(/(?<!!)\[[^\]]*\]\(([^)\s]+)[^)]*\)/g)) out.links.push(m[1])
    for (const m of raw.matchAll(/`([^`\n]+)`/g)) out.codes.push(m[1])
    for (const m of raw.replace(/`[^`\n]+`/g, ' ').replace(/\]\([^)]*\)/g, ']').matchAll(/\d+(?:[.,:]\d+)*/g)) out.numbers.push(m[0])
    if (b.kind === 'table') {
      const rows = b.lines.filter(l => !/^\s*\|?\s*:?-{2,}/.test(l.text))
      out.tables.push({ rows: rows.length, cols: rows.map(r => r.text.replace(/^\s*\||\|\s*$/g, '').split('|').length) })
      continue
    }
    // 叙述单元：段落整体；列表逐项（含续行）；引用块整体
    const groups = []
    if (b.kind === 'list') {
      for (const l of b.lines) {
        const m = /^\s*(\d+[.)]|[-*+])\s+(.*)$/.exec(l.text)
        if (m) groups.push({ ordered: /\d/.test(m[1]), parts: [{ text: m[2], no: l.no }] })
        else if (groups.length) groups.at(-1).parts.push({ text: l.text.trim(), no: l.no })
      }
    } else {
      groups.push({ ordered: false, parts: b.lines.map(l => ({ text: l.text.replace(/^\s*>\s?/, ''), no: l.no })) })
    }
    for (const g of groups) out.units.push({ kind: b.kind, ...g })
  }
  return out
}

function plain(text) {
  return text
    .replace(/!\[[^\]]*\]\([^)]*\)/g, '')
    .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
    .replace(/`[^`\n]+`/g, ' CODE ')
    .replace(/<[^>]+>/g, '')
    .replace(/(\*\*|__|~~)/g, '')
}

function measure(sentence) {
  const cjk = (sentence.match(/[㐀-鿿]/g) || []).length
  const words = (sentence.match(/[A-Za-z0-9][A-Za-z0-9_.+\-/]*/g) || []).length
  return cjk + words
}

function sentencesOf(unit) {
  // 句子跨行时保留起始行号
  const out = []
  let buf = ''
  let no = unit.parts[0].no
  for (const p of unit.parts) {
    if (!buf.trim()) no = p.no
    // 整行加粗的引导语（如列表项「**结论**」后换行再展开）单独成句，不与下一行拼接
    if (/^\*\*[^*]+\*\*[：:]?$/.test(p.text.trim())) {
      if (/[一-鿿]/.test(buf)) out.push({ text: buf.trim(), no })
      out.push({ text: plain(p.text).trim(), no: p.no })
      buf = ''
      continue
    }
    const text = plain(p.text)
    for (const ch of text) {
      buf += ch
      if ('。！？；!?;'.includes(ch)) {
        if (/[一-鿿]/.test(buf)) out.push({ text: buf.trim(), no })
        buf = ''
        no = p.no
      }
    }
  }
  if (/[一-鿿]/.test(buf)) out.push({ text: buf.trim(), no })
  return out
}

// ---------- 指标 ----------
function lint(file, src) {
  const doc = parse(src)
  const r = { file, sentences: 0, units: 0, overLimit: [], over90: [], de3: [], filler: [], deng: [], longParas: [] }
  for (const u of doc.units) {
    const ss = sentencesOf(u)
    if (!ss.length) continue
    if (u.kind !== 'list' && ss.length > LIMIT_PARA) r.longParas.push({ no: u.parts[0].no, n: ss.length })
    if (u.kind === 'list' && /等[。；;]?\s*$/.test(plain(u.parts.at(-1).text).trim())) r.deng.push({ no: u.parts.at(-1).no })
    for (const s of ss) {
      r.sentences++
      const n = measure(s.text)
      r.units += n
      const limit = u.kind === 'list' && u.ordered ? LIMIT_STEP : LIMIT_DESC
      if (n > limit) r.overLimit.push({ no: s.no, n, limit, text: s.text })
      if (n > 90) r.over90.push({ no: s.no, n, text: s.text })
      if ((s.text.match(/的/g) || []).length >= 3) r.de3.push({ no: s.no, text: s.text })
      for (const w of FILLER) if (s.text.includes(w)) r.filler.push({ no: s.no, word: w, text: s.text })
      for (const m of s.text.matchAll(JINXING)) r.filler.push({ no: s.no, word: '进行', text: s.text })
    }
  }
  return { r, doc }
}

// ---------- 保真比对 ----------
function repoPath(file) {
  return execFileSync('git', ['ls-files', '--full-name', '--error-unmatch', file], { encoding: 'utf8' }).trim()
}
function baseSource(ref, file) {
  try { return execFileSync('git', ['show', `${ref}:${repoPath(file)}`], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }) }
  catch { return null }
}
const missing = (before, after) => { const s = new Set(after); return [...new Set(before)].filter(x => !s.has(x)) }
function guard(before, after) {
  const problems = []
  if (before.front !== after.front) problems.push('front matter 有改动')
  if (JSON.stringify(before.fences) !== JSON.stringify(after.fences)) problems.push('代码块有改动（必须逐字保留）')
  if (JSON.stringify(before.headings) !== JSON.stringify(after.headings)) problems.push('标题有改动（目录锚点依赖标题原文）')
  if (JSON.stringify([...before.images].sort()) !== JSON.stringify([...after.images].sort())) problems.push('图片行有改动（alt 须与图示规格一致）')
  const lostLinks = missing(before.links, after.links)
  if (lostLinks.length) problems.push(`丢了链接：${lostLinks.join('、')}`)
  const lostCodes = missing(before.codes, after.codes)
  if (lostCodes.length) problems.push(`丢了行内代码：${lostCodes.map(c => '`' + c + '`').join('、')}`)
  const lostNums = missing(before.numbers, after.numbers)
  if (lostNums.length) problems.push(`丢了数字：${lostNums.join('、')}`)
  if (JSON.stringify(before.tables) !== JSON.stringify(after.tables)) problems.push('表格的行数或列数有改动')
  return problems
}

// ---------- 执行 ----------
let guardFailed = false
const results = []
for (const file of targets) {
  const rel = path.relative(root, path.resolve(file))
  const src = fs.readFileSync(file, 'utf8')
  const { r, doc } = lint(rel, src)
  results.push(r)
  if (opt.base) {
    const old = baseSource(opt.base, file)
    if (old != null) {
      const problems = guard(parse(old), doc)
      if (problems.length) {
        guardFailed = true
        console.log(`✗ 保真 ${rel}`)
        for (const p of problems) console.log(`    ${p}`)
      }
    }
  }
  if (opt.list) {
    const items = [
      ...r.overLimit.map(x => [x.no, `句长 ${x.n}/${x.limit}`, x.text]),
      ...r.filler.map(x => [x.no, `填充词「${x.word}」`, x.text]),
      ...r.de3.map(x => [x.no, '「的」≥3', x.text]),
      ...r.deng.map(x => [x.no, '列表以「等」收尾', '']),
      ...r.longParas.map(x => [x.no, `段落 ${x.n} 句`, '']),
    ].sort((a, b) => a[0] - b[0])
    for (const [no, what, text] of items) console.log(`${rel}:${no}  ${what}${text ? '  ' + text.slice(0, 60) : ''}`)
  }
}

const sum = k => results.reduce((a, r) => a + (Array.isArray(r[k]) ? r[k].length : r[k]), 0)
const total = sum('sentences')
const pct = n => total ? `${(100 * n / total).toFixed(1)}%` : '0%'
const byCollection = {}
for (const r of results) {
  const c = r.file.split(path.sep)[1] ?? r.file
  const b = (byCollection[c] ??= { files: 0, sentences: 0, over: 0, filler: 0 })
  b.files++; b.sentences += r.sentences; b.over += r.overLimit.length; b.filler += r.filler.length
}
console.log(`文件 ${results.length}，句子 ${total}，平均 ${(sum('units') / Math.max(total, 1)).toFixed(1)} 单位/句`)
console.log(`超出句长限值 ${sum('overLimit')}（${pct(sum('overLimit'))}），超过 90 ${sum('over90')}，「的」≥3 ${sum('de3')}，填充词 ${sum('filler')}，列表以「等」收尾 ${sum('deng')}，超过 ${LIMIT_PARA} 句的段落 ${sum('longParas')}`)
for (const [c, b] of Object.entries(byCollection)) console.log(`  ${c}: ${b.files} 篇，${b.sentences} 句，超长 ${b.over}（${(100 * b.over / Math.max(b.sentences, 1)).toFixed(1)}%），填充词 ${b.filler}`)
if (opt.base) console.log(guardFailed ? `保真比对（对照 ${opt.base}）：有丢失，见上方 ✗` : `保真比对（对照 ${opt.base}）：通过`)

const metricsFailed = sum('over90') + sum('filler') + sum('deng') > 0
process.exitCode = guardFailed || (opt.strict && metricsFailed) ? 1 : 0
