// 日历里的瓷面控件：图标、槽内滑块、浮层、下拉选择、更多操作、时刻、日期、月份与图标说明。
// 外观都在 calendar.css，这里只管行为；键盘、读屏和减少动态效果与系统控件一致。
const LongeCalendarControls = (() => {
  const Almanac = globalThis.LongeAlmanac
  const LOCK = 'M6.5 10.5h11A2.5 2.5 0 0 1 20 13v5.5a2.5 2.5 0 0 1-2.5 2.5h-11A2.5 2.5 0 0 1 4 18.5V13a2.5 2.5 0 0 1 2.5-2.5zM7.5 10.5v-3a4.5 4.5 0 0 1 '
  const MARK = 'M18.5 21 12 17l-6.5 4V5.5A2.5 2.5 0 0 1 8 3h8a2.5 2.5 0 0 1 2.5 2.5z'
  // 线宽 1.5、24 格，画法与宿主的图标一致。
  const ICONS = {
    search: 'M3.75 10.5a6.75 6.75 0 1 0 13.5 0a6.75 6.75 0 1 0-13.5 0M16 16l5 5',
    close: 'M6 6l12 12M18 6 6 18',
    prev: 'M14.5 6l-6 6 6 6', next: 'M9.5 6l6 6-6 6',
    plus: 'M12 5.5v13M5.5 12h13', more: 'M5.5 12v.01M12 12v.01M18.5 12v.01',
    down: 'M6 9l6 6 6-6',
    export: 'M12 3.5V15m0 0 4.5-4.5M12 15l-4.5-4.5M4 16v2.5A2.5 2.5 0 0 0 6.5 21h11a2.5 2.5 0 0 0 2.5-2.5V16',
    lock: LOCK + '9 0v3', open: LOCK + '8.7-1.6',
    memory: MARK + 'M12 7v6m-3-3h6', remembered: MARK + 'M9 10l2.2 2.2L15 8.3',
    agent: 'M12 3l1.9 5.3L19 10l-5.1 1.7L12 17l-1.9-5.3L5 10l5.1-1.7zM18.5 16v5M16 18.5h5',
    draft: 'M4 6h12M4 11h8M4 16h6M15 17.5h6M18 14.5v6',
    trash: 'M4 6.5h16M9 6.5V5a1.5 1.5 0 0 1 1.5-1.5h3A1.5 1.5 0 0 1 15 5v1.5M18 6.5l-.8 12a2 2 0 0 1-2 1.9H8.8a2 2 0 0 1-2-1.9L6 6.5M10 11v5M14 11v5',
    clock: 'M3.5 12a8.5 8.5 0 1 0 17 0a8.5 8.5 0 1 0-17 0M12 7v5l3.2 2',
    repeat: 'M16.5 3 20 6.5 16.5 10M4 11.5v-1a4 4 0 0 1 4-4h12M7.5 21 4 17.5 7.5 14M20 12.5v1a4 4 0 0 1-4 4H4',
    calendar: 'M6 4.5h12A2.5 2.5 0 0 1 20.5 7v11a2.5 2.5 0 0 1-2.5 2.5H6A2.5 2.5 0 0 1 3.5 18V7A2.5 2.5 0 0 1 6 4.5zM3.5 9.5h17M8 2.5v4M16 2.5v4',
    jump: 'M7.5 7.5h9v9M16.5 7.5l-9 9',
    warn: 'M10.3 4.6 3.4 16.7A2 2 0 0 0 5.1 19.7h13.8a2 2 0 0 0 1.7-3L13.7 4.6a2 2 0 0 0-3.4 0zM12 9v4.5M12 16.6v.1',
    refresh: 'M20 12a8 8 0 1 1-2.35-5.65M20 4.5v4.5h-4.5',
    edit: 'M16.5 4.5 19.5 7.5 8.5 18.5 4.5 19.5 5.5 15.5zM14 7l3 3',
    user: 'M12 12a3.75 3.75 0 1 0 0-7.5 3.75 3.75 0 0 0 0 7.5zM5 19.5a7 7 0 0 1 14 0',
    repo: 'M5.5 4.5h11A2 2 0 0 1 18.5 6.5v13l-3.5-2.2-3.5 2.2-6 0v-13a2 2 0 0 1 2-2zM8 8.5h7M8 12h5'
  }
  const SVG = 'http://www.w3.org/2000/svg'
  const draw = svg => {
    const path = document.createElementNS(SVG, 'path')
    path.setAttribute('d', ICONS[svg.dataset.i] || '')
    svg.setAttribute('viewBox', '0 0 24 24')
    svg.setAttribute('aria-hidden', 'true')
    svg.replaceChildren(path)
    return svg
  }
  const icon = name => {
    const svg = document.createElementNS(SVG, 'svg')
    svg.setAttribute('class', 'i')
    svg.dataset.i = name
    return draw(svg)
  }
  const el = (tag, cls, text) => {
    const n = document.createElement(tag)
    if (cls) n.className = cls
    if (text != null) n.textContent = text
    return n
  }
  const pad = n => String(n).padStart(2, '0')
  const still = () => matchMedia('(prefers-reduced-motion: reduce)').matches

  /**
   * 凹槽里的滑块：选中项由 find() 给出。第一次就位和槽变宽时直接落位，之后才滑过去。
   * 滑块只是装饰，选中状态始终写在按钮自己的 aria 属性上。
   */
  function glide(group, find) {
    const thumb = el('span', 'thumb')
    thumb.setAttribute('aria-hidden', 'true')
    group.prepend(thumb)
    let placed = false
    const place = (jump = false) => {
      if (thumb.parentNode !== group) group.prepend(thumb)
      const at = find()
      if (!at || !at.offsetWidth) { thumb.classList.remove('on'); placed = false; return }
      const instant = jump || !placed || still()
      if (instant) thumb.style.transition = 'none'
      thumb.style.width = at.offsetWidth + 'px'
      thumb.style.height = at.offsetHeight + 'px'
      thumb.style.transform = `translate(${at.offsetLeft}px, ${at.offsetTop}px)`
      thumb.classList.add('on')
      if (instant) { void thumb.offsetWidth; thumb.style.transition = '' }
      placed = true
    }
    new ResizeObserver(() => place(true)).observe(group)
    return place
  }

  // ---- 浮层：同一时刻只开一个，点外面、按 Esc、滚动都会收起；窗口变了就跟着挪 ----
  let current = null
  const fades = new WeakMap() // 正在淡出的。搜索结果那一块会反复打开，淡出的样子不能带到下一次
  function hidePop(refocus = false) {
    if (!current) return
    const { panel, anchor, back = anchor } = current
    current = null
    if (anchor.matches('button')) anchor.setAttribute('aria-expanded', 'false')
    if (refocus) back.focus({ preventScroll: true })
    else if (panel.contains(document.activeElement)) document.activeElement.blur()
    panel.inert = true
    if (still()) panel.remove()
    else {
      const fade = panel.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 110, easing: 'cubic-bezier(0.2, 0, 0, 1)', fill: 'forwards' })
      fades.set(panel, fade)
      fade.finished.then(() => { panel.remove(); fade.cancel() }, () => {})
    }
    anchor.dispatchEvent(new Event('popclose', { bubbles: true }))
  }
  // 一律从输入槽的下沿起 8 像素，两侧比槽各宽 4 像素，盖得住下面那一行的角
  function placePop({ panel, anchor, align, wide, fit }) {
    const a = (anchor.closest('.composer') || anchor).getBoundingClientRect(), gap = 8, edge = 12, lap = 4
    panel.style.maxHeight = ''
    if (wide || fit) panel.style.width = Math.min(innerWidth - edge * 2, Math.max(wide, fit ? a.width + lap * 2 : 0)) + 'px'
    const w = panel.offsetWidth, h = panel.offsetHeight
    const below = innerHeight - a.bottom - gap - edge, above = a.top - gap - edge
    const up = h > below && above > below
    panel.style.maxHeight = Math.max(140, up ? above : below) + 'px'
    const left = align === 'end' ? a.right + lap - w : a.left - lap
    panel.style.left = Math.max(edge, Math.min(innerWidth - w - edge, left)) + 'px'
    panel.style.top = (up ? Math.max(edge, a.top - gap - Math.min(h, above)) : a.bottom + gap) + 'px'
    panel.dataset.side = up ? 'above' : 'below'
  }
  function showPop(anchor, panel, { align = 'start', wide = 0, fit = false, keep, back } = {}) {
    hidePop()
    hideTip()
    fades.get(panel)?.cancel()
    panel.inert = false
    panel.classList.add('pop')
    // 在浮层里按 Tab 走到头就收起来，从打开它的地方接着往下走
    panel.onkeydown = e => {
      if (e.key !== 'Tab') return
      const stops = [...panel.querySelectorAll('button')].filter(b => b.tabIndex === 0), i = stops.indexOf(document.activeElement)
      if (e.shiftKey ? i <= 0 : i === stops.length - 1) hidePop(true)
    }
    document.body.append(panel)
    current = { anchor, panel, align, wide, fit, keep, back }
    placePop(current)
    if (anchor.matches('button')) anchor.setAttribute('aria-expanded', 'true')
  }
  const isOpen = anchor => current?.anchor === anchor
  const opensFrom = box => !!current && box.contains(current.anchor)
  document.addEventListener('pointerdown', e => {
    if (current && !current.panel.contains(e.target) && !current.anchor.contains(e.target) && !current.keep?.contains(e.target)) hidePop()
  }, true)
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && current) { e.preventDefault(); e.stopPropagation(); hidePop(true) }
  }, true)
  // 焦点正在浮层里时，收起以后要还回去
  const held = () => !!current?.panel.contains(document.activeElement)
  addEventListener('resize', () => { if (current) current.anchor.offsetParent ? placePop(current) : hidePop(held()) })
  document.addEventListener('scroll', e => { if (current && !current.panel.contains(e.target)) hidePop(held()) }, true)

  // 一组按钮只占一个 Tab 位，方向键在组内走
  function roam(box, list, columns, onEdge, byColumn = false) {
    const across = byColumn ? columns : 1, down = byColumn ? 1 : columns
    box.addEventListener('keydown', e => {
      const items = list(), i = items.indexOf(document.activeElement)
      if (i < 0) return
      const step = { ArrowRight: across, ArrowLeft: -across, ArrowDown: down, ArrowUp: -down }[e.key]
      const to = step ? i + step : e.key === 'Home' ? i - i % columns : e.key === 'End' ? Math.min(items.length - 1, i - i % columns + columns - 1) : -1
      if (!step && e.key !== 'Home' && e.key !== 'End') return
      e.preventDefault()
      // 日期落在折叠的另一周时，先让调用方展开对应行，再移动焦点。
      if (!items[to] || items[to].inert) { onEdge?.(step, i); return }
      if (items[to].disabled) return
      items[i].tabIndex = -1
      items[to].tabIndex = 0
      items[to].focus()
    })
  }

  /**
   * 下拉选择。按钮自己存值（button.value），改值用返回的函数。options: [[值, 文字, 收起时写的字], …]
   * mark(值) 给每一项前面加个记号；给了 onPick，选中后由它决定改不改。
   */
  function chooser(button, options, { mark, onPick, align = 'end' } = {}) {
    const label = button.querySelector('[data-label]'), name = button.getAttribute('aria-label')
    const set = value => {
      button.value = value
      const [, text = '', short = text] = options.find(o => o[0] === value) || []
      label.textContent = short
      button.setAttribute('aria-label', `${name}：${text}`)
      button.classList.toggle('set', value !== options[0][0])
    }
    button.setAttribute('aria-haspopup', 'listbox')
    button.setAttribute('aria-expanded', 'false')
    const openList = () => {
      const panel = el('div', 'options')
      panel.setAttribute('role', 'listbox')
      panel.setAttribute('aria-label', name)
      const items = options.map(([value, text]) => {
        const row = el('button', 'option', text)
        row.type = 'button'
        row.dataset.value = value
        row.tabIndex = value === button.value ? 0 : -1
        row.setAttribute('role', 'option')
        row.setAttribute('aria-selected', String(value === button.value))
        if (mark) row.prepend(mark(value))
        row.onclick = () => { hidePop(true); (onPick || set)(value) }
        panel.append(row)
        return row
      })
      roam(panel, () => items, 1)
      showPop(button, panel, { wide: 132, align })
      items.find(x => x.tabIndex === 0)?.focus({ preventScroll: true })
    }
    button.addEventListener('click', () => isOpen(button) ? hidePop(true) : openList())
    button.addEventListener('keydown', e => {
      if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && !isOpen(button)) { e.preventDefault(); openList() }
    })
    set(button.value || options[0][0])
    return set
  }

  /** 更多操作：每一项一个名字、一句说明。items: [{ id, icon, text, hint, run }, …] */
  function menu(button, items) {
    button.setAttribute('aria-haspopup', 'menu')
    button.setAttribute('aria-expanded', 'false')
    const openMenu = () => {
      const panel = el('div', 'menu')
      panel.setAttribute('role', 'menu')
      panel.setAttribute('aria-label', button.getAttribute('aria-label'))
      const rows = items.map((item, i) => {
        const row = el('button', 'menuItem')
        row.type = 'button'
        row.id = item.id
        row.tabIndex = i ? -1 : 0
        row.setAttribute('role', 'menuitem')
        row.append(icon(item.icon), el('b', '', item.text), el('span', '', item.hint))
        row.onclick = () => { hidePop(true); item.run() }
        return row
      })
      panel.append(...rows)
      roam(panel, () => rows, 1)
      showPop(button, panel, { align: 'end' })
      rows[0].focus({ preventScroll: true })
    }
    button.addEventListener('click', () => isOpen(button) ? hidePop(true) : openMenu())
    button.addEventListener('keydown', e => {
      if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && !isOpen(button)) { e.preventDefault(); openMenu() }
    })
  }

  /**
   * 把随手打的时刻读成 HH:mm。空是全天，读不懂返回 null。认得 9、930、9:30、9 点半、下午三点一刻。
   * 和前面那个词对不上的，以及「晚上 12 点」这种说不准是哪一天的，都算读不懂，不替用户猜。
   */
  const NUM = '零一二三四五六七八九'
  function readTime(raw) {
    const s = String(raw || '').normalize('NFKC').replace(/\s+/g, '').replace(/[.。]/g, ':').replace(/两/g, '二')
      .replace(/([一三])刻/, (_, q) => q === '一' ? '15分' : '45分')
      .replace(/[零一二三四五六七八九十]+/g, digits => {
        if (!digits.includes('十')) return [...digits].map(c => NUM.indexOf(c)).join('')
        const tens = /^([二三四五])?十([一二三四五六七八九])?$/.exec(digits)
        if (!tens) return digits // 不把「六十」分拆成 6 和 10 再按 6:10 读
        return (tens[1] ? NUM.indexOf(tens[1]) : 1) * 10 + (tens[2] ? NUM.indexOf(tens[2]) : 0)
      })
    if (!s || s === '全天') return ''
    const m = /^(凌晨|早上|上午|中午|下午|傍晚|晚上)?(?:(\d{1,2})(?::(\d{1,2})|[点时](?:钟|整|(半|\d{1,2})分?)?)?|(\d{1,2})(\d{2}))$/.exec(s)
    if (!m) return null
    const part = m[1], min = m[6] != null ? +m[6] : m[4] === '半' ? 30 : +(m[3] ?? m[4] ?? 0)
    let h = +(m[2] ?? m[5])
    if (!h && /中午|下午|傍晚/.test(part)) return null
    if (part === '凌晨' && h === 12) h = 0
    else if (part === '中午' ? h < 3 : part === '晚上' ? h > 4 && h < 12 : /下午|傍晚/.test(part) && h < 12) h += 12
    const fits = { 凌晨: h < 7, 早上: h < 12, 上午: h < 13, 中午: h > 10 && h < 15, 傍晚: h >= 16 && h < 21, 晚上: h > 16 }[part] ?? true
    return fits && h < 24 && min < 60 ? `${pad(h)}:${pad(min)}` : null
  }

  /** 时刻：直接打字，或者点时钟从小时和分钟里挑。 */
  function timeField(input, trigger) {
    const field = input.closest('.timeField')
    const tidy = () => {
      const t = readTime(input.value)
      field.classList.toggle('bad', t === null)
      input.setAttribute('aria-invalid', String(t === null))
      if (t !== null) input.value = t
      field.classList.toggle('set', !!t)
      return t
    }
    input.addEventListener('blur', tidy)
    input.addEventListener('input', () => { field.classList.remove('bad'); input.removeAttribute('aria-invalid') })
    trigger.setAttribute('aria-haspopup', 'dialog')
    trigger.setAttribute('aria-expanded', 'false')
    const openClock = back => {
      const panel = el('div', 'clock')
      panel.setAttribute('role', 'dialog')
      panel.setAttribute('aria-label', '选择时刻')
      const now = tidy() || ''
      let hour = now ? +now.slice(0, 2) : -1, minute = now ? +now.slice(3) : -1
      const groups = []
      const paint = () => {
        for (const [items, value] of [[groups[0], hour], [groups[1], minute]])
          for (const b of items) b.setAttribute('aria-pressed', String(+b.dataset.n === value))
      }
      const block = (title, values, columns, pick) => {
        const box = el('div', 'clockBlock')
        box.setAttribute('role', 'group')
        box.setAttribute('aria-label', title)
        box.append(el('span', 'clockName', title))
        const grid = el('div', 'clockGrid')
        const items = values.map((n, i) => {
          const b = el('button', 'cell num', pad(n))
          b.type = 'button'
          b.dataset.n = n
          b.tabIndex = i ? -1 : 0
          b.setAttribute('aria-label', `${n} ${title}`)
          b.onclick = () => pick(n)
          grid.append(b)
          return b
        })
        roam(grid, () => items, columns)
        box.append(grid)
        panel.append(box)
        groups.push(items)
      }
      const write = () => { input.value = `${pad(hour)}:${pad(Math.max(0, minute))}`; tidy(); paint(); input.dispatchEvent(new Event('change', { bubbles: true })) }
      block('点', [...Array(24).keys()], 6, n => { hour = n; if (minute < 0) minute = 0; write() })
      block('分', [...Array(12).keys()].map(n => n * 5), 6, n => { minute = n; if (hour < 0) hour = new Date().getHours(); write(); hidePop(true) })
      const all = el('button', 'btn quiet', '全天')
      all.type = 'button'
      all.onclick = () => { input.value = ''; tidy(); hidePop(true); input.dispatchEvent(new Event('change', { bubbles: true })) }
      panel.append(all)
      paint()
      showPop(trigger, panel, { wide: 244, fit: true, keep: field, back })
      const on = groups[0][hour < 0 ? new Date().getHours() : hour]
      groups[0][0].tabIndex = -1
      on.tabIndex = 0
      on.focus({ preventScroll: true })
    }
    trigger.addEventListener('click', () => isOpen(trigger) ? hidePop(true) : openClock())
    input.addEventListener('keydown', e => { if (e.key === 'ArrowDown' && e.altKey) { e.preventDefault(); openClock(input) } })
    return {
      read: tidy,
      clear: () => { input.value = ''; tidy() },
      set: v => {
        input.value = v || ''
        if (!input.value || readTime(input.value) !== null) tidy()
        else field.classList.add('set')
      }
    }
  }

  function pager(before, after, turn) {
    const head = el('div', 'miniHead'), title = el('b', 'num')
    title.setAttribute('aria-live', 'polite')
    const step = (name, text, by) => {
      const b = el('button', 'mini')
      b.type = 'button'
      b.setAttribute('aria-label', text)
      b.append(icon(name))
      b.onclick = () => turn(by)
      return b
    }
    head.append(step('prev', before, -1), title, step('next', after, 1))
    return { head, title }
  }

  /** 日期：展开是一只小月盘。按钮自己存值（button.value = YYYY-MM-DD）；给了 onPick，选好后回调。 */
  function dateField(button, onPick, { compact = false } = {}) {
    const label = button.querySelector('[data-label]'), name = button.getAttribute('aria-label')
    const set = ds => {
      const info = Almanac.dayInfo(ds)
      if (!info || info.year < 2000 || info.year > 2050) return
      button.value = ds
      const full = `${info.year} 年 ${info.month} 月 ${info.day} 日 ${info.weekdayText}`
      label.textContent = compact ? `${info.year} 年 ${info.month} 月 ${info.day} 日` : full
      button.setAttribute('aria-label', `${name}：${full}`)
    }
    button.setAttribute('aria-haspopup', 'dialog')
    button.setAttribute('aria-expanded', 'false')
    const openMonth = () => {
      const from = Almanac.parseDateStr(button.value || Almanac.todayStr())
      let y = from.year, m = from.month
      const panel = el('div', 'miniMonth')
      panel.setAttribute('role', 'dialog')
      panel.setAttribute('aria-label', '选择日期')
      const { head, title } = pager('上一月', '下一月', step => { turn(step); fill() }), grid = el('div', 'miniGrid'), week = el('div', 'miniWeek')
      const turn = step => {
        const at = new Date(y, m - 1 + step, 1)
        if (at.getFullYear() < 2000 || at.getFullYear() > 2050) return false
        y = at.getFullYear(); m = at.getMonth() + 1
        return true
      }
      for (const d of '一二三四五六日') week.append(el('span', '', d))
      week.setAttribute('aria-hidden', 'true')
      let items = []
      const fill = focus => {
        title.textContent = `${y} 年 ${m} 月`
        const today = Almanac.todayStr()
        items = Almanac.monthGrid(y, m).map(c => {
          const b = el('button', 'cell num' + (c.inMonth ? '' : ' outside') + (c.date === today ? ' today' : ''), String(c.day))
          b.type = 'button'
          b.dataset.date = c.date
          b.disabled = c.year < 2000 || c.year > 2050
          b.tabIndex = -1
          b.setAttribute('aria-label', `${c.month} 月 ${c.day} 日 ${c.cellLabel}`)
          b.setAttribute('aria-pressed', String(c.date === button.value))
          b.onclick = () => { set(c.date); hidePop(true); button.dispatchEvent(new Event('change', { bubbles: true })); onPick?.(c.date) }
          return b
        })
        grid.replaceChildren(...items)
        const at = items.find(b => b.dataset.date === (focus || button.value)) || items.find(b => !b.classList.contains('outside'))
        at.tabIndex = 0
        if (focus) at.focus({ preventScroll: true })
      }
      roam(grid, () => items, 7, (step, i) => {
        const p = Almanac.parseDateStr(items[i].dataset.date), to = new Date(p.year, p.month - 1, p.day + step)
        if (turn(Math.sign(step))) fill(Almanac.formatDate(to.getFullYear(), to.getMonth() + 1, to.getDate()))
      })
      panel.append(head, week, grid)
      fill()
      showPop(button, panel, { wide: 268, fit: true })
      items.find(b => b.tabIndex === 0)?.focus({ preventScroll: true })
    }
    button.addEventListener('click', () => isOpen(button) ? hidePop(true) : openMonth())
    return set
  }

  /** 月份：一年十二个月，两边换年。at() 给出眼下的 [年, 月]，pick(年, 月) 翻过去。 */
  function monthField(button, at, pick) {
    button.setAttribute('aria-haspopup', 'dialog')
    button.setAttribute('aria-expanded', 'false')
    const openYear = () => {
      const [year, month] = at(), today = Almanac.parseDateStr(Almanac.todayStr())
      let y = year, items = []
      const panel = el('div', 'miniMonth monthPick'), grid = el('div', 'miniGrid')
      panel.setAttribute('role', 'dialog')
      panel.setAttribute('aria-label', '选择月份')
      const { head, title } = pager('上一年', '下一年', step => { y = Math.max(2000, Math.min(2050, y + step)); fill() })
      const fill = (focus = -1) => {
        title.textContent = `${y} 年`
        items = Array.from({ length: 12 }, (_, i) => {
          const b = el('button', 'cell num' + (y === today.year && i + 1 === today.month ? ' now' : ''), `${i + 1} 月`)
          b.type = 'button'
          b.tabIndex = i === (focus < 0 ? month - 1 : focus) ? 0 : -1
          b.setAttribute('aria-pressed', String(y === year && i + 1 === month))
          b.onclick = () => { hidePop(true); pick(y, i + 1) }
          return b
        })
        grid.replaceChildren(...items)
        if (focus >= 0) items[focus].focus({ preventScroll: true })
      }
      roam(grid, () => items, 4, (step, i) => {
        const to = y + Math.sign(step)
        if (to < 2000 || to > 2050) return
        y = to
        fill((i + step + 12) % 12)
      })
      panel.append(head, grid)
      fill()
      showPop(button, panel, { wide: 268 })
      items[month - 1].focus({ preventScroll: true })
    }
    button.addEventListener('click', () => isOpen(button) ? hidePop(true) : openYear())
  }

  // ---- 图标说明：data-tip，停一下才出现；说明文字同时写在 aria-label 里 ----
  let tip = null, tipTimer = 0, tipFor = null
  function hideTip() {
    clearTimeout(tipTimer)
    tipFor = null
    tip?.classList.remove('on')
  }
  function showTip(target) {
    if (!tip) { tip = el('div', 'tip'); tip.setAttribute('aria-hidden', 'true'); document.body.append(tip) }
    // 展开了的，或者正在里面打字的，不用再说一遍
    if (!target.isConnected || current?.anchor === target || (target !== document.activeElement && target.contains(document.activeElement))) return
    tip.textContent = target.dataset.tip
    const a = target.getBoundingClientRect(), w = tip.offsetWidth, h = tip.offsetHeight
    const under = a.bottom + 7 + h < innerHeight - 6
    tip.style.left = Math.max(8, Math.min(innerWidth - w - 8, a.left + a.width / 2 - w / 2)) + 'px'
    tip.style.top = (under ? a.bottom + 7 : a.top - h - 7) + 'px'
    tip.classList.add('on')
  }
  document.addEventListener('pointerover', e => {
    const target = e.pointerType === 'touch' ? null : e.target.closest?.('[data-tip]')
    if (target === tipFor) return
    hideTip()
    if (target) { tipFor = target; tipTimer = setTimeout(showTip, 420, target) }
  })
  document.addEventListener('focusin', e => {
    const target = e.target.closest?.('[data-tip]')
    hideTip()
    if (target?.matches(':focus-visible')) { tipFor = target; tipTimer = setTimeout(showTip, 420, target) }
  })
  document.addEventListener('focusout', hideTip)
  // 触屏没有「指到」：点一下写着说明、本身又不能点的字，就把说明亮出来，再点别处收起
  let touched = false
  document.addEventListener('pointerdown', e => { touched = e.pointerType === 'touch'; hideTip() }, true)
  document.addEventListener('click', e => {
    const target = touched && e.target.closest?.('[data-tip], button, input, .search')
    if (target && target.matches('[data-tip]:not(button, input, .search)')) { tipFor = target; showTip(target) }
  })
  document.addEventListener('keydown', hideTip, true)
  document.addEventListener('scroll', hideTip, true)

  for (const svg of document.querySelectorAll('svg[data-i]')) draw(svg)
  return Object.freeze({ icon, glide, roam, chooser, menu, readTime, timeField, dateField, monthField, showPop, hidePop, isOpen, opensFrom })
})()
globalThis.LongeCalendarControls = LongeCalendarControls
