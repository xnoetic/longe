import { paintLandscape } from './landscape.js'

// D-29. Use local calendar days, not UTC timestamps or the exact astronomical
// instant. Retain #58's 21st-century estimates outside the checked dates.
// 2024–2036 checked against https://www.hko.gov.hk/en/gts/time/conversion.htm
const names='小寒 大寒 立春 雨水 惊蛰 春分 清明 谷雨 立夏 小满 芒种 夏至 小暑 大暑 立秋 处暑 白露 秋分 寒露 霜降 立冬 小雪 大雪 冬至'.split(' ')
const coefficients=[5.4055,20.12,3.87,18.73,5.63,20.646,4.81,20.1,5.52,21.04,5.678,21.37,
  7.108,22.83,7.5,23.13,7.646,23.042,8.318,23.438,7.438,22.36,7.18,21.94]
function boundary(year,index) {
  const y=year-2000
  const correction=year===2026 && index===3 ? -1 : 0
  const day=Math.floor(y*.2422+coefficients[index])-Math.floor((index<4?y-1:y)/4)+correction
  return new Date(year,index>>1,day)
}
const two=n=>String(n).padStart(2,'0')
const dateLabel=date=>two(1+date.getMonth())+'.'+two(date.getDate())
function termInYear(year,index) {
  const start=boundary(year,index)
  const next=index===23 ? boundary(year+1,0) : boundary(year,index+1)
  const last=new Date(next.getFullYear(),next.getMonth(),next.getDate()-1)
  const end=(last.getFullYear()===year ? '':last.getFullYear()+'.')+dateLabel(last)
  return {index,name:names[index],year,range:dateLabel(start)+' – '+dateLabel(last),
    dates:year+'.'+dateLabel(start)+' – '+end}
}
export function solarTerm(date=new Date()) {
  const year=date.getFullYear()
  let index=23
  while (index>=0 && date<boundary(year,index)) index--
  return index<0 ? termInYear(year-1,23) : termInYear(year,index)
}

// D-34. The ring reads clockwise in calendar order. Each term has a long tick,
// with two short ones for its pentads. The ring turns, the needle stays on top.
function drawRing(ring) {
  const draw=(parent,name,attributes)=>{
    const node=document.createElementNS('http://www.w3.org/2000/svg',name)
    for (const [key,value] of Object.entries(attributes)) node.setAttribute(key,value)
    parent.append(node)
    return node
  }
  return names.map((name,i)=>{
    const term=draw(ring,'g',{transform:'rotate('+i*15+')'})
    draw(term,'path',{d:'M0-292v17'})
    for (const at of [-5,5]) draw(term,'path',{d:'M0-292v8',transform:'rotate('+at+')',class:'pentad'})
    draw(term,'circle',{cy:-186,r:3.2})
    for (const [line,letter] of Array.from(name).entries())
      draw(term,'text',{y:line*29-233}).textContent=letter
    return term
  })
}

export function createSeason(root) {
  const plate=root.querySelector('#season')
  const mist=plate.querySelector('.valleyMist')
  // R-46. The season stays in the top left corner and always shows today. Turning the wheel is only a look.
  const corner=root.querySelector('#termTop')
  const dial=root.querySelector('#seasonDial')
  const wheel=dial.querySelector('#termWheel'),ring=dial.querySelector('#termRing')
  const marks=drawRing(ring)
  let dark=false,enabled=false,visible=true,showAlmanac=true,last='',timer=0
  // Explicit mist animation phase ('pending' | 'playing' | 'settled') and dial phase ('closed' | 'open' | 'dragging')
  let mistState='pending',dialState='closed'
  // Only an untouched, visible window gets one short movement in the empty
  // margin. No restart on a theme change, a fresh project list or re-entry.
  function settle() {
    mistState='settled'
    mist.hidden=true
  }
  for (const event of ['pointerdown','keydown','wheel'])
    window.addEventListener(event,settle,{once:true,passive:true})
  // Initial focus goes into the signed composer and blurs the parent window.
  // That hand-off is not a user gesture and must not cancel the first frame.
  window.addEventListener('blur',()=>{ if (!document.hasFocus()) settle() })
  mist.addEventListener('animationend',settle,{once:true})

  // D-34. One painter serves the day's term and the demonstration. The dial
  // only lends a term to the window: nothing is stored, the machine's date is
  // untouched, and closing repaints the day's own term.
  let today,shown,frame
  const still=matchMedia('(prefers-reduced-motion:reduce)')
  function show(term,dissolve=false) {
    cancelAnimationFrame(frame)
    shown=term
    root.dataset.term=term.name
    let tone
    for (const [id,view] of [['#terrain','terrain'],['#railPainting','rail'],['#horizon canvas','view'],['#termFan canvas','view']]) {
      const canvas=root.querySelector(id)
      if (dissolve && !still.matches) fade(canvas)
      tone=paintLandscape(canvas,term.index,dark,view) || tone
    }
    root.style.setProperty('--tone',tone || '#7b919b')
  }
  // The outgoing print lingers on a copy laid over the canvas. A quicker hand
  // gets plain cuts, so copies never pile up.
  const fading=new Set()
  function fade(canvas) {
    if (fading.has(canvas) || !canvas.getClientRects().length) return
    const old=canvas.cloneNode(),opacity=getComputedStyle(canvas).opacity
    old.removeAttribute('id')
    old.getContext('2d').drawImage(canvas,0,0)
    canvas.after(old)
    fading.add(canvas)
    const timing={duration:240,easing:'cubic-bezier(0.2, 0, 0, 1)'}
    canvas.animate({opacity:[0,opacity]},timing)
    const clear=()=>{
      old.remove()
      fading.delete(canvas)
    }
    const exit=old.animate({opacity:[opacity,0]},{...timing,fill:'forwards'})
    exit.onfinish=clear
    exit.oncancel=clear
  }
  // The position counts terms from January of the current year and never wraps,
  // so the ring keeps its direction when the year turns.
  let position=0,chosen,grip
  function turn(to) {
    position=to
    ring.style.transform='rotate('+-position*15+'deg)'
    const at=Math.round(position),index=((at%24)+24)%24
    if (at===chosen) return
    chosen=at
    const term=termInYear(today.year+Math.floor(at/24),index)
    dial.querySelector('#dialName').textContent=term.name
    dial.querySelector('#dialDates').textContent=term.dates
    wheel.setAttribute('aria-valuenow',(index+22)%24+1)
    wheel.setAttribute('aria-valuetext',term.name+' '+term.dates)
    for (const [i,mark] of marks.entries()) mark.classList.toggle('chosen',i===index)
    // Held keys and fast drags cross several terms per frame. Paint the last.
    cancelAnimationFrame(frame)
    if (dial.open) frame=requestAnimationFrame(()=>{ if (dial.open) show(term,true) })
  }
  function openDial() {
    if (!enabled || !visible || !showAlmanac) return
    if (!today) sync()
    if (!today) return
    for (const [i,mark] of marks.entries()) mark.classList.toggle('today',i===today.index)
    chosen=undefined
    // Snap directly to today without unwinding prior revolutions on a quick reopen.
    ring.style.transition='none'
    turn(today.index)
    ring.getBoundingClientRect()
    ring.style.transition=''
    dial.showModal()
    dialState='open'
    if (shown!==today) show(today)
  }
  corner.onclick=openDial
  dial.addEventListener('close',()=>{
    dialState='closed'
    outside=false
    grip=undefined
    wheel.classList.remove('held')
    cancelAnimationFrame(frame)
    if (shown!==today) show(today,true)
  })
  // The dialog fills the window, so the page around the disc is the dialog
  // itself. A drag that ends out there is still a drag.
  let outside=false
  dial.addEventListener('pointerdown',event=>{
    outside=event.isPrimary && event.button===0 && event.target===dial
  })
  dial.addEventListener('pointerup',event=>{
    if (outside && event.target!==dial) outside=false
  })
  dial.addEventListener('pointercancel',()=>{ outside=false })
  dial.addEventListener('click',event=>{
    const wasOutside=outside
    outside=false
    if (wasOutside && event.target===dial) dial.close()
  })
  dial.addEventListener('keydown',event=>{
    if (event.ctrlKey || event.metaKey || event.altKey) return
    if (event.key==='Escape') {
      // The shell also listens for Escape, to fold the drawer or leave focus mode.
      event.preventDefault()
      return dial.close()
    }
    const step={ArrowLeft:-1,ArrowDown:-1,ArrowRight:1,ArrowUp:1,a:-1,A:-1,d:1,D:1}[event.key] ??
      (/^[a-z]$/i.test(event.key) ? undefined : {KeyA:-1,KeyD:1}[event.code])
    if (!step) return
    event.preventDefault()
    if (dialState==='open') turn(Math.round(position)+step)
  })
  // Degrees clockwise from the needle, and the distance from the hub.
  function locate(event) {
    const box=wheel.getBoundingClientRect()
    const x=event.clientX-box.left-box.width/2,y=event.clientY-box.top-box.height/2
    return {angle:Math.atan2(x,-y)*180/Math.PI,reach:Math.hypot(x,y)/box.width}
  }
  wheel.onpointerdown=event=>{
    if (!event.isPrimary || event.button || dialState!=='open') return
    wheel.setPointerCapture(event.pointerId)
    dialState='dragging'
    grip={...locate(event),id:event.pointerId,x:event.clientX,y:event.clientY,moved:false}
  }
  wheel.onpointermove=event=>{
    if (dialState!=='dragging' || grip?.id!==event.pointerId) return
    if (!grip.moved && Math.hypot(event.clientX-grip.x,event.clientY-grip.y)<4) return
    if (!grip.moved) wheel.classList.add('held')
    grip.moved=true
    const {angle,reach}=locate(event)
    // Next to the hub a hair's breadth is half a turn. Wait for the ring.
    if (reach>.08) turn(position-((angle-grip.angle+540)%360-180)/15)
    grip.angle=angle
  }
  wheel.onpointerup=event=>{
    if (dialState!=='dragging' || grip?.id!==event.pointerId) return
    const {angle,reach,moved}=grip
    grip=undefined
    dialState=dial.open ? 'open' : 'closed'
    wheel.classList.remove('held')
    // A plain click on a name brings that name under the needle.
    turn(Math.round(position+(!moved && reach>.27 ? angle/15:0)))
  }
  wheel.onpointercancel=wheel.onlostpointercapture=event=>{
    if (dialState!=='dragging' || grip?.id!==event.pointerId) return
    grip=undefined
    dialState=dial.open ? 'open' : 'closed'
    wheel.classList.remove('held')
    turn(Math.round(position))
  }
  function sync() {
    clearTimeout(timer)
    timer=0
    if (!enabled || !visible || document.hidden) return
    const now=new Date(),term=solarTerm(now)
    const midnight=new Date(now.getFullYear(),now.getMonth(),now.getDate()+1)
    timer=setTimeout(sync,Math.max(1,midnight-now+50))
    const key=term.dates+'-'+dark
    if (last===key) return
    last=key
    today=term
    if (dial.open) dial.close()
    corner.textContent=term.name
    corner.title=term.range
    corner.setAttribute('aria-label',term.name+' '+term.range+'，二十四节气')
    show(today)
    if (mistState==='pending') { mistState='playing'; mist.hidden=false }
  }
  window.addEventListener('focus',sync)
  window.addEventListener('pageshow',sync)
  document.addEventListener('visibilitychange',()=>{
    if (document.hidden) settle()
    sync()
  })
  return {
    settle,
    openDial,
    currentTerm() { return today || solarTerm(new Date()) },
    setVisible(next) {
      const showNext=!!next
      if (visible===showNext) return
      visible=showNext
      root.classList.toggle('noLandscape',!visible)
      plate.hidden=!enabled || !visible
      corner.hidden=!enabled || !visible || !showAlmanac
      if (!visible) dial.close()
      else { last=''; sync() }
    },
    setAlmanacVisible(next) {
      const showNext=!!next
      if (showAlmanac===showNext) return
      showAlmanac=showNext
      corner.hidden=!enabled || !visible || !showAlmanac
      if (!showAlmanac) dial.close()
    },
    update(open,night) {
      if (open===enabled && dark===night) return
      enabled=open
      dark=night
      plate.hidden=!open || !visible
      corner.hidden=!open || !visible || !showAlmanac
      if (!open) dial.close()
      sync()
    }
  }
}
