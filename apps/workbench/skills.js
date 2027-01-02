// R-13, D-40. Skills are chosen for the next send via new-session recommendations or /.
// Listing the catalogue is app wide and writes nothing (D-27); the choice drops on switch or send.
let catalog=null,skill=null,loadingSkills=null,skillsEpoch=0
// Skills R-8, R-10. Stable id of the signed skills-creator resource, independent of its label.
const creatorId='f72c4bf062e09f63bc4721b75c9ccb647fecda52030d6cf3ce7497da3353e815'
// D-48. What to type once a skill is picked. Any other skill falls back to the general wording.
const skillHints={
  [creatorId]:'说说想做什么技能、什么时候用，以及你希望得到的结果',
  'longe-define-requirements':'说一句想要什么，或者哪里不对劲',
  'longe-find-holes':'贴上方案，或用 @ 选一个文件',
  'longe-verify-result':'说要验收哪件事，可用 @ 带上当初的要求'
}
async function loadSkills(force=false){
  if(loadingSkills&&!force)return loadingSkills
  const epoch=++skillsEpoch
  const run=(async()=>{
    const next=await call('skills',{})
    if(aborted||epoch!==skillsEpoch)return
    if(skill&&!skill.library&&(next.catalog!==catalog?.catalog||!next.skills.some(x=>x.digest===skill.digest)))pick(null)
    catalog=next
  })().finally(()=>{if(loadingSkills===run)loadingSkills=null})
  loadingSkills=run
  return run
}
// Skills R-2 and R-5. Each slash menu owns its read, even if the same text is
// typed again. Only a selection sends a ticket. No document or script comes to the page.
let libraryMenu=null,libraryView=null,libraryHistory=null,historyView=null
function libraryKnown(stamp){
  return libraryHistory?.some(row=>row.library.provider===stamp.provider&&row.id===stamp.id&&row.digest===stamp.digest)
}
async function libraryRows(history=false){
  const view=history?(historyView??=id()):(libraryView??=id())
  const result=await call('skills',{library:true,view})
  return result.library||[]
}
// S-8 / A-29. Called under the same navigation lock as a new conversation. Use the
// live catalogue just like the slash menu, never a name match or a cached ticket.
async function startSkillCreation(provider){
  const prior=session
  nextSeat='longe'
  await choose(null)
  if(aborted||queuedOpen||pending||conflict||!session||session===prior)return
  const owner=session
  const items=await libraryRows().catch(()=>[])
  if(aborted||session!==owner||queuedOpen||skill||state?.readOnly||state?.hasTurns||activeAgentId()!=='longe')return
  const creator=items.find(item=>item.id===creatorId&&item.library?.provider===provider)
  if(!creator){
    alertBox('未选中 skills-creator。请在技能库启用这个随附技能，并在应用管理中检查工作台与技能库的接线。')
    return
  }
  pick(creator)
  takeFocus()
}
function forgetLibrary(){libraryMenu=null}
function slashLibrary(){
  if(activeAgentId()!=='longe'||state?.tutorial){forgetLibrary();return null}
  if(libraryMenu&&libraryMenu.session===session)return libraryMenu
  const issued=libraryMenu={session,items:[],loading:true}
  libraryRows().then(items=>{
    if(libraryMenu===issued)issued.items=items
  }).catch(()=>{}).finally(()=>{
    if(aborted||libraryMenu!==issued||session!==issued.session||activeAgentId()!=='longe')return
    issued.loading=false
    if(document.activeElement===input&&suggestDismissedValue!==input.value)suggestions(true)
  })
  return issued
}
// R-14. The stamp in the history is the original basis. A digest that the current catalogue no
// longer lists stays readable and is never redone with a newer version.
function skillNote(stamp){
  const known=stamp.provider?libraryKnown(stamp):catalog?.skills.some(x=>x.digest===stamp.digest)
  const gap=known==null?' · 目录暂不可用，仍可查看原记录':known?'':' · 当前目录没有这个版本，历史仍可读，不会用新版重做'
  return node('small',(stamp.provider?'技能库 · ':'技能 · ')+stamp.label+(stamp.version?' '+stamp.version:'')+' · 摘要 '+stamp.digest.slice(0,8)+
    ' · 未使用教程'+gap,'skillNote')
}
function skillSummary(item){
  const parts=item.description.split('。').map(s=>s.trim()).filter(Boolean)
  const first=parts[0]===item.label&&parts[1]?parts[1]:parts[0]||''
  return first?first+'。':''
}
function renderSkillSuggestions(){
  const host=$('skillSuggestions')
  if(!host)return
  const show=!!state&&!state.hasTurns&&!state.tutorial&&!state.readOnly&&!isLocalAgent(activeAgentId())&&!!catalog?.skills?.length
  host.hidden=!show
  if(!show)return
  const head=node('div',null,'skillHead')
  head.append(node('span','推荐技能 · 语义化软件设计'),node('small','输入 / 可随时调用'))
  const list=node('div',null,'skillList')
  list.setAttribute('role','group')
  list.setAttribute('aria-label','推荐技能')
  for(const item of catalog.skills){
    const chosen=skill?.digest===item.digest
    const row=node('button',null,'skillRow')
    row.type='button'
    row.dataset.skill=item.id
    row.setAttribute('aria-pressed',String(chosen))
    row.append(symbol('sparkle'),node('span',item.label,'skillTitle'),
      node('span',skillSummary(item),'skillDesc'))
    row.onclick=guard(()=>{
      pick(chosen?null:item)
      input.focus({preventScroll:true})
    })
    list.append(row)
  }
  if(reviewAllowed())head.replaceChildren(node('span','推荐技能 · 语义化软件设计'),reviewStartButton())
  host.replaceChildren(head,list)
}
function syncActiveTags(){
  $('activeTags').hidden=$('skillChip').hidden&&($('planCarryChip')?.hidden??true)&&($('resourceChip')?.hidden??true)&&($('resourceWriteChip')?.hidden??true)&&($('pendingOrgChip')?.hidden??true)&&($('liupeiBar')?.hidden??true)
}
function renderSkill(){
  const active=!!skill
  $('skillChip').hidden=!active
  syncActiveTags()
  if(active){
    $('skillName').textContent=skill.label
    $('skillChip').title=(skill.library?'技能库 · ':'')+skill.label+' '+skill.version+' · 只用于这一次发送，能不能改文件看当前的访问权限'
  }
  renderSkillSuggestions()
}
function pick(next){
  skill=next
  renderSkill()
  updatePlaceholder()
  actions()
}
