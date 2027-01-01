// Skills S-9, R-13. The visible request is sent through the ordinary composer. Neither
// user drafts nor model-provided strings can select a different document or issue a write.
const skillLibraryUri='longe://app/ai.longe.skills'
const skillProviderNames={Universal:'通用目录',Claude:'Claude Code',Codex:'Codex',OpenCode:'OpenCode',Longe:'旧版 Longe',Cindy:'Cindy',CindyGlobal:'Cindy Global',Gemini:'Gemini CLI',Cursor:'Cursor',Copilot:'GitHub Copilot'}
let startingSkillReview=false
function reviewAllowed(){
  return !!state&&activeAgentId()==='longe'&&!state.readOnly&&!state.tutorial&&!state.memory?.incognito
}
function reviewLocked(){
  return startingSkillReview||aborted||sending||opening||presenting||starting||pending||conflict||composing||state?.busy||state?.orphan||spacePaused()
}
function reviewHasDraft(){
  return !!(input.value||draftFiles().length||materialCards.length||adding.length||skill||continuePlanSeq!=null)
}
async function requestSkillReview(entry=null,index=null){
  if(!reviewAllowed())return alertBox('请在 Longe Agent 的普通会话中审查本机技能。')
  if(reviewLocked())return toast('请等当前操作结束后再试。')
  if(reviewHasDraft())return alertBox('输入框里还有草稿或已选材料，已为你保留。请先处理，或在新会话里开始审查。')
  startingSkillReview=true
  const before=session
  try{
    if(!session||creating)await ensureSession()
    if(aborted||!session||(before&&before!==session)||!reviewAllowed()||reviewHasDraft()||state.busy||opening||pending||queuedOpen)return
    if(!state.model||state.external&&!state.authorized){
      await present('model')
      return
    }
    const intent=entry?{report:entry.seq,finding:index}:{}
    const owner=session
    const prompt=entry?'请根据报告改进第 '+(index+1)+' 项，给我一份可以另存的技能草稿。':
      '审查本机技能，筛出质量低或浪费 token 的部分，给出删除和改进建议。'
    input.value=prompt
    queueSave()
    const promptEdits=edits
    const submitted=await send({skillReview:intent,expectedText:prompt,owner})
    if(!submitted&&!pending&&!aborted&&!conflict&&session===owner&&input.value===prompt&&edits===promptEdits){
      input.value=''
      queueSave()
      try{await flush()}catch{}
    }
  }finally{startingSkillReview=false;actions()}
}
function reviewStartButton(){
  const item=button('审查本机技能',()=>requestSkillReview(),'reviewStart')
  item.id='reviewSkills'
  item.title='由当前模型查看技能清单、按需读取正文并生成报告。不会自动修改文件。'
  item.prepend(symbol('check'))
  return item
}
function skillLibraryLink(){
  const link=node('a','打开技能库','skillLibraryLink')
  link.href=skillLibraryUri
  link.title=skillLibraryUri
  link.onclick=guard(async event=>{
    event.preventDefault()
    const result=await Longe.openReference(skillLibraryUri)
    if(result?.code==='DETACHED_WINDOW')toast(result.message)
  })
  return link
}
function renderSkillReview(entry){
  const report=entry.item.skillReview,owner=session
  if(!report||$('event-'+entry.seq))return
  const block=node('article',null,'skillReview')
  block.id='event-'+entry.seq
  block.dataset.kind='skillReviewed'
  if(entry.item.task)block.dataset.task=entry.item.task
  block.tabIndex=-1
  const header=node('header')
  header.append(node('h3','本机技能审查报告'),skillLibraryLink())
  const coverage=node('p','已看概要 '+report.examined+' / '+report.total+' 份 · 已读完正文 '+report.readCount+' 份','reviewMeta')
  block.append(header,coverage)
  if(report.partial)block.append(node('p','部分目录或内容未读全，以下建议只覆盖已查看的部分。','reviewWarning'))
  block.append(node('p',report.summary,'reviewSummary'))
  const items=report.findings||[]
  const labels={delete:'建议删除',improve:'建议改进'}
  if(items.length){
    const filters=node('div',null,'reviewFilters')
    filters.setAttribute('role','group');filters.setAttribute('aria-label','筛选建议')
    const list=node('ol',null,'reviewFindings')
    const rows=items.map((item,index)=>{
      const line=node('li'),heading=node('div',null,'reviewHeading')
      line.dataset.action=item.action
      const category=node('span',labels[item.action],'reviewCategory')
      heading.append(category,node('h4',item.name))
      const sources=item.tools.map(t=>skillProviderNames[t]||t).join('、')
      const tokens='全文约 '+item.estimatedTokens.toLocaleString()+' token'+(item.repeatedTokens>0?'，其中重复约 '+item.repeatedTokens.toLocaleString():'')
      const facts=[sources,item.read?'已读全文':'仅看概要',tokens].filter(Boolean).join(' · ')
      line.append(heading,node('p',facts,'reviewMeta'),node('p',item.reason),node('p',item.suggestion,'reviewSuggestion'))
      const actions=node('div',null,'reviewActions')
      const visit=button('去技能库查看',async()=>{
        if(owner!==session||aborted||visit.disabled)return
        visit.disabled=true
        try{await Longe.openReviewedSkill(owner,entry.seq,index)}
        catch(error){
          toast(error.message==='DETACHED_WINDOW'?'请在主窗口查看技能库。':
            error.message==='REVOKED'?'请在应用管理里重新连接技能库。':
            error.message==='UNAVAILABLE'?'请在应用管理里启用技能库。':'这份记录已经变化，请重新审查。')
        }finally{if(!aborted)visit.disabled=false}
      })
      const improve=button('帮我改进',async()=>{
        if(owner===session&&!aborted)await requestSkillReview(entry,index)
      },'reviewImprove')
      improve.disabled=!reviewAllowed()||!!reviewLocked()
      visit.title='打开对应的安装位置。删除需另行确认。'
      actions.append(visit,improve)
      line.append(actions)
      list.append(line)
      return line
    })
    function select(active){
      for(const filter of filters.children)filter.setAttribute('aria-pressed',String(filter.dataset.filter===active))
      for(const line of rows)line.hidden=!!active&&line.dataset.action!==active
    }
    for(const [key,label] of [['','全部'],...Object.entries(labels)]){
      const count=items.filter(f=>!key||f.action===key).length
      const filter=button(label+' '+count,()=>select(key))
      filter.dataset.filter=key
      filter.disabled=!count
      filters.append(filter)
    }
    select('')
    block.append(filters,list,node('p','token 按加载一次全文估算。删除前请核对用途和安装位置，改进版会另存为草稿。','reviewMeta'))
  }else{
    block.append(node('p',report.total?'已查看的技能中没有需要处理的项目。':'没有找到可供审查的本机技能。','reviewMeta'))
  }
  $('record').append(block)
}
