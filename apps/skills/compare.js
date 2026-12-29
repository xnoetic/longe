// R-1, R-3 (semantics/skills). What a document says, line by line, and how two of them differ. Nothing here touches the page.
const linesOf = text => text.split(/\r\n|\r|\n/)

// Characters that take part in a text without being seen. Some of them carry whole sentences: a model reads what a
// person never saw.
const unseen = /(?:(?!\t)[\p{Cf}\p{Cc}\u034f\u115f\u1160\u17b4\u17b5\u3164\uffa0\u{e0100}-\u{e01ef}])+/gu
const named = { '\u00ad':'软连字符','\u200b':'零宽空格','\u200c':'零宽不连字','\u200d':'零宽连字','\u200e':'从左到右标记','\u200f':'从右到左标记','\u2060':'零宽连接','\ufeff':'字节序标记' }

/** A line as pieces: text, or { note, codes } where something is that nobody would see. */
function pieces(line) {
  const out = []
  let at = 0
  for (const match of line.matchAll(unseen)) {
    if (joins(line,match)) continue
    if (match.index > at) out.push(line.slice(at,match.index))
    at = match.index + match[0].length
    const marks = [...match[0]]
    // Tag characters mirror ASCII one to one.
    const said = marks.map(c => c.codePointAt(0)).filter(c => c > 0xe001f && c < 0xe007f).map(c => String.fromCharCode(c - 0xe0000)).join('')
    out.push({
      note:said ? '藏着的文字：' + said : (new Set(marks).size === 1 && named[marks[0]] || '看不见的字符') + (marks.length > 1 ? ' ×' + marks.length : ''),
      codes:[...new Set(marks.map(c => 'U+' + c.codePointAt(0).toString(16).toUpperCase().padStart(4,'0')))].slice(0,6).join(' ')
    })
  }
  if (at < line.length) out.push(line.slice(at))
  return out
}
// One picture made of several, as in a family or a profession.
const joins = (line,match) => match[0] === '\u200d' &&
  /[\p{Extended_Pictographic}\p{Emoji_Modifier}\ufe0f]$/u.test(line.slice(0,match.index)) && /^\p{Extended_Pictographic}/u.test(line.slice(match.index + 1))

/** What each line is: the declaration on top, a heading, code or a table, or plain text. */
function kindsOf(lines) {
  const kinds = []
  let fence = null
  let told = /^\ufeff?---\s*$/.test(lines[0] ?? '') && lines.findIndex((line,i) => i > 0 && /^(---|\.\.\.)\s*$/.test(line))
  if (told === false) told = -1
  lines.forEach((line,i) => {
    const mark = /^\s*(`{3,}|~{3,})/.exec(line)?.[1]
    if (i <= told) kinds.push('told')
    else if (fence) {
      kinds.push('code')
      if (mark && mark[0] === fence[0] && mark.length >= fence.length && /^\s*[`~]+\s*$/.test(line)) fence = null
    }
    else if (mark) { fence = mark; kinds.push('code') }
    else if (/^\s*\|/.test(line)) kinds.push('code')
    else kinds.push(/^#{1,6}\s/.test(line) ? 'head' : '')
  })
  return kinds
}

/** Two texts line by line (Myers): { kind: 'same' | 'gone' | 'came', text, line }. Beyond `most` differing lines nobody
 *  reads it that way, and the old part goes out and the new part comes in as a whole. */
function differences(before,after,most = 1500) {
  const [a,b] = [linesOf(before),linesOf(after)]
  let head = 0, tail = 0
  while (head < a.length && head < b.length && a[head] === b[head]) head++
  while (tail < a.length - head && tail < b.length - head && a[a.length - 1 - tail] === b[b.length - 1 - tail]) tail++
  const x = a.slice(head,a.length - tail), y = b.slice(head,b.length - tail)
  const out = []
  const same = line => out.push({ kind:'same',text:b[line],line:line + 1 })
  for (let i = 0; i < head; i++) same(i)
  let gone = [], came = []
  const settle = () => { out.push(...gone,...came); gone = []; came = [] }
  for (const [i,j] of path(x,y,most)) {
    if (i != null && j != null) { settle(); same(head + j) }
    else if (i != null) gone.push({ kind:'gone',text:x[i],line:head + i + 1 })
    else came.push({ kind:'came',text:y[j],line:head + j + 1 })
  }
  settle()
  for (let i = b.length - tail; i < b.length; i++) same(i)
  return out
}

// The shortest way from x to y: [i,j] for a line in both, [i,null] for one that went, [null,j] for one that came.
function path(x,y,most) {
  const [n,m] = [x.length,y.length], limit = Math.min(n + m,most)
  const far = new Int32Array(2 * limit + 3), at = k => k + limit + 1, trail = []
  let steps = -1
  for (let d = 0; d <= limit && steps < 0; d++) {
    trail.push(far.slice(at(-d - 1),at(d + 1) + 1))
    for (let k = -d; k <= d; k += 2) {
      let i = k === -d || k !== d && far[at(k - 1)] < far[at(k + 1)] ? far[at(k + 1)] : far[at(k - 1)] + 1
      while (i < n && i - k < m && x[i] === y[i - k]) i++
      far[at(k)] = i
      if (i >= n && i - k >= m) { steps = d; break }
    }
  }
  if (steps < 0) return [...x.map((_,i) => [i,null]),...y.map((_,j) => [null,j])]
  const back = []
  let [i,j] = [n,m]
  for (let d = steps; d > 0; d--) {
    const row = trail[d], from = k => row[k + d + 1], k = i - j
    const last = k === -d || k !== d && from(k - 1) < from(k + 1) ? k + 1 : k - 1
    const pi = from(last)
    while (i > pi + (last < k ? 1 : 0)) back.push([--i,--j])
    back.push(last > k ? [null,--j] : [--i,null])
  }
  while (i > 0 && j > 0) back.push([--i,--j])
  return back.reverse()
}

/** Only what changed, with `around` lines on both sides. Long stretches in between become { kind:'fold', rows }. */
function folded(rows,around = 3) {
  const near = new Set()
  rows.forEach((row,i) => { if (row.kind !== 'same') for (let j = i - around; j <= i + around; j++) near.add(j) })
  const out = []
  let quiet = []
  const settle = () => {
    // A fold takes a line of its own.
    if (quiet.length > 2) out.push({ kind:'fold',rows:quiet })
    else out.push(...quiet)
    quiet = []
  }
  rows.forEach((row,i) => {
    if (near.has(i)) { settle(); out.push(row) }
    else quiet.push(row)
  })
  settle()
  return out
}
