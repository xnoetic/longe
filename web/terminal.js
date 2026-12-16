// S-45 to S-49, R-23. The user's own terminals. This document belongs to the Host: no application
// frame can reach the panel, its stream or the window credential, and none of its text goes to a
// conversation. A program's output is only drawn. It cannot copy, open a page or change a setting.
import { backdropClose } from './controls.js'
const messages={
  NO_FOLDER:'请先选择终端所在的文件夹。',NO_SHELL:'没有找到可用的 shell。',
  TERMINAL_LIMIT:'终端数量已达上限，请先关闭不用的标签。已退出的也计入数量。',
  TERMINAL_FAILED:'终端没能启动，请稍后重试。',TERMINAL_GONE:'这个终端已经关闭。',
  TERMINAL_ENDED:'这个 shell 已经退出。',TERMINAL_READONLY:'另一个窗口正在使用这个终端。',
  TERMINAL_WINDOW:'连接刚刚中断，请重试。',INPUT_FULL:'命令还没有读取之前的输入，这次键入没有送达。',
  OFFLINE:'与宿主失去连接，刚才的键入可能没有送达。',UNAUTHORIZED:'连接已结束，请从桌面重新打开。',
  STALE:'目的地已改变，请重新核对。',NO_ROUTE:'这个模型不能用于终端补全。',NO_CREDENTIAL:'请先为这个提供方保存密钥。',
  UNAVAILABLE:'此设备暂不支持系统选择器，可以直接填写路径。',BAD_PATH:'请选择普通文件夹。'
}
const issues={
  REVOKED:'提供方、凭据或工作台已改变，模型补全已关闭。请重新确认。',TIMEOUT:'上次请求超时。',
  AUTH:'凭据验证失败。',FORBIDDEN:'账户无权使用此服务或模型。',RATE_LIMIT:'服务限流。',SERVER:'模型服务暂不可用。',
  TRANSPORT:'无法连接到服务。',TRUNCATED:'回复过长，已丢弃。',MODEL:'没有找到这个模型。'
}
const explain=code=>messages[code]||issues[code]||'这次操作未能确认，请重试。'
const palettes={
  light:{black:'#2b2b28',red:'#a8321f',green:'#2d6b45',yellow:'#7a5410',blue:'#2f5f9e',magenta:'#84438b',cyan:'#1f6b74',
    white:'#6a6a63',brightBlack:'#85867e',brightRed:'#c2452f',brightGreen:'#37804f',brightYellow:'#8f6515',
    brightBlue:'#3c72b8',brightMagenta:'#9a539f',brightCyan:'#2a7f89',brightWhite:'#3d3d39',selectionBackground:'#e6c9bd'},
  dark:{black:'#3a3936',red:'#f08a77',green:'#8fce9f',yellow:'#e2b56c',blue:'#8db4ea',magenta:'#cf9ad6',cyan:'#86c9d1',
    white:'#dedbd4',brightBlack:'#8f8c86',brightRed:'#ffa493',brightGreen:'#a9e2b7',brightYellow:'#f2cb8b',
    brightBlue:'#abc9f5',brightMagenta:'#e0b4e5',brightCyan:'#a4dde4',brightWhite:'#f7f4ee',selectionBackground:'#5c4038'}
}
const limits={cols:500,rows:200}
const mac=/Mac/.test(navigator.platform)
const base64=bytes=>{
  let text=''
  for(let i=0;i<bytes.length;i+=8192)text+=String.fromCharCode(...bytes.subarray(i,i+8192))
  return btoa(text)
}
const bytesOf=text=>Uint8Array.from(atob(text),c=>c.charCodeAt(0))
const folderName=path=>path==='/'?'/':path.split('/').filter(Boolean).at(-1)

export function createTerminals({api,stream,project,pick,node,button,icon,namedIcon}) {
  const el=id=>document.getElementById(id)
  const layout=el('layout'),dock=el('terminalDock'),area=el('terminalArea'),toggle=el('openTerminal')
  const head=node('header',null,'terminalHead'),tabs=node('div',null,'terminalTabs')
  tabs.setAttribute('role','group')
  tabs.setAttribute('aria-label','终端标签')
  const add=namedIcon('plus','新建终端',()=>open())
  const choose=namedIcon('more','选择文件夹和 shell',()=>showStart())
  const assistButton=button('自动补全',()=>{},'assistButton')
  assistButton.setAttribute('popovertarget','terminalAssist')
  const hide=namedIcon('below','收起终端',()=>show(false))
  const badge=node('div',null,'modelBadge'),badgeText=node('span')
  badge.setAttribute('role','status')
  badge.append(badgeText,button('关闭',()=>model({action:'disable'})))
  const status=node('div',null,'terminalStatus')
  status.setAttribute('role','status')
  const screens=node('div',null,'terminalScreens'),start=node('form',null,'terminalStart')
  const grip=node('div',null,'terminalGrip')
  grip.tabIndex=0
  grip.setAttribute('role','separator')
  grip.setAttribute('aria-orientation','horizontal')
  grip.setAttribute('aria-label','终端高度')
  head.append(tabs,add,choose,assistButton,hide)
  // Inside the panel, so that it takes the panel's colours.
  const panel=node('div')
  panel.id='terminalAssist'
  panel.popover='auto'
  panel.setAttribute('role','dialog')
  panel.setAttribute('aria-label','自动补全')
  dock.append(grip,head,badge,status,screens,start,panel)

  const views=new Map()
  let client,selected,visible=false,starting=false,ended=false,available=false,following=false,told=false,info,assist,notice=''
  let dark=false,height=0,libraries,retry=0,restored=false,checking=false,again=false
  try { height=Number(localStorage.getItem('longe:terminal-height'))||0 } catch { /* Window only. */ }

  const say=text=>{notice=text||'';render()}
  const fail=e=>say(explain(e.code))
  // xterm is only fetched with the first terminal. Both files ship with the Host.
  const load=()=>libraries??=(async()=>{
    if(!document.querySelector('link[href="/vendor/xterm/xterm.css"]')){
      const sheet=document.createElement('link')
      sheet.rel='stylesheet'
      sheet.href='/vendor/xterm/xterm.css'
      await new Promise(done=>{sheet.onload=sheet.onerror=done;document.head.append(sheet)})
    }
    const [{Terminal},{FitAddon}]=await Promise.all([import('/vendor/xterm/xterm.mjs'),import('/vendor/xterm/addon-fit.mjs')])
    return {Terminal,FitAddon}
  })()

  function theme() {
    const style=getComputedStyle(dock)
    return {...palettes[dark?'dark':'light'],background:style.backgroundColor,foreground:style.color,
      cursor:style.color,cursorAccent:style.backgroundColor}
  }

  // One stream carries every terminal, so many tabs never use up the browser's connections.
  async function follow() {
    if(following||ended)return
    following=true
    const {Terminal,FitAddon}=await load()
    while(!ended){
      try {
        const response=await stream('terminal/follow')
        if(response.status===401){ended=true;break}
        if(!response.ok)throw Error()
        const reader=response.body.pipeThrough(new TextDecoderStream()).getReader()
        let rest=''
        for(;;){
          const {done,value}=await reader.read()
          if(done)break
          const lines=(rest+value).split('\n')
          rest=lines.pop()
          // Waiting for the screen here slows the stream. The Host then skips to the latest output.
          for(const line of lines)await accept(JSON.parse(line),Terminal,FitAddon)
        }
      } catch { /* The same as a closed stream. Nothing typed is ever sent twice. */ }
      client=undefined
      render()
      if(!ended)await new Promise(done=>setTimeout(done,Math.min(5000,400*2**retry++)))
    }
    render()
  }

  async function accept(frame,Terminal,FitAddon) {
    if(frame.kind==='hello'){
      client=frame.client
      retry=0
      told=false
      for(const view of views.values())view.queue=[]
    } else if(frame.kind==='state'){
      assist=frame.assist
      const live=new Set(frame.terminals.map(t=>t.id))
      const before=views.size
      for(const [id,view] of views)if(!live.has(id)){
        view.term.dispose()
        view.box.remove()
        views.delete(id)
      }
      for(const info of frame.terminals){
        if(!views.has(info.id))create(info,Terminal,FitAddon)
        const view=views.get(info.id)
        view.info=info
        view.term.options.disableStdin=info.control!==client
      }
      if(!views.has(selected))select([...views.keys()].at(-1),false)
      told=true
      // The last tab takes the panel with it.
      if(before&&!views.size&&visible&&!starting)show(false,false)
      settle()
      render()
    } else if(frame.kind==='data'){
      const view=views.get(frame.id)
      if(!view)return
      if(frame.reset){
        view.term.reset()
        view.term.resize(frame.cols,frame.rows)
        view.replaying=frame.replay
      }
      view.waiting+=1
      const written=new Promise(done=>view.term.write(bytesOf(frame.data),()=>{
        view.waiting-=1
        if(frame.reset){
          view.replaying=false
          fit(view)
        }
        done()
      }))
      if(view.waiting>16)await written
    }
  }

  function create(info,Terminal,FitAddon) {
    const term=new Terminal({fontFamily:'ui-monospace,SFMono-Regular,Menlo,"DejaVu Sans Mono",Consolas,monospace',
      fontSize:13,cursorBlink:!matchMedia('(prefers-reduced-motion: reduce)').matches,scrollback:5000,
      minimumContrastRatio:4.5,cols:info.cols,rows:info.rows,theme:theme(),
      // A link printed by a program never opens anything.
      linkHandler:{activate(){}}})
    const addon=new FitAddon(),box=node('div',null,'terminalScreen')
    term.loadAddon(addon)
    box.hidden=true
    screens.append(box)
    const view={id:info.id,info,term,addon,box,queue:[],waiting:0,replaying:false,command:null,code:null}
    views.set(info.id,view)
    term.open(box)
    term.textarea.setAttribute('aria-label','终端 '+label(view)+'，按 Control 加反引号离开')
    const send=bytes=>{ if(!view.replaying&&view.info.control===client)type(view,bytes) }
    term.onData(text=>send(new TextEncoder().encode(text)))
    term.onBinary(text=>send(Uint8Array.from(text,c=>c.charCodeAt(0))))
    // OSC 133 from the prompt scripts: what the last command returned. Display only.
    term.parser.registerOscHandler(133,data=>{
      const [mark,code]=data.split(';')
      if(mark==='C'){view.command='running';view.code=null}
      if(mark==='D'){view.command=null;view.code=Number(code)||0}
      if(mark==='C'||mark==='D')render()
      return true
    })
    term.attachCustomKeyEventHandler(event=>{
      if(isToggle(event))return false
      if(!mac&&event.ctrlKey&&event.shiftKey&&!event.altKey&&event.code==='KeyC'){
        if(event.type==='keydown'&&term.hasSelection()){
          event.preventDefault()
          navigator.clipboard.writeText(term.getSelection()).catch(()=>{})
        }
        return false
      }
      // The browser turns this into an ordinary paste event.
      return !(!mac&&event.ctrlKey&&event.shiftKey&&event.code==='KeyV')
    })
  }

  // One request at a time keeps the keys in order. Keys typed meanwhile travel together.
  async function type(view,bytes) {
    for(let i=0;i<bytes.length;i+=32768)view.queue.push(bytes.subarray(i,i+32768))
    if(view.sending)return
    view.sending=true
    try {
      while(view.queue.length&&client){
        let size=0,count=0
        while(count<view.queue.length&&size+view.queue[count].length<=32768)size+=view.queue[count++].length
        const data=new Uint8Array(size)
        let at=0
        for(const part of view.queue.splice(0,count)){data.set(part,at);at+=part.length}
        await api('terminal/input',{client,id:view.id,data:base64(data)})
        if(notice)say('')
      }
    } catch(e){
      // Unknown delivery. Repeating it could run a command twice.
      view.queue=[]
      fail(e)
    } finally { view.sending=false }
  }

  function fit(view) {
    if(!view||view.box.hidden||!view.box.clientWidth||!view.box.clientHeight||view.replaying)return
    const {info,term}=view
    if(info.control!==client||info.state!=='running'){
      if(term.cols!==info.cols||term.rows!==info.rows)term.resize(info.cols,info.rows)
      return
    }
    const size=view.addon.proposeDimensions()
    if(!size||!size.cols||!size.rows)return
    const cols=Math.max(2,Math.min(size.cols,limits.cols)),rows=Math.max(1,Math.min(size.rows,limits.rows))
    if(term.cols!==cols||term.rows!==rows)term.resize(cols,rows)
    if(info.cols===cols&&info.rows===rows)return
    clearTimeout(view.resizing)
    view.resizing=setTimeout(()=>{
      if(view.info.control===client&&client)
        api('terminal/resize',{client,id:view.id,cols,rows}).catch(()=>{})
    },60)
  }

  // A terminal nobody types into goes to the window that is looking at it.
  function settle() {
    const view=views.get(selected)
    if(!view)return
    fit(view)
    if(visible&&client&&!document.hidden&&view.info.state==='running'&&!view.info.control)claim(view,false)
  }
  const claim=(view,force)=>api('terminal/claim',{client,id:view.id,force}).catch(fail)

  function select(id,focus=true) {
    selected=id
    if(id)starting=false
    for(const view of views.values())view.box.hidden=view.id!==id
    render()
    settle()
    if(focus&&id)views.get(id).term.focus()
  }

  const isToggle=event=>event.ctrlKey&&!event.metaKey&&!event.altKey&&event.code==='Backquote'
  document.addEventListener('keydown',event=>{
    if(!isToggle(event)||!available||document.querySelector('dialog[open]'))return
    event.preventDefault()
    show(!visible)
  })

  const openKey='longe:terminal-open'
  function keepOpen(value) {
    try { value?sessionStorage.setItem(openKey,'1'):sessionStorage.removeItem(openKey) } catch { /* Window only. */ }
  }
  async function show(value,focus=true,restore=false) {
    keepOpen(value)
    if(!value){
      visible=starting=false
      place()
      render()
      if(focus)toggle.focus({preventScroll:true})
      return
    }
    visible=true
    notice=''
    place()
    render()
    try {
      await ready()
      if(views.size)select(selected||[...views.keys()][0],focus)
      else if(restore)show(false,false)
      else await open()
    } catch(e){fail(e)}
  }

  async function ready() {
    info=await api('terminal')
    assist=info.assist
    // R-23. A consent given before a restart. The Host answers once per run; it stays visible here.
    const current=project()
    if(current)await api('terminal/model',{action:'resume',key:current.key,generation:current.generation,token:current.token})
      .then(value=>{assist=value}).catch(()=>{})
    follow()
    for(let i=0;!told&&i<100&&!ended;i++)await new Promise(done=>setTimeout(done,50))
    if(!client)throw {code:'OFFLINE'}
  }

  const guess=()=>({cols:Math.max(20,Math.min(limits.cols,Math.floor((dock.clientWidth-24)/7.83))),
    rows:Math.max(4,Math.min(limits.rows,Math.floor((dock.clientHeight-64)/17)))})
  async function open(options={}) {
    notice=''
    const current=options.folder?null:project()
    if(!options.folder&&!current?.session)return showStart(true)
    add.disabled=true
    try {
      if(!client)await ready()
      const view=await api('terminal/open',{client,shell:options.shell||null,folder:options.folder||null,
        project:options.folder?null:current,...guess()})
      starting=false
      // The stream may already have announced it.
      for(let i=0;!views.has(view.id)&&i<100;i++)await new Promise(done=>setTimeout(done,20))
      if(views.has(view.id))select(view.id)
    } catch(e){
      if(['NO_FOLDER','DENIED'].includes(e.code)&&!options.folder)showStart(true)
      else fail(e)
    } finally { add.disabled=false }
  }

  // With a known project only the shell needs choosing. An unknown folder is always asked for.
  function showStart(unknown=false) {
    starting=true
    const here=!unknown&&!!project()?.session
    const shells=info?.shells||[]
    const folder=node('input'),shell=node('select')
    folder.setAttribute('aria-label','文件夹')
    folder.placeholder=here?'留空则用当前项目的文件夹':'填写完整路径'
    folder.spellcheck=false
    folder.autocomplete='off'
    shell.setAttribute('aria-label','shell')
    for(const item of shells)shell.add(new Option(item.name+'　'+item.path,item.path))
    if(shells.some(s=>s.path===info.shell))shell.value=info.shell
    const line=node('div',null,'terminalFolder')
    const native=button('选择文件夹',async()=>{
      try { const {root}=await pick();if(root)folder.value=root }
      catch(e){fail(e)}
    },'secondary')
    const home=button('个人文件夹',()=>{folder.value=info?.home||''},'secondary')
    line.append(folder,native,home)
    const submit=node('button','打开终端','primary')
    submit.type='submit'
    start.replaceChildren(node('h3',here?'选择 shell 和文件夹':'在哪个文件夹打开终端？'),
      node('p',(here?'':'Longe 还不知道当前项目在哪里，或者这里没有选项目。')+'终端以你自己的系统权限运行，Agent 看不到它。'),
      line,shell,submit)
    start.onsubmit=event=>{
      event.preventDefault()
      const value=folder.value.trim()
      if(here&&!value)return open({shell:shell.value})
      if(!value.startsWith('/')){folder.focus();return say(messages.NO_FOLDER)}
      open({folder:value,shell:shell.value})
    }
    for(const view of views.values())view.box.hidden=true
    render()
    ;(here?shell:folder).focus({preventScroll:true})
  }

  async function close(view) {
    const order=[...views.keys()],next=order[order.indexOf(view.id)+1]||order[order.indexOf(view.id)-1]
    try { await api('terminal/close',{id:view.id}) }
    catch(e){ if(e.code!=='TERMINAL_GONE')return fail(e) }
    if(selected===view.id&&views.has(next))select(next)
  }

  function label(view) {
    const name=folderName(view.info.folder)+' · '+view.info.shell
    const same=[...views.values()].filter(v=>folderName(v.info.folder)+' · '+v.info.shell===name)
    return same.length>1?name+' '+(same.indexOf(view)+1):name
  }

  let drawn=''
  function render() {
    toggle.hidden=!available&&!visible
    toggle.setAttribute('aria-expanded',String(visible))
    dock.hidden=!visible
    const view=starting?null:views.get(selected)
    start.hidden=!starting
    screens.hidden=starting
    // Keep focus and hover on a tab while output arrives.
    const rows=[...views.values()].map(v=>[v.id,label(v),v.info.folder,v.info.state,v.info.exitCode,v.command,v===view])
    if(JSON.stringify(rows)!==drawn){
      drawn=JSON.stringify(rows)
      const held=tabs.contains(document.activeElement)&&document.activeElement.dataset.key
      tabs.replaceChildren(...[...views.values()].map(v=>{
        const tab=node('div',null,'terminalTab'),name=label(v),gone=v.info.state!=='running'
        const b=button(name,()=>select(v.id))
        b.dataset.key='tab-'+v.id
        b.title=v.info.folder
        if(v===view){tab.classList.add('selected');b.setAttribute('aria-current','true')}
        if(gone)b.append(node('span','已退出 '+(v.info.exitCode??'—'),'tabState'))
        else if(v.command&&v!==view)b.append(node('span','运行中','tabState'))
        const x=namedIcon('close','关闭'+name,()=>close(v))
        x.dataset.key='close-'+v.id
        tab.append(b,x)
        return tab
      }))
      if(held)[...tabs.querySelectorAll('button')].find(b=>b.dataset.key===held)?.focus({preventScroll:true})
      tabs.querySelector('.selected')?.scrollIntoView({block:'nearest',inline:'nearest'})
    }
    const on=!!assist?.label
    badge.hidden=!on
    badgeText.textContent=on?'模型补全发往 '+assist.destination:''
    badgeText.title=badgeText.textContent
    const parts=[]
    if(ended)parts.push(node('span',messages.UNAUTHORIZED))
    else if(visible&&following&&!client)parts.push(node('span','连接中断，正在重连。屏幕是断开前的内容。'))
    else if(view?.info.state==='exited'){
      parts.push(node('span','shell 已退出，退出码 '+(view.info.exitCode??'未知')+'。'),button('新建终端',()=>open(),'secondary'))
    } else if(view&&view.info.control&&view.info.control!==client)
      parts.push(node('span','另一个窗口正在使用，这里只能看。'),button('接管输入',()=>claim(view,true),'secondary'))
    else if(view?.code)parts.push(node('span','上一条命令退出码 '+view.code))
    if(notice)parts.push(node('span',notice,'terminalProblem'))
    const text=parts.map(p=>p.textContent).join('|')
    if(status.dataset.text!==text){
      status.dataset.text=text
      status.replaceChildren(...parts)
      queueMicrotask(()=>fit(views.get(selected)))
    }
    status.hidden=!parts.length
    renderAssist()
  }

  // S-47, S-48. Local sources are switches. The model has a separate, deliberate step.
  function row(text,hint,checked,change) {
    const line=node('label',null,'assistRow'),box=node('input'),words=node('span')
    box.type='checkbox'
    box.checked=checked
    box.onchange=()=>change(box.checked)
    words.append(node('b',text),node('small',hint))
    line.append(box,words)
    return line
  }
  let assistDrawn=''
  function renderAssist() {
    if(!assist||assistDrawn===JSON.stringify(assist))return
    assistDrawn=JSON.stringify(assist)
    const save=next=>api('terminal/sources',{history:assist.history,completion:assist.completion,...next})
      .then(value=>{assist=value;render()}).catch(fail)
    const remote=node('div',null,'assistModel'),on=!!assist.label
    remote.append(node('b','模型补全'),
      node('small',on?'已开启。发往 '+assist.destination:'已关闭。本机没有建议时，把正在输入的这一行发给你选的模型。'))
    if(assist.issue)remote.append(node('small',issues[assist.issue]||'上次请求没有结果。','assistIssue'))
    remote.append(on?button('关闭模型补全',()=>model({action:'disable'}),'secondary'):
      button('开启…',()=>{panel.hidePopover();return consent()},'secondary'))
    panel.replaceChildren(node('h2','自动补全'),
      row('历史','以前运行过的命令',assist.history,value=>save({history:value})),
      row('命令与路径','本机的命令、参数和文件名',assist.completion,value=>save({completion:value})),remote,
      node('p','→ 接受整条，'+(mac?'Option+→':'Ctrl+→')+' 接受一个词。灰字只在 zsh 里出现，bash 和 fish 用 Ctrl+G 取一次模型补全。改动从下一个提示符起生效。'))
  }
  const model=body=>api('terminal/model',body).then(value=>{
    if(value.history!==undefined){assist=value;render()}
    return value
  }).catch(e=>{fail(e);throw e})

  // A stopped workbench or an edited provider ends the consent. One question at a time, and the
  // newest Host state always gets its own.
  async function recheck() {
    again=true
    if(checking)return
    checking=true
    while(again&&!ended&&assist?.label){
      again=false
      await model({action:'check'}).catch(()=>{})
    }
    checking=false
  }

  // R-10. Choosing a model shows where the line would go. Only a real click on this page agrees.
  async function consent() {
    const current=project()
    if(!current)return say('请先打开 Agent 工作台。')
    const lease={key:current.key,generation:current.generation,token:current.token}
    let offer
    try { offer=await model({action:'offer',...lease}) } catch { return }
    const sheet=node('dialog',null,'ownerSheet'),body=node('div',null,'ownerBody'),foot=node('div',null,'ownerActions')
    const title=node('h2','开启模型补全'),bar=node('div',null,'ownerRow ownerBar'),problem=node('p',null,'ownerProblem')
    title.id='suggestHeading'
    sheet.setAttribute('aria-labelledby',title.id)
    problem.hidden=true
    problem.setAttribute('role','alert')
    const leave=()=>{sheet.close();sheet.remove();views.get(selected)?.term.focus()}
    const cancel=button('取消',leave,'secondary')
    bar.append(title)
    foot.append(cancel)
    sheet.oncancel=event=>{event.preventDefault();leave()}
    backdropClose(sheet,leave)
    if(!offer.models.length)
      body.append(node('p','还没有可用的模型。请先在会话的「模型」里添加提供方并保存密钥。'))
    else {
      const box=node('label','用于补全的模型','ownerField'),picker=node('select',null,'suggestModel')
      picker.setAttribute('aria-label','用于补全的模型')
      for(const item of offer.models)picker.add(new Option(item.label+(item.key==='missing'?'（未保存密钥）':''),item.id))
      if(offer.models.some(m=>m.id===offer.default))picker.value=offer.default
      box.append(picker)
      const where=node('div',null,'ownerItem'),address=node('strong')
      where.append(node('span','发往'),address)
      const chosen=()=>offer.models.find(m=>m.id===picker.value)
      const show=()=>{address.textContent=chosen().destination}
      picker.onchange=show
      show()
      const agree=button('确认开启',()=>{},'primary')
      agree.onclick=async event=>{
        if(!event.isTrusted)return
        agree.disabled=true
        try {
          const value=await api('terminal/model',{action:'enable',...lease,model:chosen().id,destination:chosen().destination})
          assist=value
          render()
          leave()
        } catch(e){
          problem.textContent=explain(e.code)
          problem.hidden=false
          agree.disabled=false
        }
      }
      body.append(box,where,
        node('p','历史、命令和路径都没有建议时，你停下键入，正在输入的这一行就会发送。发送后无法收回。'),
        node('p','这一行里如果写着密码或密钥，也会一起发送。终端的输出、目录和历史不发送，命令要求输入密码时不发送。'),
        node('p','对所有终端标签生效，与会话的模型授权无关。确认后一直开启，重启 Longe 也不变。你关闭它，或者提供方、密钥、工作台有改动时才停止。'))
      foot.append(agree)
    }
    sheet.append(bar,body,problem,foot)
    document.body.append(sheet)
    sheet.showModal()
    cancel.focus()
  }

  // The panel shares the main column. Its height is this window's preference and never hides the page.
  let drag
  const range=()=>{
    const room=area.clientHeight
    return {min:Math.min(150,room*.5),max:Math.max(150,room-130),room}
  }
  function place() {
    const {min,max,room}=range(),open=visible&&!layout.classList.contains('focus')&&room>0
    const size=Math.round(Math.max(min,Math.min(max,height||Math.max(220,room*.44))))
    layout.classList.toggle('hasDock',open)
    layout.style.setProperty('--dock',open?size+'px':'0px')
    grip.setAttribute('aria-valuemin',Math.round(min))
    grip.setAttribute('aria-valuemax',Math.round(max))
    grip.setAttribute('aria-valuenow',size)
    return size
  }
  function resize(next) {
    const {min,max}=range()
    height=Math.round(Math.max(min,Math.min(max,next)))
    place()
  }
  const keep=()=>{try{localStorage.setItem('longe:terminal-height',String(height))}catch{/* Window only. */}}
  grip.onpointerdown=event=>{
    if(event.button!==0)return
    grip.setPointerCapture(event.pointerId)
    drag={y:event.clientY,size:place()}
    layout.classList.add('resizing')
    event.preventDefault()
  }
  grip.onpointermove=event=>{ if(drag)resize(drag.size+drag.y-event.clientY) }
  grip.onpointerup=grip.onpointercancel=grip.onlostpointercapture=()=>{
    if(!drag)return
    drag=undefined
    layout.classList.remove('resizing')
    keep()
  }
  grip.onkeydown=event=>{
    const step={ArrowUp:24,ArrowDown:-24}[event.key]
    if(!step)return
    event.preventDefault()
    resize(place()+step)
    keep()
  }
  grip.ondblclick=()=>{height=0;place();keep()}
  new ResizeObserver(()=>place()).observe(area)
  new ResizeObserver(()=>fit(views.get(selected))).observe(screens)
  new MutationObserver(()=>place()).observe(layout,{attributes:true,attributeFilter:['class']})
  document.addEventListener('visibilitychange',settle)
  addEventListener('focus',settle)
  toggle.onclick=()=>show(!visible)

  return {
    // Called with every Host state. A panel that was open before a reload opens again.
    sync({usable,connected,isDark,stopped}) {
      available=usable
      if(stopped)ended=true
      // A reload keeps the shells. Show them again, but never start a new one by itself.
      if(usable&&!restored){
        restored=true
        let open
        try { open=sessionStorage.getItem(openKey) } catch { /* Window only. */ }
        if(open)show(true,false,true)
      }
      if(dark!==isDark){
        dark=isDark
        requestAnimationFrame(()=>{for(const view of views.values())view.term.options.theme=theme()})
      }
      render()
      if(connected)recheck()
    },
    get open() { return visible }
  }
}
