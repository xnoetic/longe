// F-9, F-10 (D-31, D-38, D-40). Independent 六辔 Agent & term cards in the workbench.
// R-18/R-28: explicit choice, never replaces default Longe Agent, grants nothing.
// R-20: classical terms are shown ONLY beside steps that changed the next action.
const methodKernels=[{id:'liuyao_graph',label:'依赖两面',version:'1',
  description:'按依赖表找出帮它成和压着它的因素，以及两面都起作用的因素。只读，不写文件。'}]
const agentCatalog=[
  {id:'longe',label:'Longe Agent',icon:'agent',subtitle:'通用工作台执行者，按权限读写项目并审批命令'},
  {id:'liupei',label:'六辔 Agent',icon:'reins',subtitle:'LiuPei Agent · 做完先自己量、再换人挑错，改好才交'}
]
const toggleDefs=[
  ['keepPath','中介保留','允许生成保留中介通路案'],
  ['legislationClosedSet','立法闭集','按调候、病药、扶抑、通关、从势依次选类'],
  ['dualTieBreak','双路平局排序','同价同分末位平局优先查两面因素'],
  ['mandatoryCoverage','强制覆盖','追问元忌两面与成破救三项'],
  ['activeProbe','主动探测','常规不可分时在获准副本上最小探测'],
  ['governedReframe','受控换框','穷尽且预算足时至多换一次等价表征'],
  ['rollbackRehearsal','先验退路','依赖可逆性前核验五项退路凭据']
]
let preferredAgent='longe'
// R-50, D-101. The Codex, Claude Code and pi shells the owner has running. Longe names them; this page cannot add one.
let localAgents=[],steward='longe',nextSeat=null
const localIcons={codex:'brandCodex',claude:'brandClaude',pi:'brandPi'}
const localNames={codex:'Codex',claude:'Claude Code',pi:'pi'}
const isLocalAgent=id=>Object.hasOwn(localNames,id)
const agentChoices=()=>[...agentCatalog,...localAgents.map(o=>({id:o.id,label:o.label,icon:localIcons[o.id],
  subtitle:o.ready?o.description:'这台电脑上还没装 '+o.label}))]
let liupeiToggles=Object.fromEntries(toggleDefs.map(([k])=>[k,true]))
let groupDSeed=''
const activeAgentId=()=>state?.executor||state?.agent||preferredAgent||'longe'
const activeAgent=()=>agentChoices().find(a=>a.id===activeAgentId())||
  (isLocalAgent(activeAgentId())?{id:activeAgentId(),label:localNames[activeAgentId()],icon:localIcons[activeAgentId()]}:agentCatalog[0])

// T-33 to T-39, T-63 to T-71 and the term table of the glossary. Plain words, borrowed boundary, source.
const termBook={
  用神:['focus','这次要达成的那件事。','先定判据，再看谁助谁阻。只取用，不起卦、不装爻。','《增删卜易》第九章'],
  元神:['feed','已证实直接帮它成的因素。','经规则或对照确认的正向关系才记。','《增删卜易》第十章'],
  忌神:['check','已证实直接压着它的因素。','只证一边就只记一边，不凑满五类。','《增删卜易》第十章'],
  仇神:['twin','同一个因素沿两条已证路径，既削弱帮手，又加强阻力。','只标出来先查，不生成改法。两跳为本版上限。','《增删卜易》第十章，研究草案 §2.5'],
  立问:['step-1','先锁这次要解决的目标、范围、反证和预算，一问一锁。','目标或权责不明时交人，不在代码里自定。','研究草案 §2.4'],
  起局:['step-2','只用已确认事实填入固定结构，未证实的单独放在假设区。','假设区只能提出查证，不能当已证事实。','研究草案 §2.4'],
  定位:['step-3','先分清不能改的约束、能改的项和谁来核对。','模型不能增删关系、换表或自批。','研究草案 §2.4'],
  取用:['step-4','先定判据，再按依赖表分出助与阻。','未测的关系不填成中性。','研究草案 §2.4'],
  论势:['step-5','只在已证生效的关系上判断，未测的记未知。','缺测、失效、未变分开记。','研究草案 §2.4'],
  成破救:['step-6','写明候选成立的依据、推翻它的观察和改后要回查的项。','证据不全只准查证。','研究草案 §2.4'],
  发用:['step-7','多处候选或冲突按规则选出第一个查证或处置点。','不压过成本或排除能力，可配 D 组核对排序。','研究草案 §2.4'],
  断与验:['step-8','按事前冻结的名、实际回执和保留反例独立核对，缺证即停。','未执行记未验，结果未知只查原号。','研究草案 §2.4、§3'],
  立法:['step-5','按固定优先次序从五类允许办法里选出首个可行处理类。','关键未知足以改类时先补证；闭集外按规弃权。','研究草案 §2.5'],
  调候:['feed','外部环境偏离约定且允许恢复时，先恢复环境再重测。','原环境本在支持范围内不得改环境交差。','《子平真诠评注》第八章，研究草案 §2.5'],
  病药:['check','存在独立可撤的异常覆盖时，先撤掉覆盖看原机制是否恢复。','覆盖未生效或撤去仍失败即撤回。','《子平真诠评注》第八章，研究草案 §2.5'],
  扶抑:['focus','有可调单量且在合法范围内能补足缺口时，按已测方向调整。','越界、实测反向或伤及保护项即撤回。','《子平真诠评注》第八章，研究草案 §2.5'],
  通关:['twin','两端都要保留却争用同一资源时，引入允许的中介或重新分配。','引入中介后仍互挡或改变硬条件即撤回。','《子平真诠评注》第八章，研究草案 §2.5'],
  从势:['step-5','主导约束不可改且原约允许等效路径时，改走已证等效路径。','缺等价证明或丢失必需行为即撤回。','研究草案 §2.5'],
  回头克:['recoil','改完之后反过来损坏这次改动依赖的前提。','只有推测时只列为回查，不当作已发现。','《增删卜易》〈动变生克冲合〉'],
  循名验实:['focus','先锁承诺范围，再拿实际动作和权威回执逐项核符，越界即拒。','多改范围外文件即使分数更高也拒收。','《韩非子·定法》《二柄》，研究草案 §3'],
  反以观往:['step-4','内部不可见时，在获准副本上做有界可恢复的小探测来分出解释。','绝不向人试探，仅淘汰不相容解释。','《鬼谷子·反应》，研究草案 §2.2'],
  易穷则变:['step-7','当前察看办法分不出解释且预算尚足时，按冻结顺序至多换一次等价表征。','保留旧失败，第二次穷尽即停；结果未知绝不换框。','《系辞下》，研究草案 §2.2'],
  先为不可胜:['step-6','动手前先核验同版可还原凭据和停止入口，撤回未验就停在只读建议。','演练成功也不授予任何写入权限。','《孙子兵法·军形》，研究草案 §2.2']
}
const routeNames={entered:'已入场',ordinary:'判据已定，按普通方法',abstained:'弃权',
  research_only:'仅研究（默认拒绝）',unwired:'未接入（停手）'}
const verdictNames={passed:'通过',rejected:'拒收',pendingReceipt:'待核对',unverified:'未验',pendingReview:'待审'}
const stepStatusNames={done:'完成',missing_evidence:'缺证',not_applicable:'不适用',abstained:'弃权'}
const triNames={true:'真',false:'假',unknown:'未知'}
const kernelLabels={liuyao_graph:'依赖两面',liupei_harness:'核心编排底座',contrast_selector:'通用对照选择'}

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
  if(!$('termCard').open)$('termCard').showModal()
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
const activeBurstTimers=new Set(),activeBurstIntervals=new Set()
function clearBurstEffects(){
  for(const t of activeBurstTimers)clearTimeout(t)
  activeBurstTimers.clear()
  for(const iv of activeBurstIntervals)clearInterval(iv)
  activeBurstIntervals.clear()
  // Stopped halfway, a word would keep the random characters it was showing.
  for(const c of document.querySelectorAll('.w i[data-c][style]')){
    c.textContent=c.dataset.c
    c.classList.remove('scramble')
    c.style.color=c.style.width=c.style.textAlign=''
  }
  if(sparkBox?.isConnected)sparkBox.replaceChildren()
}
function burstTerm(el,delay){
  const startTimer=setTimeout(()=>{
    activeBurstTimers.delete(startTimer)
    if(!el.isConnected||aborted)return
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
        if(!el.isConnected||aborted||++n>=stop){
          clearInterval(tick)
          activeBurstIntervals.delete(tick)
          c.textContent=real
          c.classList.remove('scramble')
          c.style.color=c.style.width=c.style.textAlign=''
          return
        }
        c.textContent=anyOf(sparkPool)
        c.classList.add('scramble')
        c.style.color=anyOf(colors)
      },42)
      activeBurstIntervals.add(tick)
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
    const endTimer=setTimeout(()=>{activeBurstTimers.delete(endTimer);if(el.isConnected&&!aborted)playTerm(el)},560)
    activeBurstTimers.add(endTimer)
  },delay)
  activeBurstTimers.add(startTimer)
}
const methodRecord=document.getElementById('record')
methodRecord.addEventListener('pointerover',e=>{
  const t=e.target.closest?.('.term')
  if(t&&!t.contains(e.relatedTarget))playTerm(t)
})
methodRecord.addEventListener('focusin',e=>{
  const t=e.target.closest?.('.term')
  if(t)playTerm(t)
})

function executorLabel(id=activeAgentId()){
  return localNames[id]||(id==='liupei'?'六辔 Agent':'Longe Agent')
}
function resetLiupeiOptions(){
  liupeiToggles=Object.fromEntries(toggleDefs.map(([k])=>[k,true]))
  groupDSeed=''
  renderLiupeiBar.stamp=''
}
function methodOptionsPayload(){
  if(activeAgentId()!=='liupei')return null
  const off=toggleDefs.some(([k])=>!liupeiToggles[k])
  const seed=groupDSeed.trim()
  if(!off&&!seed)return null
  return {toggles:{...liupeiToggles},groupDSeed:seed||null}
}

// R-18, R-28. Original stamp shown under the user's message.
function methodNote(stamp,exec,opts){
  const parts=[]
  if(exec==='liupei'){
    parts.push('执行者：六辔 Agent')
    if(stamp)parts.push((kernelLabels[stamp.kernel]||stamp.kernel)+' 事版 '+stamp.version)
    if(opts?.toggles){
      const closed=toggleDefs.filter(([k])=>opts.toggles[k]===false).map(([,l])=>l)
      if(closed.length)parts.push('关闭规则：'+closed.join('、'))
    }
    if(opts?.groupDSeed)parts.push('D 组对照')
  }else if(stamp){
    const kernel=methodKernels.find(k=>k.id===stamp.kernel)
    parts.push('六辔 · '+(kernel?kernel.label:stamp.kernel)+' 事版 '+stamp.version)
  }
  return node('small',parts.join(' · '),'methodNote')
}

// R-19, R-20, R-29..R-32. Kernel/harness block in the record.
function renderFinding(entry,replay=false){
  const f=entry.item.finding
  const h=f.harness
  const kernelName=kernelLabels[f.kernel]||methodKernels.find(k=>k.id===f.kernel)?.label||f.kernel
  const block=node('article',null,'method'+(h?' harness':''))
  block.dataset.kind='finding'
  block.dataset.route=f.route
  if(h)block.dataset.verdict=h.verification.verdict
  block.id='event-'+entry.seq
  block.tabIndex=-1
  const title=node('h3',(h?'六辔 Agent · ':'六辔 · ')+kernelName)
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
  if(h?.legislation&&h.legislation.enabled&&h.legislation.changed){
    const sec=node('section')
    sec.append(node('b','立法选类 · '+h.legislation.selectedLabel),
      node('p',h.legislation.action),node('p','撤回观察　'+h.legislation.withdraw))
    block.append(sec)
  }
  if(h?.contrast?.chosenId){
    const sec=node('section')
    sec.append(node('b','首查对照 · '+h.contrast.chosenName),
      node('p','成本 '+h.contrast.cost+' · 最差排除 '+h.contrast.worstCaseEliminated+' 个解释'+(h.contrast.groupDApplied?' · D 组顺序对照':'')),
      node('p',h.contrast.reason))
    block.append(sec)
  }
  if(h?.probe?.chosenId){
    const sec=node('section')
    sec.append(node('b','主动探测 · '+h.probe.chosenName),
      node('p','成本 '+h.probe.cost+' · 最差排除 '+h.probe.worstCaseEliminated+' 个解释'),
      node('p',h.probe.reason))
    block.append(sec)
  }
  if(h){
    const gateSec=node('section',null,'harnessSummary')
    const rbBadge=node('span','退路核验：'+(h.rollback.state==='verified'?'已验':h.rollback.state==='unverified'?'撤回未验':'无需'),'badge '+h.rollback.state)
    const verBadge=node('span','循名验实：'+(verdictNames[h.verification.verdict]||h.verification.verdict),'badge '+h.verification.verdict)
    const row=node('div',null,'row badges')
    row.append(rbBadge,verBadge)
    if(h.groupDApplied)row.append(node('span','D 组种子 '+(h.groupDSeedDigest||''),'badge groupD'))
    gateSec.append(row,node('p',h.verification.reason))
    block.append(gateSec)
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
  if(h){
    const details=node('details',null,'harnessAudit')
    details.append(node('summary','查看共同八步、假设隔离与规则明细'))
    const eightList=node('ol',null,'eightList')
    for(const s of h.eightSteps){
      const li=node('li')
      li.append(node('strong',s.index+'. '+s.name+'（'+(stepStatusNames[s.status]||s.status)+' · '+(triNames[s.triState]||s.triState)+'）'),
        node('span','　'+s.text))
      eightList.append(li)
    }
    details.append(node('b','共同八步契约'),eightList)
    if(h.hypothesisChecks?.length){
      const hl=node('ul')
      for(const hc of h.hypothesisChecks)
        hl.append(node('li','['+(hc.status==='check_required'?'待核查':'拒收')+'] '+hc.claim+'（预期：'+hc.expected+'）'))
      details.append(node('b','假设区（不作已证事实）'),hl)
    }
    if(h.coverage?.length){
      const cl=node('ul')
      for(const c of h.coverage)cl.append(node('li',c.obligation+'：'+c.detail))
      details.append(node('b','强制覆盖义务'),cl)
    }
    if(h.contrast?.rejected?.length){
      const rl=node('ul')
      for(const r of h.contrast.rejected)rl.append(node('li',r.name+'：'+r.reason))
      details.append(node('b','被剔除的对照格'),rl)
    }
    if(h.reframe){
      details.append(node('b','受控换框'),node('p',h.reframe.reason))
    }
    details.append(node('b','名与事'),node('p','名：'+h.verification.nameSummary),node('p','事：'+h.verification.deedSummary))
    block.append(details)
  }
  block.append(node('p',f.note,'nameReal'))
  $('record').append(block)
  if(!replay&&Date.now()-Date.parse(entry.time)<20000)shown.forEach((b,i)=>burstTerm(b,120+i*140))
}

// 05-ui items 1 and 2 (R-44, R-46, #418). In a bound project the bar shows the yardstick line and the step.
function renderGateLine(host){
  const job=state?.liupeiJob
  const open=job&&job.state==='open'
  const line=open&&(job.checks.length||job.manual.length)?'成没成看：'+[...job.checks.map(c=>c.command),...job.manual.map(m=>'你看：'+m)].join('；')+
    (job.checks.length?'':'（这件只能你看）'):''
  const step=state.liupeiStep
  const since=state.liupeiSince?Math.max(0,Math.floor((Date.now()-Date.parse(state.liupeiSince))/60000)):0
  const stepText=step?step.replace(/^在量：.*/,'在量')+(step.startsWith('在量')?'，已跑 '+since+' 分钟':''):''
  const idle=open&&!state.busy&&job.files.length>0&&!job.title
  const stamp=[line,stepText,idle,state.busy,job?.job].join('|')
  if(stamp===renderGateLine.stamp&&host.firstChild)return
  renderGateLine.stamp=stamp
  const box=node('div',null,'gateLine')
  if(job&&job.job&&job.state!=='open'){
    for(const el of document.querySelectorAll('#record .liupeiCard .gateButtons'))
      if(el.closest('.liupeiCard')?.dataset?.job===job.job)el.remove()
  }
  if(line){
    const text=node('button',line,'gateYardstick')
    text.type='button'
    text.title='点开可以直接改，改了立刻生效，先前量过的不算'
    text.onclick=guard(()=>editYardstick(job))
    box.append(text)
  }
  if(stepText||idle){
    const row=node('div',null,'row gateStep')
    row.append(node('small',stepText||'前面还有 '+job.files.length+' 个文件没验过','gateStepText'))
    if(idle){
      row.append(button('接着验',async()=>{const box=$('input');box.value='继续';box.dispatchEvent(new Event('input'));await send()},'tcLink'))
    }
    if(state.busy||idle)row.append(button('直接交',()=>gateAction('deliver'),'tcLink'))
    box.append(row)
  }
  host.replaceChildren(box)
}
async function gateAction(action,extra={}){
  await call('liupeiJob',{session,action,...extra})
  await fresh()
}
function editYardstick(job){
  const area=node('textarea',[...job.checks.map(c=>c.command),...job.manual.map(m=>'你看：'+m)].join('\n'),'gateEdit')
  area.rows=4
  area.setAttribute('aria-label','成没成看，每行一条；要你亲自看的写「你看：」开头')
  modal('成没成看',[node('p','每行一条检查命令；要你亲自看的，以「你看：」开头。改了以后先前量过的不算。','tcNote'),area],
    '保存',()=>gateAction('yardstick',{text:area.value}))
}
// R-49. The delivery card under the answer: the title and paragraphs 2 to 4 come from the ledger.
function renderDelivery(entry){
  const e=entry.item,job=e.liupeiJob
  if($('event-'+entry.seq))return
  const card=node('article',null,'liupeiCard')
  card.id='event-'+entry.seq
  card.dataset.kind=e.kind
  if(e.task)card.dataset.task=e.task
  card.dataset.job=job.job||''
  card.dataset.title=job.title||''
  const head=node('div',null,'row deliveryHead')
  const counts='量了 '+job.results.length+' 条 · 挑出 '+job.findings.length+' 处 · 改了 '+
    job.findings.filter(f=>f.status==='fixed'||f.status==='verified').length+' 处'
  head.append(node('strong',job.title||'交付','gateTitle'),node('small',counts,'methodNote'))
  const more=node('details',null,'gateCard')
  more.append(node('summary','展开'))
  for(const [label,text] of [['怎么量的',job.card?.[0]],['挑错',job.card?.[1]],['还缺什么',job.card?.[2]]]){
    if(!text)continue
    const sec=node('div',null,'gateSection')
    sec.append(node('strong',label),node('p',text,'gateText'))
    more.append(sec)
  }
  card.append(head,more)
  const live=state?.liupeiJob?.job===job.job&&state.liupeiJob.state==='open'&&!state.readOnly
  if(live){
    const row=node('div',null,'row gateButtons')
    if(job.title==='等你看')row.append(button('看过了',()=>gateAction('look'),'tcLink'))
    if(job.outAction&&job.outAction.state==='pending'&&job.outAction.command){
      const label=({合并:'仍然合并',推主干:'仍然推主干','关掉 issue 或合并请求':'仍然关闭',发布:'仍然发布',部署:'仍然部署',删远端分支:'仍然删远端分支'})[job.outAction.kind]||'仍然执行'
      row.append(button(label,()=>present('liupeiIrreversible'),'tcLink'))
    }
    for(const f of job.findings.filter(x=>x.status==='disputed')){
      const pick=node('div',null,'row gateDispute')
      pick.append(node('small',f.path+':'+f.start+'　'+f.trigger,'tcMuted'),
        button('要改',()=>gateAction('choose',{finding:f.id,choice:'fix'}),'tcLink'),
        button('不用改',()=>gateAction('choose',{finding:f.id,choice:'keep'}),'tcLink'))
      row.append(pick)
    }
    if(row.childElementCount)card.append(row)
  }
  $('record').append(card)
}

// D-148 (#456). Sync read-only triggered skill events to Host right-sidebar tab (`longe.panel.liupei`),
// or render the matching Song-edition companion drawer (`#liupeiDrawer`) inside detached windows / side panes.
// Never sends or shows un-triggered skills or a skill catalog; idle state stays serene ("静观").
let hostLiupeiSig='',liupeiDrawerSig='',liupeiDrawerActiveIdx=-1,liupeiDrawerSession='',liupeiDrawerOpener=null
const liupeiDrawerHiddenSessions=new Set()
const hasHostLiupei=()=>typeof window!=='undefined'&&!!window.Longe?.hasRightPanel&&typeof window.Longe?.panelLiupei==='function'
const useHostLiupei=()=>hasHostLiupei()&&(typeof hostSidebar==='undefined'||hostSidebar)
const lpTones={
  道:{color:'var(--lp-celadon)',soft:'var(--lp-celadon-soft)',sealBg:'var(--lp-seal-dao)',school:'道家'},
  法:{color:'var(--lp-cinnabar)',soft:'var(--lp-cinnabar-soft)',sealBg:'var(--lp-seal-fa)',school:'法家'},
  吕:{color:'var(--lp-moss)',soft:'var(--lp-moss-soft)',sealBg:'var(--lp-seal-lv)',school:'吕览'},
  医:{color:'var(--lp-celadon)',soft:'var(--lp-celadon-soft)',sealBg:'var(--lp-seal-dao)',school:'医家'},
  墨:{color:'var(--lp-slate)',soft:'var(--lp-slate-soft)',sealBg:'var(--lp-seal-mo)',school:'墨家'},
  兵:{color:'var(--lp-ochre)',soft:'var(--lp-ochre-soft)',sealBg:'var(--lp-seal-bing)',school:'兵家'},
  术:{color:'var(--lp-bronze)',soft:'var(--lp-bronze-soft)',sealBg:'var(--lp-seal-shu)',school:'大六壬'}
}
const lpCnNum=['一','二','三','四','五','六','七','八']
function lpToneFor(ev){
  const base=lpTones[ev?.seal]||lpTones['道']
  return {color:ev?.alert?'var(--lp-danger)':base.color,soft:ev?.alert?'var(--lp-danger-soft)':base.soft,
    sealBg:ev?.alert?'var(--lp-seal-danger)':base.sealBg,school:ev?.school||base.school}
}
function lpSvg(tag,attrs={}){
  const el=document.createElementNS('http://www.w3.org/2000/svg',tag)
  for(const [k,v] of Object.entries(attrs))el.setAttribute(k,String(v))
  return el
}
function lpIdleSvg(){
  const svg=lpSvg('svg',{class:'lpIdleReins',viewBox:'0 0 68 32',fill:'none',stroke:'currentColor','stroke-width':'1.25','stroke-linecap':'round','aria-hidden':'true'})
  for(const d of ['M4 5C22 5 38 12 58 16','M4 9.5C22 9.5 38 13.5 58 16','M4 14C22 14 38 15 58 16','M4 18.5C22 18.5 38 16.5 58 16','M4 23C22 23 38 18 58 16','M4 27.5C22 27.5 38 20 58 16'])
    svg.append(lpSvg('path',{d}))
  svg.append(lpSvg('circle',{cx:'60.5',cy:'16',r:'2.6'}))
  return svg
}
function lpSealSvg(char,fillExpr){
  const svg=lpSvg('svg',{class:'lpSealSvg',viewBox:'0 0 48 48','aria-hidden':'true'})
  svg.append(lpSvg('rect',{x:'2.5',y:'2.5',width:'43',height:'43',rx:'6',fill:fillExpr,stroke:'none',opacity:'0.94'}))
  svg.append(lpSvg('rect',{x:'6',y:'6',width:'36',height:'36',rx:'3.5',fill:'none',stroke:'rgba(255,250,242,0.48)','stroke-width':'1.15','stroke-dasharray':'14 2 22 1.5 18 2'}))
  const t=lpSvg('text',{x:'24',y:'31.5','text-anchor':'middle',fill:'#fffaf2',stroke:'none','font-family':'"Songti SC","STSong","Noto Serif CJK SC",serif','font-size':'22','font-weight':'600'})
  t.textContent=char||'道'
  svg.append(t)
  return svg
}
function collectLiupeiPayload(){
  const active=activeAgentId()==='liupei'&&!!state
  const curSession=typeof session==='string'&&session?session:'__new__'
  if(!active)return null
  const skills=(Array.isArray(events)?events:[])
    .filter(e=>e?.item?.kind==='liupeiSkill'&&e.item.liupeiSkill)
    .map(e=>{
      const sk=e.item.liupeiSkill
      return {
        id:sk.id||String(e.seq),
        name:sk.name||'',
        seal:sk.seal||'道',
        school:sk.school||'道家',
        quote:sk.quote||'',
        source:sk.source||'',
        effect:sk.effect||'',
        alert:!!sk.alert,
        stepSeq:resolveSkillAnchor(e),
        at:sk.at||e.time||''
      }
    })
  const step=String(state.liupeiStep||'')
  return {active:true,session:curSession,stepText:step||(state.busy?'静观中':'候命'),skills}
}
function renderLiupeiDrawer(payload,forceIdx){
  const body=$('liupeiDrawerBody')
  if(!body)return
  if(!payload){body.replaceChildren();liupeiDrawerSig='';liupeiDrawerActiveIdx=-1;return}
  const skills=payload.skills||[]
  if(payload.session!==liupeiDrawerSession){
    if(liupeiDrawerSession==='__new__'&&payload.session!=='__new__'&&liupeiDrawerHiddenSessions.has('__new__')){
      liupeiDrawerHiddenSessions.delete('__new__')
      liupeiDrawerHiddenSessions.add(payload.session)
    }
    liupeiDrawerSession=payload.session
    liupeiDrawerActiveIdx=skills.length?skills.length-1:-1
  }
  if(typeof forceIdx==='number')liupeiDrawerActiveIdx=forceIdx
  else if(!skills.length)liupeiDrawerActiveIdx=-1
  else if(liupeiDrawerActiveIdx<0||liupeiDrawerActiveIdx>=skills.length)liupeiDrawerActiveIdx=skills.length-1
  const sig=[payload.session,payload.stepText,liupeiDrawerActiveIdx,skills.length,skills.at(-1)?.id||''].join('|')
  if(sig===liupeiDrawerSig&&body.childElementCount)return
  liupeiDrawerSig=sig
  const ev=liupeiDrawerActiveIdx>=0&&liupeiDrawerActiveIdx<skills.length?skills[liupeiDrawerActiveIdx]:null
  const plaque=node('div',null,'lpPlaque'+(ev?' active':'')+(ev?.alert?' alert':''))
  plaque.id='lpDrawerPlaque'
  const wash=node('div',null,'lpWash')
  const rule=node('div',null,'lpInnerRule')
  const pBody=node('div',null,'lpBody')
  const footer=node('div',null,'lpFooter')
  footer.hidden=!ev
  if(!ev){
    plaque.style.setProperty('--tone','var(--lp-celadon)')
    plaque.style.setProperty('--tone-soft','var(--lp-celadon-soft)')
    const idle=node('div',null,'lpIdle')
    idle.append(lpIdleSvg(),node('div','静观','lpIdleWord'),node('div',payload.stepText||'候命','lpIdleSub'))
    pBody.append(idle)
  }else{
    const tone=lpToneFor(ev)
    plaque.style.setProperty('--tone',tone.color)
    plaque.style.setProperty('--tone-soft',tone.soft)
    const scene=node('div',null,'lpCast'),hero=node('div',null,'lpCastHero'),tb=node('div',null,'lpCastTitleBlock')
    const callig=node('button',null,'lpCalligraphy')
    callig.type='button'
    callig.title='点击重演'
    ;[...(ev.name||'')].forEach(c=>callig.append(node('i',c)))
    callig.onclick=()=>{liupeiDrawerSig='';renderLiupeiDrawer(payload,liupeiDrawerActiveIdx)}
    const classic=node('div',null,'lpClassic')
    if(ev.quote)classic.append(node('span',`「${ev.quote}」`,'lpQuote'))
    if(ev.source)classic.append(node('span',ev.source,'lpSource'))
    tb.append(callig,classic)
    hero.append(tb,lpSealSvg(ev.seal,tone.sealBg))
    scene.append(hero,node('div',ev.effect||'','lpFact'))
    pBody.append(scene)
    const pips=node('div',null,'lpComboPips')
    const sibs=ev.stepSeq?skills.map((item,i)=>({item,i})).filter(x=>x.item.stepSeq===ev.stepSeq):[]
    if(sibs.length>1){
      sibs.forEach((x,k)=>{
        const b=node('button',lpCnNum[k]||String(k+1),'lpComboNum'+(x.i===liupeiDrawerActiveIdx?' active':''))
        b.type='button'
        b.onclick=()=>renderLiupeiDrawer(payload,x.i)
        pips.append(b)
      })
    }else pips.append(node('span',`${tone.school} · 第 ${liupeiDrawerActiveIdx+1} 招`,'lpPlaqueMeta'))
    const ops=node('div',null,'lpOps')
    const locate=node('button','定位对话','lpOpBtn')
    locate.type='button'
    locate.hidden=!(Number.isInteger(ev.stepSeq)&&ev.stepSeq>0)
    locate.onclick=()=>scrollMessageTo(ev.stepSeq)
    ops.append(locate)
    footer.append(pips,ops)
  }
  plaque.append(wash,rule,pBody,footer)
  const logSec=node('div',null,'lpLogSection')
  const head=node('div',null,'lpLogHead')
  head.append(node('span','此局留痕'),node('span',skills.length?`${skills.length} 招`:'','lpLogCount'))
  const list=node('div',null,'lpLogList')
  list.id='lpDrawerLog'
  list.setAttribute('role','list')
  if(!skills.length)list.append(node('div','尚未发招','lpLogEmpty'))
  else skills.forEach((item,i)=>{
    const tone=lpToneFor(item)
    const row=node('button',null,'lpLogItem'+(i===liupeiDrawerActiveIdx?' selected':''))
    row.type='button'
    row.setAttribute('role','listitem')
    row.dataset.skillName=item.name||''
    row.style.setProperty('--tone',tone.color)
    row.style.setProperty('--tone-soft',tone.soft)
    const b=node('div',null,'lpLogBody')
    const tr=node('div',null,'lpLogTitleRow')
    tr.append(node('span',item.name||'','lpLogName'),node('span',tone.school,'lpLogSchool'))
    b.append(tr,node('div',item.effect||'','lpLogBrief'))
    row.append(node('span',null,'lpLogMark'),b,node('span',String(i+1).padStart(2,'0'),'lpLogStep'))
    row.onclick=()=>{renderLiupeiDrawer(payload,i);scrollMessageTo(item.stepSeq)}
    list.append(row)
  })
  logSec.append(head,list)
  body.replaceChildren(plaque,logSec)
}
function closeLiupeiDrawer(remember=true,restoreFocus=true){
  const drawer=$('liupeiDrawer')
  if(!drawer)return
  const wasOpen=!drawer.hidden
  if(remember&&liupeiDrawerSession)liupeiDrawerHiddenSessions.add(liupeiDrawerSession)
  drawer.hidden=true
  if(wasOpen&&restoreFocus)(liupeiDrawerOpener?.isConnected?liupeiDrawerOpener:input)?.focus({preventScroll:true})
  if(wasOpen)liupeiDrawerOpener=null
}
function openLiupeiDrawer(force=false){
  const drawer=$('liupeiDrawer')
  if(!drawer)return
  const payload=collectLiupeiPayload()
  if(!payload){closeLiupeiDrawer(false,false);return}
  if(force)liupeiDrawerHiddenSessions.delete(payload.session)
  if(liupeiDrawerHiddenSessions.has(payload.session))return
  if(typeof view!=='undefined'&&view==='trace'&&typeof showView==='function'){
    if(!force)return
    showView('chat',false)
  }
  if(drawer.hidden)liupeiDrawerOpener=document.activeElement
  renderLiupeiDrawer(payload)
  drawer.hidden=false
}
function syncLiupeiSidebarHandoff(){
  const drawer=$('liupeiDrawer')
  if(useHostLiupei()){
    const wasOpen=drawer&&!drawer.hidden
    if(wasOpen)closeLiupeiDrawer(false,false)
    syncHostLiupei(true)
    if(wasOpen&&activeAgentId()==='liupei')window.Longe.panel?.('liupei',{force:true})
  }else{
    syncHostLiupei(true)
  }
}
const closeLiupeiDrawerBtn=document.getElementById('closeLiupeiDrawer')
if(closeLiupeiDrawerBtn)closeLiupeiDrawerBtn.onclick=()=>closeLiupeiDrawer(true,true)
function resolveSkillAnchor(entry){
  const sk=entry?.item?.liupeiSkill
  const task=entry?.item?.task
  const list=Array.isArray(events)?events:[]
  if(task){
    if(sk?.name==='九宗门'){
      const delivery=list.findLast(x=>x?.item?.task===task&&x.item.kind==='liupeiDelivery')
      if(delivery)return delivery.seq
    }
    const prior=list.findLast(x=>x?.item?.task===task&&x.seq<=entry.seq&&(x.item.kind==='liupeiDelivery'||x.item.kind==='answer'||x.item.kind==='accepted'))
    if(prior)return prior.seq
    const anyTask=list.find(x=>x?.item?.task===task&&(x.item.kind==='accepted'||x.item.kind==='answer'||x.item.kind==='liupeiDelivery'))
    if(anyTask)return anyTask.seq
  }
  return sk?.stepSeq||entry?.seq||0
}
function syncHostLiupei(force=false){
  const payload=collectLiupeiPayload()
  if(useHostLiupei()){
    closeLiupeiDrawer(false,false)
    if(!payload){
      if(force||hostLiupeiSig!=='off'){
        hostLiupeiSig='off'
        window.Longe.panelLiupei(null)
      }
      return
    }
    const sig=[payload.session,state.busy?1:0,payload.stepText,payload.skills.length,payload.skills.at(-1)?.id||''].join('|')
    if(!force&&sig===hostLiupeiSig)return
    hostLiupeiSig=sig
    window.Longe.panelLiupei(payload)
    return
  }
  if(hasHostLiupei()&&hostLiupeiSig!=='off'){
    hostLiupeiSig='off'
    window.Longe.panelLiupei(null)
  }
  if(!payload){
    liupeiDrawerHiddenSessions.delete('__new__')
    liupeiDrawerSession=''
    renderLiupeiDrawer(null)
    closeLiupeiDrawer(false,false)
    return
  }
  const prevCount=liupeiDrawerSession===payload.session&&liupeiDrawerSig?Number(liupeiDrawerSig.split('|')[3]||0):0
  const nextIdx=payload.skills.length>prevCount?payload.skills.length-1:undefined
  renderLiupeiDrawer(payload,nextIdx)
  openLiupeiDrawer(false)
}

function renderLiupeiBar(){
  const host=$('liupeiBar')
  if(!host)return
  const show=activeAgentId()==='liupei'&&!!state&&!state.readOnly
  host.hidden=!show
  syncActiveTags()
  syncHostLiupei()
  if(!show){renderLiupeiBar.stamp='';return}
  if(state.bound){renderLiupeiBar.stamp='';renderGateLine(host);return}
  renderGateLine.stamp=''
  const stamp=session||'blank'
  if(stamp===renderLiupeiBar.stamp&&$('liupeiControls'))return
  const wasOpen=$('liupeiControls')?.open||false
  renderLiupeiBar.stamp=stamp
  const ctrl=node('details',null,'ruleControls')
  ctrl.id='liupeiControls'
  ctrl.open=wasOpen
  ctrl.append(node('summary','规则开关与 D 组对照 · 默认只读'))
  const grid=node('div',null,'toggleGrid')
  for(const [key,label,hint] of toggleDefs){
    const wrap=node('label')
    wrap.title=hint
    const box=node('input')
    box.type='checkbox'
    box.dataset.toggle=key
    box.checked=!!liupeiToggles[key]
    box.onchange=()=>{liupeiToggles[key]=box.checked}
    wrap.append(box,document.createTextNode(' '+label))
    grid.append(wrap)
  }
  const seedWrap=node('label',null,'seedRow')
  seedWrap.append(document.createTextNode('D 组封存种子（可选）'))
  const seedIn=node('input')
  seedIn.type='text'
  seedIn.id='groupDSeed'
  seedIn.maxLength=64
  seedIn.placeholder='留空按正常 B事 运行'
  seedIn.value=groupDSeed
  seedIn.oninput=()=>{groupDSeed=seedIn.value}
  seedWrap.append(seedIn)
  ctrl.append(grid,seedWrap)
  host.replaceChildren(ctrl)
}
function renderAgent(){
  const current=activeAgent(),b=$('agent')
  if(!b)return
  $('agentLabel').textContent=current.label
  b.dataset.agent=current.id
  const first=b.firstElementChild
  if(first?.dataset?.glyph!==current.icon)first.replaceWith(symbol(current.icon))
  b.setAttribute('aria-label','执行者，当前 '+current.label)
  b.title='切换执行者（当前：'+current.label+'）'
  renderLiupeiBar()
  syncHostLiupei()
}
let selectingAgent=false,nextAgent=null
async function selectAgent(nextId){
  if(aborted||sending||opening||starting||!!presenting||pending||state?.readOnly||state?.busy)return
  // The last choice counts, also one made while the previous one is still being saved.
  if(selectingAgent){nextAgent=nextId;return}
  if(session&&spacePaused())throw Error('STORAGE_PAUSED')
  const prevId=activeAgentId()
  if(nextId===prevId)return
  closeSuggestions(true)
  if(nextId!=='longe'&&skill?.library)pick(null)
  // R-51, S-85. Handing over sends the content somewhere else, so the owner confirms it on the trusted surface.
  if(isLocalAgent(nextId)){
    if(skill)pick(null)
    if(continuePlanSeq!=null)setContinuePlan(null)
    await present('agent',nextId)
    if(!aborted)takeFocus()
    return
  }
  selectingAgent=true
  const targetSession=session
  const revert=()=>{
    if(session!==targetSession)return
    preferredAgent=prevId
    if(state){state.executor=state.agent=prevId}
    renderAgent()
    nameModel(state)
    renderMode()
    renderSkill()
    updatePlaceholder()
    renderPanel()
    actions()
  }
  preferredAgent=nextId
  if(state){state.executor=state.agent=nextId}
  renderAgent()
  nameModel(state)
  renderMode()
  renderSkill()
  updatePlaceholder()
  renderPanel()
  actions()
  try{
    if(targetSession){
      // D-40. Typing on while the draft is being saved postpones the choice; it does not take it back.
      let saved=await editSession('agent',{text:nextId})
      while(!saved&&(dirty||composing)&&!aborted&&session===targetSession&&!conflict&&!pending&&!spacePaused()&&!state?.readOnly){
        await new Promise(done=>setTimeout(done,120))
        if(!aborted&&session===targetSession)saved=await editSession('agent',{text:nextId})
      }
      if(!saved&&!aborted)revert()
    }
    if(targetSession&&isLocalAgent(prevId))await fresh()
    if(!aborted)takeFocus()
  }catch(e){
    revert()
    throw e
  }finally{
    selectingAgent=false
    const wanted=nextAgent
    nextAgent=null
    if(wanted&&session===targetSession)guard(selectAgent)(wanted)
    // D-40. An autosave can advance the revision that the executor change is based on.
    // Keep typing available, then resume draft saves and sending after the last choice settles. Another conversation
    // may be open by now, and its draft was held back just the same.
    if(!aborted&&dirty)scheduleSave()
    actions()
  }
}
function agentMenu(){
  if(!state||state.readOnly||state.busy)return
  const current=activeAgentId()
  pop($('agent'),[...agentChoices().map(item=>({
    label:item.label,
    subtitle:item.subtitle,
    icon:item.icon,
    selected:item.id===current,
    action:()=>selectAgent(item.id)
  })),{label:'装一个 Agent',icon:'plus',action:()=>Longe.desk?.('agents')}])
}
