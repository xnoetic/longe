// Skills R-12. Only create text nodes and known formatting elements. Never create an
// image, live link, raw HTML, or a class derived from the document.
function typeset(text) {
  const article = el('article',{ class:'prose' })
  const lines = linesOf(text)
  const inline = (box,line) => {
    let at = 0, count = 0
    // Keep both label and destination visible. Bound the pairs on pathological lines.
    for (const m of line.matchAll(/\x60([^\x60]+)\x60|\*\*([^*]+)\*\*|__([^_]+)__|~~([^~]+)~~|\*([^*]+)\*|!?\[([^\[\]]{0,256})\]\(([^()]{1,1024})\)/g)) {
      if (++count > 128) break
      box.append(...marked(line.slice(at,m.index)))
      if (m[7]) {
        box.append(...marked(m[6]),el('span',{ class:'address' },'（',...marked(m[7]),'）'))
      } else {
        const tag = m[1] ? 'code' : m[4] ? 's' : m[5] ? 'em' : 'strong'
        box.append(el(tag,null,...marked(m[1] || m[2] || m[3] || m[4] || m[5])))
      }
      at = m.index + m[0].length
    }
    box.append(...marked(line.slice(at)))
    return box
  }
  const block = rows => {
    const pre = el('pre',{ tabindex:'0' })
    rows.forEach((row,i) => pre.append(i ? '\n' : '',...marked(row)))
    return pre
  }
  const cells = s => s.trim().replace(/^\||\|$/g,'').split(/(?<!\\)\|/).map(v => v.trim().replaceAll('\\|','|'))
  let i = 0
  // Keep the full declaration inspectable, with suspicious marks exposed even when folded.
  const end = /^\ufeff?---\s*$/.test(lines[0]) ? lines.findIndex((s,j) => j && /^(---|\.\.\.)\s*$/.test(s)) : -1
  if (end > 0) {
    const pre = block(lines.slice(0,end + 1))
    article.append(el('details',{ open:!!pre.querySelector('.unseen') },el('summary',null,'技能声明'),pre))
    i = end + 1
  }
  let paragraph, quote, lists = []
  for (; i < lines.length; i++) {
    const line = lines[i]
    const bullet = /^(\s*)([-*+]|\d{1,9}[.)])\s+(.+)$/.exec(line)
    if (bullet) {
      paragraph = quote = null
      const depth = bullet[1].replaceAll('\t','    ').length
      const tag = bullet[2].length === 1 ? 'ul' : 'ol'
      while (lists.length && (lists.at(-1).depth > depth || lists.at(-1).depth === depth && lists.at(-1).tag !== tag)) lists.pop()
      if ((!lists.length || lists.at(-1).depth < depth) && lists.length < 12) {
        const node = el(tag,tag === 'ol' ? { start:parseInt(bullet[2],10) } : null)
        ;(lists.at(-1)?.node.lastElementChild ?? article).append(node)
        lists.push({ node,depth,tag })
      }
      lists.at(-1).node.append(inline(el('li'),bullet[3]))
      continue
    }
    lists = []
    if (!/^\s*>/.test(line)) quote = null
    const title = /^\s*(#{1,6})\s+(.+)$/.exec(line)
    const fence = /^\s*(\x60{3,}|~{3,})(.*)$/.exec(line)
    if (!line.trim()) { paragraph = null; continue }
    if (fence) {
      const rows = [], close = fence[1]
      while (++i < lines.length) {
        const current = lines[i].trim()
        if (current.startsWith(close) && [...current].every(c => c === close[0])) break
        rows.push(lines[i])
      }
      const pre = block(rows)
      if (fence[2].trim()) pre.prepend(el('small',null,...marked(fence[2].trim())))
      article.append(pre)
    } else if (title) {
      article.append(inline(el('h' + Math.min(title[1].length + 2,6)),title[2]))
    } else if (line.includes('|') && lines[i+1]?.includes('|') && cells(lines[i+1]).every(v => /^:?-{3,}:?$/.test(v))) {
      const table = el('table'), body = el('tbody')
      const row = (s,kind) => el('tr',null,...cells(s).map(v => inline(el(kind),v)))
      table.append(el('thead',null,row(line,'th')),body)
      i++
      while (lines[i+1]?.includes('|')) body.append(row(lines[++i],'td'))
      article.append(el('div',{ class:'tableFrame',tabindex:'0' },table))
    } else if (/^\s*(?:-{3,}|\*{3,}|_{3,})\s*$/.test(line)) {
      article.append(el('hr'))
    } else if (/^\s*>/.test(line)) {
      if (!quote) article.append(quote = el('blockquote'))
      inline(quote,line.replace(/^\s*> ?/,'')).append(el('br'))
    } else {
      if (!paragraph) article.append(paragraph = el('p'))
      else paragraph.append(' ')
      inline(paragraph,line)
      if (/  $/.test(line)) paragraph.append(el('br'))
      continue
    }
    paragraph = null
  }
  return article
}
