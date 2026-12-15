// R-13. Semantic design is chosen by the user for the next send only. Listing the catalogue is
// app wide and writes nothing (D-27); the choice is dropped on session switch, stop or acceptance.
let catalog=null,skill=null
async function loadSkills(){
  const next=await call('skills',{})
  if(aborted)return
  if(skill&&(next.catalog!==catalog?.catalog||!next.skills.some(x=>x.digest===skill.digest)))pick(null)
  catalog=next
}
// R-14. The stamp in the history is the original basis. A digest that the current catalogue no
// longer lists stays readable and is never redone with a newer version.
function skillNote(stamp){
  const gap=!catalog?' · 目录暂不可用，仍可查看原记录':
    catalog.skills.some(x=>x.digest===stamp.digest)?'':' · 当前目录没有这个版本，历史仍可读，不会用新版重做'
  return node('small','语义设计 · '+stamp.label+' '+stamp.version+' · 摘要 '+stamp.digest.slice(0,8)+
    ' · 未使用教程'+gap,'skillNote')
}
function skillMode(s){
  if(!s.model)return '未选择模型，可先手工起草，发送前请选择模型'
  if(s.external===false)return '离线练习，不调用模型'
  if(!s.external)return '模型不可用，请重新选择'
  return '在线模型 '+s.label+(s.authorized?'':' · 未授权外发')
}
function renderSkill(){
  $('design').setAttribute('aria-pressed',String(!!skill))
  $('skillInfo').hidden=!skill
  if(!skill||!state)return
  const s=state
  const propose=s.external&&s.authorized&&s.canWrite&&s.target&&$('write').checked
  const abilities=[s.sources.length?'读取所选材料':'',propose?'可提议修改 '+s.target:'只读，不写文件'].filter(Boolean)
  $('skillLines').replaceChildren(
    node('b','语义设计 · '+skill.label+' '+skill.version+' · 摘要 '+skill.digest.slice(0,8)),
    node('span','依据　'+(s.sources.length?s.sources.map(m=>m.name).join('、'):'只用输入的内容')),
    node('span','候选产物　'+skill.outputs.join('、')),
    node('span','能力　'+abilities.join('、')),
    node('span','模式　'+skillMode(s)))
}
function pick(next){
  skill=next
  // R-18. 六辔 / 六辔 Agent and a semantic skill are alternatives for one request.
  if(next&&(method||executor==='liupei')){method=null;executor='longe';renderMethod()}
  renderSkill()
  actions()
}
async function designer(){
  const selected=session
  if(!catalog)await loadSkills()
  if(aborted||selected!==session||$('design').disabled||$('designer').open)return
  if(!catalog.skills.length)return alertBox('语义设计暂不可用，可以继续普通对话。')
  const rows=$('skills')
  const options=[{label:'普通对话',description:'不使用技能，按原要求直接回答。'},...catalog.skills]
  rows.replaceChildren(...options.map(item=>{
    const b=node('button',item.label+(item.version?' '+item.version:''))
    b.type='button'
    b.setAttribute('aria-pressed',String(item.id?skill?.digest===item.digest:!skill))
    b.append(node('small',item.description.split('。')[0]+'。'))
    if(item.outputs)b.append(node('small','候选产物　'+item.outputs.join('、')))
    b.onclick=()=>{
      $('designer').close()
      if(aborted||session!==selected||$('design').disabled)return
      pick(item.id?item:null)
      input.focus({preventScroll:true})
    }
    return b
  }))
  $('designer').showModal()
  rows.querySelector('[aria-pressed=true]')?.focus()
}
