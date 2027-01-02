// Collaboration M9 07/09 (#232, #233).
// Lead Coordinator (brain/hands separation, visible briefs, longe://session/<id> pointers,
// grouped live summary, atomic cascade stop) and Legion Standing Squads (4 roles with explicit
// rev vs #68 blindTester boundary, 4 formations, host-trusted frozen verify verdict & Journal scoreboard).

let collabTab='lead'
let collabLeadState=null
let collabLegionState=null
let collabStatusMsg=''
let collabVerifying=false

const clbModeLabels={plan:'计划模式',ask:'默认权限',acceptEdits:'允许编辑',full:'完全访问'}
const clbAdoptLabels={pending:'待采纳',adopted:'已采纳',rejected:'已退回'}
const clbFormLabels={relay:'relay · 接力',pincer:'pincer · 钳击',race:'race · 赛马',cover:'cover · 掩护'}
const clbChildStatusLabels={Starting:'启动中',Working:'进行中',NeedsYou:'需要你介入',Done:'已完成',Idle:'空闲',Error:'出错',Stopped:'已停止',Missing:'缺失',CascadeCancelled:'级联中止',StaleUpstream:'上游已改待重验'}

function clbEl(tag,className,text){
  const el=document.createElement(tag)
  if(className)el.className=className
  if(text!==undefined&&text!==null)el.textContent=String(text)
  return el
}

async function refreshCollabState(){
  if(!session||state?.tutorial){
    collabLeadState=null
    collabLegionState=null
    return
  }
  const requestedSession=session
  try{
    const [lead,legion]=await Promise.all([
      call('leadState',{session}),
      call('legionState',{session})
    ])
    if(session!==requestedSession)return
    collabLeadState=lead
    collabLegionState=legion
    collabStatusMsg=''
  }catch{
    if(session!==requestedSession)return
    collabLeadState=null
    collabLegionState=null
    collabStatusMsg='无法读取协作状态，请关闭后重试。'
  }
}

function setCollabTab(next){
  collabTab=next
  for(const tab of ['lead','legion']){
    const btn=$('collabTab-'+tab)
    if(!btn)continue
    const active=tab===collabTab
    btn.setAttribute('aria-selected',active?'true':'false')
    btn.tabIndex=active?0:-1
  }
  renderCollabBody()
}

function renderLeadPanel(root){
  const data=collabLeadState
  const toolsSec=clbEl('section','clbSection')
  const toolsHead=clbEl('div','clbSectionHead')
  toolsHead.append(clbEl('h3','','Lead 协调工具清单'))
  const cfgBtn=clbEl('button','outline','配置子线程权限…')
  cfgBtn.id='collabLeadConfigBtn'
  cfgBtn.type='button'
  cfgBtn.onclick=async()=>{
    await present('leadConfig')
    await refreshCollabState()
    renderCollabBody()
  }
  toolsHead.append(cfgBtn)
  toolsSec.append(toolsHead)
  const chips=clbEl('div','clbChips')
  const allowed=data.tools
  for(const name of allowed)chips.append(clbEl('span','clbChip ok',name))
  chips.append(clbEl('span','clbChip danger','已剥离：write_file / edit_file / run_command / git_push'))
  toolsSec.append(chips)
  const grant=data?.preGrant
  toolsSec.append(clbEl('p','clbMeta',grant
    ?`宿主预授上限：${clbModeLabels[grant.maxChildAccessMode]||grant.maxChildAccessMode} · 允许目的地：${(grant.allowedDestinations||[]).join('、')} · 预算上限：${grant.maxBudgetRequests} 次 / ${grant.maxBudgetTokens} tokens`
    :'派发前，请先配置子线程权限和目的地。'))
  toolsSec.append(clbEl('p','clbNote','保存权限后，本会话只用以上五项工具协调子线程，不再直接改文件。子线程会真实运行，停止本会话时一并停止。'))
  root.append(toolsSec)

  const sumSec=clbEl('section','clbSection')
  const sumHead=clbEl('div','clbSectionHead')
  sumHead.append(clbEl('h3','','子线程进度'))
  const stopBtn=clbEl('button','outline','停止全部（级联中止）')
  stopBtn.id='collabLeadStopBtn'
  stopBtn.type='button'
  const inFlight=[...(data.grouped?.inProgress||[]),...(data.grouped?.needsYou||[])]
    .some(child=>['Starting','Working','NeedsYou'].includes(child.status))
  stopBtn.disabled=data.stopped||!inFlight
  if(data.stopped)stopBtn.textContent='已级联中止'
  stopBtn.onclick=async()=>{
    await present('leadStop')
    await refreshCollabState()
    renderCollabBody()
  }
  sumHead.append(stopBtn)
  sumSec.append(sumHead)

  const grouped=data?.grouped||{needsYou:[],completed:[],inProgress:[],cascadeCancelled:[],unverified:[]}
  const buckets=[
    ['needsYou','需要你介入',grouped.needsYou||[]],
    ['inProgress','进行中',grouped.inProgress||[]],
    ['completed','已完成（有回执）',grouped.completed||[]],
    ['unverified','未核验（缺证据）',grouped.unverified||[]],
    ['cascadeCancelled','级联中止',grouped.cascadeCancelled||[]]
  ]
  // R-71. Reuse the existing summary. A missing or older grant keeps its ordinary progress.
  const progress=data.progress
  const attributed=new Map()
  if(progress?.activityType==='longe.subagent.progress.v1'&&progress.threadId===session&&progress.runId){
    for(const row of progress.items||[]){
      if(row.threadId===session&&row.runId===progress.runId&&row.subagentRunId)attributed.set(row.subagentRunId,row)
    }
  }
  const groupsWrap=clbEl('div','clbGroups')
  for(const [key,title,items] of buckets){
    const card=clbEl('div','clbGroupCard')
    card.dataset.bucket=key
    const head=clbEl('div','clbGroupHead')
    head.append(clbEl('b','',title),clbEl('span','clbCount',items.length))
    card.append(head)
    if(!items.length){
      card.append(clbEl('p','clbEmpty','暂无子线程'))
    }else{
      for(const ch of items){
        const row=clbEl('div','clbChild')
        const stLabel=clbChildStatusLabels[ch.status]||ch.status
        row.append(clbEl('span','clbPointer',`${ch.pointerUri} · ${clbModeLabels[ch.effectiveMode]||ch.effectiveMode} · ${stLabel}`))
        if(ch.brief?.goal){
          const deps=ch.brief.dependsOnChildIds?.length?`｜依赖：${ch.brief.dependsOnChildIds.join('、')}`:''
          row.append(clbEl('p','clbBrief',`简报：${ch.brief.goal}｜判据：${(ch.brief.acceptanceCriteria||[]).join('；')}｜禁碰：${(ch.brief.forbiddenPaths||[]).join('、')||'无'}｜预算：${ch.brief.budgetCapRequests} 次 / ${ch.brief.budgetCapTokens} tokens｜接缝：${(ch.brief.seamInvariants||[]).join('；')}${deps}`))
        }
        const item=attributed.get(ch.childSessionId)
        const summary=item?item.summary:ch.lastReplySummary
        if(summary)row.append(clbEl('p','clbSummary',summary))
        card.append(row)
      }
    }
    groupsWrap.append(card)
  }
  sumSec.append(groupsWrap)
  root.append(sumSec)
}

function renderLegionPanel(root){
  const data=collabLegionState
  const boundaryNote=data?.roleBoundaryNote||'rev 承担零历史知情代码/diff 评审（剥离工兵对话历史与自我辩解），不等同于 #68「不见 diff、只从用户入口实测」的独立盲测体验者。'
  const noteSec=clbEl('section','clbSection')
  const head=clbEl('div','clbSectionHead')
  head.append(clbEl('h3','','Legion 常备小队四角色编制'))
  const actions=clbEl('div','clbActions')
  const cfgBtn=clbEl('button','outline','扫描并确认小队…')
  cfgBtn.id='collabLegionConfigBtn'
  cfgBtn.type='button'
  cfgBtn.onclick=async()=>{
    await present('legionConfig')
    await refreshCollabState()
    renderCollabBody()
  }
  const verifyBtn=clbEl('button','outline',data?.verifying?'验收进行中…':'宿主客观验收…')
  verifyBtn.id='collabLegionVerifyBtn'
  verifyBtn.type='button'
  verifyBtn.onclick=async()=>{
    await present('legionVerify')
    await refreshCollabState()
    renderCollabBody()
  }
  verifyBtn.disabled=!data?.config
  actions.append(cfgBtn,verifyBtn)
  if(data?.reports?.length){
    const adoptBtn=clbEl('button','outline','记录采纳状态…')
    adoptBtn.type='button'
    adoptBtn.onclick=async()=>{
      await present('legionAdopt')
      await refreshCollabState()
      renderCollabBody()
    }
    actions.append(adoptBtn)
  }
  head.append(actions)
  noteSec.append(head)
  noteSec.append(clbEl('p','clbNote',boundaryNote))

  const roster=data?.config?.roster
  const rosterGrid=clbEl('div','clbRoster')
  const roles=[
    ['cmd',roster?.cmdExecutor||'未配置','指挥官（复用 Lead）'],
    ['eng',roster?.engExecutor||'未配置','工兵（隔离 Worktree）'],
    ['rev',roster?.revExecutor||'未配置',roster?(roster.engExecutor!==roster.revExecutor?'异构 · 零历史 diff 评审':'同构 · 零历史 diff 评审'):'零历史知情评审'],
    ['sco',roster?.scoExecutor||'未配置','斥候（只读调研）']
  ]
  for(const [code,val,hint] of roles){
    const box=clbEl('div','clbRole')
    box.append(clbEl('span','clbRoleCode',code),clbEl('span','clbRoleVal',val),clbEl('span','clbRoleHint',hint))
    rosterGrid.append(box)
  }
  noteSec.append(rosterGrid)

  const formChips=clbEl('div','clbChips')
  for(const k of ['relay','pincer','race','cover'])formChips.append(clbEl('span','clbChip',clbFormLabels[k]))
  noteSec.append(formChips)
  noteSec.append(clbEl('p','clbNote','四种阵型尚未接通执行。现在可以确认编制、在托管工作树上运行宿主验收，并记录采纳状态。'))
  noteSec.append(clbEl('p','clbMeta','常备军令：运行冻结验收命令时拦截常见的远端 git push 写法，不等同于系统级隔离；冻结验收命令由宿主受信层以 set -o pipefail 独立执行，触碰门禁/测试预期/军令配置强制标「门禁被修改，需人工单审」，候选提交或上游版本变了，旧验收结论标为已失效。'))
  root.append(noteSec)

  const repSec=clbEl('section','clbSection')
  repSec.append(clbEl('h3','','行动结算与有效交付比（单一 Journal，无军衔与自评分）'))
  const reports=data?.reports||[]
  if(!reports.length){
    repSec.append(clbEl('p','clbEmpty','暂无已记录的 Legion 行动结算。'))
  }else{
    const wrap=clbEl('div','clbTableWrap')
    const table=clbEl('table','clbTable')
    const thead=document.createElement('thead')
    const hr=document.createElement('tr')
    for(const col of ['行动','阵型','宿主客观验收','总成本','失败/重试','审查误拦','采纳状态'])hr.append(clbEl('th','',col))
    thead.append(hr)
    table.append(thead)
    const tbody=document.createElement('tbody')
    for(const r of reports){
      const tr=document.createElement('tr')
      tr.append(clbEl('td','',r.squadId+' / '+r.runId))
      tr.append(clbEl('td','',clbFormLabels[r.formation]||r.formation))
      const vtd=document.createElement('td')
      const vCls=r.verifyVerdict==='gateModifiedManualReview'?'clbChip danger':
        r.verifyVerdict==='objectivePass'?'clbChip ok':'clbChip warn'
      vtd.append(clbEl('span',vCls,r.hostVerifyLabel||'未验证'))
      tr.append(vtd)
      tr.append(clbEl('td','num',`${r.totalRequests} 次 / ${r.totalTokens}`))
      tr.append(clbEl('td','num',`${r.retryAndFailRequests} 次 / ${r.retryAndFailTokens}`))
      tr.append(clbEl('td','num',`${r.reviewFalseRejectionCount||0} 次`))
      tr.append(clbEl('td','',clbAdoptLabels[r.adoptionState]||r.adoptionState))
      tbody.append(tr)
    }
    table.append(tbody)
    wrap.append(table)
    repSec.append(wrap)
  }
  root.append(repSec)
}

function renderCollabBody(){
  const body=$('collabDialogBody')
  if(!body)return
  body.textContent=''
  if(collabStatusMsg||!collabLeadState||!collabLegionState){
    body.append(clbEl('p','clbMeta',collabStatusMsg||'请选择会话。'))
    return
  }
  if(collabTab==='lead')renderLeadPanel(body)
  else renderLegionPanel(body)
}

async function openCollabDialog(initialTab='lead'){
  const dlg=$('collabDialog')
  if(!dlg)return
  collabTab=initialTab
  await refreshCollabState()
  setCollabTab(collabTab)
  if(!dlg.open)dlg.showModal()
}

function syncCollabHeader(){
  const btn=$('openCollab')
  if(btn)btn.hidden=!!state?.tutorial||!session
  const running=!!state?.hostVerifying
  // A short run can start and finish between two polls, so the open panel is compared as well.
  if(running===collabVerifying&&running===!!collabLegionState?.verifying)return
  collabVerifying=running
  if($('collabDialog')?.open)refreshCollabState().then(renderCollabBody)
}

function initCollab(){
  const btn=$('openCollab')
  if(btn)btn.onclick=()=>openCollabDialog('lead')
  const close=$('closeCollabDialog')
  if(close)close.onclick=()=>{ const dlg=$('collabDialog');if(dlg?.open)dlg.close() }
  const leadTab=$('collabTab-lead')
  const legionTab=$('collabTab-legion')
  if(leadTab)leadTab.onclick=()=>setCollabTab('lead')
  if(legionTab)legionTab.onclick=()=>setCollabTab('legion')
  for(const tab of [leadTab,legionTab]){
    if(!tab)continue
    tab.onkeydown=e=>{
      if(!['ArrowLeft','ArrowRight','Home','End'].includes(e.key))return
      e.preventDefault()
      const next=e.key==='Home'?leadTab:e.key==='End'?legionTab:tab===leadTab?legionTab:leadTab
      next.click()
      next.focus()
    }
  }
  const dlg=$('collabDialog')
  if(dlg)backdropClose(dlg,()=>dlg.close())
}
