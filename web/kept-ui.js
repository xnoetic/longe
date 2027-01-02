// R-104, R-111, D-150. Only the host asks where to put the current values or packs a kept surface.
// A caller cannot pick a board, mint a component, supply code, pack, install, or list kept surfaces.
import { picker, closePopup } from './controls.js'

const NEW_BOARD = '__new__'

function nextBoardName(targets) {
  const used = new Set((targets || []).map(t => (t.name || '').trim()))
  for (let i = 1; i < 1000; i++) {
    const candidate = '白板 ' + i
    if (!used.has(candidate)) return candidate
  }
  return '新建白板'
}

export function createSurfaceCopies({api,node,button,modal,close,notice,report,theme,delivered,review,openApp,onChanged}) {
  const dialog=document.getElementById('modal')
  const send=(action,data={})=>api('surfaces',{...data,action})
  let choosing=false, selection=0
  // R-104. Edits that were not saved stay here, in this window only, until they are saved or the copy is removed.
  const drafts=new Map()
  const errorText=error=>({
    STALE:'这份内容刚在别处改过，请重新打开。',
    CONFLICT:'这份内容刚在别处改过，请重新打开。',
    DISABLED:'请先在应用管理里启用白板。',
    NO_APP:'请先在应用管理里打开白板。',
    PROVIDER_STOPPED:'请先在应用管理里打开白板。',
    DENIED:'当前无法在本机打包应用，请先检查本机打包设置。',
    STORAGE_PAUSED:'存储已暂停，请先检查本机存储。',
    READ_ONLY:'内容暂时无法读取，原件已保留。',
    CAPTURE_TOO_LARGE:'内容太大或白板数量已达上限，无法保存。',
    BAD_INPUT:'请检查填写的内容。',
    OFFLINE:'没有收到保存结果，请先查看目标位置。'
  })[error.code]||error.message||'没能保存，请稍后再试。'
  function field(label,widget){
    const group=node('label',null,'surfaceField');group.append(node('span',label),widget);return group
  }
  function controlField(label,widget){
    const group=node('div',null,'surfaceField');group.append(node('span',label),widget);return group
  }
  const packErrors={
    READ_ONLY:'当前档案只读，无法在本机打包做成应用。',
    DENIED:'当前无法在本机打包做成应用。',
    CAPTURE_TOO_LARGE:'内容太多，做成应用后会存不下，请继续在案头使用。'
  }
  function errorIn(target,error,special={}){target.textContent=special[error.code]||errorText(error);target.hidden=false}
  function notifyChanged(remote=true){ onChanged?.(remote) }

  async function copy({action,session,answerSeq,state},current){
    if(!['keep','send'].includes(action)||typeof session!=='string'||!/^[a-f0-9]{32}$/.test(session)||
       !Number.isSafeInteger(answerSeq)||answerSeq<=0||typeof state!=='string'||state.length>64*1024)
      return {ok:false}
    if(choosing||dialog.open||!current())return {cancelled:true}
    choosing=true
    try{
      const board=action==='send', origin={session,answerSeq,state}
      const preview=await send('prepare',origin)
      const targets=board?(await send('boards')).boards:[]
      if(dialog.open||!current())return {cancelled:true}
      const name=node('input');name.id='surfaceTitle';name.maxLength=60;name.value=preview.title;name.autocomplete='off'
      const intro=node('p',board?'复制整张界面和当前值。以后在白板上修改，不影响原对话。':'保存当前填写的值。卡片会直接摆上案头，下次点开就能接着用。')
      const group=node('div',null,'surfaceForm');group.append(intro)
      let choose=null, newBoardInput=null, boardNameField=null
      if(board){
        const options=[
          ...targets.map(target=>({value:target.id,label:target.name})),
          {value:NEW_BOARD,label:'新建白板',hint:'创建一块新白板并直接放入这张卡片',...(targets.length?{group:'新建'}:{})}
        ]
        // D-150 / R-104. Never pre-select an existing board; when no board exists yet, switch straight to creating one.
        choose=picker('目标白板',options,{
          value:targets.length?'':NEW_BOARD,
          placeholder:'选择一块白板，或新建白板',
          search:8
        })
        choose.id='surfaceBoard'
        choose.classList.add('surfaceBoardPicker')
        group.append(controlField('目标白板',choose))
        if(!targets.length)group.append(node('p','还没有白板，确认后将直接新建一块并送入卡片。','surfaceNote'))
        newBoardInput=node('input')
        newBoardInput.id='surfaceNewBoardName'
        newBoardInput.maxLength=80
        newBoardInput.value=nextBoardName(targets)
        newBoardInput.placeholder='例如：家装预算'
        newBoardInput.autocomplete='off'
        boardNameField=field('新白板名称',newBoardInput)
        boardNameField.hidden=choose.value!==NEW_BOARD
        group.append(boardNameField)
      }
      group.append(field('名称',name))
      if(preview.incognito)group.append(node('p','这是无痕会话。确认后会在'+(board?'白板':'案头')+'留下独立副本，关闭无痕会话不会清除它。','surfaceCaution'))
      const error=node('p',null,'surfaceCaution');error.setAttribute('role','alert');error.hidden=true;group.append(error)
      const requestId=crypto.randomUUID()
      return await new Promise(resolve=>{
        let pending=false,settled=false,blocked=false
        const dismiss=document.getElementById('dismiss')
        function finish(result){
          if(settled)return
          settled=true
          closePopup(false)
          dialog.removeEventListener('close',cancelled)
          dialog.removeEventListener('cancel',onCancel)
          dismiss.disabled=false
          resolve(result)
        }
        function cancelled(){finish({cancelled:true})}
        function onCancel(event){
          if(closePopup(true)){event.preventDefault();return}
          if(pending)event.preventDefault()
        }
        const cancel=button('取消',()=>{if(!pending){closePopup(false);close()}},'secondary')
        const confirm=button(board?'送到白板':'留着',async event=>{
          if(!event.isTrusted||blocked||settled||pending||!group.isConnected||!dialog.open)return
          if(!current()){close();cancelled();return}
          const creating=board&&choose.value===NEW_BOARD
          const target=board&&!creating?targets.find(t=>t.id===choose.value):null
          if(!name.value.trim())return
          if(board&&(creating?!newBoardInput.value.trim():!target))return
          closePopup(false)
          pending=true;sync();error.hidden=true
          try{
            const payload=board
              ?(creating
                ?{createBoard:true,boardName:newBoardInput.value.trim()}
                :{boardId:target.id,boardRevision:target.revision})
              :{}
            const result=await send(action,{...origin,requestId,confirmed:true,title:name.value.trim(),...payload})
            // The saved receipt is final even if a second window closes before its refresh hint.
            if(board)try{delivered({boardId:result.boardId,revision:result.revision,cardId:result.cardId,boardName:result.boardName})}catch{/* refreshed on next open */}
            else notifyChanged(true)
            finish({ok:true});if(group.isConnected)close()
          }catch(err){
            pending=false;sync();errorIn(error,err)
            if(['STALE','CONFLICT','OFFLINE','PROVIDER_FAILED'].includes(err.code))blocked=confirm.disabled=true
          }
        },'primary')
        function sync(){
          const creating=board&&choose.value===NEW_BOARD
          name.disabled=cancel.disabled=dismiss.disabled=pending
          if(choose)choose.disabled=pending
          if(newBoardInput)newBoardInput.disabled=pending
          if(boardNameField)boardNameField.hidden=!creating
          if(board)confirm.textContent=creating?'新建并送到白板':'送到白板'
          confirm.disabled=blocked||pending||!name.value.trim()||(board&&(creating?!newBoardInput.value.trim():!choose.value))
        }
        name.oninput=sync
        if(newBoardInput)newBoardInput.oninput=sync
        if(choose)choose.onchange=()=>{
          if(choose.value===NEW_BOARD&&!newBoardInput.value.trim())newBoardInput.value=nextBoardName(targets)
          sync()
          if(choose.value===NEW_BOARD){newBoardInput.focus();newBoardInput.select()}
        }
        dialog.addEventListener('close',cancelled,{once:true})
        dialog.addEventListener('cancel',onCancel)
        modal(board?'送到白板':'留在案头',[group],[cancel,confirm]);sync()
        if(board){
          if(choose.value===NEW_BOARD)newBoardInput.select()
          else choose.focus()
        }else name.select()
      })
    }catch(error){
      if(current()&&!dialog.open)modal(action==='send'?'无法送到白板':'无法留在案头',[node('p',errorText(error))],[button('知道了',close,'primary')])
      return {ok:false}
    }finally{choosing=false}
  }

  let source
  async function runtime(){
    if(source)return source
    const response=await fetch('/baici.generated.js',{credentials:'omit',cache:'no-store',redirect:'error'})
    if(!response.ok)throw new Error('未能加载随附组件。')
    source=await response.text()
    return source
  }

  function confirmRemove(item,onCancel){
    const confirm=button('确认移除',async()=>{
      if(confirm.disabled)return
      confirm.disabled=true
      try{
        await send('remove',{id:item.id,revision:item.revision,confirmed:true})
        drafts.delete(item.id)
        close()
        notifyChanged(true)
        notice('已从案头移除。')
      }catch(error){
        confirm.disabled=false
        errorIn(warn,error)
      }
    },'primary')
    const warn=node('p',null,'surfaceCaution');warn.hidden=true
    modal('从案头移除「'+item.title+'」？',[node('p','原回答和已送到白板的副本不受影响。'),warn],[
      button('取消',()=>onCancel?onCancel():close(),'secondary'),confirm
    ])
  }

  async function packFromDesk(item){
    if(!review)return
    try{
      const draft=drafts.get(item.id)
      const state=draft&&draft.revision===item.revision?draft.state:undefined
      const packed=await send('pack',{id:item.id,revision:item.revision,...(state!==undefined?{state}:{})})
      const removed=Array.isArray(packed.removedButtons)?packed.removedButtons:[]
      const note=removed.length
        ?'已移除无法在独立应用中使用的对话按钮：'+removed.join('、')+'。安装后原案头副本仍会保留。'
        :'由案头留存的界面机械打包，安装后作为独立应用运行并保存修改，原案头副本仍会保留。'
      review(packed.review,packed.package,'案头留存 · '+item.title,note)
    }catch(error){
      notice(packErrors[error.code]||errorText(error),true)
    }
  }

  async function open(id,countOpen=true){
    const mine=++selection
    const [item,renderer]=await Promise.all([send(countOpen?'open':'read',{id}),runtime()])
    if(mine!==selection)return
    const frame=node('iframe');frame.id='keptFrame';frame.title=item.title
    frame.setAttribute('sandbox','allow-scripts');frame.referrerPolicy='no-referrer'
    const area=node('div',null,'keptArea'),hint=node('p',null,'surfaceNote')
    hint.setAttribute('role','status');hint.textContent='正在打开…'
    const channel=new MessageChannel(),port=channel.port1
    let draft=drafts.get(id)
    const outdated=draft&&draft.revision!==item.revision
    if(outdated){drafts.delete(id);draft=undefined;notifyChanged(false)}
    let values=draft?.state??null,dirty=!!draft,revision=item.revision,writing=false,packing=false,changed=0,available=true
    const controls=[]
    function setBusy(busy){
      for(const btn of controls) btn.disabled=busy
      save.disabled=busy||!dirty
    }
    async function packAsApp(event){
      if(!event.isTrusted||writing||packing||!available||!review)return
      packing=true;setBusy(true);hint.className='surfaceNote';hint.textContent='正在打包应用…'
      try{
        const packed=await send('pack',{id,revision,...(values!==null?{state:values}:{})})
        if(!available)return
        const removed=Array.isArray(packed.removedButtons)?packed.removedButtons:[]
        const note=removed.length
          ?'已移除无法在独立应用中使用的对话按钮：'+removed.join('、')+'。安装后原案头副本仍会保留。'
          :'由案头留存的界面机械打包，安装后作为独立应用运行并保存修改，原案头副本仍会保留。'
        release()
        review(packed.review,packed.package,'案头留存 · '+item.title,note)
      }catch(error){
        if(!available)return
        packing=false;setBusy(false)
        hint.className='surfaceCaution';errorIn(hint,error,packErrors)
      }
    }
    // R-111. Show the 3-open reminder only for interactive surfaces that are neither dismissed nor installed.
    let promptBar=null
    if(item.installedAppKey){
      const bar=node('div',null,'surfaceInstalled')
      bar.append(node('span','已做成独立应用。'))
      if(openApp){
        const launch=button('打开应用',()=>{release();close();openApp(item.installedAppKey)},'secondary')
        controls.push(launch);bar.append(launch)
      }
      area.append(bar)
    }else if(item.shouldPrompt){
      promptBar=node('section',null,'surfacePrompt')
      promptBar.setAttribute('aria-label','做成应用提醒')
      const text=node('p','这张界面已打开 '+item.openCount+' 次，要做成独立应用吗？')
      const actions=node('div',null,'surfacePromptActions')
      const makeBtn=button('做成应用',packAsApp,'primary')
      const skipBtn=button('不用',async event=>{
        if(!event.isTrusted||writing||packing||!available)return
        writing=true;setBusy(true)
        try{
          await send('dismissPrompt',{id,revision,confirmed:true})
          if(!available)return
          promptBar.remove();promptBar=null
          if(footerPack)footerPack.hidden=false
          hint.className='surfaceNote';hint.textContent='不再对这张界面提醒做成应用。'+(dirty?'还有改动没有保存。':'')
          notifyChanged(true)
        }catch(error){
          if(available){hint.className='surfaceCaution';errorIn(hint,error)}
        }finally{
          if(available){writing=false;setBusy(false)}
        }
      },'secondary')
      controls.push(makeBtn,skipBtn)
      actions.append(skipBtn,makeBtn)
      promptBar.append(text,actions)
      area.append(promptBar)
    }
    area.append(frame,hint)
    const remove=button('移除',()=>{
      if(writing||packing)return
      release()
      confirmRemove({id,title:item.title,revision},()=>open(id,false))
    },'secondary')
    let footerPack=null
    if(item.interactive&&!item.installedAppKey&&review){
      footerPack=button('做成应用',packAsApp,'secondary')
      if(item.shouldPrompt)footerPack.hidden=true
      controls.push(footerPack)
    }
    const save=button('保存',async()=>{
      if(writing||packing||!dirty||!available)return
      const before=changed,submitted=values
      writing=true;setBusy(true)
      try{
        const saved=await send('save',{id,revision,confirmed:true,state:submitted})
        // The dialog may have closed meanwhile. What was just saved is no longer a draft.
        const left=drafts.get(id)
        if(left?.state===submitted)drafts.delete(id)
        else if(left)left.revision=saved.revision
        notifyChanged(true)
        if(!available)return
        revision=saved.revision;dirty=changed!==before;hint.className='surfaceNote';hint.textContent=dirty?'还有改动没有保存。':'已保存。'
      }catch(error){hint.className='surfaceCaution';errorIn(hint,error)}
      finally{if(available){writing=false;setBusy(false)}}
    },'primary')
    controls.push(remove)
    save.disabled=!dirty
    function release(){
      available=false;port.close();dialog.removeEventListener('close',release);frame.onload=null;frame.remove()
    }
    port.onmessage=({data})=>{
      if(!available||!frame.isConnected||!dialog.open)return
      if(data?.failed){hint.textContent='暂时无法显示，原内容已保留。';return}
      if(data?.height)frame.style.height=Math.max(150,Math.min(720,data.height))+'px'
      if(data?.ready)hint.textContent=draft?'有改动尚未保存。':outdated?'这份内容在别处改过，之前没保存的改动已放弃。':'修改后点「保存」，只更新案头这一份。'
      if(typeof data?.state==='string'){
        values=data.state;dirty=true;changed++;drafts.set(id,{revision,state:values});save.disabled=writing||packing
        hint.className='surfaceNote';hint.textContent='有改动尚未保存。'
        notifyChanged(false)
      }
    }
    frame.onload=()=>{
      frame.onload=null
      frame.contentWindow.postMessage({ui:item.ui,state:values,dark:theme()},'*',[channel.port2])
    }
    // The sandbox gets no account, app, or communication bridge. Its only port carries local state and height.
    frame.srcdoc='<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src \'none\';script-src \'unsafe-inline\';style-src \'unsafe-inline\';base-uri \'none\';form-action \'none\'"><style>body{margin:0}</style><body><div id="surface"></div><script>'+renderer+'\n;('+isolated.toString()+')()<\/script></body></html>'
    modal(item.title,[area],[remove,...(footerPack?[footerPack]:[]),save])
    dialog.addEventListener('close',release,{once:true})
    if(countOpen)notifyChanged(true)
  }
  return {
    copy,
    open:(id,countOpen=true)=>open(id,countOpen).catch(report),
    remove:item=>confirmRemove(item),
    pack:item=>packFromDesk(item),
    hasDraft:id=>drafts.has(id),
    list:()=>send('list')
  }
}

// Executed only in the sandbox, never interpolated with answer bytes.
function isolated(){
  window.addEventListener('message',event=>{
    if(event.source!==parent||!event.ports[0])return
    const port=event.ports[0]
    try{
      const spec=JSON.parse(event.data.ui).createSurface
      if(spec.catalogId!==baiciRenderer.catalogId)throw new Error()
      if(typeof event.data.state==='string')spec.dataModel=JSON.parse(event.data.state)
      document.documentElement.style.colorScheme=event.data.dark?'dark':'light'
      const tree=document.getElementById('surface').attachShadow({mode:'open'})
      const panel=document.createElement('div'),style=document.createElement('style')
      panel.className='slab';style.textContent=baiciRenderer.style+' .slab{border-radius:14px;box-shadow:none}.action{display:none}'
      tree.append(style,panel)
      baiciRenderer.mount(panel,spec,{onChange:state=>port.postMessage({state:JSON.stringify(state)})})
      new ResizeObserver(()=>port.postMessage({height:Math.ceil(panel.getBoundingClientRect().height)+2})).observe(panel)
      port.postMessage({ready:true})
    }catch{port.postMessage({failed:true})}
  },{once:true})
}
