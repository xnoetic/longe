// A-34/35. Layout owns geometry only. It never opens an app or reads an application frame.
const byId = id => document.getElementById(id)
const storageKey = 'longe:layout:1'
const defaults = Object.freeze({nav:'left',side:'right',navWidth:224,sideWidth:360,
  sideHeight:330,rail:true,tabs:true})
const clamp = (n,min,max) => Math.max(min,Math.min(max,n))

function preferences() {
  const clean = {...defaults}
  try {
    const raw = JSON.parse(localStorage.getItem(storageKey))
    for (const id of ['nav','side']) if (['left','right'].includes(raw?.[id])) clean[id] = raw[id]
    for (const id of ['rail','tabs']) if (typeof raw?.[id] === 'boolean') clean[id] = raw[id]
    for (const id of ['navWidth','sideWidth','sideHeight'])
      if (Number.isInteger(raw?.[id]) && raw[id] >= 144 && raw[id] <= 1024) clean[id] = raw[id]
  } catch { /* Storage may be unavailable. The window still works. */ }
  return clean
}

function describe(button,label,icon) {
  button.title = label
  button.setAttribute('aria-label',label)
  if (icon) button.querySelector('use').setAttribute('href','#i-'+icon)
}

export function createLayout(onSide,onPages) {
  const root = byId('layout'), settings = byId('settings'), rail = byId('rail')
  const navButton = byId('toggleNav'), sideButton = byId('toggleSide')
  const hideRail = byId('hideRail'), hideSide = byId('hideSide')
  const brand = hideRail.parentElement, sideHead = byId('sideHead')
  const utility = byId('arrange').parentElement, title = byId('title')
  let pref = preferences(), side = false, focus = false, drawer = false, overlay = false
  let drag, stack = false
  const sizes = {}
  function save() {
    try { localStorage.setItem(storageKey,JSON.stringify(pref)) } catch { /* Memory only. */ }
  }
  const opened = byId('opened'), bar = byId('workbar'), pagesMenu = byId('pagesMenu')
  const popovers = [[settings,byId('arrange')],[pagesMenu,byId('showPages')],[byId('appsMenu'),byId('openApps')]]
  function placeMenu() {
    const [menu,button] = popovers.find(([menu])=>menu.matches(':popover-open')) || []
    if (!menu) return
    if (!button.getClientRects().length) { menu.hidePopover();return }
    const rect = button.getBoundingClientRect()
    menu.style.left = clamp(rect.right-menu.offsetWidth,8,innerWidth-menu.offsetWidth-8)+'px'
    menu.style.top = clamp(rect.bottom+6,8,innerHeight-menu.offsetHeight-8)+'px'
  }
  // S-7. Never leave part of a tab (or its close button) outside the strip.
  // The separate page list always contains every document, in opening order.
  function measureTabs() {
    const tabs = [...opened.children]
    if (!tabs.length || !opened.clientWidth) {
      bar.classList.remove('overflow')
      placeMenu()
      return
    }
    const gap = parseFloat(getComputedStyle(opened).columnGap) || 0
    const list = byId('showPages')
    const extra = list.offsetWidth ? list.offsetWidth + (parseFloat(getComputedStyle(bar).columnGap)||0) : 0
    const available = opened.clientWidth+extra
    for (const tab of tabs) tab.hidden = false
    const widths = tabs.map(tab=>tab.getBoundingClientRect().width)
    const more = widths.reduce((sum,width)=>sum+width+gap,-gap) > available
    bar.classList.toggle('overflow',more)
    if (more) {
      const space = opened.clientWidth
      const active = Math.max(0,tabs.findIndex(tab=>tab.classList.contains('selected')))
      let first = active, last = active, used = widths[active]
      while (last+1<tabs.length && used+gap+widths[last+1]<=space)
        used += gap+widths[++last]
      while (first>0 && used+gap+widths[first-1]<=space)
        used += gap+widths[--first]
      const focused = tabs.find(tab=>tab.contains(document.activeElement))
      tabs.forEach((tab,i)=>{ tab.hidden = i<first || i>last })
      if (focused?.hidden) list.focus()
    }
    placeMenu()
  }
  new ResizeObserver(() => requestAnimationFrame(measureTabs)).observe(opened)
  function measure(id,visible,size,min,max,dock,vertical = false) {
    const grip = byId(id+'Grip'), range = byId(id+'Range')
    const name = id === 'nav' ? '项目与会话' : '辅助栏'
    const field = id+(vertical ? 'Height':'Width')
    sizes[id] = {field,min,max,size,vertical,sign:vertical || dock==='right' ? -1:1}
    grip.hidden = !visible
    grip.dataset.edge = vertical ? 'bottom':dock
    const label = name+(vertical ? '高度':'宽度')
    grip.setAttribute('aria-label',label)
    grip.setAttribute('aria-orientation',vertical ? 'horizontal':'vertical')
    grip.setAttribute('aria-valuemin',min)
    grip.setAttribute('aria-valuemax',max)
    grip.setAttribute('aria-valuenow',size)
    grip.setAttribute('aria-valuetext',size+' 像素')
    grip.title = '拖动调整'+label+'，双击恢复默认'
    byId(id+'Measure').hidden = !visible
    range.setAttribute('aria-label',label)
    range.min = min
    range.max = max
    range.value = size
    byId(id+'Size').value = size+' px'
    const buttons = byId(id+'Position')
    buttons.hidden = vertical || (id==='nav' && overlay)
    buttons.closest('fieldset').hidden = buttons.hidden && !visible ||
      (id==='side' && !visible && sideButton.hidden)
    for (const b of buttons.children) b.setAttribute('aria-pressed',String(b.dataset.dock===dock))
  }
  // A-35. Collapse belongs to the panel itself, reopen belongs to the main bar.
  // Reorder only controls, and only when the dock changes. Keep the applications mounted.
  function atEdge(parent,button,start) {
    if (start && parent.firstElementChild!==button) parent.prepend(button)
    if (!start && parent.lastElementChild!==button) parent.append(button)
  }
  function arrange() {
    const width = document.documentElement.clientWidth, height = window.innerHeight
    stack = width < 760
    const shown = side && !focus
    // A narrow window borrows the navigation space without erasing the last desktop sizes.
    overlay = stack || (shown && width < 940)
    if (!overlay || focus) drawer = false
    const nav = !focus && (overlay ? drawer : pref.rail)
    const railShown = nav && !overlay, sideShown = shown && !stack
    const minNav = 184, minSide = 304, minMain = 392
    // Constrain both against the actual opposite pane, including after a viewport shrink.
    const capNav = Math.min(376,width-minMain-(sideShown?minSide:0))
    const nw = railShown ? clamp(pref.navWidth,minNav,capNav) : 0
    const maxSide = Math.max(minSide,Math.min(760,width-minMain-nw))
    const sw = sideShown ? clamp(pref.sideWidth,minSide,maxSide) : 0
    const maxNav = Math.max(minNav,Math.min(376,width-minMain-sw))
    const minHeight = Math.min(200,Math.floor(height*.4))
    const maxHeight = Math.max(minHeight,Math.min(720,Math.floor(height*.64),height-224))
    const sh = stack && shown ? clamp(pref.sideHeight,minHeight,maxHeight) : 0
    root.style.setProperty('--nav-width',nw+'px')
    root.style.setProperty('--side-width',sw+'px')
    const tracks = {nav:'var(--nav-width)',side:'var(--side-width)',main:'minmax(0,1fr)'}
    const order = pref.side==='left' ? ['side','main'] : ['main','side']
    if (pref.nav==='left') order.unshift('nav')
    else order.push('nav')
    root.style.gridTemplateColumns = order.map((k,i) =>
      '['+(i ? order[i-1]+'-end ' : '')+k+'-start] '+tracks[k]).join(' ')+' ['+order[2]+'-end]'
    root.style.setProperty('--side-height',Math.max(0,sh-48)+'px')
    root.style.setProperty('--side-head',sh?'48px':'0px')
    atEdge(brand,hideRail,pref.nav==='right')
    atEdge(sideHead,hideSide,!stack && pref.side==='right')
    atEdge(bar,navButton,pref.nav==='left')
    if (!stack && pref.side==='left') {
      if (title.previousElementSibling!==sideButton) title.before(sideButton)
    } else if (utility.nextElementSibling!==sideButton) utility.after(sideButton)
    root.dataset.nav = pref.nav
    root.dataset.side = pref.side
    root.classList.toggle('stack',stack)
    root.classList.toggle('drawer',drawer)
    root.classList.toggle('focus',focus)
    root.classList.toggle('show-side',shown)
    byId('compactHint').hidden = !stack || sideButton.hidden
    byId('workbar').hidden = focus
    byId('leaveFocus').hidden = !focus
    byId('togglePages').setAttribute('aria-pressed',String(pref.tabs))
    rail.hidden = !nav
    rail.setAttribute('role',drawer ? 'dialog':'complementary')
    if (drawer) rail.setAttribute('aria-modal','true')
    else rail.removeAttribute('aria-modal')
    navButton.hidden = nav && !drawer
    byId('shade').hidden = !drawer
    for (const id of ['page','sideHead','sideChoices','sideGrip']) byId(id).inert = drawer
    describe(navButton,'展开项目与会话',pref.nav)
    describe(hideRail,'收起项目与会话',pref.nav)
    navButton.setAttribute('aria-expanded',String(nav))
    describe(sideButton,'展开辅助栏',stack?'below':'pair')
    describe(hideSide,'收起辅助栏',stack?'below':pref.side)
    sideButton.setAttribute('aria-expanded',String(shown))
    measure('nav',railShown,nw||minNav,minNav,maxNav,pref.nav)
    if (stack) measure('side',shown,sh||minHeight,minHeight,maxHeight,pref.side,true)
    else measure('side',shown,sw||minSide,minSide,maxSide,pref.side)
    placeMenu()
  }
  function changeSize(id,next,persist=true) {
    const {field,min,max} = sizes[id]
    pref[field] = clamp(Math.round(next),min,max)
    arrange()
    if (persist) save()
  }
  function finish() {
    if (!drag) return
    const {grip,pointer} = drag
    drag = null
    if (grip.hasPointerCapture(pointer)) grip.releasePointerCapture(pointer)
    root.classList.remove('resizing')
    save()
  }
  for (const id of ['nav','side']) {
    const grip = byId(id+'Grip')
    byId(id+'Range').oninput = e => changeSize(id,Number(e.target.value))
    for (const button of byId(id+'Position').children) button.onclick = () => {
      pref[id] = button.dataset.dock
      save()
      arrange()
    }
    grip.onpointerdown = e => {
      if (drag || !e.isPrimary || e.button!==0) return
      const {vertical,sign,size} = sizes[id]
      grip.setPointerCapture(e.pointerId)
      drag = {grip,pointer:e.pointerId,coordinate:vertical?'clientY':'clientX',
        start:vertical?e.clientY:e.clientX,sign,size}
      root.classList.add('resizing')
      grip.focus({preventScroll:true})
      e.preventDefault()
    }
    grip.onpointermove = e => {
      if (drag?.grip!==grip || drag.pointer!==e.pointerId) return
      changeSize(id,drag.size+(e[drag.coordinate]-drag.start)*drag.sign,false)
    }
    grip.onpointerup = grip.onpointercancel = grip.onlostpointercapture = e => {
      if (drag?.pointer===e.pointerId) finish()
    }
    grip.ondblclick = () => changeSize(id,defaults[sizes[id].field])
    grip.onkeydown = e => {
      const {vertical,sign,size,min,max} = sizes[id]
      const step = (e.shiftKey?40:12)*sign
      const keys = vertical ? {ArrowUp:-step,ArrowDown:step} : {ArrowLeft:-step,ArrowRight:step}
      const delta = keys[e.key]
      if (delta===undefined && e.key!=='Home' && e.key!=='End') return
      e.preventDefault()
      changeSize(id,e.key==='Home' ? min:e.key==='End' ? max:size+delta)
    }
  }
  function hideDrawer(restore=true) {
    if (!drawer) return
    drawer=false
    arrange()
    if (restore) navButton.focus()
  }
  function setFocus(value) {
    focus = value
    settings.hidePopover()
    arrange()
    const target = focus ? byId('leaveFocus') : byId('arrange')
    target.focus()
  }
  navButton.onclick = () => {
    if (overlay) drawer = true
    else { pref.rail = true;save() }
    arrange()
    hideRail.focus({preventScroll:true})
  }
  byId('shade').onclick = () => hideDrawer()
  hideRail.onclick = () => {
    if (drawer) return hideDrawer()
    pref.rail = false
    save()
    arrange()
    navButton.focus({preventScroll:true})
  }
  sideButton.onclick = () => onSide(true)
  hideSide.onclick = () => { onSide(false);sideButton.focus({preventScroll:true}) }
  byId('togglePages').onclick = () => {
    pref.tabs = !pref.tabs
    save()
    arrange()
    onPages()
  }
  byId('resetLayout').onclick = () => {
    pref = {...defaults}
    save()
    onSide(false)
    onPages()
    arrange()
    settings.hidePopover()
    byId('arrange').focus()
  }
  byId('focusMode').onclick = () => setFocus(true)
  byId('leaveFocus').onclick = () => setFocus(false)
  for (const [menu,button] of popovers) {
    // Popover toggle fires asynchronously. Set the starting point before the first paint.
    menu.addEventListener('beforetoggle',e => {
      if (e.newState!=='open') return
      const rect = button.getBoundingClientRect()
      const width = Math.min(304,innerWidth-16)
      menu.style.left = clamp(rect.right-width,8,innerWidth-width-8)+'px'
      menu.style.top = rect.bottom+6+'px'
    })
    menu.addEventListener('toggle',placeMenu)
  }
  document.addEventListener('keydown',e => {
    if (byId('helpReader').open) return
    if (drawer && e.key==='Tab') {
      const items = [...rail.querySelectorAll('button:enabled')].filter(b=>b.getClientRects().length)
      const first = items[0], last = items.at(-1)
      if (e.shiftKey && document.activeElement===first) { e.preventDefault();last.focus() }
      if (!e.shiftKey && document.activeElement===last) { e.preventDefault();first.focus() }
    }
    if (e.key!=='Escape' || e.defaultPrevented || byId('modal').open || settings.matches(':popover-open')) return
    if (drawer) hideDrawer()
    else if (focus) setFocus(false)
  })
  window.addEventListener('resize',() => { finish();arrange() })
  window.addEventListener('blur',finish)
  arrange()
  return {
    get side() { return side },
    get tabs() { return pref.tabs },
    pagesChanged() {
      byId('togglePages').hidden = byId('showPages').hidden
      byId('sideOptions').hidden = sideButton.hidden || stack && !side
      byId('compactHint').hidden = !stack || sideButton.hidden
      measureTabs()
    },
    showSide(value) { side=value;hideDrawer(false);arrange() },
    dismissDrawer() { hideDrawer(false) }
  }
}

// D-27. Group by opaque workspace identity. A project name is display text only.
export function sessionNavigation({button,node,icon,mark,select}) {
  const projects=byId('projects'), start=byId('newSession')
  const collapsed=new Set()
  let previous,owner
  start.onclick=()=>select({action:'new'})
  function entry(row,current) {
    const b=button(null,()=>select({action:'open',session:row.session}),'session')
    b.dataset.ref=b.dataset.session=row.session
    b.title=row.title || '新会话'
    b.append(node('span',b.title,'truncate'))
    const state=row.broken?'损坏':row.readOnly?'只读':row.busy?'执行中':row.hasDraft?'草稿':''
    if (state) b.append(node('small',state))
    b.disabled=!!row.broken
    mark(b,row.session===current)
    return b
  }
  return (page,available,selected)=>{
    const items=page?.sessions?.filter(row=>!row.tutorial) || []
    const current=selected ? page?.selected : null
    const signature=JSON.stringify([available,!!page?.sessions,current,items.map(row=>[row.session,row.workspace,row.project,
      row.title,row.readOnly,row.busy,row.hasDraft,row.broken])])
    if (owner===page && previous===signature) return
    if (owner!==page) collapsed.clear()
    previous=signature
    owner=page
    start.hidden=!available
    start.disabled=!!page && !page.sessions
    const focused=projects.contains(document.activeElement) ? document.activeElement.dataset.ref : null
    const groups=new Map(),free=[]
    for (const row of items) {
      if (!row.workspace) { free.push(row);continue }
      if (!groups.has(row.workspace)) groups.set(row.workspace,[])
      groups.get(row.workspace).push(row)
    }
    const content=document.createDocumentFragment()
    content.append(node('h2','项目'))
    if (!groups.size) content.append(node('p',page && !page.sessions?'正在读取…':'暂无项目','emptyNav'))
    const names=[...groups.values()].map(group=>group[0].project)
    for (const [id,rows] of groups) {
      const heading=node('div',null,'projectHead'), entries=node('div',null,'nested')
      const folder=rows[0].project
      const distinguish=!folder || names.filter(n=>n===folder).length>1
      const name=(folder || '项目')+(distinguish?' · '+id.slice(0,6):'')
      const open=button(null,()=>{
        entries.hidden=!entries.hidden
        if (entries.hidden) collapsed.add(id)
        else collapsed.delete(id)
        open.setAttribute('aria-expanded',String(!entries.hidden))
      },'projectName')
      open.append(icon('folder'),node('span',folder || '项目','truncate'))
      if (distinguish) open.append(node('small',id.slice(0,6)))
      open.title=name
      open.dataset.ref='folder-'+id
      entries.id='group-'+id
      entries.hidden=collapsed.has(id)
      open.setAttribute('aria-controls',entries.id)
      open.setAttribute('aria-expanded',String(!entries.hidden))
      heading.append(open)
      const source=rows.find(s=>!s.broken && !s.readOnly)
      if (source) {
        const add=button(null,()=>{
          collapsed.delete(id)
          select({action:'new',projectSession:source.session})
        },'icon')
        add.append(icon('plus'))
        add.title='在「'+name+'」新建会话'
        add.dataset.ref='add-'+id
        add.setAttribute('aria-label',add.title)
        heading.append(add)
      }
      entries.append(...rows.map(row=>entry(row,current)))
      content.append(heading,entries)
    }
    if (free.length || !groups.size) content.append(node('h2',groups.size?'未关联项目':'会话'))
    if (!free.length && !groups.size) content.append(node('p',available && !page?'打开工作台后查看会话':'暂无会话','emptyNav'))
    for (const row of free) {
      const b=entry(row,current)
      b.prepend(icon('chat'))
      content.append(b)
    }
    projects.replaceChildren(content)
    if (focused) [...projects.querySelectorAll('button')].find(b=>b.dataset.ref===focused)?.focus({preventScroll:true})
  }
}
