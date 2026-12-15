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

// The face advances one tick per term. It has a single text equivalent.
function drawDial(dial,index) {
  const svg=name=>document.createElementNS('http://www.w3.org/2000/svg',name)
  const ticks=[]
  for (let i=0;i<24;i++) {
    const selected=i===index
    const path=svg('path')
    path.setAttribute('d',selected ? 'M18 1v8' : i%6===5 ? 'M18 2v5' : 'M18 2v2.5')
    path.setAttribute('transform','rotate('+((i+1)*15)+' 18 18)')
    if (selected) path.setAttribute('class','now')
    ticks.push(path)
  }
  const center=svg('circle')
  center.setAttribute('cx','18')
  center.setAttribute('cy','18')
  center.setAttribute('r','4.5')
  dial.replaceChildren(...ticks,center)
}

export function createSeason(root) {
  const plate=root.querySelector('#season')
  const mist=plate.querySelector('.valleyMist')
  const book=root.querySelector('#seasonBook')
  let dark=false,enabled=false,last='',timer,settled=false
  // Only an untouched, visible window gets one short movement in the empty
  // margin. No restart on a theme change, a fresh project list or re-entry.
  function settle() {
    settled=true
    mist.hidden=true
  }
  for (const event of ['pointerdown','keydown','wheel'])
    window.addEventListener(event,settle,{once:true,passive:true})
  // Initial focus goes into the signed composer and blurs the parent window.
  // That hand-off is not a user gesture and must not cancel the first frame.
  window.addEventListener('blur',()=>{ if (!document.hasFocus()) settle() })
  mist.addEventListener('animationend',settle,{once:true})
  // Browse the cycle starting at 立春. The preview never mutates the shell's
  // current term, the machine's date, storage or the active page.
  const choices=book.querySelector('#termChoices')
  let cycle,selected
  function preview(position) {
    selected=(position+24)%24
    const term=cycle[selected]
    book.querySelector('#studyName').textContent=term.name
    book.querySelector('#studyDates').textContent=term.dates
    paintLandscape(book.querySelector('canvas'),term.index,dark,'view')
    for (const [i,button] of Array.from(choices.children).entries()) {
      button.tabIndex=i===selected ? 0:-1
      button.setAttribute('aria-checked',String(i===selected))
    }
  }
  book.addEventListener('beforetoggle',event=>{
    if(event.newState!=='open') return
    const today=solarTerm()
    const start=today.year-(today.index<2?1:0)
    cycle=names.map((_,i)=>termInYear(start+(i>=22?1:0),(i+2)%24))
    choices.replaceChildren(...cycle.map((term,i)=>{
      const button=document.createElement('button')
      button.textContent=term.name
      button.title=term.dates
      button.setAttribute('role','radio')
      if(term.index===today.index) button.setAttribute('aria-current','date')
      button.onclick=()=>preview(i)
      return button
    }))
    preview((today.index+22)%24)
  })
  book.addEventListener('toggle',event=>{
    if (event.newState==='open') choices.children[selected].focus({preventScroll:true})
  })
  choices.addEventListener('keydown',event=>{
    const keys={ArrowLeft:selected-1,ArrowRight:selected+1,ArrowUp:selected-6,ArrowDown:selected+6,Home:0,End:23}
    if (!Object.hasOwn(keys,event.key)) return
    event.preventDefault()
    preview(keys[event.key])
    choices.children[selected].focus()
  })
  new ResizeObserver(([entry])=>{
    if (!entry.contentRect.width && book.matches(':popover-open')) book.hidePopover()
  }).observe(plate.querySelector('#almanac'))
  function sync() {
    clearTimeout(timer)
    if (!enabled || document.hidden) return
    const now=new Date(),term=solarTerm(now)
    const midnight=new Date(now.getFullYear(),now.getMonth(),now.getDate()+1)
    timer=setTimeout(sync,Math.max(1,midnight-now+50))
    const key=term.dates+'-'+dark
    if (last===key) return
    last=key
    if (book.matches(':popover-open')) book.hidePopover()
    root.dataset.term=term.name
    plate.querySelector('#termName').textContent=term.name
    plate.querySelector('#termDates').textContent=term.range
    drawDial(plate.querySelector('#termDial'),term.index)
    const tone=paintLandscape(root.querySelector('#terrain'),term.index,dark,'terrain')
    root.style.setProperty('--tone',tone || '#7b919b')
    paintLandscape(plate.querySelector('canvas'),term.index,dark,'rail')
    paintLandscape(root.querySelector('#horizon canvas'),term.index,dark,'view')
    if (!settled) mist.hidden=false
  }
  window.addEventListener('focus',sync)
  window.addEventListener('pageshow',sync)
  document.addEventListener('visibilitychange',()=>{
    if (document.hidden) settle()
    sync()
  })
  return {settle,update(open,night) {
    if (open===enabled && dark===night) return
    enabled=open
    dark=night
    plate.hidden=!open
    sync()
  }}
}
