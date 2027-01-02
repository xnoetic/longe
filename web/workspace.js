// A-34/35, D-67, D-124, R-63. Layout owns geometry only. It never opens an app, reads an application frame
// or touches browser localStorage; preferences persist in the Host profile via onPersist.
const byId = id => document.getElementById(id)
// D-124. Keyboard, drag and preference hydration must agree with ShellSettings.
const sideWidthLimit = 2400
const defaults = Object.freeze({nav:'left',side:'right',navWidth:null,sideWidth:null,
  sideHeight:330,rail:true,tabs:true})
const clamp = (n,min,max) => Math.max(min,Math.min(max,n))

function normalizePreferences(raw) {
  const clean = {...defaults}
  if (!raw || typeof raw !== 'object') return clean
  for (const id of ['nav','side']) {
    const val = raw['layout' + id[0].toUpperCase() + id.slice(1)] ?? raw[id]
    if (['left','right'].includes(val)) clean[id] = val
  }
  for (const id of ['rail','tabs']) {
    const val = raw['layout' + id[0].toUpperCase() + id.slice(1)] ?? raw[id]
    if (typeof val === 'boolean') clean[id] = val
  }
  for (const [id, max, nullable] of [['navWidth',1024,true],['sideWidth',sideWidthLimit,true],['sideHeight',1024,false]]) {
    const val = raw['layout' + id[0].toUpperCase() + id.slice(1)] ?? raw[id]
    if (val === null && nullable) clean[id] = null
    else if (Number.isInteger(val) && val >= 144 && val <= max) clean[id] = val
  }
  return clean
}

function toPatch(pref) {
  return {
    layoutNav: pref.nav,
    layoutSide: pref.side,
    ...(pref.navWidth === null ? { clearLayoutNavWidth: true } : { layoutNavWidth: pref.navWidth }),
    ...(pref.sideWidth === null ? { clearLayoutSideWidth: true } : { layoutSideWidth: pref.sideWidth }),
    layoutSideHeight: pref.sideHeight,
    layoutRail: pref.rail,
    layoutTabs: pref.tabs
  }
}

function describe(button,label,icon) {
  button.title = label
  button.setAttribute('aria-label',label)
  if (icon) button.querySelector('use').setAttribute('href','#i-'+icon)
}

export function createLayout(onSide,onPages,onPersist) {
  const root = byId('layout'), rail = byId('rail')
  const navButton = byId('toggleNav'), sideButton = byId('toggleSide')
  const hideRail = byId('hideRail'), hideSide = byId('hideSide')
  const brand = hideRail.parentElement
  const title = byId('title')
  let pref = {...defaults}, side = false, focus = false, drawer = false, overlay = false
  let drag = null, stack = false, hasWorkbench = false, suppressNotify = 0, lastMainWidth = 0
  const sizes = {}
  const listeners = new Set()
  function notify() {
    if (suppressNotify > 0) return
    const state = getState()
    for (const fn of listeners) fn(state)
  }
  function save() {
    onPersist?.(toPatch(pref))
  }
  const opened = byId('opened'), bar = byId('workbar'), pagesMenu = byId('pagesMenu')
  const popovers = [
    [pagesMenu, byId('showPages')]
  ]
  function placeMenu() {
    const [menu, button] = popovers.find(([menu]) => menu.matches(':popover-open')) || []
    if (!menu) return
    if (!button.getClientRects().length) { menu.hidePopover(); return }
    const rect = button.getBoundingClientRect()
    menu.style.bottom = ''
    menu.style.left = clamp(rect.right - menu.offsetWidth, 8, innerWidth - menu.offsetWidth - 8) + 'px'
    menu.style.top = clamp(rect.bottom + 6 + menu.offsetHeight > innerHeight ? rect.top - menu.offsetHeight - 6 : rect.bottom + 6, 8, innerHeight - menu.offsetHeight - 8) + 'px'
  }
  // S-7. Never leave part of a tab (or its close button) outside the strip.
  // The separate page list always contains every document, in opening order.
  function measureTabs() {
    if (root.classList.contains('detachedWindow')) return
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
    const grip = byId(id+'Grip')
    const name = id === 'nav' ? '项目与会话' : '并排栏'
    const field = id+(vertical ? 'Height':'Width')
    sizes[id] = {field,min,max,size,vertical,sign:vertical || dock==='right' ? -1:1}
    if (!visible && drag?.grip === grip) finish()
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
  }
  // A-35. Collapse belongs to the panel itself, reopen belongs to the main bar.
  // Reorder only controls, and only when the dock changes. Keep the applications mounted.
  function atEdge(parent,button,start) {
    if (start && parent.firstElementChild!==button) parent.prepend(button)
    if (!start && parent.lastElementChild!==button) parent.append(button)
  }
  function isDefault() {
    return pref.nav===defaults.nav && pref.side===defaults.side && pref.navWidth===defaults.navWidth &&
      pref.sideWidth===defaults.sideWidth && pref.sideHeight===defaults.sideHeight &&
      pref.rail===defaults.rail && pref.tabs===defaults.tabs && !side
  }
  function getState() {
    return {
      nav: pref.nav,
      side: pref.side,
      tabs: pref.tabs,
      hasPages: !byId('showPages').hidden,
      focus,
      stack,
      overlay,
      sideVisible: side && !focus,
      sideAvailable: (!sideButton.hidden && !sideButton.disabled) || side,
      isDefault: isDefault()
    }
  }
  const minNav = 184, minSide = 304, minMain = 392
  // D-124. Use the same geometry to lay out a split and to check one that is still opening.
  function columns(width,shown) {
    const stack = width < 760
    const overlay = stack || (shown && width < 940)
    const railShown = !focus && !overlay && pref.rail, sideShown = shown && !stack
    // Constrain both against the actual opposite pane, including after a viewport shrink.
    const capNav = Math.min(376,width-minMain-(sideShown?minSide:0))
    const nw = railShown ? clamp(pref.navWidth ?? (hasWorkbench ? 280:224),minNav,capNav) : 0
    // D-124. Default to a ~1:1 split and lift the 760px cap so large displays can split freely.
    // Keep at least 600px for the main workbench pane when space allows so D-37/D-123 landscape & desk mist stay seamless.
    const maxSide = clamp(width-minMain-nw,minSide,sideWidthLimit)
    const stage = width-nw
    const half = Math.round(stage/2)
    const autoSide = hasWorkbench ? Math.min(half,stage-600) : half
    const sw = sideShown ? clamp(pref.sideWidth ?? autoSide,minSide,maxSide) : 0
    const maxNav = Math.max(minNav,Math.min(376,width-minMain-sw))
    return {stack,overlay,railShown,nw,sw,maxNav,maxSide,mainWidth:Math.max(0,stage-sw)}
  }
  function arrange() {
    if (root.classList.contains('detachedWindow')) return
    const shown = side && !focus, height = window.innerHeight
    const layout = columns(document.documentElement.clientWidth,shown)
    const {nw,sw,maxNav,maxSide,railShown} = layout
    stack = layout.stack
    overlay = layout.overlay
    lastMainWidth = layout.mainWidth
    const drawerHadFocus = drawer && rail.contains(document.activeElement)
    if (!overlay || focus) drawer = false
    const nav = railShown || drawer
    const minHeight = Math.min(200,Math.floor(height*.4))
    const maxHeight = Math.max(minHeight,Math.min(720,Math.floor(height*.64),height-272))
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
    atEdge(bar,navButton,pref.nav==='left')
    // D-124. Keep #toggleSide anchored in the top-right utility group next to #arrange, never before #barBrand.
    if (byId('arrange').previousElementSibling!==sideButton) byId('arrange').before(sideButton)
    root.dataset.nav = pref.nav
    root.dataset.side = pref.side
    root.classList.toggle('stack',stack)
    root.classList.toggle('drawer',drawer)
    root.classList.toggle('focus',focus)
    root.classList.toggle('show-side',shown)
    byId('workbar').hidden = focus
    byId('leaveFocus').hidden = !focus
    rail.hidden = !nav
    rail.setAttribute('role',drawer ? 'dialog':'complementary')
    if (drawer) rail.setAttribute('aria-modal','true')
    else rail.removeAttribute('aria-modal')
    navButton.hidden = nav && !drawer
    byId('shade').hidden = !drawer
    for (const id of ['page','sideHead','sideGrip','deskband']) byId(id).inert = drawer
    describe(navButton,'展开项目与会话',pref.nav)
    describe(hideRail,'收起项目与会话',pref.nav)
    navButton.setAttribute('aria-expanded',String(nav))
    describe(sideButton,shown ? '退出并排' : '并排打开',stack ? 'below' : 'pair')
    describe(hideSide,'退出并排')
    sideButton.setAttribute('aria-pressed',String(shown))
    measure('nav',railShown,nw||minNav,minNav,maxNav,pref.nav)
    if (stack) measure('side',shown,sh||minHeight,minHeight,maxHeight,pref.side,true)
    else measure('side',shown,sw||minSide,minSide,maxSide,pref.side)
    if (drawerHadFocus && !drawer && !focus && !nav) {
      if (!navButton.hidden) navButton.focus({preventScroll:true})
      else title.focus({preventScroll:true})
    }
    placeMenu()
    notify()
  }
  function changeSize(id,next,persist=true) {
    const {field,min,max} = sizes[id]
    pref[field] = next==null ? null : clamp(Math.round(next),min,max)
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
    if (restore) navButton.focus({preventScroll:true})
  }
  function setFocus(value, moveFocus = true) {
    focus = !!value
    arrange()
    if (moveFocus) {
      const target = focus ? byId('leaveFocus') : byId('arrange')
      target?.focus()
    }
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
  sideButton.onclick = () => onSide(!side)
  hideSide.onclick = () => {
    onSide(false)
    const target = sideButton.disabled || sideButton.hidden ? title : sideButton
    target.focus({preventScroll:true})
  }
  byId('leaveFocus').onclick = () => setFocus(false)
  for (const [menu,button] of popovers) {
    // Popover toggle fires asynchronously. Set the starting point before the first paint.
    menu.addEventListener('beforetoggle',e => {
      if (e.newState!=='open') return
      const rect = button.getBoundingClientRect()
      const width = Math.min(304, innerWidth - 16)
      menu.style.left = clamp(rect.right - width, 8, innerWidth - width - 8) + 'px'
      if (rect.bottom > innerHeight / 2) {
        menu.style.top = 'auto'
        menu.style.bottom = Math.max(8, innerHeight - rect.top + 6) + 'px'
      } else {
        menu.style.bottom = ''
        menu.style.top = (rect.bottom + 6) + 'px'
      }
    })
    menu.addEventListener('toggle',placeMenu)
  }
  document.addEventListener('keydown',e => {
    if (root.classList.contains('detachedWindow')) return
    if (byId('settingsPage') && !byId('settingsPage').hidden) return
    if (document.querySelector('dialog[open]')) return
    if (drawer && e.key==='Tab') {
      const items = [...rail.querySelectorAll('button:enabled,input:enabled')].filter(b=>b.getClientRects().length)
      const first = items[0], last = items.at(-1)
      if (e.shiftKey && document.activeElement===first) { e.preventDefault();last.focus() }
      if (!e.shiftKey && document.activeElement===last) { e.preventDefault();first.focus() }
    }
    if (e.key!=='Escape' || e.defaultPrevented || rail.querySelector(':popover-open')) return
    if (drawer) hideDrawer()
    else if (focus) setFocus(false)
  })
  window.addEventListener('resize',() => { finish();arrange() })
  window.addEventListener('blur',finish)
  arrange()
  return {
    // D-29. Visiting management does not resize an open workbench's project tree.
    setWorkbench(visible,open) {
      root.classList.toggle('homeSurface',visible)
      if (hasWorkbench===open) return
      hasWorkbench=open
      root.classList.toggle('withWorkbench',open)
      arrange()
    },
    get side() { return side },
    get stack() { return stack },
    mainWidth({previewSplit = false} = {}) {
      return previewSplit && !side && !focus ? columns(document.documentElement.clientWidth,true).mainWidth : lastMainWidth
    },
    get tabs() { return pref.tabs },
    get focus() { return focus },
    getState,
    setDock(id, dock) {
      if (!['nav','side'].includes(id) || !['left','right'].includes(dock)) return
      pref[id] = dock
      save()
      arrange()
    },
    setTabs(value) {
      pref.tabs = !!value
      save()
      arrange()
      onPages()
    },
    setFocus,
    resetLayout() {
      suppressNotify++
      try {
        pref = {...defaults}
        focus = false
        save()
        onSide(false)
        onPages()
      } finally {
        suppressNotify--
      }
      arrange()
    },
    onChange(fn) {
      listeners.add(fn)
      return () => listeners.delete(fn)
    },
    pagesChanged() {
      measureTabs()
      notify()
    },
    showSide(value) { side=value;hideDrawer(false);arrange() },
    dismissDrawer(restore=false) { hideDrawer(restore) },
    applyPreferences(raw) {
      if (drag) return
      pref = normalizePreferences(raw)
      arrange()
    }
  }
}
