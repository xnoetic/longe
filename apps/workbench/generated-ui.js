// S-100..S-102, R-68. Only the host's completed answer field reaches this renderer.
// The signed workbench already runs in an opaque, offline application frame. Shadow DOM
// isolates styles, while the renderer only accepts data and receives no service bridge.
const generatedUiViews=new Map()
function clearGeneratedUi(){
  for(const view of generatedUiViews.values())view.destroy()
  generatedUiViews.clear()
}
function clearGeneratedUiStatus(){
  for(const section of generatedUiViews.keys()){
    const status=section.querySelector('.generatedUiStatus')
    if(status){status.textContent='';status.hidden=true}
  }
}
function attachGeneratedUi(block,entry){
  const {kind,ui}=entry.item
  if(kind!=='answer'||typeof ui!=='string'||!ui||ui.length>32768)return
  const owner=session
  const section=node('section',null,'generatedUi')
  const caption=node('div',null,'generatedUiCaption')
  const source=node('span',null,'generatedUiSource')
  source.append(symbol('sparkle'),node('span','Agent 画的'))
  caption.append(source)
  section.setAttribute('aria-label','Agent 画的')
  const surface=node('div',null,'generatedUiSurface')
  const status=node('p',null,'generatedUiStatus')
  status.setAttribute('role','status')
  status.hidden=true
  function report(text){status.textContent=text;status.hidden=!text}
  const current=()=>section.isConnected&&generatedUiViews.has(section)&&owner&&session===owner&&state?.session===owner&&!aborted&&!opening&&!starting
  // D-137, R-72. These actions belong to the workbench, outside the model's component tree.
  // Capture just the values at the moment of the click. Only the Host can review and commit a copy.
  function addCopyActions(view){
    if(typeof window.Longe?.copyGeneratedUi!=='function')return
    const actions=node('div',null,'generatedUiActions')
    const keep=button('留着',event=>copy(event,'keep'))
    const send=button('送到白板',event=>copy(event,'send'))
    actions.append(keep,send)
    caption.append(actions)
    let copying=false
    async function copy(event,action){
      if(!event.isTrusted||copying||!current())return
      if(spacePaused())return report('存储已暂停，请先检查本机存储。')
      copying=true
      keep.ariaDisabled=send.ariaDisabled='true'
      report('')
      const failed=action==='keep'?'没能留在案头，请重试。':'没能送到白板，请检查白板是否可用。'
      try{
        const result=await window.Longe.copyGeneratedUi(action,owner,entry.seq,JSON.stringify(view.state))
        if(!current())return
        if(result?.cancelled)return report('已取消')
        report(result?.ok?(action==='keep'?'已留在案头':'已送到白板'):failed)
      }catch{
        if(current())report(failed)
      }finally{
        copying=false
        keep.ariaDisabled=send.ariaDisabled=null
      }
    }
  }
  function propose({userMessage}){
    // A selection supplies only the visible words, never a tool, target, context or approval.
    if(!current())return
    if(typeof userMessage!=='string'||!userMessage.trim()||userMessage.length>input.maxLength||userMessage.includes('\0')){
      report('这段话无法放入输入框。');return
    }
    if(sending||presenting||pending||composing||state.busy||state.readOnly||state.archived||state.orphan||
        input.readOnly||input.disabled||spacePaused()){
      report('现在无法填写草稿，请稍后再试。');return
    }
    if(input.value||(!dirty&&!saving&&state.draft)||conflict||draftFiles().length||materialCards.length||adding.length){
      report('请先处理输入框里的草稿');return
    }
    input.value=userMessage
    queueSave()
    report('已放入输入框，尚未发送。')
    input.focus({preventScroll:true})
  }
  try{
    const message=JSON.parse(ui)
    const spec=message?.createSurface
    if(message?.version!=='1.0'||spec?.catalogId!==baiciRenderer.catalogId||!Array.isArray(spec.components))return
    const tree=surface.attachShadow({mode:'open'})
    const style=document.createElement('style')
    style.textContent=baiciRenderer.style
    const panel=node('div',null,'slab')
    tree.append(style,panel)
    section.append(caption,surface,status)
    block.append(section)
    const view=baiciRenderer.mount(panel,spec,{onAction:propose,onChange:()=>report('')})
    generatedUiViews.set(section,view)
    addCopyActions(view)
  }catch{
    // Never leave a partially mounted surface, or replace the answer text with a rendering error.
    section.remove()
  }
}
