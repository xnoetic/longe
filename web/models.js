// D-35, D-66, T-32, T-41. Where models come from, and which one this conversation uses. The layout of the
// centre (a rail of sources beside one open source, automatic routing on top) and of the picker
// follows Cindy (makecindy/cindy 8dee20a, Apache-2.0). Trusted Host document only: the sandbox can
// ask for either view and say where its button is, never what they contain or what is chosen.
import { backdropClose, closePopup, commandMenu, confirmSheet, entry, icon, iconButton, node, picker, searchBox, sheet, sortable, switcher, toggle } from './controls.js'

const efforts={off:'关闭',minimal:'极低',low:'低',medium:'中',high:'高',xhigh:'极高',max:'最高'}
const allEfforts=Object.keys(efforts)
export const effortName=e=>efforts[e]||e
const protocols={'openai-completions':'OpenAI Chat Completions','anthropic-messages':'Anthropic Messages'}
const egressTrustLevels={
  'external-byok':'外部公开（仅带公开记忆）',
  'standard-cloud':'企业/私有云（公开及内部）',
  'internal-only':'本机/内网专有（含高敏）'
}
const egressTrustShort={
  'external-byok':'外部公开',
  'standard-cloud':'企业/私有云',
  'internal-only':'本机/内网'
}
const strategies={
  auto:['自动','综合优先级、正在运行的任务和近期出错情况挑选，条件相近时沿用这段会话上次的来源。'],
  order:['按顺序用','总是先用排在最前面的，用不了才换下一个，恢复后换回来。'],
  rotate:['轮流','每段新会话换下一个来源。'],
  drain:['用不了再换','一直用上一次的来源，用不了才换下一个，恢复后也不换回去。'],
  weighted:['按比例分配','新会话按各来源的权重分配。']
}
const tiers={primary:'主力',secondary:'备用',fallback:'兜底'}
const blocks={off:'已在这条路由里关闭',unavailable:'提供方里没有这个模型',suspended:'提供方已停用',disabled:'模型已停用',noKey:'还没有保存密钥',
  limited:'服务限流，稍后恢复',quota:'额度已用尽，暂不可用',unreachable:'连不上这个地址，稍后再试',refused:'密钥或权限被拒绝',notFound:'服务找不到这个模型',unstable:'刚出过错，稍后再试',
  capacity:'放不下这段会话'}
const reasons={...blocks,order:'排在最前面的可用来源',rotate:'这次轮到它',only:'现在只有它能用',drain:'接着用它',
  drainNext:'上一个来源用不了，换到它',weighted:'按比例这次分到它',balance:'综合优先级、负载和近期情况选择',
  lessBusy:'其他来源正在运行任务，先用空闲的它',kept:'沿用这段会话的来源',secondaryFallback:'主力来源都不可用，改用备用',
  tierFallback:'主力和备用都不可用，改用兜底',standby:'这次没轮到',secondaryReserve:'备用，主力可用时不用',tierReserve:'兜底，前面的都不可用时再用'}
const days=['日','一','二','三','四','五','六']
const size=n=>n>=1e6?(Math.round(n/1e5)/10)+'M':n>=1000?Math.round(n/1000)+'K':String(n)
const clock=n=>String(Math.floor(n/60)).padStart(2,'0')+':'+String(n%60).padStart(2,'0')
function formatUntil(iso){
  if(!iso)return ''
  const d=new Date(iso)
  if(Number.isNaN(d.getTime()))return ''
  const now=new Date()
  const sameDay=d.getFullYear()===now.getFullYear()&&d.getMonth()===now.getMonth()&&d.getDate()===now.getDate()
  const hm=d.toLocaleTimeString('zh-CN',{hour:'2-digit',minute:'2-digit',hour12:false})
  return sameDay?hm:(d.getMonth()+1)+'月'+d.getDate()+'日 '+hm
}
function blockText(block,until){
  if(block==='quota'){
    const at=formatUntil(until)
    return at?'到 '+at+' 前不可用（额度已用尽）':'额度已用尽，暂不可用'
  }
  return blocks[block]||block
}
function blockSuffix(block,until){
  if(block==='disabled'||block==='suspended')return '（已停用）'
  if(block==='noKey')return '（待填密钥）'
  if(block==='quota'){
    const at=formatUntil(until)
    return at?'（到 '+at+' 前不可用）':'（额度已用尽）'
  }
  return block?'（不可用）':''
}
const host=url=>{try{const u=new URL(url);return u.host}catch{return url}}
const newId=()=>[...crypto.getRandomValues(new Uint8Array(6))].map(n=>n.toString(16).padStart(2,'0')).join('')

function glyphIndex(seed){
  let h=0
  for(const ch of String(seed||''))h=(h*31+ch.codePointAt(0))>>>0
  return h%6
}
function avatar(name,cls='',seed=''){
  const e=node('span',[...name.trim()][0]?.toLocaleUpperCase()||'?','mcAvatar '+cls)
  e.dataset.glyph=String(glyphIndex(seed||name))
  e.setAttribute('aria-hidden','true')
  return e
}
function routeAvatar(cls='',glyph='route'){
  const e=node('span',null,'mcAvatar mcRouteMark '+cls)
  e.setAttribute('aria-hidden','true')
  e.append(icon(glyph))
  return e
}
function textButton(label,action,cls='secondary',glyph){
  const b=node('button',null,cls)
  b.type='button'
  if(glyph)b.append(icon(glyph))
  b.append(label)
  b.onclick=e=>{if(e.isTrusted)action(b)}
  return b
}
function field(label,control,hint){
  const box=node('div',null,'mcField')
  box.append(node('span',label),control)
  if(hint)box.append(node('small',hint))
  return box
}
function row(title,hint,...controls){
  const box=node('div',null,'mcRow'),text=node('div',null,'mcRowText')
  text.append(node('span',title))
  if(hint)text.append(node('small',hint))
  box.append(text,...controls)
  return box
}
const searchable=m=>[m.name,m.model,m.modelName,m.modelId,m.providerLabel].filter(Boolean).join(' ').toLocaleLowerCase()

/** The configuration centre. It never changes the model of a conversation.
 *  When `container` is given, mounts inline inside the full-screen Settings page; otherwise opens a modal dialog. */
function buildCentre({call,explain,register,focus=null,container=null,onChanged=null,onClose=null}){
  let resolvePromise
  const promise=new Promise(r=>{resolvePromise=r})
  const embedded=!!container
  // Explicit centre lifecycle: 'loading' | 'ready' | 'mutating' | 'closed'
  let phase='loading',data,selected=focus||null,openGroup=null,listing=null,timer=0,readEpoch=0,pollBackoff=700,lastError=''
  let filter='',suspendedOpen=false,tried=false,disabledOpen=true
  const isClosed=()=>phase==='closed'
  const isWaiting=()=>phase==='mutating'
  const asked=new Set()
  const dialog=embedded?node('div',null,'modelCentre embedded'):node('dialog',null,'modelCentre')
  dialog.setAttribute('aria-labelledby','modelCentreTitle')
  const top=node('header'),titles=node('div'),title=node('h2','模型提供方')
  title.id='modelCentreTitle'
  titles.append(title,node('p','会话选模在输入框旁切换。'))
  const card=node('div',null,'mcCard'),rail=node('nav',null,'mcRail'),pane=node('section',null,'mcPane')
  rail.setAttribute('aria-label','模型来源')
  pane.tabIndex=-1
  pane.addEventListener('scroll',()=>pane.classList.toggle('scrolled',pane.scrollTop>2),{passive:true})
  const problem=node('p',null,'mcProblem')
  problem.setAttribute('role','alert')
  problem.hidden=true
  card.append(rail,pane)
  function close(value=true){
    if(isClosed())return
    phase='closed'
    clearTimeout(timer)
    timer=0
    closePopup()
    for(const d of document.querySelectorAll('.uiDialog'))d.dispatchEvent(new Event('cancel',{cancelable:true}))
    register?.(null)
    if(!embedded&&dialog.open)dialog.close()
    dialog.remove()
    onClose?.(value)
    resolvePromise(value)
  }
  top.append(titles)
  if(!embedded)top.append(iconButton('close','关闭模型提供方',()=>close()))
  dialog.append(top,problem,card)
  if(!embedded){
    dialog.oncancel=e=>{e.preventDefault();if(e.target===dialog&&!closePopup(true))close()}
    dialog.addEventListener('close',()=>close(false))
    backdropClose(dialog,()=>close())
    document.body.append(dialog)
    dialog.showModal()
  }else{
    container.replaceChildren(dialog)
  }
  register?.(()=>close(false))

  function fail(text){lastError=text||'';problem.textContent=lastError;problem.hidden=!lastError}
  async function read(){
    const epoch=++readEpoch
    const next=await call('providers')
    if(isClosed()||epoch!==readEpoch)return
    data=next
    pollBackoff=700
    if(phase==='loading')phase='ready'
    if(selected!=='routes'&&!data.providers?.some(p=>p.route===selected))selected=data.providers?.[0]?.route??(data.groups?.length?'routes':null)
    render()
  }
  /** Applies one change, then shows what was really saved. Returns whether it was. */
  async function update(args){
    // A server's list is also read without being asked for. A change made meanwhile waits for that.
    if(args.action!=='discover')await listing
    if(isWaiting()||isClosed())return false
    phase='mutating'
    fail('')
    dialog.setAttribute('aria-busy','true')
    let ok=false,message=''
    try{
      const next=await call('provider',args)
      readEpoch++
      data=next
      ok=true
    }
    catch(e){
      message=explain(e)
      if(e.code==='SETTINGS')try{message='未保存：'+((await call('providers')).rejected||'请核对填写的内容。')}catch{}
    }finally{
      if(!isClosed())phase='ready'
      dialog.removeAttribute('aria-busy')
    }
    if(isClosed())return ok
    if(ok){render();if(args.action!=='discover')onChanged?.()}else {await read().catch(()=>{});fail(message)}
    return ok
  }
  function discover(route){
    if(!isWaiting()&&!isClosed())listing=update({action:'discover',route}).finally(()=>{listing=null})
  }
  const live=()=>data?.providers?.find(p=>p.route===selected)

    function render(){
      if(isClosed()||!data)return
      const scroll=pane.scrollTop,held=document.activeElement?.closest?.('[data-key]')?.dataset.key
      clearTimeout(timer)
      timer=0
      closePopup()
      renderRail()
      pane.replaceChildren()
      if(data.issue)pane.append(banner('设置文件有误，已停用全部提供方：'+data.issue,'bad'))
      if(selected==='routes')renderRoutes()
      else if(live())renderProvider(live())
      else renderEmpty()
      pane.scrollTop=scroll
      pane.classList.toggle('scrolled',pane.scrollTop>2)
      if(held)dialog.querySelector('[data-key="'+CSS.escape(held)+'"]')?.focus({preventScroll:true})
      if(data.providers?.some(p=>p.discovery?.state==='running')){
        const schedulePoll=delay=>{
          clearTimeout(timer)
          timer=setTimeout(()=>{
            if(isClosed())return
            if(isWaiting()){schedulePoll(500);return}
            read().catch(()=>{
              if(isClosed())return
              pollBackoff=Math.min(5000,Math.round(pollBackoff*1.5))
              schedulePoll(pollBackoff)
            })
          },delay)
        }
        schedulePoll(pollBackoff)
      }
      // A server without any known model says nothing useful until its own list has been read. Once per visit.
      else{
        const p=selected!=='routes'&&live()
        if(p&&!p.models.length&&!p.suspended&&p.key!=='missing'&&!p.discovery&&!asked.has(p.route)){
          timer=setTimeout(()=>{if(!isClosed()){asked.add(p.route);discover(p.route)}},60)
        }
      }
    }
    function banner(text,kind='',action){
      const box=node('div',null,'mcBanner '+kind)
      box.append(node('span',text))
      if(action)box.append(action)
      return box
    }
    const status=p=>p.suspended?['已停用','idle']:p.key==='missing'?['待填密钥','warn']:
      !p.models.some(m=>m.visible&&!m.disabled)?['没有显示模型','warn']:['已就绪','ok']
    function choose(next){
      selected=next
      openGroup=null
      filter=''
      tried=false
      fail('')
      rail.classList.remove('open')
      render()
      pane.scrollTop=0
    }
    function renderRail(){
      const scroll=rail.querySelector('.mcSources')?.scrollTop||0
      const routes=node('button',null,'mcSource mcSourceRoute')
      routes.type='button'
      const routeText=node('span',null,'mcSourceText')
      routeText.append(node('span','智能路由','mcSourceLabel'))
      const routeCount=data.groups?.length||0
      routes.append(routeAvatar(),routeText)
      if(routeCount)routes.append(node('span',String(routeCount),'mcRailCount'))
      routes.setAttribute('aria-current',String(selected==='routes'))
      routes.onclick=()=>choose('routes')
      const head=node('div',null,'mcRailTop')
      head.append(routes)
      const line=p=>{
        const box=node('div',null,'mcSourceRow'),b=node('button',null,'mcSource')
        box.dataset.sort=p.route
        b.type='button'
        b.dataset.key='source:'+p.route
        b.setAttribute('aria-current',String(selected===p.route))
        const [stateText,stateKind]=status(p)
        const activeCount=p.models.filter(m=>!m.disabled).length
        const shownCount=p.models.filter(m=>!m.disabled&&m.visible).length
        const subText=p.suspended?'已停用':p.key==='missing'?'待填密钥':activeCount?shownCount+'/'+activeCount+' 显示':'暂无模型'
        const text=node('span',null,'mcSourceText')
        text.append(node('span',p.label,'mcSourceLabel'),node('small',subText,'mcSourceSub'+(stateKind==='warn'?' warn':'')))
        const dot=node('span',null,'mcDot '+stateKind)
        dot.setAttribute('aria-hidden','true')
        dot.title=stateText
        b.append(avatar(p.label,'',p.route),text,dot,node('span','，'+stateText,'uiHidden'))
        b.onclick=()=>choose(p.route)
        const grip=node('span',null,'mcGrip')
        grip.dataset.grip=''
        grip.title='拖动排序，或选中后按 Alt 加上下方向键'
        grip.append(icon('grip'))
        box.append(b,grip)
        return box
      }
      const list=node('div',null,'mcSources'),on=(data.providers||[]).filter(p=>!p.suspended),off=(data.providers||[]).filter(p=>p.suspended)
      if(on.length){
        const sec=node('div',null,'mcRailLabel')
        sec.append(node('span','提供方'),node('small',String(on.length)))
        list.append(sec)
      }
      const active=node('div')
      active.append(...on.map(line))
      sortable(active,order=>update({action:'order',order:[...order,...off.map(p=>p.route)]}))
      list.append(active)
      if(!on.length&&!off.length)list.append(node('p','还没有提供方。','uiEmpty'))
      if(off.length){
        const fold=node('button',null,'mcFold mcRailFold'),inner=node('div')
        fold.type='button'
        suspendedOpen||=off.some(p=>p.route===selected)
        fold.setAttribute('aria-expanded',String(suspendedOpen))
        fold.append(icon('right'),node('span','已停用 '+off.length))
        fold.onclick=()=>{suspendedOpen=!suspendedOpen;fold.setAttribute('aria-expanded',String(suspendedOpen));inner.hidden=!suspendedOpen}
        inner.hidden=!suspendedOpen
        inner.append(...off.map(line))
        for(const g of inner.querySelectorAll('[data-grip]'))g.remove()
        list.append(fold,inner)
      }
      const bottom=node('div',null,'mcRailBottom')
      bottom.hidden=!on.length&&!off.length
      bottom.append(textButton('添加提供方',addProvider,'secondary','plus'))
      const compact=node('button',null,'mcCompact')
      compact.type='button'
      compact.append(node('span',selected==='routes'?'智能路由':live()?.label||'选择来源'),icon('down'))
      compact.setAttribute('aria-expanded',String(rail.classList.contains('open')))
      compact.onclick=()=>compact.setAttribute('aria-expanded',String(rail.classList.toggle('open')))
      rail.replaceChildren(compact,head,list,bottom)
      list.scrollTop=scroll
    }
    function renderEmpty(){
      const box=node('div',null,'mcBlank')
      box.append(routeAvatar('large','models'),node('h3','添加第一个模型提供方'),
        node('p','支持 DeepSeek、OpenAI、Anthropic、预置或本机兼容服务；密钥仅保存在这台设备的安全存储中。'),
        textButton('添加提供方',addProvider,'primary','plus'))
      pane.append(box)
    }

    // ---- One provider -------------------------------------------------------------------------
    function renderProvider(p){
      const head=node('div',null,'mcHead'),text=node('div',null,'mcHeadText'),titleRow=node('div',null,'mcHeadTitle'),name=node('h3',p.label)
      const [label,kind]=status(p)
      const stateBadge=node('span',null,'mcStatus '+kind)
      const stateDot=node('span',null,'mcDot '+kind)
      stateDot.setAttribute('aria-hidden','true')
      stateBadge.append(stateDot,node('span',label))
      titleRow.append(name,stateBadge)
      const meta=node('div',null,'mcHeadMeta')
      meta.append(node('span',host(p.baseUrl),'mcHost'),node('span','·','mcMetaSep'),node('span',protocols[p.api]||p.api))
      if(p.egressTrustLevel){
        meta.append(node('span','·','mcMetaSep'),node('span',egressTrustShort[p.egressTrustLevel]||p.egressTrustLevel,'mcTrustTag'))
      }
      text.append(titleRow,meta)
      const more=iconButton('more','更多操作',()=>commandMenu(more,[
        p.suspended?['启用',()=>update({action:'suspend',route:p.route,enabled:true})]:
          ['停用',()=>update({action:'suspend',route:p.route,enabled:false})],
        ['手动添加模型…',()=>addModel(p)],
        p.hasCustomModels&&p.hasCatalogDefault?['恢复预置模型目录',()=>update({action:'resetModels',route:p.route})]:undefined,
        null,
        ['移除提供方…',()=>removeProvider(p),{danger:true}]
      ].filter(x=>x!==undefined)))
      more.setAttribute('aria-haspopup','menu')
      const edit=textButton(p.key==='missing'?'填写密钥':'编辑连接',()=>editConnection(p),p.key==='missing'?'primary':'secondary')
      const headActions=node('div',null,'mcHeadActions')
      headActions.append(edit,more)
      head.append(avatar(p.label,'large',p.route),text,headActions)
      pane.append(head)
      if(p.suspended)pane.append(banner('已停用，新任务不会再使用它，密钥已保留。','',textButton('启用',()=>update({action:'suspend',route:p.route,enabled:true}))))
      const found=p.discovery
      if(found?.state==='failed')pane.append(banner('没有拿到模型列表：'+explain(found.issue),'bad',
        textButton('重试',()=>discover(p.route))))
      if(p.refusedFallbacks?.length){
        const box=node('div',null,'mcFallbackList')
        box.setAttribute('role','region')
        box.setAttribute('aria-label','自动兼容降级记录')
        for(const fb of p.refusedFallbacks){
          const item=node('div',null,'mcFallbackItem')
          const info=node('div',null,'mcFallbackInfo')
          const headline=node('p',null,'mcFallbackHeadline')
          headline.append(node('b',fb.modelName||fb.model),' 已自动省略 ')
          ;(fb.fields||[]).forEach((name,idx)=>{
            if(idx)headline.append('、')
            headline.append(node('code',name,'mcFallbackCode'))
          })
          info.append(headline)
          if(fb.usageUnreported){
            info.append(node('p','该来源不提供用量。流式回复的用量将标为未上报。','mcFallbackHint'))
          }
          const compatSnippet=JSON.stringify({modelCompat:{[fb.model]:fb.compatPatch||{}}})
          const compatLine=node('div',null,'mcFallbackCompat')
          compatLine.append(node('span','等价 compat 写法：','mcFallbackLabel'),node('code',compatSnippet,'mcFallbackJson'))
          info.append(compatLine)
          const applyBtn=textButton('写入 compat 配置',()=>update({action:'applyCompat',route:p.route,model:fb.model}),'secondary')
          applyBtn.dataset.key='apply-compat:'+fb.model
          item.append(info,applyBtn)
          box.append(item)
        }
        pane.append(box)
      }

      const active=p.models.filter(m=>!m.disabled),onOffer=active.filter(m=>m.visible).length,listed=new Set(p.models.map(m=>m.model))
      const extra=found?.state==='done'?found.models.filter(id=>!listed.has(id)):[]
      const disableTotal=Math.max(p.models.filter(m=>m.disabled).length,p.disableOverrideCount||0)
      const hasVisibilityOverrides=p.visibilityOverrideCount==null?true:p.visibilityOverrideCount>0
      const bar=node('div',null,'mcToolbar'),metaCluster=node('div',null,'mcToolbarMeta'),actionCluster=node('div',null,'mcToolbarActions')
      metaCluster.append(node('span','模型','mcToolbarTitle'),node('small','已显示 '+onOffer+' / '+active.length,'mcToolbarCount'))
      if(active.length){
        const meter=node('span',null,'mcMeter')
        meter.setAttribute('aria-hidden','true')
        const fill=node('span',null,'mcMeterFill')
        fill.style.setProperty('--ratio',String(Math.max(0,Math.min(1,onOffer/active.length))))
        meter.append(fill)
        metaCluster.append(meter)
      }
      const refresh=iconButton('refresh',found?.state==='running'?'正在获取模型列表':'获取服务端的模型列表',
        ()=>discover(p.route),found?.state==='running'?'spinning':'')
      refresh.disabled=found?.state==='running'
      const manage=textButton('管理',b=>commandMenu(b,[
        ['全部显示',async()=>{
          const all=[...active.map(m=>m.model),...extra]
          if(!extra.length||await update({action:'models',route:p.route,models:[...p.models.map(m=>m.model),...extra]}))
            await update({action:'visibility',route:p.route,models:all})
        },{disabled:onOffer===active.length&&!extra.length}],
        ['全部隐藏',()=>offer(p,[]),{disabled:!onOffer}],
        ['恢复默认显示',()=>update({action:'resetVisibility',route:p.route}),{disabled:!hasVisibilityOverrides}],
        ['全部启用',()=>update({action:'enableAll',route:p.route}),{disabled:!disableTotal}],
        null,['手动添加模型…',()=>addModel(p)]]))
      manage.append(icon('down'))
      manage.setAttribute('aria-haspopup','menu')
      if(p.models.length+extra.length>8){
        const find=searchBox('搜索模型',value=>{filter=value;paint()})
        find.item.value=filter
        find.item.dataset.key='model-search'
        find.box.classList.add('mcInlineSearch')
        actionCluster.append(find.box)
      }else filter=''
      actionCluster.append(refresh,manage)
      bar.append(metaCluster,actionCluster)
      pane.append(bar)
      const hasReasoning=p.models.some(m=>m.reasoningEfforts.length)
      const list=node('div',null,'mcModels'+(hasReasoning?' has-reasoning':''))
      const paint=()=>{
        list.replaceChildren()
        const own=active.filter(m=>!filter||searchable(m).includes(filter))
        const more=extra.filter(id=>!filter||id.toLocaleLowerCase().includes(filter))
        const disabled=p.models.filter(m=>m.disabled&&(!filter||searchable(m).includes(filter)))
        const showVault=disabled.length>0||(!filter&&(p.disableOverrideCount||0)>0)
        if(own.length||more.length||disabled.length){
          const cols=node('div',null,'mcTableHead')
          cols.setAttribute('aria-hidden','true')
          cols.append(node('span','模型'),node('span','上下文','mcColFact'))
          if(hasReasoning)cols.append(node('span','推理','mcColFact'))
          cols.append(node('span','选择器显示','mcColAction'))
          list.append(cols)
        }
        if(own.length){
          const body=node('div',null,'mcModelGroup')
          for(const m of own.sort((a,b)=>b.visible-a.visible))body.append(modelRow(p,m,hasReasoning))
          list.append(body)
        }
        if(more.length){
          const extraWrap=node('div',null,'mcExtraSection')
          const subBar=node('h4',null,'mcSubBar')
          subBar.append(node('span','服务还提供 '+more.length+' 个'),node('small','接口新发现 · 打开开关即可收录'))
          extraWrap.append(subBar)
          const extraRows=node('div',null,'mcModelGroup')
          for(const id of more){
            const line=node('div',null,'mcModel off extra')
            const name=node('span',null,'mcModelName')
            name.append(node('span',null,'mcModelTitle').appendChild(node('b',id)).parentNode)
            const acts=node('span',null,'mcModelActions')
            const add=switcher('在选择器里显示 '+id,false,async()=>{
              if(await update({action:'models',route:p.route,models:[...p.models.map(m=>m.model),id]}))
                await update({action:'visibility',route:p.route,models:[...active.filter(m=>m.visible).map(m=>m.model),id]})
            })
            add.dataset.key='model:'+id
            acts.append(add)
            line.append(name,node('span','—','mcFact mcMutedDash'))
            if(hasReasoning)line.append(node('span','—','mcFact mcMutedDash'))
            line.append(acts)
            extraRows.append(line)
          }
          extraWrap.append(extraRows)
          list.append(extraWrap)
        }
        if(!own.length&&!more.length&&!showVault)list.append(node('p',filter?'没有匹配的模型。':found?.state==='running'?'正在获取模型列表…':
          found?.state==='done'?'服务没有返回模型，可以手动添加。':'还没有模型。可以获取服务端的列表，或手动添加。','uiEmpty mcEmptyPad'))
        if(showVault){
          const vault=node('div',null,'mcDisabledVault')
          const vaultHead=node('div',null,'mcVaultHead')
          const fold=node('button',null,'mcFold'),inner=node('div',null,'mcVaultBody')
          fold.type='button'
          const countShown=disabled.length||p.disableOverrideCount||0
          fold.setAttribute('aria-expanded',String(disabledOpen))
          fold.append(icon('right'),node('span','已停用 '+countShown))
          fold.onclick=()=>{disabledOpen=!disabledOpen;fold.setAttribute('aria-expanded',String(disabledOpen));inner.hidden=!disabledOpen}
          inner.hidden=!disabledOpen
          vaultHead.append(fold,textButton('全部启用',()=>update({action:'enableAll',route:p.route}),'mcQuiet'))
          if(disabled.length){
            for(const m of disabled)inner.append(modelRow(p,m,hasReasoning))
          }else{
            inner.append(node('p','还有 '+p.disableOverrideCount+' 条已下架模型的停用记录，点右侧「全部启用」清除。','uiEmpty mcEmptyPad'))
          }
          vault.append(vaultHead,inner)
          list.append(vault)
        }
      }
      paint()
      pane.append(list)
    }
    function modelRow(p,m,hasReasoning){
      const line=node('div',null,'mcModel'+(m.disabled?' disabled':m.visible?'':' off')),name=node('span',null,'mcModelName'),head=node('span',null,'mcModelTitle')
      head.append(node('b',m.name))
      if(m.disabled)head.append(node('span','已停用','mcTag warn'))
      else if(!m.defaultEnabled)head.append(node('span','默认隐藏','mcDefaultNote'))
      name.append(head)
      if(m.name!==m.model){
        const sub=node('small',null,'mcModelSub')
        sub.append(node('span',m.model,'mcMonoId'))
        name.append(sub)
      }
      if(m.description)name.title=m.description
      line.append(name)
      const fact=(value,title,muted=false)=>{const e=node('span',value,'mcFact'+(muted?' mcMutedDash':''));if(title)e.title=title;return e}
      line.append(fact(size(m.contextWindow),'上下文 '+m.contextWindow.toLocaleString()+' token'))
      if(hasReasoning)line.append(fact(m.reasoningEfforts.length?effortName(m.defaultReasoningEffort||m.reasoningEfforts[0]):'—',
        m.reasoningEfforts.length?'可选推理强度：'+m.reasoningEfforts.map(effortName).join('、'):'',!m.reasoningEfforts.length))
      const actions=node('span',null,'mcModelActions')
      if(p.hasCustomModels){
        actions.append(iconButton('close','移除模型 '+m.name,async()=>{
          if(await confirmSheet('移除「'+m.name+'」？','正在使用它的会话要另选模型。需要时可以再添加。','移除'))
            update({action:'models',route:p.route,models:p.models.filter(x=>x.model!==m.model).map(x=>x.model)})
        },'mcRemove'))
      }
      if(m.disabled){
        const enableBtn=textButton('启用',()=>update({action:'disable',route:p.route,model:m.model,enabled:true}),'mcEnableBtn')
        enableBtn.setAttribute('aria-label','启用模型 '+m.name)
        enableBtn.dataset.key='enable:'+m.model
        actions.append(enableBtn)
      }else{
        const more=iconButton('more','停用模型 '+m.name,()=>commandMenu(more,[
          ['停用此模型',()=>update({action:'disable',route:p.route,model:m.model,enabled:false})]
        ]),'mcRemove')
        more.setAttribute('aria-haspopup','menu')
        const on=switcher('在选择器里显示 '+m.name,m.visible,value=>offer(p,
          p.models.filter(x=>!x.disabled&&(x.model===m.model?value:x.visible)).map(x=>x.model)))
        on.dataset.key='model:'+m.model
        actions.append(more,on)
      }
      line.append(actions)
      return line
    }
    const offer=(p,models)=>update({action:'visibility',route:p.route,models})
    function addModel(p){
      sheet('添加模型','small',({body,footer,close:end})=>{
        const id=entry('模型 ID',{placeholder:'例如 deepseek-v4-pro',mono:true})
        body.append(field('模型 ID',id,'填写服务文档里给出的编号，区分大小写。'))
        const add=()=>{
          const value=id.value.trim()
          if(!value)return
          end()
          if(!p.models.some(m=>m.model===value))update({action:'models',route:p.route,models:[...p.models.map(m=>m.model),value]})
        }
        id.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing&&e.isTrusted){e.preventDefault();add()}}
        footer.append(textButton('取消',()=>end()),textButton('添加',add,'primary'))
      })
    }
    async function removeProvider(p){
      if(await confirmSheet('移除「'+p.label+'」？','这台设备上的密钥会一并清除，正在使用它的任务会停止。','移除'))
        update({action:'remove',route:p.route})
    }
    function editConnection(p){
      sheet('编辑连接 · '+p.label,'',({body,footer,close:end})=>{
        const name=entry('显示名称',{value:p.displayName||'',placeholder:p.label})
        const url=entry('服务地址',{value:p.profile?.baseURL||p.profile?.baseUrl||'',placeholder:p.defaultBaseUrl||'https://…/v1',mono:true})
        const api=picker('协议',Object.entries(protocols).map(([value,label])=>({value,label})),{value:p.api})
        const retries=picker('自动重试',[0,1,2,3,4,5].map(n=>({value:String(n),label:n?'最多 '+n+' 次':'不重试'})),{value:String(p.maxRetries)})
        const currentTrust=p.egressTrustLevel||(p.isLoopback?'internal-only':'external-byok')
        const trust=picker('出域信任级别',Object.entries(egressTrustLevels).map(([value,label])=>({value,label})),{value:currentTrust})
        const secret=entry('API 密钥',{type:'password',mono:true,placeholder:p.key==='saved'?'已保存，填写新的会替换':p.key==='none'?'本机服务通常不需要':'粘贴密钥'})
        const clear=textButton('清除密钥',async()=>{
          if(!await confirmSheet('清除「'+p.label+'」的密钥？','将从这台设备的安全存储移除密钥，正在使用它的任务会立即停止。','清除密钥'))return
          end()
          update({action:'clearKey',route:p.route})
        },'mcQuiet')
        const wrong=node('p',null,'mcProblem')
        wrong.hidden=true
        wrong.setAttribute('role','alert')
        const keyBlock=[]
        if(data.available||p.key==='saved')keyBlock.push(field('API 密钥',secret,'只存入这台设备的安全存储，不写进设置文件。'))
        else keyBlock.push(node('p','此设备没有可用的安全存储，只能使用本机无需密钥的服务。'))
        if(p.key==='saved')keyBlock.push(clear)
        const baseBlock=[field('显示名称',name),field('服务地址',url,'必须是 HTTPS，本机地址可以用 HTTP。留空用默认地址。')]
        body.append(wrong,...(p.key==='none'?[...baseBlock,...keyBlock]:[...keyBlock,...baseBlock]))
        const pair=node('div',null,'mcPair')
        pair.append(field('协议',api),field('自动重试',retries))
        body.append(pair,field('出域信任级别',trust,
          p.isLoopback
            ?'本机回环地址未显式配置时默认按「本机/内网专有」对待；若该端口实际代理到外部云端（如 LiteLLM Proxy），请显式下调为「外部公开」。'
            :'远程服务默认按「外部公开」对待（仅携带公开记忆）；受信任的企业或私有云端点可显式标高。'))
        const buildProfile=()=>{
          const next=structuredClone(p.profile||{})
          const label=name.value.trim(),address=url.value.trim()
          if(label)next.displayName=label;else delete next.displayName
          delete next.baseUrl
          if(address)next.baseURL=address;else delete next.baseURL
          if(api.value!==p.api||next.api)next.api=api.value
          if(Number(retries.value)!==p.maxRetries)next.retryPolicy={mode:'normal',maxRetries:Number(retries.value)}
          if(trust.value!==currentTrust||next.egressTrustLevel)next.egressTrustLevel=trust.value
          return next
        }
        let source=JSON.stringify(p.profile,null,2)
        const raw=entry('高级设置',{rows:9,mono:true,value:source})
        const fold=node('button',null,'mcFold'),inner=node('div')
        fold.type='button'
        fold.setAttribute('aria-expanded','false')
        fold.append(icon('right'),node('span','高级设置（JSON）'))
        inner.hidden=true
        inner.append(raw,node('small','请求头、模型改名和兼容选项写在这里，不能写密钥。改动后以这里的内容为准。'))
        fold.onclick=()=>{
          const opening=inner.hidden
          if(opening&&raw.value===source){source=JSON.stringify(buildProfile(),null,2);raw.value=source}
          inner.hidden=!opening
          fold.setAttribute('aria-expanded',String(opening))
        }
        body.append(fold,inner)
        const commit=async()=>{
          let next
          if(raw.value!==source){
            try{next=JSON.parse(raw.value)}catch{wrong.textContent='高级设置不是有效的 JSON。';wrong.hidden=false;return}
          }else next=buildProfile()
          const key=secret.value
          save.disabled=true
          try{
            const saved=JSON.stringify(next)===JSON.stringify(p.profile)||await update({action:'save',route:p.route,profile:next})
            if(!saved){wrong.textContent=lastError||'未保存，请核对填写的内容。';wrong.hidden=false;return}
            if(key&&!await update({action:'key',route:p.route,secret:key})){wrong.textContent=lastError||'密钥未保存，请重试。';wrong.hidden=false;return}
            secret.value=''
            end()
          }finally{save.disabled=false}
        }
        const save=textButton('保存',commit,'primary')
        for(const box of [name,url,secret])box.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing&&e.isTrusted){e.preventDefault();commit()}}
        footer.append(textButton('取消',()=>end()),save)
      })
    }

    // Pick a provider first, connect it second, as in Cindy's wizard. Models are then chosen in the pane.
    function addProvider(){
      const kinds=data.kinds.filter(k=>k.id!=='openai-compatible').map(k=>({...k,kind:true,requiresApiKey:true}))
      const groups=[['内置提供方',kinds],['本机服务，无需密钥',data.templates.filter(t=>!t.requiresApiKey)],
        ['更多提供方 · 国内',data.templates.filter(t=>t.requiresApiKey&&t.regionHint==='cn')],
        ['更多提供方 · 国际',data.templates.filter(t=>t.requiresApiKey&&t.regionHint!=='cn')]]
      sheet('添加提供方','wide',({head,heading,body,footer,close:end})=>{
        const custom=textButton('没找到？添加自定义',()=>connect(null),'mcLink')
        heading.after(custom)
        function list(){
          heading.textContent='添加提供方'
          custom.hidden=false
          footer.replaceChildren()
          footer.hidden=true
          const rows=node('div',null,'mcChoices')
          const fill=term=>{
            rows.replaceChildren()
            for(const [label,items] of groups){
              const shown=items.filter(t=>!term||(t.name+' '+t.id).toLocaleLowerCase().includes(term))
              if(!shown.length)continue
              rows.append(node('h4',label))
              for(const t of shown){
                const b=node('button',null,'mcChoice'),text=node('span',null,'mcRowText')
                b.type='button'
                text.append(node('span',t.name),node('small',t.baseUrl?host(t.baseUrl.replace(/\{.*?\}/g,'…')):''))
                b.append(avatar(t.name,'',t.id),text,t.added?node('span','已添加','mcTag'):icon('right'))
                b.onclick=()=>{if(t.added){end();choose(t.id)}else connect(t)}
                rows.append(b)
              }
            }
            if(!rows.children.length)rows.append(node('p','没有匹配的提供方，可以添加自定义服务。','uiEmpty'))
          }
          fill('')
          const find=searchBox('搜索提供方',fill)
          body.replaceChildren(find.box,rows)
          find.item.focus()
        }
        function connect(t){
          heading.textContent=t?'添加 · '+t.name:'添加自定义服务'
          custom.hidden=true
          footer.hidden=false
          const name=entry('显示名称',{placeholder:t?.name||'例如 公司网关'})
          const url=entry('服务地址',{placeholder:t?.baseUrl||'https://…/v1',mono:true})
          if(t?.needsBaseUrl)url.value=t.baseUrl
          const api=picker('协议',Object.entries(protocols).map(([value,label])=>({value,label})))
          const secret=entry('API 密钥',{type:'password',mono:true,placeholder:t?'粘贴密钥':'服务需要时填写'})
          const wrong=node('p',null,'mcProblem')
          wrong.hidden=true
          wrong.setAttribute('role','alert')
          const rows=[wrong]
          if(!t)rows.push(field('显示名称',name))
          if(!t||t.needsBaseUrl||t.baseUrlEditable)rows.push(field('服务地址',url,!t?'必须是 HTTPS，本机地址可以用 HTTP。':
            t.needsBaseUrl?'把花括号里的部分换成自己的账号信息。':'留空用默认地址。'))
          if(!t)rows.push(field('协议',api))
          if(!t||t.requiresApiKey)rows.push(data.available?field('API 密钥',secret,'只存入这台设备的安全存储。也可以以后再填。'):
            node('p','此设备没有可用的安全存储，暂时不能保存密钥。'))
          else rows.push(node('p','这是本机服务，不需要密钥。请先启动它。'))
          if(t?.docsUrl){
            const docs=node('a','查看服务说明')
            docs.href=t.docsUrl
            docs.target='_blank'
            docs.rel='noopener noreferrer'
            rows.push(docs)
          }
          body.replaceChildren(...rows)
          let added=null
          const commit=async()=>{
            const address=url.value.trim(),label=name.value.trim(),profile={}
            if(address)profile.baseURL=address
            let route=t?.id
            if(!t){
              Object.assign(profile,{kind:'openai-compatible',api:api.value})
              if(label)profile.displayName=label
              route=label.toLocaleLowerCase().replace(/[^a-z0-9]+/g,'-').replace(/^[^a-z]+|-+$/g,'').slice(0,40)||'custom'
              const base=route
              // Trying again after only the key failed changes the provider just added, not a second one.
              if(added)route=added
              else for(let i=2;data.providers.some(p=>p.route===route)||data.templates.some(x=>x.id===route)||data.kinds.some(k=>k.id===route);i++)
                route=base+'-'+i
            }
            const key=secret.value
            save.disabled=true
            try{
              if(!await update({action:'save',route,profile})){wrong.textContent=lastError||'未能保存提供方。';wrong.hidden=false;fail('');return}
              selected=added=route
              if(key&&!await update({action:'key',route,secret:key})){wrong.textContent=lastError||'提供方已添加，但密钥未保存，请核对后重试。';wrong.hidden=false;fail('');return}
              secret.value=''
              end()
              choose(route)
            }finally{save.disabled=false}
          }
          const save=textButton('添加',commit,'primary')
          for(const box of [name,url,secret])box.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing&&e.isTrusted){e.preventDefault();commit()}}
          footer.replaceChildren(textButton('返回',list,'mcQuiet mcBack','back'),textButton('取消',()=>end()),save)
          body.querySelector('input')?.focus()
        }
        list()
      })
    }

    // ---- Automatic routing --------------------------------------------------------------------
    const plain=g=>({id:g.id,name:g.name,note:g.note||null,strategy:g.strategy,effort:g.effort||null,autoSwitch:g.autoSwitch,
      sources:g.sources.map(({provider,model,off,weight,tier,effort})=>({provider,model,off,weight,tier,effort:effort||null})),
      hours:g.hours.map(({from,to,days,group})=>({from,to,days,group}))})
    const save=(g,change)=>update({action:'group',group:{...plain(g),...change}})
    function renderRoutes(){
      const g=data.groups.find(x=>x.id===openGroup)
      if(g)return renderGroup(g)
      openGroup=null
      const head=node('div',null,'mcHead'),text=node('div',null,'mcHeadText')
      text.append(node('h3','智能路由'),node('small','把几个来源合成一个可选项，每个任务开始时挑一个，出问题时自动换下一个。'))
      const create=async()=>{
        const id=newId(),names=new Set(data.groups.map(x=>x.name))
        let name='新路由'
        for(let i=2;names.has(name);i++)name='新路由 '+i
        if(await update({action:'group',group:{id,name}})){
          openGroup=id
          render()
          pane.querySelector('[data-key=group-name]')?.select()
        }
      }
      head.append(routeAvatar('large'),text)
      if(data.groups.length)head.append(textButton('新建路由',create,'primary','plus'))
      pane.append(head)
      if(!data.groups.length){
        const box=node('div',null,'mcBlank')
        box.append(node('h3','还没有路由'),node('p','新建一条，放进几个已经接入的模型，就能在输入框旁当作一个模型来选。'),textButton('新建路由',create,'primary','plus'))
        pane.append(box)
        return
      }
      const list=node('div',null,'mcRouteLedger')
      for(const x of data.groups){
        const b=node('button',null,'mcChoice mcRouteRow'),lines=node('span',null,'mcRowText'),topLine=node('span',null,'mcRouteTitle')
        b.type='button'
        b.dataset.key='group:'+x.id
        const now=x.preview.trace.find(t=>t.state==='picked')
        const activeSources=x.sources.filter(s=>!s.off)
        const state=node('span',null,'mcStatus '+(now?'ok':'warn'))
        const dot=node('span',null,'mcDot '+(now?'ok':'warn'))
        dot.setAttribute('aria-hidden','true')
        state.append(dot,node('span',now?'可用':'无可用来源'))
        topLine.append(node('span',x.name,'mcRouteName'),node('span',strategies[x.strategy][0],'mcTag'))
        if(x.effort)topLine.append(node('span','推理 '+effortName(x.effort),'mcTag'))
        topLine.append(state)
        const trail=node('small',null,'mcRouteTrail')
        if(activeSources.length){
          activeSources.forEach((s,i)=>{
            if(i)trail.append(node('span','→','mcTrailArrow'))
            const offBlock=s.block==='disabled'||s.block==='suspended'
            const suffix=blockSuffix(s.block,s.until)
            const cls=now?.id===s.id?'picked':offBlock?'blocked blocked-off':s.block?'blocked':''
            trail.append(node('span',s.name+suffix,cls))
          })
        }else{
          trail.append(node('span','还没有可用来源'))
        }
        lines.append(topLine,trail)
        if(x.note)lines.append(node('small',x.note,'mcRouteNote'))
        b.append(lines,icon('right'))
        b.onclick=()=>{openGroup=x.id;tried=false;render();pane.scrollTop=0}
        list.append(b)
      }
      pane.append(list)
    }
    function section(title,hint,action,cls=''){
      const box=node('section',null,'mcSection'+(cls?' '+cls:'')),head=node('div',null,'mcSectionHead'),text=node('div',null,'mcRowText')
      text.append(node('h3',title))
      if(hint)text.append(node('small',hint))
      head.append(text)
      if(action)head.append(action)
      const list=node('div',null,'mcCardList')
      box.append(head,list)
      pane.append(box)
      return list
    }
    function onCommit(item,value,apply){
      item.onkeydown=e=>{if(e.key==='Enter'&&!e.isComposing){e.preventDefault();item.blur()}}
      item.onchange=()=>{const next=item.value.trim();if(next!==value)apply(next)}
    }
    function renderGroup(g){
      const head=node('div',null,'mcHead')
      const name=entry('路由名称',{value:g.name,placeholder:'输入路由名称'})
      name.classList.add('mcTitleInput')
      name.maxLength=60
      name.dataset.key='group-name'
      onCommit(name,g.name,next=>next?save(g,{name:next}):render())
      head.append(iconButton('back','返回智能路由',()=>{openGroup=null;render()}),name)
      pane.append(head)

      const basics=section('怎么挑')
      const note=entry('用途说明',{value:g.note||'',placeholder:'例如：日常轻量改动'})
      note.maxLength=200
      note.dataset.key='group-note'
      onCommit(note,g.note||'',next=>save(g,{note:next||null}))
      const keyed=(item,key)=>{item.dataset.key=key;return item}
      const auto=switcher('出问题时自动换来源',g.autoSwitch,value=>save(g,{autoSwitch:value}))
      basics.append(
        row('用途说明','选模型时显示在名称下面。',note),
        row('选法',strategies[g.strategy][1],keyed(picker('选法',Object.entries(strategies).map(([value,[label,hint]])=>({value,label,hint})),
          {value:g.strategy,width:'160px',align:'end',onchange:value=>save(g,{strategy:value})}),'group-strategy')),
        row('推理强度','来源没有单独设置时用这一档；模型不支持时取最接近的。',keyed(picker('推理强度',
          [{value:'',label:'跟随模型'},...allEfforts.map(value=>({value,label:effortName(value)}))],
          {value:g.effort||'',width:'160px',align:'end',onchange:value=>save(g,{effort:value||null})}),'group-effort')),
        row('出问题时自动换来源','请求被服务拒绝时换下一个可用来源，并记在轨迹里。',keyed(auto,'group-switch')))

      const used=new Set(g.sources.map(s=>s.id))
      const choices=data.providers.filter(p=>!p.suspended).flatMap(p=>p.models.filter(m=>!used.has(m.id)&&m.visible&&!m.disabled)
        .map(m=>({value:m.id,label:m.name,meta:size(m.contextWindow),group:p.label})))
      const add=picker('添加模型',choices,{value:'',placeholder:choices.length?'添加模型…':'无更多模型',align:'end',search:6,onchange:id=>{
        const at=id.indexOf('/')
        save(g,{sources:[...plain(g).sources,{provider:id.slice(0,at),model:id.slice(at+1)}]})
      }})
      add.disabled=!choices.length
      add.classList.add('mcAddBtn')
      keyed(add,'group-add')
      const sources=section('可以用的来源',g.strategy==='auto'?'按「主力、备用、兜底」依次选用。拖动可以调整先后。':'拖动可以调整先后。',add)
      const each=(s,change)=>save(g,{sources:plain(g).sources.map((x,i)=>g.sources[i].id===s.id?{...x,...change}:x)})
      const hasAnyEffort=g.sources.some(s=>s.efforts.length)
      if(g.sources.length){
        const colHead=node('div',null,'mcCandidateHead')
        colHead.setAttribute('aria-hidden','true')
        colHead.append(node('span','来源','mcCandColName'))
        const colTools=node('span',null,'mcTools')
        if(g.strategy==='auto')colTools.append(node('span','优先级','mcCandCol mcCandColTier'))
        if(g.strategy==='weighted')colTools.append(node('span','权重','mcCandCol mcCandColWeight'))
        if(hasAnyEffort)colTools.append(node('span','推理','mcCandCol mcCandColEffort'))
        colTools.append(node('span','参与路由','mcCandCol mcCandColUse'))
        colHead.append(colTools)
        sources.append(colHead)
      }else{
        sources.append(node('p','还没有来源，点右上角「添加模型」加入。','uiEmpty'))
      }
      const sortBox=node('div',null,'mcSortList')
      for(const [i,s] of g.sources.entries()){
        const blockedOff=s.block==='disabled'||s.block==='suspended'
        const line=node('div',null,'mcCandidate'+(s.off?' off':'')+(blockedOff?' blocked':''))
        line.dataset.sort=s.id
        const grip=node('button',null,'mcGrip')
        grip.type='button'
        grip.dataset.grip=''
        grip.dataset.key='grip:'+s.id
        grip.setAttribute('aria-label','调整 '+s.name+' 的先后，按 Alt 加上下方向键')
        grip.append(icon('grip'))
        const text=node('span',null,'mcRowText')
        const sub=node('small',null,s.block&&!s.off?'mcWarn':'')
        sub.append(s.providerLabel+(s.block&&!s.off?' · '+blockText(s.block,s.until):''))
        if(blockedOff&&!s.off){
          const jump=textButton('去启用',()=>choose(s.provider),'mcInlineLink')
          jump.setAttribute('aria-label','前往 '+s.providerLabel+' 启用 '+s.name)
          sub.append(' ',jump)
        }
        text.append(node('span',s.name),sub)
        const tools=node('span',null,'mcTools')
        if(g.strategy==='auto')tools.append(keyed(picker('「'+s.name+'」的优先级',Object.entries(tiers).map(([value,label])=>({value,label})),
          {value:s.tier,width:'84px',align:'end',onchange:tier=>each(s,{tier})}),'tier:'+s.id))
        if(g.strategy==='weighted'){
          const weight=entry('「'+s.name+'」的权重',{value:String(s.weight)})
          weight.inputMode='numeric'
          weight.classList.add('mcWeight')
          weight.dataset.key='weight:'+s.id
          onCommit(weight,String(s.weight),next=>/^\d{1,4}$/.test(next)&&+next>=1&&+next<=1000?each(s,{weight:Number(next)}):(render(),fail('权重须为 1 至 1000 的整数。')))
          tools.append(weight)
        }
        if(s.efforts.length)tools.append(keyed(picker('「'+s.name+'」的推理强度',[{value:'',label:'跟随路由'},
          ...s.efforts.map(value=>({value,label:effortName(value)}))],{value:s.effort||'',width:'104px',align:'end',
          onchange:value=>each(s,{effort:value||null})}),'effort:'+s.id))
        else if(hasAnyEffort)tools.append(node('span','—','mcCandBlank'))
        const useSwitch=keyed(switcher('让这条路由使用 '+s.name,!s.off,value=>each(s,{off:!value})),'use:'+s.id)
        if(blockedOff&&!s.off)useSwitch.title='底层已停用，当前暂不参与路由'
        tools.append(useSwitch,
          iconButton('close','移出这条路由：'+s.name,()=>save(g,{sources:plain(g).sources.filter((_,n)=>n!==i)})))
        line.append(grip,node('span',String(i+1),'mcIndex'),text,tools)
        sortBox.append(line)
      }
      if(g.sources.length){
        sources.append(sortBox)
        sortable(sortBox,order=>save(g,{sources:order.map(id=>plain(g).sources[g.sources.findIndex(s=>s.id===id)])}))
      }

      const others=data.groups.filter(x=>x.id!==g.id)
      const hours=section('例外','到了这些时段，改走另一条路由。',others.length?textButton('添加时段',()=>addHours(g,others),'secondary','plus'):null)
      if(!g.hours.length)hours.append(node('p',others.length?'还没有例外。':'再建一条路由，才能按时段改走它。','uiEmpty'))
      g.hours.forEach((h,i)=>hours.append(row(clock(h.from)+' 至 '+(h.from>h.to?'次日 ':'')+clock(h.to)+' 改走「'+(h.name||'已删除的路由')+'」',
        h.days.length?'每周'+h.days.map(d=>days[d]).join('、'):'每天',
        iconButton('close','删除这条例外',()=>save(g,{hours:plain(g).hours.filter((_,n)=>n!==i)})))))

      const trial=section('试一下','按当前规则与时段试算命中结果，不发送真实请求。',keyed(textButton('看看会选谁',async()=>{tried=true;await read()}),'group-try'),'mcSectionTrial')
      trial.hidden=!tried
      if(tried){
        if(g.preview.via)trial.append(node('p','这个时段改走「'+g.preview.via+'」。','mcNote'))
        if(!g.preview.trace.some(t=>t.state==='picked'))trial.append(node('p','现在没有可用的来源，选了这条路由也发不出消息。','mcNote'))
        for(const t of g.preview.trace){
          const line=node('div',null,'mcRow '+t.state),text=node('div',null,'mcRowText')
          const whyText=t.why==='quota'?blockText('quota',t.until):(reasons[t.why]||t.why)
          text.append(node('span',t.name+' · '+t.providerLabel),node('small',whyText))
          const stateCls=t.state==='picked'?'mcStatus ok':t.state==='skipped'?'mcStatus warn':'mcStatus'
          const stateText={picked:'当前命中',standby:'待命',skipped:'已跳过'}[t.state]
          const stateEl=node('span',null,stateCls)
          if(t.state==='picked'){const d=node('span',null,'mcDot ok');d.setAttribute('aria-hidden','true');stateEl.append(d)}
          stateEl.append(node('span',stateText))
          line.append(icon({picked:'check',standby:'standby',skipped:'minus'}[t.state]),text,stateEl)
          trial.append(line)
        }
      }
      const remove=node('div',null,'mcSection mcSectionDanger')
      remove.append(textButton('删除这条路由',async()=>{
        if(!await confirmSheet('删除「'+g.name+'」？','正在使用它的会话要另选模型，其他路由里改走它的时段例外会一起删除。','删除'))return
        if(await update({action:'removeGroup',id:g.id})){openGroup=null;render()}
      },'mcDanger'))
      pane.append(remove)
    }
    function addHours(g,others){
      sheet('添加时段','small',({body,footer,close:end})=>{
        const times=Array.from({length:48},(_,i)=>({value:String(i*30),label:clock(i*30)}))
        const from=picker('从',times,{value:'1320',search:99}),to=picker('到',times,{value:'480',search:99})
        const target=picker('改走',others.map(x=>({value:x.id,label:x.name})))
        const picks=days.map((d,i)=>{
          const b=node('button',d,'mcDay')
          b.type='button'
          b.setAttribute('aria-pressed','false')
          b.setAttribute('aria-label','星期'+d)
          b.onclick=()=>b.setAttribute('aria-pressed',String(b.getAttribute('aria-pressed')!=='true'))
          return [b,i]
        })
        const week=node('div',null,'mcDays'),pair=node('div',null,'mcPair'),wrong=node('p','开始和结束不能是同一个时刻。','mcProblem')
        week.append(...picks.slice(1).map(x=>x[0]),picks[0][0])
        pair.append(field('从',from),field('到',to))
        wrong.hidden=true
        body.append(wrong,pair,field('星期',week,'不选就是每天；跨午夜的时段按开始那一天算。'),field('改走',target))
        footer.append(textButton('取消',()=>end()),textButton('添加',()=>{
          if(from.value===to.value){wrong.hidden=false;return}
          end()
          save(g,{hours:[...plain(g).hours,{from:Number(from.value),to:Number(to.value),
            days:picks.filter(x=>x[0].getAttribute('aria-pressed')==='true').map(x=>x[1]),group:target.value}]})
        },'primary'))
      })
    }
  read().then(()=>{if(!isClosed()&&!embedded)(rail.querySelector('[aria-current=true]')||rail.querySelector('button'))?.focus({preventScroll:true})})
    .catch(e=>{if(!isClosed())fail(explain(e))})
  return {
    promise,
    close,
    reload:()=>{if(!isClosed())read().catch(e=>{if(!isClosed())fail(explain(e))})},
    focusRoute:next=>{if(!isClosed()&&next){selected=next;openGroup=null;if(data)render()}}
  }
}

/** Modal configuration centre (used in detached windows or direct authority calls). */
export function centre(opts){ return buildCentre(opts).promise }

/** Embedded configuration centre mounted inside the full-screen Settings page. */
export function mountCentre(opts){ return buildCentre(opts) }

/** The model of one conversation, beside its composer. Resolves with the next view to open, or a boolean. */
export function choose({call,explain,register,session,anchor,focus}){
  return new Promise(resolve=>{
    const opened=performance.now()
    let data,closed=false,waiting=false,at=-1,options=[]
    const dialog=node('dialog',null,'modelPicker')
    dialog.setAttribute('aria-label','选择模型')
    const problem=node('p',null,'mcProblem')
    problem.hidden=true
    problem.setAttribute('role','alert')
    const list=node('div',null,'mpList'),foot=node('div',null,'mpFoot')
    list.setAttribute('role','listbox')
    list.setAttribute('aria-label','模型')
    list.tabIndex=-1
    const find=searchBox('搜索模型',term=>{if(data)fill(term)})
    find.box.hidden=true
    dialog.append(find.box,problem,list,foot)
    function close(value=false){
      if(closed)return
      closed=true
      removeEventListener('resize',place)
      closePopup()
      register(null)
      if(dialog.open)dialog.close()
      dialog.remove()
      resolve(value)
    }
    register(()=>close())
    dialog.oncancel=e=>{e.preventDefault();if(!closePopup(true))close()}
    dialog.addEventListener('close',()=>close(false))
    backdropClose(dialog,()=>close())
    document.body.append(dialog)
    dialog.showModal()
    function place(){
      if(closed||!anchor)return
      const edge=10,gap=6,w=dialog.offsetWidth
      dialog.style.left=Math.max(edge,Math.min(innerWidth-w-edge,anchor.right-w))+'px'
      const above=anchor.top-gap-edge,below=innerHeight-anchor.bottom-gap-edge
      if(above>=300||above>=below){
        dialog.style.maxHeight=Math.min(520,Math.max(240,above))+'px'
        dialog.style.top='auto'
        dialog.style.bottom=Math.max(edge,innerHeight-anchor.top+gap)+'px'
      }else{
        dialog.style.maxHeight=Math.min(520,Math.max(240,below))+'px'
        dialog.style.top=Math.min(innerHeight-250,anchor.bottom+gap)+'px'
        dialog.style.bottom='auto'
      }
    }
    function mark(i){
      options[at]?.el.classList.remove('active')
      at=i
      const now=options[i]
      find.item.setAttribute('aria-activedescendant',now?.el.id||'')
      now?.el.classList.add('active')
      now?.el.scrollIntoView({block:'nearest'})
    }
    async function apply(model,effort,keep){
      if(waiting||closed)return
      waiting=true
      problem.hidden=true
      dialog.setAttribute('aria-busy','true')
      try{
        // D-40. Switching models carries the conversation's visible history automatically like Cindy.
        const payload={session,expected:data.seq,model:model.id,external:model.external,references:[],all:data.history.length>0}
        if(model.reasoningEfforts?.length||model.source==='provider'||model.source==='group'){
          payload.setReasoningEffort=true
          payload.reasoningEffort=effort||null
        }
        await call('route',payload)
        if(!keep){close(true);return}
        data=await call('handoff',{session})
        if(!closed){fill(find.item.value.trim().toLocaleLowerCase());footer()}
      }catch(e){
        if(!closed){problem.textContent=explain(e);problem.hidden=false}
      }finally{waiting=false;dialog.removeAttribute('aria-busy')}
    }
    const usable=m=>m.key!=='missing'&&(!m.disabled&&!m.suspended||m.id===data.model)
    function fill(term=''){
      options=[]
      list.replaceChildren()
      const groups=new Map()
      for(const m of data.models){
        if(term&&!searchable(m).includes(term))continue
        if(!groups.has(m.provider))groups.set(m.provider,[])
        groups.get(m.provider).push(m)
      }
      const order=[...groups].sort(([a],[b])=>(b==='group')-(a==='group'))
      for(const [provider,models] of order){
        const first=models[0],head=node('div',null,'mpGroup')
        head.append(node('span',first.providerLabel))
        if(first.source==='provider')head.append(node('small',host(first.destination.split(' · ').at(-1))))
        list.append(head)
        if(first.source!=='group'&&models.every(m=>m.key==='missing')){
          const b=textButton('还没有保存密钥，去填写',()=>close({view:'models',focus:provider}),'mpMissing')
          b.append(icon('right'))
          list.append(b)
          continue
        }
        for(const m of models){
          const el=node('div',null,'mpRow'),text=node('span',null,'mcRowText'),now=m.id===data.model
          el.id='modelOption-'+options.length
          el.setAttribute('role','option')
          el.setAttribute('aria-selected',String(now))
          el.dataset.model=m.id
          const title=node('span',m.modelName)
          if(m.suspended)title.append(node('span','提供方已停用','mcTag warn'))
          else if(m.disabled)title.append(node('span','已停用','mcTag warn'))
          else if(m.hidden)title.append(node('span','已隐藏','mcTag'))
          text.append(title)
          if(m.source==='group')text.append(node('small',m.description?m.description+' · '+m.sources.length+' 个来源':m.sources.length?[...new Set(m.sources.map(s=>s.providerLabel))].join('、')+
            ' · '+m.sources.length+' 个来源':'还没有来源'))
          el.append(m.source==='group'?routeAvatar('small'):avatar(m.providerLabel||m.modelName,'small',m.provider),text)
          el.append(node('small',m.external&&m.source!=='group'?size(m.capacity):'','mpMeta'))
          el.append(icon('check'))
          const entry={el,m,disabled:!usable(m)}
          if(entry.disabled)el.setAttribute('aria-disabled','true')
          el.onpointermove=()=>{const i=options.indexOf(entry);if(i!==at&&!entry.disabled)mark(i)}
          // A double click on the composer's button must not fall through to a destination.
          el.onclick=e=>{if(e.isTrusted&&!entry.disabled&&performance.now()-opened>250)take(entry)}
          options.push(entry)
          list.append(el)
        }
      }
      if(!list.children.length){
        if(term)list.append(node('p','没有匹配的模型。','uiEmpty'))
        else{
          const box=node('div',null,'mcBlank')
          box.append(node('h3','还没有可用模型'),node('p','先接入一个模型提供方，再回到这里选择。'),
            textButton('添加模型提供方',()=>close({view:'models'}),'primary','plus'))
          list.append(box)
        }
      }
      const current=options.findIndex(o=>o.m.id===(focus||data.model))
      mark(current>=0&&!term?current:options.findIndex(o=>!o.disabled))
    }
    function take({m}){
      if(m.id===data.model&&(data.authorized||!m.external))close(true)
      else apply(m,m.id===data.model?data.effort:null)
    }
    function footer(){
      foot.replaceChildren()
      if(!data.models.length){requestAnimationFrame(place);return}
      const now=data.models.find(m=>m.id===data.model)
      if(now&&now.reasoningEfforts.length&&data.authorized){
        const follow=now.defaultReasoningEffort?'默认（'+effortName(now.defaultReasoningEffort)+'）':'默认'
        const effort=picker('推理强度',[{value:'',label:follow},...now.reasoningEfforts.map(value=>({value,label:effortName(value)}))],
          {value:data.effort||'',align:'end',width:'112px',onchange:value=>apply(now,value,true)})
        const line=node('div',null,'mpLine')
        line.append(node('span','推理强度'),effort)
        foot.append(line)
      }
      const manage=textButton('管理模型提供方',()=>close({view:'models'}),'mpManage','sliders')
      foot.append(manage)
      requestAnimationFrame(place)
    }
    dialog.addEventListener('keydown',e=>{
      if(e.isComposing||![find.item,list].includes(e.target)||!e.isTrusted)return
      const move=step=>{
        for(let i=at+step;i>=0&&i<options.length;i+=step)if(!options[i].disabled){mark(i);return}
      }
      if(e.key==='ArrowDown')move(1)
      else if(e.key==='ArrowUp')move(-1)
      else if(e.key==='Enter'){if(options[at]&&!e.repeat)take(options[at])}
      else return
      e.preventDefault()
    })
    addEventListener('resize',place)
    list.append(node('p','正在读取…','uiEmpty'))
    place()
    call('handoff',{session}).then(result=>{
      if(closed)return
      data=result
      find.box.hidden=data.models.length<=3
      fill(find.item.value.trim().toLocaleLowerCase())
      footer()
      place()
      ;(find.box.hidden?list:find.item).focus({preventScroll:true})
    }).catch(e=>{if(!closed){list.replaceChildren();problem.textContent=explain(e);problem.hidden=false}})
  })
}
