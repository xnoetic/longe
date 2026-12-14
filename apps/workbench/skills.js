// R-13. Semantic design is chosen by the user for the next send only. Listing the catalogue is
// app wide and writes nothing (D-27); the choice is dropped on session switch, stop or acceptance.
let catalog=null,skill=null
async function loadSkills(){
  catalog=await call('skills',{})
  if(skill&&!catalog.skills.some(x=>x.digest===skill.digest))pick(null)
}
// R-14. The stamp in the history is the original basis. A digest that the current catalogue no
// longer lists stays readable and is never redone with a newer version.
function skillNote(stamp){
  const missing=catalog&&!catalog.skills.some(x=>x.digest===stamp.digest)
  return node('small','语义设计 · '+stamp.label+' '+stamp.version+' · 摘要 '+stamp.digest.slice(0,8)+
    (missing?' · 当前目录没有这个版本，历史仍可读，不会用新版重做':''),'skillNote')
}
function renderSkill(){
  $('design').setAttribute('aria-pressed',String(!!skill))
  $('skillInfo').hidden=!skill
  if(!skill||!state)return
  const s=state
  const abilities=[s.sources.length?'读取所选材料':'',s.canWrite&&s.target?'可提议修改 '+s.target:''].filter(Boolean)
  $('skillLines').replaceChildren(
    node('b','语义设计 · '+skill.label+' '+skill.version+' · 摘要 '+skill.digest.slice(0,8)),
    node('span','依据　'+(s.sources.length?s.sources.map(m=>m.name).join('、'):'只用输入的内容')),
    node('span','候选产物　'+skill.outputs.join('、')),
    node('span','能力　'+(abilities.join('、')||'只读，不写文件')),
    node('span','模式　'+(s.external?'在线模型 '+s.label:'离线练习，不调用模型')))
}
function pick(next){
  skill=next
  renderSkill()
  actions()
}
async function designer(){
  if(!catalog)await loadSkills()
  const rows=$('skills')
  const options=[{label:'普通对话',description:'不使用技能，按原要求直接回答。'},...catalog.skills]
  rows.replaceChildren(...options.map(item=>{
    const b=node('button',item.label+(item.version?' '+item.version:''))
    b.type='button'
    b.setAttribute('role','radio')
    b.setAttribute('aria-checked',String(item.id?skill?.digest===item.digest:!skill))
    b.append(node('small',item.description.split('。')[0]+'。'))
    if(item.outputs)b.append(node('small','候选产物　'+item.outputs.join('、')))
    b.onclick=()=>{pick(item.id?item:null);$('designer').close();input.focus({preventScroll:true})}
    return b
  }))
  $('designer').showModal()
  rows.querySelector('[aria-checked=true]')?.focus()
}
