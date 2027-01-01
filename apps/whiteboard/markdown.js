// 思维白板 · Markdown：显示，以及打字时接着写列表

const INLINE = /(`+)([\s\S]+?)\1|\*\*([\s\S]+?)\*\*|~~([\s\S]+?)~~|==([\s\S]+?)==|\*([^\s*](?:[^*]*[^\s*])?)\*|\[([^\]\n]+)\]\((https?:\/\/[^\s)]+)\)|(https?:\/\/[^\s<>，。；！？、）】」』"']+)/

function inlineNodes(text) {
  const nodes = []
  for (let found; (found = INLINE.exec(text));) {
    const [whole, , code, bold, strike, mark, italic, name, address, bare] = found
    if (found.index) nodes.push(text.slice(0, found.index))
    nodes.push(code !== undefined ? h('code', null, code.trim() || code) : bold !== undefined ? h('strong', null, inlineNodes(bold))
      : strike !== undefined ? h('s', null, inlineNodes(strike)) : mark !== undefined ? h('mark', null, inlineNodes(mark))
        : italic !== undefined ? h('em', null, inlineNodes(italic)) : linkNode(name || bare, address || bare))
    text = text.slice(found.index + whole.length)
  }
  if (text) nodes.push(text)
  return nodes
}

// 应用不能打开外面的网页，所以点链接是复制地址。
function linkNode(name, address) {
  return h('button', { type: 'button', class: 'mdLink', 'data-key': address, title: `复制 ${address}`, on: { click: event => {
    event.stopPropagation()
    say(copyText(address) ? '链接已复制，可以贴到浏览器里打开。' : '没能复制链接，请手动选中地址。')
  } } }, name)
}

const LIST_LINE = /^(\s*)([-*+]|\d{1,9}[.)])\s+(?:\[([ xX])\]\s+)?(.*)$/
const splitRow = line => line.trim().replace(/^\||\|$/g, '').replace(/\\\|/g, '\u0001').split('|').map(cell => cell.replaceAll('\u0001', '|').trim())

// onTask(第几行, 勾没勾)：点正文里的方框时调用。
function markdownView(text, { onTask } = {}) {
  const view = h('div', { class: 'md' })
  const lines = String(text || '').replace(/\r\n?/g, '\n').split('\n')
  for (let at = 0; at < lines.length;) {
    const line = lines[at]
    const fence = /^\s*(```+|~~~+)/.exec(line)
    const heading = /^(#{1,6})\s+(.*)$/.exec(line)
    if (!line.trim()) at++
    else if (fence) {
      const code = []
      for (at++; at < lines.length && !lines[at].trim().startsWith(fence[1]); at++) code.push(lines[at])
      at++
      view.append(h('pre', null, h('code', null, code.join('\n'))))
    } else if (heading) {
      view.append(h(`h${Math.min(6, heading[1].length + 2)}`, null, inlineNodes(heading[2])))
      at++
    } else if (/^\s*([-*_])(\s*\1){2,}\s*$/.test(line)) {
      view.append(h('hr'))
      at++
    } else if (/^\s*>/.test(line)) {
      const quote = []
      for (; at < lines.length && /^\s*>/.test(lines[at]); at++) quote.push(lines[at].replace(/^\s*>\s?/, ''))
      view.append(h('blockquote', null, markdownView(quote.join('\n'))))
    } else if (line.includes('|') && /^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$/.test(lines[at + 1] || '')) {
      const rows = [splitRow(line)]
      for (at += 2; at < lines.length && lines[at].includes('|'); at++) rows.push(splitRow(lines[at]))
      view.append(h('table', null, h('thead', null, h('tr', null, rows[0].map(cell => h('th', null, inlineNodes(cell))))),
        h('tbody', null, rows.slice(1).map(row => h('tr', null, rows[0].map((_, n) => h('td', null, inlineNodes(row[n] || ''))))))))
    } else if (LIST_LINE.test(line)) at = listInto(view, lines, at, onTask)
    else {
      const words = []
      for (; at < lines.length && lines[at].trim() && !LIST_LINE.test(lines[at]) && !/^(#{1,6}\s|\s*>|\s*(```|~~~))/.test(lines[at]); at++) words.push(lines[at])
      view.append(h('p', null, words.flatMap((one, n) => n ? [h('br'), ...inlineNodes(one)] : inlineNodes(one))))
    }
  }
  return view
}

function listInto(view, lines, at, onTask) {
  const open = []
  for (; at < lines.length; at++) {
    const found = LIST_LINE.exec(lines[at])
    if (!found) break
    const [, space, sign, box, words] = found
    const depth = space.replace(/\t/g, '  ').length
    while (open.length && depth < open.at(-1).depth) open.pop()
    if (!open.length || depth > open.at(-1).depth) {
      const list = h(/\d/.test(sign) ? 'ol' : 'ul', { start: /\d/.test(sign) && parseInt(sign, 10) !== 1 ? parseInt(sign, 10) : null })
      const parent = open.at(-1)?.list
      parent ? (parent.lastElementChild || parent).append(list) : view.append(list)
      open.push({ depth, list })
    }
    const done = box && box !== ' ', row = at
    open.at(-1).list.append(h('li', { class: box ? `task${done ? ' done' : ''}` : null },
      box && (onTask ? tick(done, words, on => onTask(row, on), `task${row}`) : h('span', { class: 'tick', 'aria-checked': String(!!done) }, icon('check'))),
      box ? h('span', null, inlineNodes(words)) : inlineNodes(words)))
  }
  return at
}

const setTask = (text, row, on) => text.split('\n').map((line, n) => n === row ? line.replace(/\[[ xX]\]/, on ? '[x]' : '[ ]') : line).join('\n')

// 在列表里按回车接着写下一条，空的一条再按一次就结束；Tab 缩进。返回 true 表示已经处理。
function listKey(event) {
  const box = event.currentTarget
  if (composing(event) || event.metaKey || event.ctrlKey || event.altKey || box.selectionStart !== box.selectionEnd && event.key === 'Enter') return false
  const { value, selectionStart: from, selectionEnd: to } = box
  const start = value.lastIndexOf('\n', from - 1) + 1
  const found = LIST_LINE.exec(value.slice(start, value.indexOf('\n', to) < 0 ? undefined : value.indexOf('\n', to)))
  if (!found) return false
  const replace = (a, b, text) => { box.setRangeText(text, a, b, 'end'); box.dispatchEvent(new Event('input', { bubbles: true })) }
  if (event.key === 'Enter' && !event.shiftKey) {
    event.preventDefault()
    const [, space, sign, task, words] = found
    if (!words.trim()) replace(start, to, '')
    else replace(from, to, `\n${space}${/\d/.test(sign) ? parseInt(sign, 10) + 1 + sign.at(-1) : sign} ${task === undefined ? '' : '[ ] '}`)
    return true
  }
  if (event.key === 'Tab') {
    event.preventDefault()
    if (event.shiftKey) { if (value.startsWith('  ', start)) replaceKeep(box, start, start + 2, '') }
    else replaceKeep(box, start, start, '  ')
    return true
  }
  return false
}

function replaceKeep(box, a, b, text) {
  const shift = text.length - (b - a), { selectionStart: from, selectionEnd: to } = box
  box.setRangeText(text, a, b, 'preserve')
  box.setSelectionRange(Math.max(a, from + shift), Math.max(a, to + shift))
  box.dispatchEvent(new Event('input', { bubbles: true }))
}
