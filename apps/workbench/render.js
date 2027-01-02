// S-17. Fixed line icons. All user, file and provider text stays in text nodes.
const glyphs={
  book:'M12 6c-3-2-6-2-10-1v14c4-1 7-1 10 1 3-2 6-2 10-1V5c-4-1-7-1-10 1v14',
  edit:'M13 5H5a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-8M17 3l4 4-10 10-5 1 1-5z',
  panel:'M5 4h14q2 0 2 2v12q0 2-2 2H5q-2 0-2-2V6q0-2 2-2M15 4v16m3-12v.5m0 3v.5',
  more:'M5 12h.1M12 12h.1M19 12h.1',
  clock:'M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0M12 7v5l3 2',
  collapse:'M5 5h14v14H5zM8 12h8',
  terminal:'M4 5h16v14H4zM7 9l3 3-3 3M12 15h5',
  search:'M17 10a7 7 0 1 1-14 0 7 7 0 0 1 14 0m-2 5 6 6',
  down:'m6 9 6 6 6-6',up:'m6 15 6-6 6 6',right:'m9 6 6 6-6 6',close:'m6 6 12 12M6 18 18 6',
  plus:'M5 12h14m-7-7v14',send:'M12 20V4m-7 7 7-7 7 7',stop:'M6 6h12v12H6z',
  expand:'M9 4H4v5m11-5h5v5M4 15v5h5m11-5v5h-5',
  folder:'M2 7V5a1 1 0 0 1 1-1h6l2 3h9q2 0 2 2l-1 9q0 2-2 2H4q-2 0-2-2zm0 3h20',
  agent:'M14 5a2 2 0 1 1-4 0 2 2 0 0 1 4 0M6 8l-2 5m14-5 2 5M9 18h6M7 17a2 2 0 1 1-4 0 2 2 0 0 1 4 0m14 0a2 2 0 1 1-4 0 2 2 0 0 1 4 0',
  shield:'M12 2 3 6v5q0 7 9 11 9-4 9-11V6zM12 8v4m0 3v.1',
  paperclip:'m20 12-8 8a6 6 0 0 1-8-8L14 2a4 4 0 0 1 6 6L10 18a2 2 0 0 1-3-3l9-9',
  copy:'M6 6h10v14H4V8q0-2 2-2m2-3h10q2 0 2 2v11',
  fork:'M8 7a2 2 0 1 1-4 0 2 2 0 1 1 4 0M6 9v7m2 2a2 2 0 1 1-4 0 2 2 0 1 1 4 0M20 6a2 2 0 1 1-4 0 2 2 0 1 1 4 0m-2 2q0 5-6 5t-6 4',
  usage:'M19 6a7 3 0 1 1-14 0 7 3 0 1 1 14 0v12a7 3 0 0 1-14 0V6m0 6a7 3 0 0 0 14 0',
  like:'M3 10h4v10H3zm4 0q5-5 5-8 4 0 2 7h5q2 0 1 4l-2 6q0 1-2 1H7',
  file:'M6 3h8l5 5v13H5V3zM14 3v6h5M8 13h7m-7 4h6',
  image:'M5 4h14q2 0 2 2v12q0 2-2 2H5q-2 0-2-2V6q0-2 2-2m-2 13 6-6 5 5 3-3 4 4M15 9h.1',
  trace:'M4 6h7m3 0h5M7 12h10m-5 6h8M3 18h4',
  design:'M4 6h10M4 12h7M4 18h10M17 9l3 3-3 3',
  reins:'M4 6h6m4 0h6M4 12h16M4 18h6m4 0h6',
  plan:'M9 5H7a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2h-2M9 5a2 2 0 0 1 2-2h2a2 2 0 0 1 2 2v0a2 2 0 0 1-2 2h-2a2 2 0 0 1-2-2zm0 7h6m-6 4h4',
  alert:'M10.3 4.3 2.5 17.7A2 2 0 0 0 4.2 20.7h15.6a2 2 0 0 0 1.7-3L13.7 4.3a2 2 0 0 0-3.4 0zM12 9v4m0 3.5v.1',
  sparkle:'M12 3l1.9 5.3L19 10l-5.1 1.7L12 17l-1.9-5.3L5 10l5.1-1.7z',
  tag:'M12 3H5a2 2 0 0 0-2 2v7l8.5 8.5a2 2 0 0 0 2.8 0l6.2-6.2a2 2 0 0 0 0-2.8zM7.5 7.5h.1',
  pin:'M7 3h10m-2 0v8l4 4H5l4-4V3m3 12v6',
  check:'m4 12 5 5L20 6',wrap:'M3 6h18M3 12h14a3 3 0 0 1 0 6h-6m2-3-3 3 3 3M3 18h3'
}
// T-106. Drawn after the marks of Codex, Claude Code and pi, only to tell which one it is.
const brands={
  brandCodex:[['M6.2 5.6a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM12.2 8a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM13.1 14.4a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM8 18.4a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM2 16a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM1.1 9.6a4.9 4.9 0 1 0 9.8 0a4.9 4.9 0 1 0 -9.8 0zM4.6 12a7.4 7.4 0 1 0 14.8 0a7.4 7.4 0 1 0 -14.8 0z',['#b9a4ff','#6f7dff','#3b3ff2']],['M7.6 8.2l2.7 3.8-2.7 3.8M13 15.8h4.2',null]],
  brandClaude:[['M12.9 11.6L8.6 1.4L7.4 .9L6.1 1.6L5.9 3L11.1 12.4zM12.9 12.2L15.3 2L14.8 .9L13.5 .8L12.6 1.7L11.1 11.8zM12.7 12.6L19.8 5.1L19.9 3.8L18.8 3L17.5 3.4L11.3 11.4zM12.2 12.9L22.4 11.1L23.2 10.3L22.9 9.1L21.7 8.7L11.8 11.1zM11.8 12.9L22 15.7L23.2 15.1L23.4 13.8L22.4 12.9L12.2 11.1zM11.4 12.7L19.3 19.9L20.4 20L21.1 19.1L20.7 17.9L12.6 11.3zM11.1 12.4L15.4 21.7L16.4 22.3L17.4 21.7L17.5 20.5L12.9 11.6zM11.1 11.9L10.1 22.2L10.8 23.3L12.1 23.2L12.9 22.2L12.9 12.1zM11.2 11.5L5.4 20L5.5 21.2L6.6 21.8L7.7 21.2L12.8 12.5zM11.5 11.2L3.1 16.4L2.6 17.5L3.3 18.4L4.6 18.3L12.5 12.8zM12 11.1L1.6 10.5L.6 11.1L.7 12.3L1.8 13L12 12.9zM12.5 11.2L4 4.9L2.8 5L2.1 6.1L2.6 7.3L11.5 12.8z','#d97757']],
  brandPi:[['M2 2h15v10h-5v5H7v5H2zM7 7v5h5V7zM17 12h5v10h-5z','currentColor']]
}
let skies=0
function brand(name){
  const ns='http://www.w3.org/2000/svg',svg=document.createElementNS(ns,'svg')
  const add=(parent,tag,values)=>{
    const item=document.createElementNS(ns,tag)
    for(const [key,value] of Object.entries(values))item.setAttribute(key,value)
    parent.append(item)
    return item
  }
  svg.setAttribute('viewBox','0 0 24 24')
  svg.setAttribute('aria-hidden','true')
  svg.dataset.glyph=name
  for(const [d,paint] of brands[name]){
    if(!paint){add(svg,'path',{d,fill:'none',stroke:'#fff','stroke-width':1.9});continue}
    let fill=paint
    if(Array.isArray(paint)){
      const sky=add(add(svg,'defs',{}),'linearGradient',{id:'agentSky'+(++skies),x1:9,y1:1,x2:14,y2:23,gradientUnits:'userSpaceOnUse'})
      paint.forEach((color,i)=>add(sky,'stop',{offset:[0,.5,1][i],'stop-color':color}))
      fill='url(#'+sky.id+')'
    }
    add(svg,'path',{d,fill,stroke:'none','fill-rule':name==='brandPi'?'evenodd':'nonzero'})
  }
  return svg
}
function symbol(name){
  if(Object.hasOwn(brands,name))return brand(name)
  const svg=document.createElementNS('http://www.w3.org/2000/svg','svg')
  const path=document.createElementNS(svg.namespaceURI,'path')
  svg.setAttribute('viewBox','0 0 24 24')
  svg.setAttribute('aria-hidden','true')
  svg.dataset.glyph=name
  path.setAttribute('d',glyphs[name])
  svg.append(path)
  return svg
}
// D-40. Click on the backdrop outside any modal dialog closes it (drag-safe). The second half of
// the double click that opened the dialog does not.
function backdropClose(dialog,onClose){
  let armed=false
  const outside=e=>{
    if(e.target!==dialog)return false
    const r=dialog.getBoundingClientRect()
    return e.clientX<r.left||e.clientX>r.right||e.clientY<r.top||e.clientY>r.bottom
  }
  dialog.addEventListener('pointerdown',e=>{armed=e.button===0&&outside(e)})
  dialog.addEventListener('pointerup',e=>{if(armed&&!outside(e))armed=false})
  dialog.addEventListener('pointercancel',()=>{armed=false})
  dialog.addEventListener('close',()=>{armed=false})
  dialog.addEventListener('click',e=>{
    const close=armed&&outside(e)&&e.detail<2
    armed=false
    if(close)onClose()
  })
}
// D-33. No native check box: the button carries the role, and reads and writes like the input did.
function checkbox(item){
  const set=v=>item.setAttribute('aria-checked',String(!!v))
  Object.defineProperty(item,'checked',{get:()=>item.getAttribute('aria-checked')==='true',set})
  item.addEventListener('click',()=>{set(!item.checked);item.dispatchEvent(new Event('change'))})
}
function button(label,action,cls,icon){
  const b=node('button',null,cls)
  b.type='button'
  b.title=label
  if(icon){
    b.setAttribute('aria-label',label)
    b.append(symbol(icon))
  }else b.textContent=label
  b.onclick=guard(action)
  return b
}
let toastTimer=null
function hideToast(){
  clearTimeout(toastTimer)
  toastTimer=null
  const box=$('toast')
  box.hidden=true
  box.onpointerenter=box.onpointerleave=box.onfocusin=box.onfocusout=null
}
function toast(text,label,action,duration=label?6000:2400){
  clearTimeout(toastTimer)
  toastTimer=null
  const box=$('toast')
  box.textContent=text
  // Explicit timer state: 'running' | 'paused', freezing remainingMs while hovered or focused.
  let toastState='running',remainingMs=duration,armedAt=performance.now()
  const arm=ms=>{
    clearTimeout(toastTimer)
    remainingMs=Math.max(0,ms)
    armedAt=performance.now()
    toastState='running'
    toastTimer=setTimeout(()=>{hideToast()},remainingMs)
  }
  const pause=()=>{
    if(toastState!=='running')return
    clearTimeout(toastTimer)
    toastTimer=null
    remainingMs=Math.max(0,remainingMs-(performance.now()-armedAt))
    toastState='paused'
  }
  const resume=()=>{
    if(toastState!=='paused'||box.hidden)return
    arm(Math.max(1800,remainingMs))
  }
  if(label){
    box.append(button(label,()=>{hideToast();return action()}))
    box.onpointerenter=box.onfocusin=pause
    box.onpointerleave=()=>{if(!box.contains(document.activeElement))resume()}
    box.onfocusout=e=>{if(!box.contains(e.relatedTarget)&&!box.matches(':hover'))resume()}
  }else box.onpointerenter=box.onpointerleave=box.onfocusin=box.onfocusout=null
  box.hidden=false
  arm(duration)
}
function copyValue(value){
  const text=node('textarea'),active=document.activeElement
  text.value=value;text.className='clip'
  document.body.append(text)
  text.focus({preventScroll:true})
  text.select()
  let ok=false
  try{ok=document.execCommand('copy')}catch{}
  text.remove()
  active?.focus({preventScroll:true})
  if(ok)toast('已复制')
  else{
    const box=node('textarea',null,'manualCopy')
    box.readOnly=true;box.value=value
    modal('按 ⌘ C 或 Ctrl C 复制',[box],null)
    box.select()
  }
}
function tabs(section,choose){
  section.onkeydown=e=>{
    if(!['Home','End','ArrowLeft','ArrowRight'].includes(e.key))return
    const all=[...section.querySelectorAll('[role=tab]')]
    const i=all.indexOf(e.target)
    if(i<0)return
    e.preventDefault()
    const next=e.key==='Home'?0:e.key==='End'?all.length-1:(i+(e.key==='ArrowRight'?1:-1)+all.length)%all.length
    choose(all[next])
    section.querySelectorAll('[role=tab]')[next]?.focus({preventScroll:true})
  }
}
function selectTab(section,current){
  for(const tab of section.querySelectorAll('[role=tab]')){
    tab.tabIndex=tab===current?0:-1
    tab.setAttribute('aria-selected',String(tab===current))
  }
}
function pretty(value){return typeof value==='string'?value:JSON.stringify(value,null,2)}
function elapsed(ms){
  if(ms==null||!Number.isFinite(ms)||ms<0)return '未记录'
  if(ms<1000)return Math.round(ms)+' 毫秒'
  return (ms<60000?Number((ms/1000).toFixed(2))+' 秒':Math.floor(ms/60000)+' 分 '+Math.floor(ms%60000/1000)+' 秒')
}
function localTime(value,full=false){
  if(!value)return '未记录'
  const date=new Date(value)
  if(!Number.isFinite(+date))return '未记录'
  const hhmm=date.toLocaleTimeString('zh-CN',{hour12:false,hour:'2-digit',minute:'2-digit'})
  return full?date.toLocaleDateString('zh-CN')+' '+hhmm+':'+String(date.getSeconds()).padStart(2,'0')+'.'+String(date.getMilliseconds()).padStart(3,'0'):hhmm
}
function pair(key,value){
  const row=node('div',null,'pair')
  row.append(node('span',key),node('span',value??'未记录'))
  return row
}
// D-112 (#302). Read-only identifier row with one-click copy; never triggers model calls.
function copyablePair(key,value){
  const row=node('div',null,'pair pairCopy')
  const wrap=node('span',null,'pairValue')
  const code=node('code',value,'monoId')
  const copy=button('复制',()=>copyValue(value),'copyIdBtn')
  copy.prepend(symbol('copy'))
  copy.title='复制'+key
  copy.setAttribute('aria-label','复制'+key)
  wrap.append(code,copy)
  row.append(node('span',key),wrap)
  return row
}
const hlWords=text=>new Set(text.split(' '))
const hlCLike=hlWords('abstract as assert async await base bool boolean break byte case catch char class const continue decimal default defer delegate delete do double dynamic else enum event explicit export extends extern false final finally fixed float fn for foreach from func function get go goto if impl implements implicit import in init inout instanceof int interface internal is let lock long loop map match mod module move mut namespace nameof native new nil null object of operator out override package params private protected protocol public readonly record ref register required return sbyte sealed select self set short sizeof static string struct super switch synchronized template this throw throws trait transient true try type typedef typename typeof uint ulong undefined union unsafe unsigned use using val var virtual void volatile when where while with yield')
const hlHashLike=hlWords('and as assert async await begin break case class continue def del do done elif else elsif end ensure esac except export false False fi finally for from function global if import in is lambda let local module nil None nonlocal not or pass raise require rescue return self set source then true True try unless until when while with yield FROM RUN COPY WORKDIR ENV ARG CMD ENTRYPOINT EXPOSE')
const hlSql=hlWords('add all alter and any as asc begin between by case cascade check column commit constraint create cross database default delete desc distinct drop else end exists false for foreign from full grant group having if in index inner insert into is join key left like limit not null offset on or order outer primary references right rollback row select set table then to transaction true union unique update using values view when where with')
const hlLean=hlWords('abbrev axiom by calc class def deriving do else end example extends false for from fun have if import in inductive instance let macro match mut mutual namespace noncomputable notation open opaque partial private protected public return section show sorry structure suffices syntax then theorem true try unfold universe variable where while with at simp exact intro apply rfl cases induction rw omega decide module')
const hlCss=hlWords('important media supports container keyframes import layer from to and not only')
const hlBlock=/\/\*[\s\S]*?(?:\*\/|$)/,hlLine=/\/\/[^\n]*/,hlHash=/(?<![^\s;(){}])#[^\n]*/,hlDash=/--[^\n]*/
const hlDouble=/"(?:\\[\s\S]|[^"\\\n])*"?/,hlSingle=/'(?:\\[\s\S]|[^'\\\n])*'?/,hlBack=/`(?:\\[\s\S]|[^`\\])*`?/
const hlTriple=/"""[\s\S]*?(?:"""|$)|'''[\s\S]*?(?:'''|$)/
const hlFamilies={
  c:{comment:[hlBlock,hlLine],text:[/"""[\s\S]*?(?:"""|$)/,/@"(?:""|[^"])*"?/,hlDouble,hlSingle,hlBack],words:hlCLike},
  hash:{comment:[hlHash],text:[hlTriple,hlDouble,hlSingle],words:hlHashLike},
  data:{comment:[hlHash],text:[hlDouble,hlSingle],words:hlWords('true false null yes no on off'),key:/^[ \t-]*[\w.\-/]+(?=\s*[:=])/m},
  json:{comment:[hlBlock,hlLine],key:/"(?:\\.|[^"\\\n])*"(?=\s*:)/,text:[hlDouble],words:hlWords('true false null')},
  sql:{comment:[hlBlock,hlDash],text:[hlSingle,hlDouble],words:hlSql,fold:true},
  lean:{comment:[/\/-[\s\S]*?(?:-\/|$)/,hlDash],text:[hlDouble],words:hlLean},
  css:{comment:[hlBlock],text:[hlDouble,hlSingle],key:/(?:--)?[a-z-]+(?=\s*:)/,words:hlCss},
  markup:{comment:[/<!--[\s\S]*?(?:-->|$)/],key:/<\/?[A-Za-z][\w:.-]*|\/?>/,text:[hlDouble],words:new Set()}
}
const hlLang=new Map(Object.entries({
  c:'c h cc cpp cxx hpp hh cs java kt kts scala swift go rs js mjs cjs jsx ts mts cts tsx php dart groovy gradle proto m mm zig sol glsl vue svelte',
  hash:'py pyi rb sh bash zsh fish pl r jl ex exs mk cmake nix tcl ps1 dockerfile makefile justfile gemfile rakefile',
  data:'yaml yml toml ini cfg conf env properties editorconfig gitignore gitattributes lock',
  json:'json jsonc json5 webmanifest map',sql:'sql',lean:'lean',css:'css scss sass less',
  markup:'html htm xml svg xhtml csproj props targets plist resx xaml slnx config'
}).flatMap(([family,list])=>list.split(' ').map(x=>[x,family])))
const hlAlias={javascript:'js',typescript:'ts',csharp:'cs','c#':'cs','c++':'cpp',golang:'go',rust:'rs',python:'py',ruby:'rb',shell:'sh',console:'sh',kotlin:'kt'}
const hlReady=new Map()
const hlNum='\\b(?:0[xXbBoO][\\da-fA-F_]+|\\d[\\d_]*(?:\\.\\d+)?(?:[eE][+-]?\\d+)?)[a-zA-Z%]*\\b'
function highlightCode(target,text,lang){
  const key=String(lang||'').trim().toLowerCase()
  const family=hlLang.get(hlAlias[key]||key)||null
  if(!family||text.length>64000){target.textContent=text;return}
  const rule=hlFamilies[family]
  if(!hlReady.has(family)){
    const grp=list=>'('+list.map(r=>'(?:'+r.source+')').join('|')+')'
    hlReady.set(family,new RegExp([grp(rule.comment),grp(rule.key?[rule.key]:[/(?!)/]),grp(rule.text),
      '('+hlNum+')','([\\p{L}_$][\\p{L}\\p{N}_$]*)'].join('|'),'gmu'))
  }
  const pattern=hlReady.get(family),parts=[]
  let at=0
  const push=(kind,part)=>{
    if(!part)return
    const last=parts.at(-1)
    if(last&&last[0]===kind)last[1]+=part
    else parts.push([kind,part])
  }
  pattern.lastIndex=0
  for(const m of text.matchAll(pattern)){
    push(null,text.slice(at,m.index))
    const word=m[5]
    push(m[1]!=null?'comment':m[2]!=null?'name':m[3]!=null?'text':m[4]!=null?'number':
      rule.words.has(rule.fold?word.toLowerCase():word)?'word':null,m[0])
    at=m.index+m[0].length
  }
  push(null,text.slice(at))
  for(const [kind,part] of parts)target.append(kind?node('span',part,'code-'+kind):part)
}
function codeBlock(text,label='原文',wrap=true,lang=''){
  const box=node('section',null,'codebox'),bar=node('div',null,'row')
  const pre=node('pre')
  highlightCode(pre,text,lang)
  const toggle=button('自动换行',()=>{
    pre.classList.toggle('wrapLines')
    toggle.setAttribute('aria-pressed',String(pre.classList.contains('wrapLines')))
  },null,'wrap')
  toggle.setAttribute('aria-pressed',String(wrap))
  pre.classList.toggle('wrapLines',wrap);pre.tabIndex=0
  bar.append(node('small',label),toggle,button('复制'+label,()=>copyValue(text),null,'copy'))
  box.append(bar,pre)
  return box
}

// A deliberately small Markdown subset. No HTML, remote images or executable URLs.
// Large responses remain plain text to cap time and node count on the UI thread.
function markdown(source){
  if(source.length>48000)return node('pre',source,'prose')
  const box=node('div',null,'prose')
  const lines=source.replaceAll('\r','').split('\n')
  if(lines.length>900)return node('pre',source,'prose')
  const tick=String.fromCharCode(96),fence=tick.repeat(3)
  const refButton=(label,uri)=>{
    const btn=node('button',label,'refLink')
    btn.type='button'
    btn.dataset.refUri=uri
    btn.title='打开指针 '+uri
    btn.onclick=guard(async()=>{
      if(!window.Longe?.openReference)return
      // The main window names a missing or stopped application itself; saying it again here would only repeat it.
      const res=await window.Longe.openReference(uri)
      if(res?.code==='DETACHED_WINDOW')toast(res.message)
    })
    return btn
  }
  const inline=(target,text)=>{
    let start=0,n=0
    for(const m of text.matchAll(/\x60([^\x60\r\n]+)\x60|\*\*([^*\n]+)\*\*|~~([^~\n]+)~~|@\[([^\]\r\n]{1,200})\]\((longe:\/\/[a-z][a-z0-9-]{0,31}\/[A-Za-z0-9._:/-]+)\)|(longe:\/\/app\/ai\.longe\.(?:jineng|skills)(?![A-Za-z0-9._:/-])|longe:\/\/(?:dengxia|note)\/[A-Za-z0-9._:/-]*[A-Za-z0-9_])/g)){
      if(++n>90)break
      target.append(text.slice(start,m.index))
      if(m[1])target.append(node('code',m[1]))
      else if(m[2])target.append(node('strong',m[2]))
      else if(m[3])target.append(node('s',m[3]))
      else if(m[4]&&m[5])target.append(refButton(m[4],m[5]))
      else if(m[6])target.append(refButton(m[6],m[6]))
      start=m.index+m[0].length
    }
    target.append(text.slice(start))
    return target
  }
  const columns=line=>line.trim().replace(/^\||\|$/g,'').split('|').map(v=>v.trim())
  let list,paragraph
  for(let i=0;i<lines.length;i++){
    const line=lines[i]
    if(!line.trim()){list=paragraph=null;continue}
    if(line.startsWith(fence)){
      const block=[]
      while(++i<lines.length&&!lines[i].startsWith(fence))block.push(lines[i])
      const lang=line.slice(3).trim().split(/\s+/)[0].slice(0,24)
      box.append(codeBlock(block.join('\n'),lang||'代码',false,lang))
    }else if(line.includes('|')&&lines[i+1]?.includes('|')&&columns(lines[i+1]).every(c=>/^:?-{3,}:?$/.test(c))){
      const frame=node('div',null,'tableFrame'),table=node('table')
      const add=(txt,kind)=>{
        const tr=node('tr')
        for(const value of columns(txt).slice(0,32))tr.append(inline(node(kind),value))
        table.append(tr)
      }
      add(line,'th');i++
      while(lines[i+1]?.includes('|'))add(lines[++i],'td')
      frame.append(table);frame.tabIndex=0;box.append(frame)
    }else if(/^#{1,5}\s/.test(line)){
      box.append(inline(node('h'+Math.min(5,line.indexOf(' ')+1)),line.slice(line.indexOf(' ')+1)))
    }else if(/^(\s*[-+*]|\s*\d+\.)\s/.test(line)){
      const tag=/^\s*\d/.test(line)?'ol':'ul'
      if(list?.localName!==tag){list=node(tag);box.append(list)}
      list.append(inline(node('li'),line.replace(/^\s*(?:[-+*]|\d+\.)\s+/,'')))
      paragraph=null;continue
    }else if(line.startsWith('> '))box.append(inline(node('blockquote'),line.slice(2)))
    else{
      if(!paragraph){paragraph=node('p');box.append(paragraph)}
      else paragraph.append(node('br'))
      inline(paragraph,line);list=null;continue
    }
    list=paragraph=null
  }
  return box
}
