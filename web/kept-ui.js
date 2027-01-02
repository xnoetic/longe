// R-104. Only the host asks where to put the current values. A caller cannot pick a board,
// mint a component, supply code, or get a list of the owner's previously kept surfaces.
export function createSurfaceCopies({api,node,button,modal,close,notice,report,theme,delivered}) {
  const dialog=document.getElementById('modal')
  const send=(action,data={})=>api('surfaces',{...data,action})
  let choosing=false, selection=0
  // R-104. Edits that were not saved stay here, in this window only, until they are saved or the copy is removed.
  const drafts=new Map()
  const errorText=error=>({
    STALE:'这份内容刚在别处改过，请重新打开。',
    CONFLICT:'这份内容刚在别处改过，请重新打开。',
    DISABLED:'请先在应用管理里启用思维白板。',
    NO_APP:'请先在应用管理里打开思维白板。',
    PROVIDER_STOPPED:'请先在应用管理里打开思维白板。',
    READ_ONLY:'内容暂时无法读取，原件已保留。',
    CAPTURE_TOO_LARGE:'内容太大，无法保存。',
    BAD_INPUT:'请检查填写的内容。',
    OFFLINE:'没有收到保存结果，请先查看目标位置。'
  })[error.code]||error.message||'没能保存，请稍后再试。'
  function field(label,widget){
    const group=node('label',null,'surfaceField');group.append(node('span',label),widget);return group
  }
  function errorIn(target,error){target.textContent=errorText(error);target.hidden=false}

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
      const choose=node('select');choose.id='surfaceBoard'
      const intro=node('p',board?'复制整张界面和当前值。以后在白板上修改，不影响原对话。':'保存当前填写的值。下次从案头打开，可以接着用。')
      const group=node('div',null,'surfaceForm');group.append(intro)
      if(board){
        choose.append(new Option(targets.length?'请选择一块白板':'还没有可用的白板',''))
        for(const target of targets) choose.append(new Option(target.name,target.id))
        choose.disabled=!targets.length
        group.append(field('目标白板',choose))
        if(!targets.length)group.append(node('p','请先在思维白板里新建一块白板。','surfaceNote'))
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
          dialog.removeEventListener('close',cancelled)
          dialog.removeEventListener('cancel',onCancel)
          dismiss.disabled=false
          resolve(result)
        }
        function cancelled(){finish({cancelled:true})}
        function onCancel(event){if(pending)event.preventDefault()}
        const cancel=button('取消',()=>{if(!pending)close()},'secondary')
        const confirm=button(board?'送到白板':'留着',async event=>{
          if(!event.isTrusted||blocked||settled||pending||!group.isConnected||!dialog.open)return
          if(!current()){close();cancelled();return}
          const target=targets.find(t=>t.id===choose.value)
          if(!name.value.trim()||board&&!target)return
          pending=true;sync();error.hidden=true
          try{
            const result=await send(action,{...origin,requestId,confirmed:true,title:name.value.trim(),
              ...(board?{boardId:target.id,boardRevision:target.revision}:{})})
            // The saved receipt is final even if a second window closes before its refresh hint.
            if(board)try{delivered({boardId:result.boardId,revision:result.revision,cardId:result.cardId})}catch{/* refreshed on next open */}
            finish({ok:true});if(group.isConnected)close()
          }catch(err){
            pending=false;sync();errorIn(error,err)
            if(['STALE','CONFLICT','OFFLINE','PROVIDER_FAILED'].includes(err.code))blocked=confirm.disabled=true
          }
        },'primary')
        function sync(){
          name.disabled=cancel.disabled=dismiss.disabled=pending
          choose.disabled=pending||!targets.length
          confirm.disabled=blocked||pending||!name.value.trim()||board&&!choose.value
        }
        name.oninput=choose.onchange=sync
        dialog.addEventListener('close',cancelled,{once:true})
        dialog.addEventListener('cancel',onCancel)
        modal(board?'送到白板':'留在案头',[group],[cancel,confirm]);sync()
        if(board)choose.focus();else name.select()
      })
    }catch(error){
      if(current()&&!dialog.open)modal(action==='send'?'无法送到白板':'无法留在案头',[node('p',errorText(error))],[button('知道了',close,'primary')])
      return {ok:false}
    }finally{choosing=false}
  }

  async function list(){
    const mine=++selection
    const {items}=await send('list')
    if(mine!==selection)return
    const area=node('div',null,'keptList')
    if(!items.length)area.append(node('p','在回答的界面旁点「留着」，就能从这里继续使用。'))
    for(const item of items){
      const row=button(null,()=>open(item.id),'keptOpen')
      row.append(node('span',item.title),node('span','打开'))
      area.append(row)
    }
    modal('留着的界面',[area])
  }
  let source
  async function runtime(){
    if(source)return source
    const response=await fetch('/baici.generated.js',{credentials:'omit',cache:'no-store',redirect:'error'})
    if(!response.ok)throw new Error('未能加载随附组件。')
    source=await response.text()
    return source
  }
  async function open(id){
    const mine=++selection
    const [item,renderer]=await Promise.all([send('read',{id}),runtime()])
    if(mine!==selection||!dialog.open)return
    const frame=node('iframe');frame.id='keptFrame';frame.title=item.title
    frame.setAttribute('sandbox','allow-scripts');frame.referrerPolicy='no-referrer'
    const area=node('div',null,'keptArea'),hint=node('p',null,'surfaceNote')
    hint.setAttribute('role','status');hint.textContent='正在打开…';area.append(frame,hint)
    const channel=new MessageChannel(),port=channel.port1
    let draft=drafts.get(id)
    const outdated=draft&&draft.revision!==item.revision
    if(outdated){drafts.delete(id);draft=undefined}
    let values=draft?.state??null,revision=item.revision,writing=false,changed=0,available=true
    const remove=button('移除',()=>{
      if(writing)return
      release()
      const confirm=button('确认移除',async()=>{
        if(confirm.disabled)return
        confirm.disabled=true
        try{await send('remove',{id,revision,confirmed:true});drafts.delete(id);close();notice('已从案头移除。')}
        catch(error){errorIn(warn,error)}
      },'primary')
      const warn=node('p',null,'surfaceCaution');warn.hidden=true
      modal('从案头移除「'+item.title+'」？',[node('p','原回答和已送到白板的副本不受影响。'),warn],[button('取消',()=>open(id),'secondary'),confirm])
    },'secondary')
    const save=button('保存',async()=>{
      if(writing||values===null||!available)return
      const before=changed,submitted=values
      let savedOk=false
      save.disabled=remove.disabled=back.disabled=writing=true
      try{
        const saved=await send('save',{id,revision,confirmed:true,state:submitted})
        // The dialog may have closed meanwhile. What was just saved is no longer a draft.
        const left=drafts.get(id)
        if(left?.state===submitted)drafts.delete(id)
        else if(left)left.revision=saved.revision
        if(!available)return
        revision=saved.revision;savedOk=true;hint.textContent=changed===before?'已保存。':'还有改动没有保存。'
      }catch(error){errorIn(hint,error)}
      finally{writing=false;remove.disabled=back.disabled=false;save.disabled=savedOk&&changed===before}
    },'primary')
    save.disabled=values===null
    const back=button('返回列表',()=>{release();return list()},'secondary')
    function release(){
      available=false;port.close();dialog.removeEventListener('close',release);frame.onload=null;frame.remove()
    }
    port.onmessage=({data})=>{
      if(!available||!frame.isConnected||!dialog.open)return
      if(data?.failed){hint.textContent='暂时无法显示，原内容已保留。';return}
      if(data?.height)frame.style.height=Math.max(150,Math.min(720,data.height))+'px'
      if(data?.ready)hint.textContent=draft?'有改动尚未保存。':outdated?'这份内容在别处改过，之前没保存的改动已放弃。':'修改后点「保存」，只更新案头这一份。'
      if(typeof data?.state==='string'){
        values=data.state;changed++;drafts.set(id,{revision,state:values});save.disabled=writing;hint.textContent='有改动尚未保存。'
      }
    }
    frame.onload=()=>{
      frame.onload=null
      frame.contentWindow.postMessage({ui:item.ui,state:values,dark:theme()},'*',[channel.port2])
    }
    // The sandbox gets no account, app, or communication bridge. Its only port carries local state and height.
    frame.srcdoc='<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src \'none\';script-src \'unsafe-inline\';style-src \'unsafe-inline\';base-uri \'none\';form-action \'none\'"><style>body{margin:0}</style><body><div id="surface"></div><script>'+renderer+'\n;('+isolated.toString()+')()<\/script></body></html>'
    modal(item.title,[area],[remove,back,save])
    dialog.addEventListener('close',release,{once:true})
  }
  return {copy,list:()=>list().catch(report)}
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
