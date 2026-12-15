// F-9. 六辔 in the workbench. R-18 the choice is per request and grants nothing; R-20 a term is shown
// only beside a step that changed the next action. Effects follow prototypes/liupei.
const methodKernels=[{id:'liuyao_graph',label:'依赖两面',version:'1',
  description:'按所选依赖表找出帮它成和压着它的因素，以及两面都起作用的因素。只读，不写文件。'}]
let method=null

// T-33 to T-39 and the term table of the glossary. Plain words, borrowed boundary, source.
const termBook={
  用神:['focus','这次要达成的那件事。','先定判据，再看谁助谁阻。只取用，不起卦、不装爻。','《增删卜易》第九章'],
  元神:['feed','已证实直接帮它成的因素。','经规则或对照确认的正向关系才记。','《增删卜易》第十章'],
  忌神:['check','已证实直接压着它的因素。','只证一边就只记一边，不凑满五类。','《增删卜易》第十章'],
  仇神:['twin','同一个因素沿两条已证路径，既削弱帮手，又加强阻力。','只标出来先查，不生成改法。两跳为本版上限。','《增删卜易》第十章，研究草案 §2.5'],
  取用:['step-4','先定判据，再按依赖表分出助与阻。','未测的关系不填成中性。','研究草案 §2.4'],
  论势:['step-5','只在已证生效的关系上判断，未测的记未知。','缺测、失效、未变分开记。','研究草案 §2.4'],
  成破救:['step-6','写明候选成立的依据、推翻它的观察和改后要回查的项。','证据不全只准查证。','研究草案 §2.4'],
  回头克:['recoil','改完之后反过来损坏这次改动依赖的前提。','只有推测时只列为回查，不当作已发现。','《增删卜易》〈动变生克冲合〉']
}
const routeNames={entered:'已入场',ordinary:'判据已定，按普通方法',abstained:'弃权'}

// D-29. The same calendar as the host's season.js. Terms take the season's tone, not the accent.
const seasonCoefficients=[5.4055,20.12,3.87,18.73,5.63,20.646,4.81,20.1,5.52,21.04,5.678,21.37,
  7.108,22.83,7.5,23.13,7.646,23.042,8.318,23.438,7.438,22.36,7.18,21.94]
const seasonPalettes=[['#55796c','#95b6a7','#b78672'],['#356662','#7aa9a4','#a88b58'],
  ['#79634e','#c0a88e','#aa5935'],['#465c70','#96abba','#af744d']]
function termBoundary(year,index){
  const y=year-2000
  const correction=year===2026&&index===3?-1:0
  return new Date(year,index>>1,Math.floor(y*.2422+seasonCoefficients[index])-Math.floor((index<4?y-1:y)/4)+correction)
}
function solarIndex(date=new Date()){
  let year=date.getFullYear(),index=23
  while(index>=0&&date<termBoundary(year,index))index--
  return index<0?23:index
}
function paintSeason(){
  const root=document.documentElement,dark=root.dataset.theme==='dark'
  const [day,night,ochre]=seasonPalettes[Math.floor(((solarIndex()+22)%24)/6)]
  root.style.setProperty('--tone',dark?night:day)
  root.style.setProperty('--ochre',dark?'#d8c5a2':ochre)
  root.style.setProperty('--mist',dark?day:night)
}
new MutationObserver(paintSeason).observe(document.documentElement,{attributes:true,attributeFilter:['data-theme']})
paintSeason()

const svgFx=(w,h,inner,cls)=>{
  const box=document.createElementNS('http://www.w3.org/2000/svg','svg')
  box.setAttribute('class','fx '+cls)
  box.setAttribute('viewBox','0 0 '+w+' '+h)
  box.setAttribute('preserveAspectRatio','none')
  box.setAttribute('aria-hidden','true')
  for(const [d,c] of inner){
    const p=document.createElementNS(box.namespaceURI,'path')
    p.setAttribute('d',d)
    if(c)p.setAttribute('class',c)
    box.append(p)
  }
  return box
}
const termDeco={
  focus:()=>node('b',null,'fx corners'),
  feed:()=>node('b',null,'fx seed'),
  check:()=>node('b',null,'fx strike'),
  twin:()=>svgFx(60,12,[['M2 2 C 20 12, 40 12, 58 4','p1'],['M2 10 C 20 0, 40 0, 58 8','p2']],'under'),
  recoil:()=>svgFx(60,16,[['M56 12 C 50 -2, 10 -2, 5 10'],['M2 6 L5 11 L10 8','tip']],'over')
}
function termButton(key){
  const entry=termBook[key]
  const b=node('button',null,'term')
  b.type='button'
  b.dataset.fx=entry?entry[0]:'plain'
  b.dataset.term=key
  b.style.setProperty('--n',[...key].length)
  if(entry?.[0].startsWith('step-'))b.append(node('b',entry[0].slice(5),'fx num'))
  const word=node('span',null,'w')
  ;[...key].forEach((c,i)=>{
    const ch=node('i',c)
    ch.style.setProperty('--i',i)
    ch.dataset.c=c
    word.append(ch)
  })
  b.append(word)
  if(entry&&termDeco[entry[0]])b.append(termDeco[entry[0]]())
  b.setAttribute('aria-label',key+'：'+(entry?entry[1]:''))
  b.onclick=()=>termCard(key)
  return b
}
function termCard(key){
  const entry=termBook[key]
  if(!entry)return
  $('termName').textContent=key
  $('termPlain').textContent=entry[1]
  $('termEdge').textContent=entry[2]
  $('termSource').textContent='出处　'+entry[3]
  $('termCard').showModal()
}

const reducedMotion=matchMedia('(prefers-reduced-motion: reduce)')
const playTimers=new WeakMap()
function playTerm(el){
  if(reducedMotion.matches)return
  el.classList.remove('play')
  void el.offsetWidth
  el.classList.add('play')
  clearTimeout(playTimers.get(el))
  playTimers.set(el,setTimeout(()=>el.classList.remove('play'),2400))
}
// The dazzling entrance: characters scramble through trigrams, stems, branches and hexagrams with
// their widths locked, season-coloured sparks fly, then the word settles into its own steady effect.
const sparkPool=[...'乾坤震巽坎离艮兑甲乙丙丁戊己庚辛壬癸子丑寅卯辰巳午未申酉戌亥元亨利贞'].concat(
  Array.from({length:64},(_,i)=>String.fromCodePoint(0x4DC0+i)))
const anyOf=a=>a[Math.floor(Math.random()*a.length)]
let sparkBox
function sparkLayer(){
  if(sparkBox?.isConnected)return sparkBox
  sparkBox=node('div',null,'sparkLayer')
  sparkBox.setAttribute('aria-hidden','true')
  document.body.append(sparkBox)
  return sparkBox
}
function seasonColors(){
  const cs=getComputedStyle(document.documentElement),v=n=>cs.getPropertyValue(n).trim()
  const tone=v('--tone'),ochre=v('--ochre'),mist=v('--mist')
  return [v('--term'),tone,ochre,mist,`color-mix(in oklch,${ochre} 55%,#ffc21a)`,`color-mix(in oklch,${tone} 50%,#1ec8e0)`,
    `color-mix(in oklch,${tone} 45%,#c04ee8)`,`color-mix(in oklch,${ochre} 50%,#ff4f6a)`]
}
function burstTerm(el,delay){
  setTimeout(()=>{
    if(!el.isConnected)return
    const r=el.getBoundingClientRect()
    if(reducedMotion.matches||!r.width||r.bottom<0||r.top>innerHeight)return playTerm(el)
    const colors=seasonColors()
    for(const [i,c] of [...el.querySelectorAll('.w i')].entries()){
      const real=c.dataset.c
      c.style.width=c.getBoundingClientRect().width+'px'
      c.style.textAlign='center'
      let n=0
      const stop=5+i*2
      const tick=setInterval(()=>{
        if(!el.isConnected||++n>=stop){
          clearInterval(tick)
          c.textContent=real
          c.classList.remove('scramble')
          c.style.color=c.style.width=c.style.textAlign=''
          return
        }
        c.textContent=anyOf(sparkPool)
        c.classList.add('scramble')
        c.style.color=anyOf(colors)
      },42)
    }
    el.animate([
      {transform:'scale(1.7) rotate(-7deg)',filter:'blur(1.5px) hue-rotate(0deg) saturate(2.2)',opacity:0},
      {transform:'scale(1.25) rotate(4deg)',filter:'blur(0) hue-rotate(140deg) saturate(2)',opacity:1,offset:.35},
      {transform:'scale(.94) rotate(-1deg)',filter:'hue-rotate(300deg) saturate(1.4)',offset:.7},
      {transform:'none',filter:'none',opacity:1}
    ],{duration:560,easing:'cubic-bezier(.2,.9,.25,1)'})
    const box=sparkLayer(),cx=r.left+r.width/2,cy=r.top+r.height/2
    for(const [cls,color,scale,ms,wait] of [['spark ring',colors[1],3.6,620,0],['spark ring dashed',colors[4],2.6,700,70]]){
      const ring=node('i',null,cls)
      ring.style.cssText=`left:${cx}px;top:${cy}px;border-color:${color}`
      box.append(ring)
      const anim=ring.animate([{transform:'translate(-50%,-50%) scale(.3)',opacity:.9},{transform:`translate(-50%,-50%) scale(${scale})`,opacity:0}],
        {duration:ms,delay:wait,easing:'cubic-bezier(.1,.7,.3,1)',fill:'backwards'})
      anim.onfinish=anim.oncancel=()=>ring.remove()
    }
    const count=26+Math.round(Math.random()*8)
    for(let k=0;k<count;k++){
      const glyph=k%4===0
      const p=node('i',glyph?anyOf(sparkPool):null,'spark '+(glyph?'glyph':k%3?'dot':'line'))
      p.style.cssText=`left:${cx}px;top:${cy}px;${glyph?'color':'background'}:${anyOf(colors)}`
      box.append(p)
      const a=(k/count)*Math.PI*2+Math.random()*.5,d=26+Math.random()*54+r.width*.4
      const dx=Math.cos(a)*d,dy=Math.sin(a)*d*.7,rot=a*180/Math.PI
      const anim=p.animate([
        {transform:`translate(-50%,-50%) rotate(${rot}deg) scale(.4)`,opacity:1},
        {transform:`translate(calc(-50% + ${dx*.7}px),calc(-50% + ${dy*.7}px)) rotate(${rot+90}deg) scale(1.1)`,opacity:1,offset:.45},
        {transform:`translate(calc(-50% + ${dx}px),calc(-50% + ${dy+6}px)) rotate(${rot+160}deg) scale(.3)`,opacity:0}
      ],{duration:520+Math.random()*260,easing:'cubic-bezier(.15,.8,.3,1)',delay:Math.random()*60})
      anim.onfinish=anim.oncancel=()=>p.remove()
    }
    setTimeout(()=>{if(el.isConnected)playTerm(el)},560)
  },delay)
}
// Top level runs before workbench.js defines $, so look the record up directly.
const methodRecord=document.getElementById('record')
methodRecord.addEventListener('pointerover',e=>{
  const t=e.target.closest?.('.term')
  if(t&&!t.contains(e.relatedTarget))playTerm(t)
})
methodRecord.addEventListener('focusin',e=>{
  const t=e.target.closest?.('.term')
  if(t)playTerm(t)
})

// R-18, R-14. The stamp in the history is the original basis of that request.
function methodNote(stamp){
  const kernel=methodKernels.find(k=>k.id===stamp.kernel)
  return node('small','六辔 · '+(kernel?kernel.label:stamp.kernel)+' 事版 '+stamp.version,'methodNote')
}
// R-19, R-20. The kernel's own block. A new result enters dazzling; reopening history stays still.
function renderFinding(entry,replay=false){
  const f=entry.item.finding
  const kernel=methodKernels.find(k=>k.id===f.kernel)
  const block=node('article',null,'method')
  block.dataset.kind='finding'
  block.dataset.route=f.route
  block.id='event-'+entry.seq
  block.tabIndex=-1
  const title=node('h3','六辔 · '+(kernel?kernel.label:f.kernel))
  const source=entry.item.sources?.[0]?.name
  title.append(node('small','事版 '+f.version+' · '+(routeNames[f.route]||f.route)+(source?' · '+source:'')))
  block.append(title)
  const steps=node('ol',null,'steps'),shown=[]
  for(const step of f.steps){
    const row=node('li'),marks=node('span',null,'marks')
    if(step.changed)for(const key of step.terms){
      const b=termButton(key)
      marks.append(b)
      shown.push(b)
    }
    row.append(marks,node('p',step.text))
    steps.append(row)
  }
  block.append(steps)
  for(const c of f.candidates){
    const keep=node('section')
    keep.append(node('b','保留通路案'),node('p','办法　'+c.action))
    const list=node('ul')
    for(const w of c.withdraw)list.append(node('li',w))
    keep.append(node('b','撤回条件'),list)
    block.append(keep)
  }
  if(f.checks.length){
    const sec=node('section'),list=node('ol')
    for(const c of f.checks)list.append(node('li',c))
    sec.append(node('b','改后回查'),list)
    block.append(sec)
  }
  if(f.handed.length){
    const sec=node('section'),list=node('ul')
    for(const c of f.handed)list.append(node('li',c))
    sec.append(node('b','交给你核对'),list)
    block.append(sec)
  }
  block.append(node('p',f.note,'nameReal'))
  $('record').append(block)
  if(!replay&&Date.now()-Date.parse(entry.time)<20000)shown.forEach((b,i)=>burstTerm(b,120+i*140))
}

function renderMethod(){
  $('liupei').setAttribute('aria-pressed',String(!!method))
  $('methodInfo').hidden=!method
  if(!method||!state)return
  const s=state,tables=(s.sources||[]).filter(m=>!m.instruction)
  const lines=[node('b','六辔 · '+method.label+' 事版 '+method.version)]
  if(tables.length)lines.push(node('span','依赖表　'+tables.map(m=>m.name).join('、')))
  else lines.push(node('span','先在「材料」里选一份依赖表','need'))
  lines.push(node('span','能力　只读，不写文件'),node('span','模式　'+skillMode(s)))
  $('methodLines').replaceChildren(...lines)
}
function pickMethod(next){
  method=next
  if(next&&skill){skill=null;renderSkill()}
  renderMethod()
  actions()
}
async function methodPicker(){
  const selected=session
  if(aborted||$('liupei').disabled||$('methodPicker').open)return
  const options=[{label:'普通对话',description:'不使用六辔，按原要求直接回答。'},...methodKernels]
  $('methods').replaceChildren(...options.map(item=>{
    const b=node('button',item.label+(item.version?' · 事版 '+item.version:''))
    b.type='button'
    b.setAttribute('aria-pressed',String(item.id?method?.id===item.id:!method))
    b.append(node('small',item.description))
    b.onclick=()=>{
      $('methodPicker').close()
      if(aborted||session!==selected||$('liupei').disabled)return
      pickMethod(item.id?item:null)
      input.focus({preventScroll:true})
    }
    return b
  }))
  $('methodPicker').showModal()
  $('methods').querySelector('[aria-pressed=true]')?.focus()
}
