import { paintLandscape } from './landscape.js'

// D-29, D-143. Use local calendar days, not UTC timestamps or the exact astronomical
// instant. Retain #58's 21st-century estimates outside the checked dates.
// 2024–2036 checked against https://www.hko.gov.hk/en/gts/time/conversion.htm
const names='小寒 大寒 立春 雨水 惊蛰 春分 清明 谷雨 立夏 小满 芒种 夏至 小暑 大暑 立秋 处暑 白露 秋分 寒露 霜降 立冬 小雪 大雪 冬至'.split(' ')
const coefficients=[5.4055,20.12,3.87,18.73,5.63,20.646,4.81,20.1,5.52,21.04,5.678,21.37,
  7.108,22.83,7.5,23.13,7.646,23.042,8.318,23.438,7.438,22.36,7.18,21.94]
// 72 pentads aligned with apps/calendar/almanac.js.
const pentads=[
  ['雁北乡','鹊始巢','雉始雊'], ['鸡乳','征鸟厉疾','水泽腹坚'],
  ['东风解冻','蛰虫始振','鱼陟负冰'], ['獭祭鱼','鸿雁来','草木萌动'],
  ['桃始华','仓庚鸣','鹰化为鸠'], ['玄鸟至','雷乃发声','始电'],
  ['桐始华','田鼠化为鴽','虹始见'], ['萍始生','鸣鸠拂其羽','戴胜降于桑'],
  ['蝼蝈鸣','蚯蚓出','王瓜生'], ['苦菜秀','靡草死','麦秋至'],
  ['螳螂生','鵙始鸣','反舌无声'], ['鹿角解','蜩始鸣','半夏生'],
  ['温风至','蟋蟀居宇','鹰始鸷'], ['腐草为萤','土润溽暑','大雨时行'],
  ['凉风至','白露降','寒蝉鸣'], ['鹰乃祭鸟','天地始肃','禾乃登'],
  ['鸿雁来','玄鸟归','群鸟养羞'], ['雷始收声','蛰虫坯户','水始涸'],
  ['鸿雁来宾','雀入大水为蛤','菊有黄华'], ['豺乃祭兽','草木黄落','蛰虫咸俯'],
  ['水始冰','地始冻','雉入大水为蜃'], ['虹藏不见','天气上升地气下降','闭塞而成冬'],
  ['鹖鴠不鸣','虎始交','荔挺出'], ['蚯蚓结','麋角解','水泉动']
]
const pentadLabels=['初候','二候','三候']
const SVG_NS='http://www.w3.org/2000/svg'

function boundary(year,index) {
  const y=year-2000
  const correction=year===2026 && index===3 ? -1 : 0
  const day=Math.floor(y*.2422+coefficients[index])-Math.floor((index<4?y-1:y)/4)+correction
  return new Date(year,index>>1,day)
}
const dayNum=date=>Math.floor(Date.UTC(date.getFullYear(),date.getMonth(),date.getDate())/86400000)
const two=n=>String(n).padStart(2,'0')
const dateLabel=date=>two(1+date.getMonth())+'.'+two(date.getDate())

function termInYear(year,index) {
  const start=boundary(year,index)
  const nextIndex=(index+1)%24
  const nextYear=index===23 ? year+1 : year
  const next=boundary(nextYear,nextIndex)
  const last=new Date(next.getFullYear(),next.getMonth(),next.getDate()-1)
  const totalDays=dayNum(next)-dayNum(start)
  const end=(last.getFullYear()===year ? '':last.getFullYear()+'.')+dateLabel(last)
  return {
    index,
    name:names[index],
    year,
    nextIndex,
    nextYear,
    nextName:names[nextIndex],
    start,
    next,
    last,
    totalDays,
    startShort:dateLabel(start),
    nextShort:dateLabel(next),
    range:dateLabel(start)+' – '+dateLabel(last),
    dates:year+'.'+dateLabel(start)+' – '+end,
    pentads:pentads[index]
  }
}

export function solarTerm(date=new Date()) {
  const year=date.getFullYear()
  let index=23
  while (index>=0 && date<boundary(year,index)) index--
  const span=index<0 ? termInYear(year-1,23) : termInYear(year,index)
  const offset=Math.max(0,Math.min(span.totalDays-1,dayNum(date)-dayNum(span.start)))
  const pentadIndex=Math.min(2,Math.floor(offset/5))
  return {
    ...span,
    offset,
    dayOfTerm:offset+1,
    daysLeft:span.totalDays-offset,
    progress:offset/span.totalDays,
    pentadIndex,
    pentadLabel:pentadLabels[pentadIndex],
    pentadName:span.pentads[pentadIndex],
    dateShort:dateLabel(date),
    dateFull:year+'.'+dateLabel(date)
  }
}

function svgEl(parent,name,attributes={}) {
  const node=document.createElementNS(SVG_NS,name)
  for (const [key,value] of Object.entries(attributes)) node.setAttribute(key,value)
  if (parent) parent.append(node)
  return node
}

function polarTop(r,deg) {
  const rad=(deg-90)*Math.PI/180
  return [r*Math.cos(rad),r*Math.sin(rad)]
}

function arcCW(r,deg1,deg2) {
  const [x1,y1]=polarTop(r,deg1)
  const [x2,y2]=polarTop(r,deg2)
  const large=(deg2-deg1)>180 ? 1 : 0
  return `M${x1.toFixed(2)} ${y1.toFixed(2)} A${r} ${r} 0 ${large} 1 ${x2.toFixed(2)} ${y2.toFixed(2)}`
}

// Scheme B curved sundial arc geometry inside #dialArc (viewBox="0 0 340 340").
const ARC_R=128
const ARC_START=144
const ARC_END=36
const ARC_SPAN=ARC_START-ARC_END

function arcPoint(r,deg) {
  const rad=deg*Math.PI/180
  return [170+r*Math.cos(rad),170+r*Math.sin(rad)]
}

function arcCCW(r,deg1,deg2) {
  const [x1,y1]=arcPoint(r,deg1)
  const [x2,y2]=arcPoint(r,deg2)
  return `M${x1.toFixed(2)} ${y1.toFixed(2)} A${r} ${r} 0 0 0 ${x2.toFixed(2)} ${y2.toFixed(2)}`
}

// D-34, D-143. The ring reads clockwise in calendar order. Each term starts with
// a long tick, followed clockwise by two pentad ticks (+5°/+10°) and delicate daily
// graduations. Keep exactly 24 <g> elements directly inside #termRing.
function drawRing(ring) {
  svgEl(ring,'circle',{cx:0,cy:0,r:186,class:'orbitBase'})
  const marks=names.map((name,i)=>{
    const term=svgEl(ring,'g',{transform:'rotate('+i*15+')'})
    svgEl(term,'path',{d:'M0-293v17',class:'tickMajor'})
    for (const at of [5,10]) svgEl(term,'path',{d:'M0-293v9',transform:'rotate('+at+')',class:'pentad'})
    for (let deg=1;deg<15;deg++) {
      if (deg===5 || deg===10) continue
      svgEl(term,'path',{d:'M0-293v4.5',transform:'rotate('+deg+')',class:'dayTick'})
    }
    svgEl(term,'circle',{cy:-186,r:1.8,class:'orbitNode'})
    for (const [line,letter] of Array.from(name).entries())
      svgEl(term,'text',{y:line*29-233}).textContent=letter
    return term
  })
  // Dynamic between-terms progress elements appended directly under #termRing (no extra <g>).
  const progressNodes={
    rimTrack:svgEl(ring,'path',{class:'rimSpanTrack'}),
    rimFill:svgEl(ring,'path',{class:'rimSpanFill'}),
    orbitTrack:svgEl(ring,'path',{class:'orbitSpanTrack'}),
    orbitFill:svgEl(ring,'path',{class:'orbitSpanFill'}),
    halo:svgEl(ring,'circle',{r:5.8,class:'todayBeadHalo'}),
    pulse:svgEl(ring,'circle',{r:3.2,class:'todayBeadPulse'}),
    bead:svgEl(ring,'circle',{r:3.0,class:'todayBeadCore'}),
    rimBead:svgEl(ring,'circle',{r:1.9,class:'todayRimBead'})
  }
  return {marks,progressNodes}
}

export function createSeason(root) {
  const plate=root.querySelector('#season')
  const mist=plate.querySelector('.valleyMist')
  // R-46, D-143. The season stays in the top left corner and always shows today.
  const corner=root.querySelector('#termTop')
  const dial=root.querySelector('#seasonDial')
  const wheel=dial.querySelector('#termWheel'),ring=dial.querySelector('#termRing')
  const dialName=dial.querySelector('#dialName')
  const dialDates=dial.querySelector('#dialDates')
  const pentadRank=dial.querySelector('#dialPentadRank')
  const pentadText=dial.querySelector('#dialPentadName')
  const dialArc=dial.querySelector('#dialArc')
  const dialArcMeta=dial.querySelector('#dialArcMeta')
  const dialProgress=dial.querySelector('#dialProgress')
  const backTodayBtn=dial.querySelector('#dialBackToday')
  const {marks,progressNodes}=drawRing(ring)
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
  let today,shown,shownDark,frame
  const still=matchMedia('(prefers-reduced-motion:reduce)')

  function show(term,dissolve=false) {
    cancelAnimationFrame(frame)
    shown=term
    shownDark=dark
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

  function updateRingTodayArcs() {
    if (!today) return
    const startDeg=today.index*15
    const endDeg=startDeg+15
    const curDeg=startDeg+Math.max(0.012,today.progress)*15
    const exactDeg=startDeg+today.progress*15
    progressNodes.rimTrack.setAttribute('d',arcCW(293,startDeg,endDeg))
    progressNodes.rimFill.setAttribute('d',arcCW(293,startDeg,curDeg))
    progressNodes.orbitTrack.setAttribute('d',arcCW(186,startDeg,endDeg))
    progressNodes.orbitFill.setAttribute('d',arcCW(186,startDeg,curDeg))
    const [bx,by]=polarTop(186,exactDeg)
    for (const node of [progressNodes.halo,progressNodes.pulse,progressNodes.bead]) {
      node.setAttribute('cx',bx.toFixed(2))
      node.setAttribute('cy',by.toFixed(2))
    }
    const [rx,ry]=polarTop(293,exactDeg)
    progressNodes.rimBead.setAttribute('cx',rx.toFixed(2))
    progressNodes.rimBead.setAttribute('cy',ry.toFixed(2))
  }

  // Pointing at a day borrows the date line, the one row wide enough for the longest
  // pentad. The line inside the arc only counts days.
  function inspect(span,day) {
    if (day===span.totalDays) {
      dialDates.textContent=`${span.nextShort} · 交节 ${span.nextName}`
      return
    }
    const date=new Date(span.start.getFullYear(),span.start.getMonth(),span.start.getDate()+day)
    const rank=Math.min(2,Math.floor(day/5))
    dialDates.textContent=`${dateLabel(date)} · ${pentadLabels[rank]} ${span.pentads[rank]}`
    dialProgress.textContent=`第 ${day+1}/${span.totalDays} 天`
  }

  function setProgressText(span,isTodayTerm) {
    dialDates.textContent=span.dates
    dialProgress.textContent=''
    if (!isTodayTerm) {
      dialProgress.textContent=`共 ${span.totalDays} 天`
      return
    }
    if (today.offset===0) {
      const a=document.createElement('em')
      a.textContent='今日交节'
      const b=document.createElement('em')
      b.textContent=String(today.daysLeft)
      dialProgress.append(a,` · 距${today.nextName} `,b,' 天')
      return
    }
    if (today.daysLeft===1) {
      const a=document.createElement('strong')
      a.textContent=`${today.dayOfTerm}/${today.totalDays}`
      const b=document.createElement('em')
      b.textContent=`明日${today.nextName}`
      dialProgress.append('第 ',a,' 天 · ',b)
      return
    }
    const a=document.createElement('strong')
    a.textContent=`${today.dayOfTerm}/${today.totalDays}`
    const b=document.createElement('em')
    b.textContent=String(today.daysLeft)
    dialProgress.append('第 ',a,` 天 · 距${today.nextName} `,b,' 天')
  }

  // D-143. Scheme B curved sundial timeline with slender gnomon cursor inside #termFan.
  function renderArc(span,isTodayTerm,animateSweep=false) {
    if (!dialArc) return
    dialArc.textContent=''
    svgEl(dialArc,'path',{d:arcCCW(ARC_R,ARC_START,ARC_END),class:'arcTrack'})

    for (let d=0;d<=span.totalDays;d++) {
      const a=ARC_START-(d/span.totalDays)*ARC_SPAN
      const isEnd=d===0 || d===span.totalDays
      const isPentad=d===5 || d===10
      const isPassed=isTodayTerm && d<=today.offset
      if (!isEnd) {
        const rIn=isPentad ? ARC_R-4 : ARC_R-2
        const rOut=isPentad ? ARC_R+4.5 : ARC_R+2.8
        const [x1,y1]=arcPoint(rIn,a)
        const [x2,y2]=arcPoint(rOut,a)
        const cls='arcTick'+(isPentad?' pentad':'')+(isPassed?' passed':'')
        svgEl(dialArc,'line',{x1:x1.toFixed(2),y1:y1.toFixed(2),x2:x2.toFixed(2),y2:y2.toFixed(2),class:cls})
      }
      const [hx,hy]=arcPoint(ARC_R,a)
      const hit=svgEl(dialArc,'circle',{cx:hx.toFixed(1),cy:hy.toFixed(1),r:7.5,class:d===span.totalDays?'arcHit arcInteractive':'arcHit'})
      hit.addEventListener('pointerenter',()=>inspect(span,d))
      hit.addEventListener('pointerleave',()=>setProgressText(span,isTodayTerm))
      if (d===span.totalDays) {
        hit.addEventListener('click',event=>{ event.stopPropagation(); stepBy(1) })
      }
    }

    const [sx,sy]=arcPoint(ARC_R,ARC_START)
    const [ex,ey]=arcPoint(ARC_R,ARC_END)
    svgEl(dialArc,'circle',{cx:sx.toFixed(2),cy:sy.toFixed(2),r:2.8,class:isTodayTerm?'arcNode start today':'arcNode start'})
    svgEl(dialArc,'circle',{cx:ex.toFixed(2),cy:ey.toFixed(2),r:2.8,class:'arcNode end'})

    const leftG=svgEl(dialArc,'g',{class:'arcEndLabel'})
    svgEl(leftG,'text',{x:(sx-2).toFixed(1),y:(sy-25).toFixed(1),class:'arcTermName start'}).textContent=span.name
    svgEl(leftG,'text',{x:(sx-2).toFixed(1),y:(sy-12).toFixed(1),class:'arcTermDate start'}).textContent=span.startShort

    const rightG=svgEl(dialArc,'g',{class:'arcEndLabel arcInteractive'})
    svgEl(rightG,'text',{x:(ex+2).toFixed(1),y:(ey-25).toFixed(1),class:'arcTermName next'}).textContent=span.nextName
    svgEl(rightG,'text',{x:(ex+2).toFixed(1),y:(ey-12).toFixed(1),class:'arcTermDate next'}).textContent=span.nextShort
    rightG.addEventListener('click',event=>{ event.stopPropagation(); stepBy(1) })

    if (isTodayTerm) {
      const exactAngle=ARC_START-today.progress*ARC_SPAN
      const arcToAngle=ARC_START-Math.max(0.012,today.progress)*ARC_SPAN
      const fillPath=svgEl(dialArc,'path',{d:arcCCW(ARC_R,ARC_START,arcToAngle),class:'arcFill'})
      const [ox,oy]=arcPoint(ARC_R+3.5,exactAngle)
      const [nx,ny]=arcPoint(ARC_R,exactAngle)
      const [ix,iy]=arcPoint(ARC_R-11,exactAngle)
      // Extra-slender sundial gnomon needle & fine vermilion jewel cursor (D-143).
      const gnomon=svgEl(dialArc,'line',{x1:ox.toFixed(2),y1:oy.toFixed(2),x2:ix.toFixed(2),y2:iy.toFixed(2),class:'arcGnomon'})
      const halo=svgEl(dialArc,'circle',{cx:nx.toFixed(2),cy:ny.toFixed(2),r:5.8,class:'arcBeadHalo'})
      const bead=svgEl(dialArc,'circle',{cx:nx.toFixed(2),cy:ny.toFixed(2),r:2.8,class:'arcBeadCore'})
      const labelAngle=Math.max(54,Math.min(126,exactAngle))
      const [lx,ly]=arcPoint(ARC_R+21,labelAngle)
      const caption=svgEl(dialArc,'text',{x:lx.toFixed(1),y:(ly+4).toFixed(1),class:'arcTodayLabel'})
      caption.textContent='今 '+today.dateShort

      if (animateSweep && !still.matches) {
        const arcLen=fillPath.getTotalLength ? fillPath.getTotalLength() : 160
        fillPath.setAttribute('stroke-dasharray',arcLen)
        fillPath.animate([{strokeDashoffset:arcLen},{strokeDashoffset:0}],
          {duration:500,delay:90,easing:'cubic-bezier(0.22, 1, 0.36, 1)',fill:'backwards'})
        for (const node of [gnomon,halo,bead,caption]) {
          node.animate([{opacity:0},{opacity:1}],
            {duration:340,delay:150,easing:'cubic-bezier(0.22, 1, 0.36, 1)',fill:'both'})
        }
      }
    }

    setProgressText(span,isTodayTerm)
    if (dialArcMeta) dialArcMeta.classList.toggle('hasBack',!isTodayTerm)
    if (backTodayBtn) {
      // Hiding the focused button would drop focus to the page, and the dial's keys with it.
      if (isTodayTerm && document.activeElement===backTodayBtn) wheel.focus({preventScroll:true})
      backTodayBtn.hidden=isTodayTerm
      backTodayBtn.textContent='回今日 · '+today.name
    }
  }

  // The position counts terms from January of the current year and never wraps,
  // so the ring keeps its direction when the year turns.
  let position=0,chosen,grip
  const todayAt=()=>today.index+today.progress
  // D-143. Every term rests on its opening tick, except today's, which rests on the
  // day itself. The disc previews the nearest resting place, so letting go of a drag
  // always lands on the term already shown.
  function nearest(to) {
    let at=Math.round(to)
    if (at===today.index) at+=to<at ? -1 : 1
    return Math.abs(to-todayAt())<=Math.abs(to-at) ? today.index : at
  }
  const termAt=at=>at===today.index ? today : termInYear(today.year+Math.floor(at/24),((at%24)+24)%24)
  function turn(to,{animateArc=false,refresh=false}={}) {
    position=to
    ring.style.transform='rotate('+-position*15+'deg)'
    const at=nearest(to)
    if (at===chosen && !animateArc && !refresh) return
    const changedTerm=at!==chosen
    chosen=at
    const isTodayTerm=at===today.index,term=termAt(at),index=term.index
    dialName.textContent=term.name
    if (pentadRank && pentadText) {
      pentadRank.textContent=isTodayTerm ? today.pentadLabel : pentadLabels[0]
      pentadText.textContent=isTodayTerm ? today.pentadName : term.pentads[0]
    }
    const progressNote=isTodayTerm ? `，第 ${today.dayOfTerm}/${today.totalDays} 天，距${today.nextName} ${today.daysLeft} 天` : ''
    wheel.setAttribute('aria-valuenow',(index+22)%24+1)
    wheel.setAttribute('aria-valuetext',term.name+' '+term.dates+progressNote)
    for (const [i,mark] of marks.entries()) {
      mark.classList.toggle('chosen',i===index)
      mark.classList.toggle('nextUp',i===(index+1)%24)
    }
    renderArc(term,isTodayTerm,animateArc)
    // Held keys and fast drags cross several terms per frame. Paint the last.
    if (changedTerm) {
      cancelAnimationFrame(frame)
      if (dial.open) frame=requestAnimationFrame(()=>{ if (dial.open) show(term,true) })
    }
  }

  function land(at,animateArc=false) {
    turn(at===today.index ? todayAt() : at,{animateArc:animateArc && at===today.index})
  }

  function stepBy(step) { land(chosen+step,true) }

  // Spawn an ink-vermilion double ripple over #termTop without mutating #termTop children.
  function spawnCornerRipple() {
    if (still.matches) return
    const rect=corner.getBoundingClientRect()
    if (!rect.width || !rect.height) return
    const cx=rect.left+rect.width/2,cy=rect.top+rect.height/2
    for (const cls of ['termRipple outer','termRipple']) {
      const node=document.createElement('span')
      node.className=cls
      node.setAttribute('aria-hidden','true')
      node.style.left=cx.toFixed(1)+'px'
      node.style.top=cy.toFixed(1)+'px'
      dial.append(node)
      const clear=()=>node.remove()
      const anim=node.getAnimations()[0]
      if (anim) { anim.onfinish=clear; anim.oncancel=clear }
      else setTimeout(clear,620)
    }
  }

  function playSmoothOpen() {
    if (still.matches) return
    for (const anim of wheel.getAnimations()) anim.cancel()
    const rect=corner.getBoundingClientRect()
    let dx=0,dy=0
    if (rect.width>0 && rect.height>0) {
      const ox=(rect.left+rect.width/2)-window.innerWidth/2
      const oy=(rect.top+rect.height/2)-window.innerHeight/2
      dx=Math.max(-48,Math.min(48,ox*0.10))
      dy=Math.max(-32,Math.min(32,oy*0.10))
    }
    // Separate transform glide (340ms silky quintic-out) and opacity reveal (200ms)
    // so the glass disc stays luminous throughout its soft deceleration tail.
    wheel.animate([
      {transform:`translate3d(${dx.toFixed(1)}px,${dy.toFixed(1)}px,0) scale(0.92)`},
      {transform:'translate3d(0,0,0) scale(1)'}
    ],{duration:340,easing:'cubic-bezier(0.22, 1, 0.36, 1)'})
    wheel.animate([
      {opacity:0},
      {opacity:1}
    ],{duration:200,easing:'cubic-bezier(0.2, 0, 0, 1)'})
  }

  function openDial(event) {
    if (!enabled || !visible || !showAlmanac) return
    if (!today) sync()
    if (!today) return
    const byPointer=!!(event && event.detail>0)
    wheel.classList.toggle('mouseOpen',byPointer)
    for (const [i,mark] of marks.entries()) mark.classList.toggle('today',i===today.index)
    updateRingTodayArcs()
    chosen=undefined
    // Snap directly to today's exact between-terms position without unwinding prior revolutions.
    ring.style.transition='none'
    land(today.index,true)
    ring.getBoundingClientRect()
    ring.style.transition=''
    corner.setAttribute('aria-expanded','true')
    dial.showModal()
    dialState='open'
    spawnCornerRipple()
    playSmoothOpen()
    if (shown!==today) show(today)
  }

  corner.onclick=event=>openDial(event)
  if (backTodayBtn) backTodayBtn.onclick=event=>{ event.stopPropagation(); land(today.index,true) }

  dial.addEventListener('close',()=>{
    dialState='closed'
    outside=false
    grip=undefined
    wheel.classList.remove('held','mouseOpen')
    corner.setAttribute('aria-expanded','false')
    for (const ripple of dial.querySelectorAll('.termRipple')) ripple.remove()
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
    if (event.key==='Tab') wheel.classList.remove('mouseOpen')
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
    if (dialState==='open') stepBy(step)
  })

  // Degrees clockwise from the needle, and the distance from the hub.
  function locate(event) {
    const box=wheel.getBoundingClientRect()
    const x=event.clientX-box.left-box.width/2,y=event.clientY-box.top-box.height/2
    return {angle:Math.atan2(x,-y)*180/Math.PI,reach:Math.hypot(x,y)/box.width}
  }
  wheel.onpointerdown=event=>{
    if (!event.isPrimary || event.button || dialState!=='open') return
    if (event.target.closest('button,.arcInteractive')) return
    // Settle any in-flight open glide before capturing pointer geometry so immediate drags stay accurate.
    for (const anim of wheel.getAnimations()) anim.finish()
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
  function finishDrag(event,cancelled=false) {
    if (dialState!=='dragging' || grip?.id!==event.pointerId) return
    const {angle,reach,moved}=grip
    grip=undefined
    dialState=dial.open ? 'open' : 'closed'
    wheel.classList.remove('held')
    // A plain click on a ring name brings that name under the needle.
    if (!cancelled && !moved) {
      if (reach>.27) land(Math.round(position+angle/15),true)
      return
    }
    land(nearest(position))
  }
  wheel.onpointerup=event=>finishDrag(event,false)
  wheel.onpointercancel=wheel.onlostpointercapture=event=>finishDrag(event,true)

  let wheelStepAt=0
  wheel.addEventListener('wheel',event=>{
    // A pinch arrives as a wheel event with Ctrl held. Leave zooming alone.
    if (dialState!=='open' || event.ctrlKey) return
    event.preventDefault()
    const now=performance.now()
    if (now-wheelStepAt<110) return
    wheelStepAt=now
    const delta=Math.abs(event.deltaY)>=Math.abs(event.deltaX) ? event.deltaY : event.deltaX
    if (delta) stepBy(delta>0 ? 1 : -1)
  },{passive:false})

  function sync() {
    clearTimeout(timer)
    timer=0
    if (!enabled || !visible || document.hidden) return
    const now=new Date(),term=solarTerm(now)
    const midnight=new Date(now.getFullYear(),now.getMonth(),now.getDate()+1)
    timer=setTimeout(sync,Math.max(1,midnight-now+50))
    const key=term.dateFull+'-'+dark
    if (last===key) return
    const termChanged=!today || today.dates!==term.dates
    last=key
    today=term
    if (dial.open && termChanged) dial.close()
    corner.textContent=term.name
    const pct=Math.max(4,Math.min(96,term.progress*100)).toFixed(1)+'%'
    corner.style.setProperty('--term-progress',pct)
    const hint=term.offset===0
      ? `今日交节 · 距${term.nextName} ${term.daysLeft} 天`
      : term.daysLeft===1
        ? `第 ${term.dayOfTerm}/${term.totalDays} 天 · 明日${term.nextName}`
        : `第 ${term.dayOfTerm}/${term.totalDays} 天 · 距${term.nextName} ${term.daysLeft} 天`
    corner.title=`${term.name} · ${hint}`
    corner.setAttribute('aria-label',`${term.name} ${term.range}，${hint}，二十四节气`)
    updateRingTodayArcs()
    // Same term, new day or new theme: the dial stays open on what it shows. Resting
    // on today, it moves to the new day. A drag in progress keeps the hand's position.
    const staying=dial.open && !termChanged
    if (staying) turn(dialState==='open' && chosen===today.index ? todayAt() : position,{refresh:true})
    if (termChanged || shownDark!==dark) show(staying ? termAt(chosen) : today)
    else if (shown.dates===today.dates) shown=today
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
