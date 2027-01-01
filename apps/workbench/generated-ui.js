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
  caption.append(symbol('sparkle'),node('span','Agent 画的'))
  section.setAttribute('aria-label','Agent 画的')
  const surface=node('div',null,'generatedUiSurface')
  const status=node('p',null,'generatedUiStatus')
  status.setAttribute('role','status')
  status.hidden=true
  function report(text){status.textContent=text;status.hidden=!text}
  function propose({userMessage}){
    // A selection supplies only the visible words, never a tool, target, context or approval.
    if(!section.isConnected||session!==owner||!owner||!state||aborted||opening||starting)return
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
  }catch{
    // Never leave a partially mounted surface, or replace the answer text with a rendering error.
    section.remove()
  }
}
