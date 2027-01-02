// R-46..R-50, D-101. The desk is for using: open, side by side, add. Versions, stopping, uninstalling, export and
// connections are in application management.
// 整条就是一个按钮：点空白处收起或展开。它不读应用页面，只取应用已经保存在本机的内容做预览。
import { DESK_STYLES, agentMark, appMark, paintSample } from './deskart.js'

const PACKAGE = 'ai.longe.agent.'
const AGENTS = {
  longe:{ label:'Longe Agent', who:'Longe 自带', account:'你在 Longe 里接的模型' },
  codex:{ label:'Codex', who:'OpenAI', account:'你本机登录的 Codex' },
  claude:{ label:'Claude Code', who:'Anthropic', account:'你本机登录的 Claude Code' },
  pi:{ label:'pi', who:'earendil-works', account:'你在 pi 里配好的账号' }
}
// 窗口不到 840 高时默认收着：展开会把工作台里的推荐技能和证据挤没。用户自己点开的照旧。
const LINE = () => innerHeight < 640 ? 32 : 48, FULL = { shore:212,glaze:136 }, SHORT = 840

export function createDeskband(ctx) {
  const { root, api, node, button, icon, modal, close, menu, report } = ctx
  const band = document.getElementById('deskband')
  const toggle = document.getElementById('deskToggle')
  const line = document.getElementById('deskLine'), top = document.getElementById('deskTop')
  const panel = document.getElementById('deskStyles')
  const previews = new Map(), wrote = new Set()
  const roomy = () => innerHeight >= SHORT && innerWidth >= 480
  let tall = roomy(), wanted = true, hints = true, open = null, style = 'shore', steward = 'longe', ready = false, signature = '', shelf = null, shelfRead = 0, passed = [], dialogEpoch = 0
  let keptItems = [], keptLoaded = false, keptSeq = 0, appsKeySig = ''

  async function refreshSurfaces() {
    if (!ctx.listSurfaces || !ctx.snapshot() || ctx.ended()) return
    const seq = ++keptSeq
    try {
      const result = await ctx.listSurfaces()
      if (seq !== keptSeq || ctx.ended()) return
      keptLoaded = true
      keptItems = Array.isArray(result?.items) ? result.items : []
      draw()
    } catch { /* READ_ONLY or offline: keep the current desk visible without overwriting anything */ }
  }

  const agentOf = app => app.id === ctx.snapshot()?.home?.id || app.key === ctx.snapshot()?.home?.key ? 'longe' :
    app.id.startsWith(PACKAGE) && AGENTS[app.id.slice(PACKAGE.length)] ? app.id.slice(PACKAGE.length) : null
  const present = () => (ctx.snapshot()?.applications || []).filter(a => !['removed','fresh'].includes(a.installation.state))
  const order = Object.keys(AGENTS)
  const agents = () => present().map(app => ({ app,id:agentOf(app) })).filter(a => a.id).sort((a,b) => order.indexOf(a.id)-order.indexOf(b.id))
  const seated = () => agents().some(a => a.id === steward && a.app.running) ? steward : 'longe'
  const agentName = id => id === 'longe' && agents().length < 2 ? 'Agent' : AGENTS[id].label
  const height = () => FULL[style] ?? FULL.shore
  // 管案头的排第一，其余按固定次序。
  const roster = () => { const id = seated();return agents().sort((a,b) => (b.id === id)-(a.id === id)) }
  const sessions = () => (ctx.homePage()?.sessions || []).filter(s => !s.tutorial && !s.archived && !s.broken)

  // ── 收起与展开 ───────────────────────────────
  function shape() {
    // S-52 / A-97. Move focus before folding makes the cards inert.
    if (!open && top.contains(document.activeElement)) toggle.focus({ preventScroll:true })
    band.dataset.open = String(open)
    toggle.setAttribute('aria-expanded',String(open))
    band.style.setProperty('--desk-line',LINE()+'px')
    band.style.setProperty('--desk-full',height()+'px')
    top.inert = !open
    band.dataset.style = style
    // 山水画到窗底，案头展开时跟着上移，样式表按这两项算。
    root.dataset.desk = style
    root.dataset.deskOpen = String(open && !band.hidden)
  }
  toggle.onclick = () => {
    open = wanted = !open
    shape()
    ctx.save({ deskOpen:open }).catch(report)
    draw()
  }

  // A conversation, or any other page, is painted opaque above the desk and would cut the hills in a straight line.
  // Mist hides the cut. A new session lets the hills through only from 600 by 560 up (D-37, the @media in index.html).
  // The side panel and the project right panel are opaque too; when only those are, the mist stays under them.
  function mist() {
    const home = ctx.homePage(), at = home?.sessions?.find(s => s.session === home.selected)
    const main = document.querySelector('#surface .appPane[data-slot=main]:not([hidden])'), pane = main?.getBoundingClientRect()
    const desk = band.getBoundingClientRect(), side = document.getElementById('sideHead').getBoundingClientRect()
    const rp = document.getElementById('projectPanel')
    const rpRect = rp && root.classList.contains('hasProjectPanel') && !root.classList.contains('focus') ? rp.getBoundingClientRect() : null
    const rpShown = !!rpRect && rpRect.width > 0
    const beside = side.width > 0 && !root.classList.contains('stack')
    const all = !!main && main !== home?.pane || !!at && !at.blank || !!pane && (pane.width < 600 || pane.height < 560) ||
      side.width > 0 && !beside || rpShown && rpRect.left <= desk.left + 1
    const left = root.dataset.side === 'left'
    const leftW = beside && left ? Math.max(0, side.right - desk.left) : 0
    let rightEdge = Infinity
    if (beside && !left) rightEdge = Math.min(rightEdge, side.left)
    if (rpShown) rightEdge = Math.min(rightEdge, rpRect.left)
    const rightW = rightEdge < Infinity ? Math.max(0, desk.right - rightEdge) : 0
    if (all) {
      band.dataset.mist = 'true'
    } else if (leftW > 0 && rightW > 0) {
      band.dataset.mist = 'both'
      band.style.setProperty('--mist', rightW + 'px')
      band.style.setProperty('--mist-left', leftW + 'px')
    } else if (rightW > 0) {
      band.dataset.mist = 'right'
      band.style.setProperty('--mist', rightW + 'px')
    } else if (leftW > 0) {
      band.dataset.mist = 'left'
      band.style.setProperty('--mist', leftW + 'px')
    } else {
      band.dataset.mist = 'false'
    }
  }
  const edges = new ResizeObserver(() => edges.edge?.())
  let across = 0
  const layoutWatch = new ResizeObserver(() => requestAnimationFrame(() => {
    mist()
    if (across !== band.clientWidth) { across = band.clientWidth;fit() }
    if (panel.matches(':popover-open')) positionPanel()
  }))
  band.addEventListener('transitionend',e => {
    if (e.target === band && e.propertyName === 'height' && panel.matches(':popover-open')) positionPanel()
  })
  for (const el of [band,document.getElementById('sideHead'),document.getElementById('projectPanel')])
    if (el) layoutWatch.observe(el)
  addEventListener('resize',() => {
    if (!ready) return
    const now = roomy()
    // 窗口大小变了就直接到位，不放收展的动画。
    band.classList.add('still')
    setTimeout(() => band.classList.remove('still'),300)
    const changed = now !== tall
    if (changed) { tall = now;open = tall && wanted }
    shape()
    if (changed) draw()
    if (!changed) fit()
    if (panel.matches(':popover-open')) positionPanel()
  })

  // ── 那一条 ───────────────────────────────────
  // R-46, D-123. One Agent takes many conversations, across projects, and one project has many Agents. So nobody
  // here is "busy" or "waiting": what waits for the owner is a conversation. The desk counts them and lists them.
  function jobs(id) {
    const rows = sessions().filter(s => !id || (s.agent || 'longe').replace('liupei','longe') === id)
    return { asks:rows.filter(s => s.pending),works:rows.filter(s => s.busy && !s.pending) }
  }
  const placeOf = s => s.workspace ? s.alias || s.project || '项目' : '未关联项目'
  const titleOf = s => {
    const t = (s.title || '').trim() || '新会话'
    const chars = [...t]
    return chars.length > 20 ? chars.slice(0,19).join('')+'…' : t
  }
  // 件数是单独的按钮：只有一件就直接去，几件就列出来挑。wide 时两种都写，窄处先写等你的。
  function tally(id,wide) {
    const { asks,works } = jobs(id), all = [...asks,...works]
    if (!all.length) return null
    const go = s => ctx.openSession(s.session)
    const b = button(null,() => all.length === 1 ? go(all[0]) : menu(b,[
      ...asks.map(s => [titleOf(s)+' · '+placeOf(s)+' · 等你拍板',() => go(s)]),
      ...(asks.length && works.length ? [null] : []),
      ...works.map(s => [titleOf(s)+' · '+placeOf(s)+' · 在做',() => go(s)])
    ],'start'),'deskTally')
    const part = (n,kind,full,short) => {
      const el = node('small',n+(wide ? full : short),kind)
      if (wide) { el.dataset.full = n+full;el.dataset.short = n+short }
      return el
    }
    if (asks.length) b.append(part(asks.length,'asks',' 件等你拍板',' 等你'))
    if (works.length && (wide || !asks.length)) b.append(part(works.length,'works',' 件在做',' 在做'))
    b.title = (id ? AGENTS[id].label+'：' : '')+[asks.length && asks.length+' 件等你拍板',works.length && works.length+' 件在做'].filter(Boolean).join('，')+
      (all.length === 1 ? '。打开「'+titleOf(all[0])+'」' : '。看看是哪几件')
    b.setAttribute('aria-label',b.title)
    if (all.length > 1) b.setAttribute('aria-haspopup','menu')
    return b
  }
  function openAgent(app,id,lead) {
    if (!app.running) return ctx.detail(app)
    // D-124. A click on the workbench in the side pane only focuses it.
    if (id === 'longe' && ctx.showing(app) === 'side') return ctx.openApp(app)
    return lead ? ctx.openAgent() : ctx.openAgent(id)
  }
  function agentButton(app,id,lead) {
    const b = button(null,() => openAgent(app,id,lead),'deskAgent')
    b.append(agentMark(id))
    // 收着的时候只有管案头的露名字，别的留个标记。
    if (lead) { b.append(node('span',agentName(id)));b.classList.add('lead') }
    b.title = lead ? '打开 '+agentName(id) : '和 '+agentName(id)+' 开一段新会话'
    if (id === 'longe') {
      shown(b,b,app,agentName(id))
      b.oncontextmenu = e => { e.preventDefault();menu(b,agentActions(app,id,lead)) }
    }
    b.setAttribute('aria-label',b.title)
    return b
  }
  // 放不下的名字先不露，末尾说还有几款。这句话不是按钮，点它就是点这一条，案头展开后都在。
  function fit() {
    const names = line.querySelector('.deskNames'), left = names?.querySelector('.deskLeft')
    if (!names) return
    left?.remove()
    names.classList.remove('tight')
    const count = names.querySelector(':scope>.deskTally')
    if (count) for (const el of count.children) { el.hidden = false;if (el.dataset.full) el.textContent = el.dataset.full }
    const appAll = [...names.querySelectorAll('.deskAgent:not(.lead),.deskName')]
    const surfaceAll = [...names.querySelectorAll('.deskSurfaceChip')]
    const keptGap = names.querySelector('.deskGap.keptGap'), appGap = names.querySelector('.deskGap.appGap')
    for (const b of [...appAll, ...surfaceAll]) b.hidden = false
    if (keptGap) keptGap.hidden = false
    if (appGap) appGap.hidden = false
    if (open || names.scrollWidth <= names.clientWidth) return
    const more = node('span',null,'deskLeft')
    names.append(more)
    let hiddenApps = 0, hiddenSurfaces = 0
    const writeMore = () => {
      // R-46, D-150. Never count kept surfaces as installed applications.
      const parts = []
      if (hiddenApps) parts.push('还有 '+hiddenApps+' 款')
      if (hiddenSurfaces) parts.push((hiddenApps ? '' : '还有 ')+hiddenSurfaces+' 张')
      more.textContent = parts.join(' · ')
    }
    for (const b of [...appAll].reverse()) {
      if ((hiddenApps || hiddenSurfaces) && names.scrollWidth <= names.clientWidth) break
      if (document.activeElement === b) toggle.focus({ preventScroll:true })
      b.hidden = true
      hiddenApps++
      writeMore()
    }
    for (const b of [...surfaceAll].reverse()) {
      if ((hiddenApps || hiddenSurfaces) && names.scrollWidth <= names.clientWidth) break
      if (document.activeElement === b) toggle.focus({ preventScroll:true })
      b.hidden = true
      hiddenSurfaces++
      writeMore()
    }
    if (keptGap) keptGap.hidden = !names.querySelector('.deskSurfaceChip:not([hidden])')
    if (appGap) appGap.hidden = !names.querySelector('.deskName:not([hidden])')
    // 极窄窗口同时带着件数时，先收短件数写法，保住「还有几款」不被裁断。
    if (count && names.scrollWidth > names.clientWidth) {
      const asks = count.querySelector('.asks'), works = count.querySelector('.works')
      if (asks && works) works.hidden = true
      for (const el of count.children) if (el.dataset.short) el.textContent = el.dataset.short
    }
    // 还放不下，就让管案头的名字末尾省略。
    names.classList.toggle('tight',names.scrollWidth > names.clientWidth)
  }
  // 已经在主区或并排栏里的，在案头上标出来。
  function shown(b,holder,app,name=app.name) {
    const at = ctx.showing(app)
    if (at === 'main') b.setAttribute('aria-current','page')
    if (at !== 'side') return
    b.title = name+'，在并排栏'
    holder.append(icon('beside'))
  }
  const sideAction = app => ['并排打开',() => ctx.openApp(app,true),{ disabled:!app.running || !!ctx.showing(app) }]
  function appActions(app) {
    return [
      ['打开',() => ctx.openApp(app)],
      sideAction(app),
      ['拆开看看',() => takeApart(app).catch(report),{ disabled:!whole(app) }],
      null,['管理…',() => ctx.detail(app)]
    ]
  }
  function appButton(app,at) {
    const b = button(null,() => ctx.openApp(app),'deskName')
    vessel(b,app,at)
    b.append(node('span',app.name))
    if (!app.running) { b.classList.add('away');b.title = app.name+'，没有在运行' }
    else b.title = '打开'+app.name
    shown(b,b,app)
    b.setAttribute('aria-label',b.title)
    // D-124. Collapsed desk strip also supports right-click side-by-side opening.
    b.oncontextmenu = e => { e.preventDefault();menu(b,appActions(app)) }
    return b
  }

  // ── 展开后的案面 ─────────────────────────────
  function lines(text) {
    if (!text?.trim()) return []
    try {
      const value = JSON.parse(text)
      if (value && typeof value === 'object') {
        const items = Array.isArray(value) ? value : Object.values(value).flat()
        return items.map(v => typeof v === 'string' ? v : v?.title || v?.text || v?.name).filter(v => typeof v === 'string' && v.trim()).slice(0,5)
          .map(v => v.trim())
      }
    } catch { /* plain text below */ }
    return text.trim().split(/\n+/).slice(0,5).map(v => v.trim())
  }
  async function look(app) {
    if (!app.running) return
    const stamp = app.installation.data?.revision ?? app.installation.revision
    const had = previews.get(app.key)
    if (!app.installation.data?.saved && !wrote.has(app.key) || had?.stamp === stamp) return
    const reading = { stamp,at:Date.now(),text:had?.text || '' }
    previews.set(app.key,reading)
    try {
      const { text } = await api('export/'+app.key)
      // A later read has taken over, or nothing changed.
      if (previews.get(app.key) !== reading || had?.text === text) return
      previews.set(app.key,{ stamp,at:Date.now(),text })
      draw(true)
    } catch { /* 没有内容可看，磁贴照常能打开。 */ }
  }
  // 釉器按摆放的次序取色，相邻两件不会同色；随附应用使用清琉双墨专属图标（临水直接落水线，釉色托轻瓷底）。
  function vessel(holder,app,at) {
    const art = appMark(app.id)
    if (style !== 'glaze') {
      if (art) holder.append(art)
      return
    }
    if (art) {
      const mark = node('i',null,'deskGlyph hasMark')
      mark.setAttribute('aria-hidden','true')
      mark.append(art)
      holder.append(mark)
      return
    }
    const ch = [...(app.name || '').trim()][0] || '应'
    const mark = node('i',ch,'deskGlyph')
    mark.dataset.tint = String(at%6)
    if (/^[A-Za-z0-9]$/.test(ch)) mark.dataset.latin = 'true'
    mark.setAttribute('aria-hidden','true')
    holder.append(mark)
  }
  // ── 留着的卡片（D-150，直接摆上案头） ──────────
  function surfaceActions(item) {
    const rows = [['打开',() => ctx.openSurface?.(item.id)]]
    if (item.installedAppKey && ctx.openAppByKey) rows.push(['打开应用',() => ctx.openAppByKey(item.installedAppKey)])
    else if (item.interactive && item.packAvailable !== false && ctx.packable() && ctx.packSurface)
      rows.push(['做成应用',() => ctx.packSurface(item)])
    rows.push(null,['移除',() => ctx.removeSurface?.(item)])
    return rows
  }
  function surfaceButton(item) {
    const hasDraft = !!ctx.hasSurfaceDraft?.(item.id)
    const b = button(null,() => ctx.openSurface?.(item.id),'deskSurfaceChip'+(hasDraft ? ' hasDraft' : ''))
    b.dataset.surfaceId = item.id
    b.append(icon('surface'),node('span',item.title,'truncate'))
    b.title = '打开留着的卡片「'+item.title+'」'+(hasDraft ? '（有改动尚未保存）' : '')
    b.setAttribute('aria-label',b.title)
    b.oncontextmenu = e => { e.preventDefault();menu(b,surfaceActions(item)) }
    return b
  }
  function surfaceTile(item) {
    const hasDraft = !!ctx.hasSurfaceDraft?.(item.id)
    const card = node('li',null,'deskTile deskSurfaceTile'+(hasDraft ? ' hasDraft' : ''))
    card.dataset.surfaceId = item.id
    const b = button(null,() => ctx.openSurface?.(item.id),'deskOpen')
    const title = node('b')
    if (style === 'glaze') {
      const mark = node('i',null,'deskGlyph isSurface')
      mark.setAttribute('aria-hidden','true')
      mark.append(icon('surface'))
      title.append(mark)
    } else {
      const mark = node('span',null,'deskSurfaceMark')
      mark.setAttribute('aria-hidden','true')
      mark.append(icon('surface'))
      title.append(mark)
    }
    title.append(node('span',item.title,'truncate'))
    if (hasDraft) title.append(node('em','未保存','deskSurfaceTag draft'))
    else if (item.installedAppKey) title.append(node('em','已成应用','deskSurfaceTag done'))
    else if (item.shouldPrompt) title.append(node('em','可成应用','deskSurfaceTag hint'))
    b.append(title)
    const body = node('div',null,'deskPeek')
    const preview = Array.isArray(item.preview) ? item.preview : []
    if (style === 'glaze') {
      if (hasDraft) body.append(node('p','有改动尚未保存','draft'))
      else if (preview.length) body.append(node('p',preview.slice(0,2).join(' · ')))
      else body.append(node('p','点开继续使用','quiet'))
    } else {
      if (hasDraft) body.append(node('p','有改动尚未保存','draft'))
      if (preview.length) for (const row of preview.slice(0,hasDraft ? 3 : 4)) body.append(node('p',row))
      else if (!hasDraft) body.append(node('p','点开继续使用','quiet'))
    }
    b.append(body)
    b.title = '打开留着的卡片「'+item.title+'」'
    b.setAttribute('aria-label',b.title)
    b.oncontextmenu = e => { e.preventDefault();menu(b,surfaceActions(item)) }
    const more = button(null,() => menu(more,surfaceActions(item)),'icon deskMore')
    more.append(icon('more'))
    more.title = '留着的卡片「'+item.title+'」的操作'
    more.setAttribute('aria-label',more.title)
    card.append(b,more)
    return card
  }

  function tile(app,at) {
    const item = node('li',null,'deskTile'), b = button(null,() => ctx.openApp(app),'deskOpen')
    const title = node('b')
    vessel(title,app,at)
    title.append(node('span',app.name,'truncate'))
    b.append(title)
    const seen = lines(previews.get(app.key)?.text), body = node('div',null,'deskPeek')
    if (!app.running) body.append(node('p',app.installation.state === 'repair' ? '需要修一下' : '已停用','quiet'))
    else if (seen.length) for (const row of seen) body.append(node('p',row))
    else body.append(node('p','还是空的','quiet'))
    b.append(body)
    b.title = '打开'+app.name
    shown(b,title,app)
    b.setAttribute('aria-label',b.title)
    const more = button(null,() => menu(more,appActions(app)),'icon deskMore')
    more.append(icon('more'))
    more.title = app.name+'的操作'
    more.setAttribute('aria-label',more.title)
    item.append(b,more)
    look(app)
    return item
  }
  // ── 常做的事 ─────────────────────────────────
  // 只在本机按会话标题数：去掉日期、数字和标点以后一样，就算同一件事。回绝过的不再提。
  // R-50. A turned-down one is remembered on this computer by a mark of its words, never by the words.
  function markOf(key) {
    let a = 0xdeadbeef, b = 0x41c6ce57
    for (const c of key) { const n = c.codePointAt(0);a = Math.imul(a^n,2654435761);b = Math.imul(b^n,1597334677) }
    a = Math.imul(a^(a>>>16),2246822507)^Math.imul(b^(b>>>13),3266489909)
    b = Math.imul(b^(b>>>16),2246822507)^Math.imul(a^(a>>>13),3266489909)
    return ((b>>>0).toString(16).padStart(8,'0')+(a>>>0).toString(16).padStart(8,'0')).slice(2)
  }
  const DATE_PARTS = /\b\d{4}[-/.]\d{1,2}(?:[-/.]\d{1,2})?\b|\b\d{1,2}[-/.]\d{1,2}\b|\d{2,4}\s*年(?:\s*\d{1,2}\s*月(?:\s*\d{1,2}\s*[日号])?)?|\d{1,2}\s*月(?:\s*\d{1,2}\s*[日号])?|\d{1,2}\s*[日号]|第\s*[0-9一二三四五六七八九十百]+\s*[周年月日号天期次]|[上下本]?(?:星期|礼拜)[一二三四五六日天]|(?:星期|礼拜|周)[一二三四五六日天]|\b(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?|mon(?:day)?|tue(?:sday)?|wed(?:nesday)?|thu(?:rsday)?|fri(?:day)?|sat(?:urday)?|sun(?:day)?)\b/giu
  function normalizeHabit(raw) {
    const stripped = raw.replace(DATE_PARTS,' ')
    const key = stripped.replace(/[\p{P}\p{S}\p{N}\s]+/gu,'').toLocaleLowerCase()
    const title = stripped.replace(/\p{N}+/gu,' ').replace(/^[\s\p{P}\p{S}]+|[\s\p{P}\p{S}]+$/gu,'').replace(/\s+/g,' ')
    return { key,title:title || raw }
  }
  function habit() {
    if (!hints) return null
    const seen = new Map()
    for (const s of sessions()) {
      if (s.blank || !s.title) continue
      const { key,title } = normalizeHabit(s.title)
      if (!key || key.length < 2 || passed.includes(markOf(key))) continue
      const row = seen.get(key) || { key,title,times:0 }
      row.times++
      seen.set(key,row)
    }
    return [...seen.values()].filter(r => r.times >= 3).sort((a,b) => b.times-a.times)[0] || null
  }
  function hint(found) {
    const box = node('span',null,'deskHint')
    const go = button(null,() => ctx.openAgent(null,'把「'+found.title+'」这件事做成一款 Longe 应用，下次我直接打开用：'),'deskHintGo')
    go.append(node('span','「'+found.title+'」','truncate'),node('span','做过 '+found.times+' 次，留在案头？'))
    go.title = '让 Agent 把它做成一款应用'
    const no = button(null,() => {
      const hadFocus = document.activeElement === no
      passed = [...passed,markOf(found.key)]
      ctx.save({ deskPass:markOf(found.key) }).catch(report)
      draw()
      if (hadFocus) toggle.focus({ preventScroll:true })
    },'icon')
    no.append(icon('close'))
    no.title = '不用提了'
    no.setAttribute('aria-label',no.title)
    box.append(go,no)
    return box
  }
  function agentActions(app,id,first) {
    const disabled = !app.running
    return [
      ['开一段新会话',() => ctx.openAgent(id),{ disabled }],
      ...(id === 'longe' ? [sideAction(app)] : []),
      first ? ['换一位来管案头',() => chooseSteward()] : ['请它来管案头',() => handOver(id),{ disabled }],
      ...(id === 'longe' ? [] : [['看它的名片',() => ctx.openApp(app),{ disabled }],['拆开看看',() => takeApart(app).catch(report),{ disabled:!whole(app) }]]),
      ['装一个 Agent',() => addAgent().catch(report)],
      null,['管理…',() => ctx.detail(app)]
    ]
  }
  // 所有 Agent 在同一张卡片里，一位一行。点名字就去找它，其余的事在这一行的「更多」里。
  function crew() {
    const card = node('ul',null,'deskCrew'), rows = roster(), lead = seated()
    card.setAttribute('aria-label','Agent')
    for (const { app,id } of rows) {
      const name = AGENTS[id].label, first = id === lead, on = app.running
      const missing = shelf?.find(s => s.agent === id)?.ready === false
      const item = node('li',null,'crewRow'), b = button(null,() => openAgent(app,id,first),'crewOpen')
      b.append(agentMark(id),node('span',name,'truncate'))
      if (first) item.classList.add('lead')
      if (!on || missing) item.classList.add('away')
      b.title = !on ? name+'，已停用' : missing ? name+'，本机还没装它的程序' :
        first ? '打开 '+name+(rows.length > 1 ? '，它管着案头' : '') : '和 '+name+' 开一段新会话'
      if (id === 'longe') shown(b,b,app,name)
      b.setAttribute('aria-label',b.title)
      const more = button(null,() => menu(more,agentActions(app,id,first)),'icon deskMore')
      more.append(icon('more'))
      more.title = name+'的操作'
      more.setAttribute('aria-label',more.title)
      const count = tally(id)
      item.append(b,...(count ? [count] : []),more)
      card.append(item)
    }
    return card
  }
  function draw(force = false) {
    if (!ready || band.hidden) return
    const apps = present().filter(a => !agentOf(a)), id = seated(), foundHabit = habit()
    const now = JSON.stringify([open,style,id,hints,passed.join(','),foundHabit?.key,foundHabit?.times,shelf?.map(s => s.ready),present().map(a => [a.key,a.name,a.installation.version,a.installation.generation,a.running,a.installation.state,a.installation.data?.revision,ctx.showing(a)]),
      keptItems.map(k => [k.id,k.title,k.revision,k.openCount,k.installedAppKey,k.shouldPrompt,k.preview,!!ctx.hasSurfaceDraft?.(k.id)]),
      sessions().map(s => [s.session,s.title,s.busy,s.pending,s.agent,s.blank,placeOf(s)])])
    if (!force && now === signature) { if (open) apps.forEach(look);return }
    signature = now
    const held = document.activeElement?.closest?.('#deskLine,#deskTop') ? document.activeElement.getAttribute('aria-label') || document.activeElement.textContent : null
    const names = node('div',null,'deskNames')
    // 展开以后名字和件数都在案面上，这一条只留「案头」两个字，其余地方点了就收起。
    // 有件事常做，也写在这里。
    if (open) {
      names.append(node('span','案头','deskTitle'))
      if (foundHabit) names.append(hint(foundHabit))
    } else {
      const group = node('span',null,'deskAgents')
      for (const { id:each,app } of roster()) if (app.running || each === id) group.append(agentButton(app,each,each === id))
      if (group.childElementCount) names.append(group)
      const count = tally(null,true)
      if (count) names.append(count)
    }
    if (!open && keptItems.length) {
      if (names.childElementCount) names.append(node('i',null,'deskGap keptGap'))
      names.append(...keptItems.map(surfaceButton))
    }
    if (!open && apps.length) {
      if (names.childElementCount) names.append(node('i',null,'deskGap appGap'))
      names.append(...apps.map(appButton))
    }
    const place = button(null,() => showPanel(),'icon deskPlace')
    place.id = 'deskPlace'
    place.append(icon('palette'))
    place.title = '案头的样式'
    place.setAttribute('aria-label','案头的样式')
    place.setAttribute('aria-haspopup','dialog')
    place.setAttribute('aria-controls','deskStyles')
    place.setAttribute('aria-expanded',String(panel.matches(':popover-open')))
    line.replaceChildren(names,place)
    fit()
    const list = node('ul',null,'deskTiles')
    if (keptItems.length) {
      list.append(...keptItems.map(surfaceTile))
      if (apps.length) {
        const sep = node('li',null,'deskTilesDivider')
        sep.setAttribute('role','separator')
        sep.setAttribute('aria-orientation','vertical')
        sep.setAttribute('aria-hidden','true')
        list.append(sep)
      }
    }
    list.append(...apps.map(tile))
    const add = node('div',null,'deskTile empty'), plus = button(null,() => addApp().catch(report),'deskOpen')
    plus.append(icon('plus'),node('span','添加应用'))
    plus.title = '添加应用'
    plus.setAttribute('aria-label',plus.title)
    add.append(plus)
    const scroll = top.querySelector('.deskTiles')?.scrollLeft || 0
    // 一位 Agent 都没有时，不留一张空卡片。
    top.replaceChildren(...(roster().length ? [crew()] : []),list,add)
    list.scrollLeft = scroll
    // 放不下时边上淡出，说明还能横着滚。
    const edge = () => {
      list.classList.toggle('moreBefore',list.scrollLeft > 1)
      list.classList.toggle('moreAfter',list.scrollLeft+list.clientWidth < list.scrollWidth-1)
    }
    list.onscroll = edge
    edges.disconnect()
    edges.observe(list)
    edges.edge = edge
    requestAnimationFrame(edge)
    if (held) {
      const target = [...band.querySelectorAll('button:not([hidden])')].find(b =>
        !b.closest('[inert]') && (b.getAttribute('aria-label') || b.textContent) === held)
      ;(target || toggle).focus({ preventScroll:true })
    }
  }

  // ── 样式 ────────────────────────────────────
  function stylePicker() {
    function check(option,selected) {
      option.setAttribute('aria-checked',String(selected))
      option.tabIndex = selected ? 0 : -1
    }
    const box = node('div',null,'deskStyleList')
    box.setAttribute('role','radiogroup')
    box.setAttribute('aria-label','案头样式')
    const dark = root.classList.contains('dark')
    for (const item of DESK_STYLES) {
      const b = node('button',null,'deskStyle')
      b.type = 'button'
      b.dataset.deskStyle = item.id
      b.setAttribute('role','radio')
      check(b,style === item.id)
      const sample = node('canvas')
      paintSample(sample,{ style:item.id,dark,width:132,height:63 })
      const text = node('span')
      text.append(node('b',item.name),node('small',item.note))
      b.append(sample,text)
      b.onclick = () => {
        for (const other of box.children) check(other,other === b)
        ctx.save({ deskStyle:item.id }).catch(report)
      }
      box.append(b)
    }
    box.onkeydown = e => {
      const step = { ArrowRight:1,ArrowDown:1,ArrowLeft:-1,ArrowUp:-1 }[e.key]
      if (!step) return
      e.preventDefault()
      const all = [...box.children], next = all[(all.indexOf(document.activeElement)+step+all.length)%all.length]
      next.focus()
      next.click()
    }
    return box
  }
  let skipNextPlaceClick = false, restorePanelFocus = false, clearSkipTimer = 0
  function dismissPanel(restore = false) {
    restorePanelFocus = restore
    if (panel.matches(':popover-open')) panel.hidePopover()
  }
  panel.addEventListener('beforetoggle',e => {
    const opened = e.newState === 'open'
    if (opened) restorePanelFocus = true
    document.getElementById('deskPlace')?.setAttribute('aria-expanded',String(opened))
  })
  panel.addEventListener('toggle',e => {
    const place = document.getElementById('deskPlace')
    const opened = e.newState === 'open'
    place?.setAttribute('aria-expanded',String(opened))
    if (!opened) {
      const restore = restorePanelFocus
      restorePanelFocus = false
      if (restore && (document.activeElement === document.body || panel.contains(document.activeElement)))
        place?.focus({ preventScroll:true })
    }
  })
  document.addEventListener('pointerdown',e => {
    if (!panel.matches(':popover-open') || panel.contains(e.target)) return
    const place = document.getElementById('deskPlace')
    if (place?.contains(e.target)) {
      if (!e.isPrimary || e.button !== 0) return
      // Native auto-popover light-dismiss hides `panel` on pointerup before `click` runs.
      skipNextPlaceClick = true
      restorePanelFocus = true
      clearTimeout(clearSkipTimer)
      return
    }
    restorePanelFocus = false
  },true)
  const releasePlaceClick = () => {
    if (!skipNextPlaceClick) return
    clearTimeout(clearSkipTimer)
    clearSkipTimer = setTimeout(() => { skipNextPlaceClick = false },0)
  }
  addEventListener('pointerup',releasePlaceClick,true)
  addEventListener('pointercancel',releasePlaceClick,true)
  function showPanel() {
    if (skipNextPlaceClick) {
      skipNextPlaceClick = false
      clearTimeout(clearSkipTimer)
      if (panel.matches(':popover-open')) dismissPanel(true)
      return
    }
    if (panel.matches(':popover-open')) return dismissPanel(true)
    panel.replaceChildren(node('h2','案头的样式'),stylePicker())
    panel.showPopover()
    positionPanel()
    panel.querySelector('[aria-checked=true]')?.focus({ preventScroll:true })
  }
  function positionPanel() {
    const place = document.getElementById('deskPlace')
    if (!place || band.hidden) return
    const at = place.getBoundingClientRect()
    panel.style.left = Math.max(8,Math.min(innerWidth-panel.offsetWidth-8,at.right-panel.offsetWidth))+'px'
    panel.style.top = Math.max(8,at.top-panel.offsetHeight-10)+'px'
    panel.querySelector('[aria-checked=true]')?.scrollIntoView({ block:'nearest' })
  }

  // ── 放应用、装 Agent ─────────────────────────
  async function readShelf(fresh) {
    if (!fresh && shelf && Date.now()-shelfRead < 15000) return shelf
    shelf = await api('shelf')
    shelfRead = Date.now()
    return shelf
  }
  async function takeFromShelf(item,trigger,epoch) {
    if (trigger) trigger.disabled = true
    try {
      const packed = await api('shelf',{ id:item.id })
      if (epoch !== dialogEpoch || !document.getElementById('modal').open) return
      close()
      ctx.review(packed.preview,packed.package,item.agent ? 'Longe 随带的 Agent 外壳' : 'Longe 随带的样例')
    } catch (error) {
      if (trigger && epoch === dialogEpoch) trigger.disabled = !ctx.packable()
      throw error
    }
  }
  // R-49, R-61. A read-only profile cannot sign an application.
  const packingNotice = () => ctx.packable() ? [] : [node('p','现在无法在本机打包，请在应用管理里查看原因。','deskNote')]
  const installed = item => present().find(a => a.id === item.packageId)
  function shelfRow(item,epoch) {
    const row = node('div',null,'shelfRow'), text = node('div'), had = installed(item)
    const title = node('b',item.name)
    text.append(title,node('small',item.agent ? AGENTS[item.agent].who+' 做的，用'+AGENTS[item.agent].account+'，只看不写' :
      { notes:'写几句话，存在本机', tasks:'记下一件件要做的事' }[item.id] || ''))
    if (item.agent && !item.ready) text.append(node('small','这台电脑上还没找到它的程序。可以先装上外壳，名片里写着怎么装。','warn'))
    const newer = had && item.version.localeCompare(had.installation.version || '',undefined,{ numeric:true }) > 0
    const act = had && !newer ? node('span','已装上','shelfDone') : button(newer ? '更新' : '装上',() => takeFromShelf(item,act,epoch).catch(report),'secondary')
    if (act.tagName === 'BUTTON') act.disabled = !ctx.packable()
    row.append(item.agent ? agentMark(item.agent) : ctx.glyph({ name:item.name,key:'00' }),text,act)
    return row
  }
  async function addApp() {
    const epoch = ++dialogEpoch
    const items = await readShelf(true).catch(() => []), own = node('div',null,'shelfOwn')
    if (epoch !== dialogEpoch) return
    own.append(
      button('让 Agent 做一款',() => { close();ctx.openAgent(null,'帮我做一款 Longe 应用：') },'secondary'),
      button('从文件添加',() => { close();ctx.choose() },'secondary'),
      ...(ctx.packable() ? [button('从文件夹打包',() => { close();ctx.pack() },'secondary')] : []))
    const rows = (title,list) => list.length ? [node('h3',title),...list.map(item => shelfRow(item,epoch))] : []
    modal('添加应用',[own,...packingNotice(),...rows('Longe 随带的应用',items.filter(i => !i.agent)),...rows('Agent',items.filter(i => i.agent)),
      node('p','装上的应用都能拆开看。只含清单和一个页面的本机应用，还可以自己改。','deskNote')],[])
  }
  async function addAgent() {
    const epoch = ++dialogEpoch
    const items = (await readShelf(true)).filter(i => i.agent)
    if (epoch !== dialogEpoch) return
    modal('装一个 Agent',[node('p','每位 Agent 也是一款应用，可以同时装几位。装上以后，在输入框右上角就能换着用。','deskNote'),...packingNotice(),...items.map(item => shelfRow(item,epoch)),
      node('p','Claude Code 本体不是开源软件，这里开源的是它的外壳。','deskNote')],[button('谁来管案头',() => chooseSteward(),'secondary')])
  }

  // ── 谁来管案头 ───────────────────────────────
  function chooseSteward() {
    const now = seated()
    const rows = agents().map(({ app,id }) => {
      const row = node('div',null,'shelfRow'), text = node('div'), a = AGENTS[id]
      text.append(node('b',a.label),node('small',id === 'longe' ? 'Longe 自带，用你在 Longe 里接的模型，动手前按访问权限问你' : a.who+' 做的，用'+a.account+'，只看不写'))
      row.append(agentMark(id),text,id === now ? node('span','正在管','shelfDone') :
        button('换它来',() => handOver(id),'secondary'))
      if (!app.running) row.lastChild.replaceWith(node('span','已停用','shelfDone'))
      return row
    })
    modal('谁来管案头',rows,[button('装一个 Agent',() => addAgent().catch(report),'secondary')])
  }
  function handOver(id) {
    const a = AGENTS[id], from = AGENTS[seated()].label
    const facts = node('dl',null,'deskFacts')
    const fact = (name,text) => { const row = node('div');row.append(node('dt',name),node('dd',text));facts.append(row) }
    fact('以后的新会话','默认由 '+a.label+' 来做，内容会交给 '+({ longe:'你在 Longe 里接的模型',codex:'OpenAI',claude:'Anthropic',pi:'你在 pi 里选的那家' })[id])
    fact('已有的会话','不动，还是原来那位接着做')
    fact('动手之前',id === 'longe' ? '按你选的访问权限问你' : '它只看不写，改法写给你。Longe 拦不住它读项目以外的文件')
    fact(from,'留在案头上当帮手，随时可以换回来')
    modal('请 '+a.label+' 来管案头',[facts],[button('先不换',close,'secondary'),button('请它来管',async () => {
      close()
      await ctx.save({ steward:id,stewardConfirmed:true })
      ctx.told('以后由 '+a.label+' 管案头。')
    },'danger')])
  }

  // ── 拆开 ────────────────────────────────────
  // R-48. Looking runs nothing, so a stopped one can be looked at as well. One under repair has no package to trust.
  const whole = app => ['active','disabled'].includes(app.installation.state)
  async function takeApart(app) {
    const epoch = ++dialogEpoch
    const source = await api('source/'+app.key)
    if (epoch !== dialogEpoch) return
    const mine = source.own && source.active !== false && ctx.packable()
    const name = node('input'), text = node('textarea'), problem = node('p',null,'warning')
    name.value = source.name
    name.maxLength = 48
    name.setAttribute('aria-label','名字')
    text.value = source.text
    text.spellcheck = false
    text.setAttribute('aria-label',source.entry)
    text.readOnly = name.readOnly = !mine
    problem.setAttribute('role','alert')
    problem.hidden = true
    const label = node('label',null,'apartName')
    label.append(node('span','名字'),name)
    const manifest = node('details',null,'apartManifest')
    manifest.append(node('summary','它的清单'),node('pre',source.manifest))
    const save = button('装上改过的',async () => {
      save.disabled = true
      problem.hidden = true
      try {
        const packed = await api('source/'+app.key,{ text:text.value,name:name.value,version:source.version,digest:source.digest })
        if (epoch !== dialogEpoch || !document.getElementById('modal').open) return
        close()
        ctx.review(packed.preview,packed.package,'你改过的「'+source.name+'」')
      } catch (e) {
        if (epoch !== dialogEpoch) return
        problem.textContent = e.code === 'STALE' ? '这款应用已被改动。请先复制你的修改，再重新拆开。' : e.message
        problem.hidden = false
        save.disabled = e.code === 'STALE'
        problem.scrollIntoView({ block:'nearest' })
      }
    },'primary')
    // R-48, R-77. Show exactly the destinations declared in the same verified source we display.
    const destinations = JSON.parse(source.manifest).network || []
    const whyReadOnly = !source.own ? '只有本机打包、只含清单和一个页面的应用可以改。' :
      !ctx.packable() ? '现在无法在本机打包，只能查看源码。' :
      '这款应用现在没有启用，先只能看。在应用管理里启用它以后就能改。'
    modal('拆开「'+source.name+'」',[label,node('p',source.entry+'，第 '+source.version+' 版','deskNote'),text,manifest,
      ...(destinations.length ? [node('h3','联网目的地'),ctx.networkList(destinations)] :
        [node('p','清单没有声明联网目的地。','deskNote')]),
      ...(mine ? [] : [node('p',whyReadOnly,'deskNote')]),problem],
    [button('合上',close,'secondary'),...(mine ? [save] : [])])
    document.getElementById('modal').classList.add('apart')
  }
  document.getElementById('modal').addEventListener('close',e => {
    dialogEpoch++
    e.currentTarget.classList.remove('apart')
  })

  return {
    addAgent, addApp, stylePicker, dismissPanel, refreshSurfaces,
    redrawSurfaces() { draw(true) },
    // R-46. Something was just stored, here or in a window of its own. Only this tile reads again.
    saved(key) {
      const app = present().find(a => a.key === key), had = previews.get(key)
      wrote.add(key)
      if (had) had.stamp = null
      if (app && open && !band.hidden) look(app)
    },
    update() {
      const show = !!ctx.snapshot() && !ctx.ended() && !ctx.managing()
      mist()
      if (band.hidden === show) {
        band.hidden = !show
        if (!show && panel.matches(':popover-open')) dismissPanel(false)
        shape()
      }
      const nextAppsSig = present().map(a => a.key+':'+a.installation.state).join(',')
      if (ctx.snapshot() && !ctx.ended() && (!keptLoaded || (keptItems.length > 0 && nextAppsSig !== appsKeySig))) {
        appsKeySig = nextAppsSig
        refreshSurfaces()
      } else appsKeySig = nextAppsSig
      draw()
    },
    apply(preferences) {
      style = preferences.deskStyle
      steward = preferences.steward
      wanted = preferences.deskOpen
      hints = preferences.deskHints
      passed = preferences.deskPassed || []
      if (open === null || tall) open = tall && wanted
      if (!ready) {
        ready = true
        readShelf().then(() => draw()).catch(() => {})
        refreshSurfaces()
      }
      shape()
      if (panel.matches(':popover-open')) {
        for (const option of panel.querySelectorAll('[role=radio]')) {
          const selected = option.dataset.deskStyle === style
          option.setAttribute('aria-checked',String(selected))
          option.tabIndex = selected ? 0 : -1
        }
      }
      draw()
    }
  }
}
