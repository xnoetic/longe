// Collaboration CR-30..CR-39 (#232, #233).
// Lead Coordinator (brain/hands separation, visible briefs, clickable longe://session/<id> links,
// live grouped summary, atomic cascade stop) and Legion Standing Squads (4-role roster,
// host-trusted frozen objective verification, tampered-gate visibility & adoption ledger).

let collabTab='lead'
let collabBucketFilter='all'
let collabLeadState=null
let collabLegionState=null
let collabLoading=false
let collabStatusMsg=''
let collabVerifying=false
let collabPollTimer=0
let collabPolling=false
let collabDataSession=''

const clbModeLabels={plan:'计划模式',ask:'默认权限',acceptEdits:'允许编辑',full:'完全访问'}
const clbAdoptLabels={pending:'待采纳',adopted:'已采纳',rejected:'已退回'}
const clbFormLabels={relay:'接力',pincer:'钳击',race:'赛马',cover:'掩护'}
const clbChildStatusLabels={
  Starting:'启动中',Working:'进行中',NeedsYou:'需要你介入',Done:'已完成',
  Idle:'待核验',Error:'出错',Stopped:'已停止',Missing:'缺失',
  CascadeCancelled:'级联中止',StaleUpstream:'上游已改待重验'
}
const clbExecutorName=id=>{
  if(!id)return '未配置'
  if(id==='longe')return 'Longe 默认模型'
  if(id.startsWith('agent:')){
    const raw=id.slice(6)
    return raw.charAt(0).toUpperCase()+raw.slice(1)
  }
  return id
}

function clbEl(tag,className,text){
  const el=document.createElement(tag)
  if(className)el.className=className
  if(text!==undefined&&text!==null)el.textContent=String(text)
  return el
}

function clbFormatNum(n){
  return Number.isFinite(n)?Number(n).toLocaleString('zh-CN'):'0'
}

function clbHasLiveWork(){
  if(collabLegionState?.verifying||state?.hostVerifying)return true
  const g=collabLeadState?.grouped
  if(!g)return false
  return [...(g.inProgress||[]),...(g.needsYou||[])].some(c=>['Starting','Working','NeedsYou'].includes(c.status))
}

function clbSyncPoll(){
  const dlg=$('collabDialog')
  const want=!!(dlg?.open&&session&&!state?.tutorial&&clbHasLiveWork())
  if(want&&!collabPollTimer){
    collabPollTimer=setInterval(()=>{
      if(!$('collabDialog')?.open){clbStopPoll();return}
      if(collabPolling)return
      collabPolling=true
      refreshCollabState({quiet:true}).then(changed=>{
        if(changed&&$('collabDialog')?.open)renderCollabBody()
      }).finally(()=>{collabPolling=false})
    },2500)
  }else if(!want&&collabPollTimer){
    clbStopPoll()
  }
}

function clbStopPoll(){
  if(collabPollTimer){clearInterval(collabPollTimer);collabPollTimer=0}
}

function clbSyncHeaderChrome(){
  const pill=$('collabHeaderPill')
  if(pill){
    let text='',cls='clbStatePill'
    if(collabTab==='lead'&&collabLeadState){
      if(collabLeadState.stopped){text='已级联中止';cls+=' danger'}
      else if(collabLeadState.preGrant){text='协调已启用';cls+=' ok'}
    }else if(collabTab==='legion'&&collabLegionState){
      if(collabLegionState.verifying){text='验收运行中';cls+=' warn'}
      else if(collabLegionState.config?.squadId){text='小队 · '+collabLegionState.config.squadId;cls+=' ok'}
    }
    pill.hidden=!text
    pill.className=cls
    pill.textContent=text
  }

  const leadBadge=$('collabTabCountLead')
  if(leadBadge){
    const g=collabLeadState?.grouped
    const needs=(g?.needsYou||[]).length
    const active=(g?.inProgress||[]).length
    const total=(collabLeadState?.children||[]).length
    const count=needs||active||total
    leadBadge.hidden=!count
    leadBadge.textContent=String(count)
    leadBadge.className='clbTabCount'+(needs?' warn':'')
  }

  const legionBadge=$('collabTabCountLegion')
  if(legionBadge){
    const count=(collabLegionState?.reports||[]).length
    legionBadge.hidden=!count
    legionBadge.textContent=String(count)
  }
}

async function refreshCollabState({quiet=false}={}){
  if(!session||state?.tutorial){
    collabLeadState=null
    collabLegionState=null
    collabLoading=false
    collabStatusMsg=''
    clbSyncHeaderChrome()
    clbSyncPoll()
    return
  }
  const requestedSession=session
  const snapshot=()=>JSON.stringify([collabLeadState,collabLegionState,collabStatusMsg])
  const before=snapshot()
  if(collabDataSession!==session){
    collabDataSession=session
    collabLeadState=null
    collabLegionState=null
  }
  if(!quiet){
    collabLoading=!collabLeadState&&!collabLegionState
    collabStatusMsg=''
    if(collabLoading)renderCollabBody()
  }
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
    if(!quiet){
      collabLeadState=null
      collabLegionState=null
    }
    collabStatusMsg='未能读取协作状态，请检查宿主连接后重试。'
  }finally{
    if(session===requestedSession){
      collabLoading=false
      clbSyncHeaderChrome()
      clbSyncPoll()
    }
  }
  return before!==snapshot()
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
  clbSyncHeaderChrome()
  renderCollabBody()
}

async function clbOpenChildSession(childSessionId){
  if(!childSessionId)return
  const dlg=$('collabDialog')
  if(dlg?.open)dlg.close()
  try{
    await choose(childSessionId)
    if(session!==childSessionId)toast('暂时不能切换会话，请稍后再试。')
  }catch(e){toast(msg(e))}
}

function renderLeadPanel(root){
  const data=collabLeadState
  const grant=data?.preGrant||null

  // Block 1: Pre-grant configuration & boundary disclosure
  const cfgBlock=clbEl('section','clbBlock')
  const cfgHead=clbEl('div','clbBlockHead')
  const cfgTitle=clbEl('div','clbBlockTitle')
  cfgTitle.append(
    clbEl('h3','','子线程预授权限'),
    clbEl('p','clbSub',grant
      ?'本会话只拆解、派发与汇总；子线程在以下边界内运行，随本会话一起停止。'
      :'启用后，本会话仅负责拆解任务、派发子线程与汇总结果，不再直接修改文件或运行命令。')
  )
  const cfgActions=clbEl('div','clbActions')
  const cfgBtn=clbEl('button',grant?'outline':'primary',grant?'调整权限…':'配置子线程权限…')
  cfgBtn.id='collabLeadConfigBtn'
  cfgBtn.type='button'
  cfgBtn.onclick=async()=>{
    await present('leadConfig')
    await refreshCollabState()
    renderCollabBody()
  }
  cfgActions.append(cfgBtn)
  cfgHead.append(cfgTitle,cfgActions)
  cfgBlock.append(cfgHead)

  if(grant){
    const facts=clbEl('div','clbFacts')
    const addFact=(label,val,mono=false)=>{
      const f=clbEl('div','clbFact')
      f.append(clbEl('span','clbFactLabel',label),clbEl('span','clbFactVal'+(mono?' mono':''),val))
      facts.append(f)
    }
    addFact('最高权限上限',clbModeLabels[grant.maxChildAccessMode]||grant.maxChildAccessMode)
    addFact('允许目的地',(grant.allowedDestinations||[]).join('、')||'无',true)
    addFact('总预算上限',`${clbFormatNum(grant.maxBudgetRequests)} 次 · ${clbFormatNum(grant.maxBudgetTokens)} tokens`)
    addFact('协调模式状态',data.stopped?'已级联中止':'协调中（不直接改文件）')
    cfgBlock.append(facts)
  }

  if(data.stopped){
    const stopBar=clbEl('div','clbAlertBar')
    stopBar.append(clbEl('p','','本轮子线程已级联停止。如需继续派发新任务，请点击「调整权限…」重新确认预授上限。'))
    cfgBlock.append(stopBar)
  }

  const boundaryFold=clbEl('details','clbFold')
  boundaryFold.dataset.key='boundary'
  boundaryFold.append(clbEl('summary','','查看协调工具边界（仅保留 5 项协调工具，不含直接读写与命令）'))
  const foldBody=clbEl('dl','clbFoldBody')
  const rowAllowed=clbEl('div','clbFoldRow')
  rowAllowed.append(clbEl('dt','','可用工具'))
  const allowedDd=clbEl('dd')
  const allowedTags=clbEl('div','clbCodeList')
  for(const name of (data.tools||[]))allowedTags.append(clbEl('span','clbCodeTag',name))
  allowedDd.append(allowedTags)
  rowAllowed.append(allowedDd)
  const rowStripped=clbEl('div','clbFoldRow')
  rowStripped.append(clbEl('dt','','已剥离能力'))
  const strippedDd=clbEl('dd')
  const strippedTags=clbEl('div','clbCodeList')
  for(const name of ['文件写入','文件编辑','Shell 命令','远端推送'])strippedTags.append(clbEl('span','clbBadge',name))
  strippedDd.append(strippedTags)
  rowStripped.append(strippedDd)
  foldBody.append(rowAllowed,rowStripped)
  boundaryFold.append(foldBody)
  root.append(cfgBlock)

  // Block 2: Live child thread progress
  const sumBlock=clbEl('section','clbBlock fill')
  const sumHead=clbEl('div','clbBlockHead')
  const sumTitle=clbEl('div','clbBlockTitle')
  const allChildren=data?.children||[]
  sumTitle.append(
    clbEl('h3','','子线程进度'),
    clbEl('p','clbSub',allChildren.length
      ?`共 ${allChildren.length} 个子线程；点击右侧入口可直接打开对应子会话查看详情或处理审批。`
      :'子线程按状态实时分组，需要人工介入的任务会优先置顶。')
  )
  const sumActions=clbEl('div','clbActions')
  const grouped=data?.grouped||{needsYou:[],completed:[],inProgress:[],cascadeCancelled:[],unverified:[]}
  const inFlight=[...(grouped.inProgress||[]),...(grouped.needsYou||[])]
    .some(child=>['Starting','Working','NeedsYou'].includes(child.status))
  const stopBtn=clbEl('button','outline'+(inFlight&&!data.stopped?' clbDangerOutline':''),data.stopped?'已级联中止':'停止全部子线程')
  stopBtn.id='collabLeadStopBtn'
  stopBtn.type='button'
  stopBtn.disabled=data.stopped||!inFlight
  stopBtn.onclick=async()=>{
    await present('leadStop')
    await refreshCollabState()
    renderCollabBody()
  }
  sumActions.append(stopBtn)
  sumHead.append(sumTitle,sumActions)
  sumBlock.append(sumHead)

  const buckets=[
    ['needsYou','需要你介入',grouped.needsYou||[]],
    ['inProgress','进行中',grouped.inProgress||[]],
    ['unverified','未核验',grouped.unverified||[]],
    ['completed','已完成',grouped.completed||[]],
    ['cascadeCancelled','已级联中止',grouped.cascadeCancelled||[]]
  ]
  // R-71. Reuse the existing summary. A missing or older grant keeps its ordinary progress.
  const progress=data.progress
  const attributed=new Map()
  if(progress?.activityType==='longe.subagent.progress.v1'&&progress.threadId===session&&progress.runId){
    for(const row of progress.items||[]){
      if(row.threadId===session&&row.runId===progress.runId&&row.subagentRunId)attributed.set(row.subagentRunId,row)
    }
  }

  if(!allChildren.length){
    const empty=clbEl('div','clbEmptyState')
    empty.append(
      clbEl('strong','',grant?'尚未派发子线程':'尚未启用协调模式'),
      clbEl('p','',grant
        ?'回到当前会话直接描述需要拆解的任务，模型会按预授边界派发子线程，并在这里实时汇报状态。'
        :'先点击上方「配置子线程权限…」设定权限上限、允许目的地与总预算，即可开始多子线程协作。')
    )
    sumBlock.append(empty)
  }else{
    const filterBar=clbEl('div','clbFilterBar')
    filterBar.setAttribute('role','group')
    filterBar.setAttribute('aria-label','按状态筛选子线程')
    const addFilter=(id,label,count,dotKey)=>{
      const btn=clbEl('button','clbFilterBtn')
      btn.type='button'
      btn.dataset.key='filter-'+id
      btn.setAttribute('aria-pressed',collabBucketFilter===id?'true':'false')
      if(dotKey)btn.append(clbEl('span','clbDot '+dotKey))
      btn.append(clbEl('span','',`${label} ${count}`))
      btn.onclick=()=>{ collabBucketFilter=id; renderCollabBody() }
      filterBar.append(btn)
    }
    addFilter('all','全部',allChildren.length,null)
    for(const [key,title,items] of buckets){
      addFilter(key,title,items.length,key)
    }
    sumBlock.append(filterBar)

    const visibleBuckets=buckets.filter(([key,,items])=>
      collabBucketFilter==='all'?items.length>0:key===collabBucketFilter
    )
    const groupsWrap=clbEl('div','clbGroupWrap')
    for(const [key,title,items] of visibleBuckets){
      const groupBox=clbEl('div')
      groupBox.dataset.bucket=key
      const gHead=clbEl('div','clbGroupHead')
      gHead.append(clbEl('span','clbDot '+key),clbEl('h4','',title),clbEl('span','clbCount',String(items.length)))
      groupBox.append(gHead)
      if(!items.length){
        groupBox.append(clbEl('p','clbSub','该分类下暂无子线程。'))
      }else{
        const rows=clbEl('div','clbRows')
        for(const ch of items){
          const row=clbEl('div','clbRow')
          const top=clbEl('div','clbRowTop')
          const main=clbEl('div','clbRowMain')
          const stLabel=clbChildStatusLabels[ch.status]||ch.status
          const badgeCls=key==='completed'?'clbBadge ok':key==='needsYou'?'clbBadge danger':key==='inProgress'||key==='unverified'?'clbBadge warn':'clbBadge'
          main.append(
            clbEl('span',badgeCls,stLabel),
            clbEl('span','clbRowGoal',ch.brief?.goal||ch.childSessionId)
          )
          top.append(main)
          // Errors share this group, but only NeedsYou has something to approve. A child that never
          // started has no conversation to open.
          if(!ch.budgetReleased){
            const approval=ch.status==='NeedsYou'
            const openBtn=clbEl('button',approval?'primary clbRowBtn':'outline clbRowBtn',approval?'去处理审批':'打开会话')
            openBtn.type='button'
            openBtn.dataset.key='open-'+ch.childSessionId
            openBtn.onclick=()=>clbOpenChildSession(ch.childSessionId)
            top.append(openBtn)
          }
          row.append(top)

          const meta=clbEl('div','clbRowMeta')
          meta.append(
            clbEl('span','',clbModeLabels[ch.effectiveMode]||ch.effectiveMode),
            clbEl('span','','·'),
            clbEl('span','clbMono',ch.brief?.destination||'longe'),
            clbEl('span','','·'),
            clbEl('span','clbMono',ch.pointerUri||`longe://session/${ch.childSessionId}`)
          )
          if(ch.brief?.budgetCapRequests){
            meta.append(clbEl('span','','·'),clbEl('span','',`预算 ${clbFormatNum(ch.brief.budgetCapRequests)} 次 / ${clbFormatNum(ch.brief.budgetCapTokens)} tokens`))
          }
          row.append(meta)

          const item=attributed.get(ch.childSessionId)
          const summary=ch.budgetReleased&&ch.terminalReason?.startsWith('LAUNCH_FAILED:')
            ?'子线程没有启动：'+msg(ch.terminalReason.slice(14))
            :item?item.summary:ch.lastReplySummary
          if(summary){
            row.append(clbEl('p','clbRowSummary',summary))
          }

          if(ch.brief?.goal){
            const briefFold=clbEl('details','clbFold')
            briefFold.dataset.key='brief-'+ch.childSessionId
            briefFold.append(clbEl('summary','','查看交接简报'))
            const dl=clbEl('dl','clbFoldBody')
            const addRow=(k,v,mono=false)=>{
              if(!v)return
              const item=clbEl('div','clbFoldRow')
              item.append(clbEl('dt','',k),clbEl('dd',mono?'clbMono':'',v))
              dl.append(item)
            }
            addRow('任务目标',ch.brief.goal)
            addRow('验收标准',(ch.brief.acceptanceCriteria||[]).join('；'))
            addRow('接缝不变量',(ch.brief.seamInvariants||[]).join('；'))
            addRow('禁碰路径',(ch.brief.forbiddenPaths||[]).join('、')||'无',true)
            if(ch.brief.dependsOnChildIds?.length)addRow('依赖上游',ch.brief.dependsOnChildIds.join('、'),true)
            if(ch.worktreePath)addRow('工作树',ch.worktreePath,true)
            briefFold.append(dl)
            row.append(briefFold)
          }
          rows.append(row)
        }
        groupBox.append(rows)
      }
      groupsWrap.append(groupBox)
    }
    sumBlock.append(groupsWrap)
  }
  root.append(sumBlock,boundaryFold)
}

function renderLegionPanel(root){
  const data=collabLegionState
  const cfg=data?.config||null
  const roster=cfg?.roster||null
  const bound=data?.projectBound!==false

  // Block 1: Standing Squad Roster & Objective Verify Actions
  const squadBlock=clbEl('section','clbBlock')
  const head=clbEl('div','clbBlockHead')
  const titleBox=clbEl('div','clbBlockTitle')
  titleBox.append(
    clbEl('h3','','常备小队编制'),
    clbEl('p','clbSub',cfg
      ?`当前小队「${cfg.squadId}」已启用；审查官采用${roster?.engExecutor!==roster?.revExecutor?'异构':'同构'}零历史评审。`
      :'扫描项目目录与验证脚本，确认四角色分工后即可在隔离工作树上运行宿主客观验收。')
  )
  const actions=clbEl('div','clbActions')
  const cfgBtn=clbEl('button',cfg?'outline':'primary',cfg?'调整小队配置…':'扫描并配置小队…')
  cfgBtn.id='collabLegionConfigBtn'
  cfgBtn.type='button'
  cfgBtn.disabled=!bound
  cfgBtn.onclick=async()=>{
    await present('legionConfig')
    await refreshCollabState()
    renderCollabBody()
  }
  const verifyBtn=clbEl('button',cfg?'primary':'outline',data?.verifying?'验收进行中…':'宿主客观验收…')
  verifyBtn.id='collabLegionVerifyBtn'
  verifyBtn.type='button'
  verifyBtn.disabled=!cfg||!bound
  verifyBtn.onclick=async()=>{
    await present('legionVerify')
    await refreshCollabState()
    renderCollabBody()
  }
  actions.append(cfgBtn,verifyBtn)
  head.append(titleBox,actions)
  squadBlock.append(head)

  if(!bound){
    const notice=clbEl('div','clbAlertBar warn')
    notice.append(clbEl('p','','当前会话尚未关联项目文件夹。请先在工作台左上角选择项目目录，再配置常备小队与宿主验收。'))
    squadBlock.append(notice)
  }

  const rosterGrid=clbEl('div','clbRoster')
  const roles=[
    ['指挥官','cmd',roster?.cmdExecutor,'拆解与统筹（复用 Lead）'],
    ['工兵','eng',roster?.engExecutor,'在隔离工作树修改代码'],
    ['审查官','rev',roster?.revExecutor,roster?(roster.engExecutor!==roster.revExecutor?'异构 · 只读代码与差异':'同构 · 只读代码与差异'):'只读差异，不看工兵过程'],
    ['斥候','sco',roster?.scoExecutor,'只读调研与信息检索']
  ]
  for(const [cn,code,val,hint] of roles){
    const box=clbEl('div','clbRole')
    const top=clbEl('div','clbRoleTop')
    top.append(clbEl('span','clbRoleTitle',cn),clbEl('span','clbRoleCode',code))
    box.append(
      top,
      clbEl('span','clbRoleVal'+(val?'':' isEmpty'),clbExecutorName(val)),
      clbEl('span','clbRoleHint',hint)
    )
    rosterGrid.append(box)
  }
  squadBlock.append(rosterGrid)

  squadBlock.append(clbEl('p','clbQuietBar',
    '阵型编排（接力 / 钳击 / 赛马 / 掩护）尚未接通自动执行；当前支持确认小队编制、在隔离工作树运行宿主客观验收并记录采纳状态。'))

  const boundaryFold=clbEl('details','clbFold')
  boundaryFold.dataset.key='boundary'
  boundaryFold.append(clbEl('summary','','查看评审、验收与推送拦截边界'))
  const bBody=clbEl('dl','clbFoldBody')
  const addBoundary=(k,v)=>{
    const row=clbEl('div','clbFoldRow')
    row.append(clbEl('dt','',k),clbEl('dd','',v))
    bBody.append(row)
  }
  addBoundary('审查官边界',data?.roleBoundaryNote||'审查官（rev）只读候选代码、差异与验收标准，剥离工兵对话历史与自我解释；不等同于不见代码、只从用户入口实测的独立盲测体验。')
  addBoundary('客观验收','冻结验收命令由宿主在隔离工作树独立执行并核对相对基线的改动；触碰门禁脚本、测试预期或小队配置文件时强制标为「门禁被修改，需人工单审」，候选提交或上游版本变更后旧结论自动失效。')
  addBoundary('推送拦截','运行冻结验收命令时会拦截常见的远端 git push 写法；该保护位于命令与配置层，不等同于操作系统级容器隔离。')
  boundaryFold.append(bBody)
  root.append(squadBlock)

  // Block 2: Objective Verification & Adoption Ledger
  const repBlock=clbEl('section','clbBlock fill')
  const repHead=clbEl('div','clbBlockHead')
  const repTitle=clbEl('div','clbBlockTitle')
  const reports=data?.reports||[]
  repTitle.append(
    clbEl('h3','','验收与采纳记录'),
    clbEl('p','clbSub','汇总宿主客观验收结论、请求与 Token 开销及最终采纳结果。')
  )
  const repActions=clbEl('div','clbActions')
  if(reports.length){
    const adoptBtn=clbEl('button','outline','更新采纳状态…')
    adoptBtn.id='collabLegionAdoptBtn'
    adoptBtn.type='button'
    adoptBtn.onclick=async()=>{
      await present('legionAdopt')
      await refreshCollabState()
      renderCollabBody()
    }
    repActions.append(adoptBtn)
  }
  repHead.append(repTitle,repActions)
  repBlock.append(repHead)

  if(!reports.length){
    const empty=clbEl('div','clbEmptyState')
    empty.append(
      clbEl('strong','','暂无验收记录'),
      clbEl('p','',cfg
        ?'点击上方「宿主客观验收…」选择托管工作树运行冻结命令，验收结论与成本明细会记录在这里。'
        :'先确认常备小队编制并准备托管工作树，再运行宿主客观验收。')
    )
    repBlock.append(empty)
  }else{
    const wrap=clbEl('div','clbTableWrap')
    const table=clbEl('table','clbTable')
    const thead=document.createElement('thead')
    const hr=document.createElement('tr')
    for(const col of ['行动','方式','宿主客观验收','开销','采纳'])hr.append(clbEl('th','',col))
    thead.append(hr)
    table.append(thead)
    const tbody=document.createElement('tbody')
    for(const r of reports){
      const tr=document.createElement('tr')
      const idCell=document.createElement('td')
      const idStack=clbEl('div','clbCellStack')
      const runId=clbEl('span','clbMono clbRunId',r.runId)
      const squadId=clbEl('span','clbMono clbRunId clbCellSub',r.squadId)
      runId.title=r.runId
      squadId.title=r.squadId
      idStack.append(runId,squadId)
      if(r.candidateCommitSha)idStack.append(clbEl('span','clbMono clbCellSub','提交 '+r.candidateCommitSha.slice(0,8)))
      idCell.append(idStack)
      tr.append(idCell)

      tr.append(clbEl('td','',r.formation?(clbFormLabels[r.formation]||r.formation):'直接验收'))

      const vtd=document.createElement('td')
      const vStack=clbEl('div','clbCellStack')
      const vCls=r.verifyVerdict==='gateModifiedManualReview'?'clbBadge danger':
        r.verifyVerdict==='objectivePass'?'clbBadge ok':'clbBadge warn'
      vStack.append(clbEl('span',vCls,r.hostVerifyLabel||'未验收'))
      if(r.touchedProtectedPaths?.length){
        vStack.append(clbEl('span','clbTouchedList','受保护改动：'+r.touchedProtectedPaths.join('、')))
      }
      vtd.append(vStack)
      tr.append(vtd)

      const costTd=clbEl('td','num')
      const costStack=clbEl('div','clbCellStack')
      costStack.append(
        clbEl('span','',`${clbFormatNum(r.totalRequests)} 次 · ${clbFormatNum(r.totalTokens)} tokens`),
        clbEl('span','clbCellSub',`其中失败与重试 ${clbFormatNum(r.retryAndFailRequests)} 次 · ${clbFormatNum(r.retryAndFailTokens)}`)
      )
      costTd.append(costStack)
      tr.append(costTd)

      const adoptCls=r.adoptionState==='adopted'?'clbBadge ok':r.adoptionState==='rejected'?'clbBadge danger':'clbBadge'
      const atd=document.createElement('td')
      const adoptStack=clbEl('div','clbCellStack')
      adoptStack.append(clbEl('span',adoptCls,clbAdoptLabels[r.adoptionState]||r.adoptionState))
      const rowAdoptBtn=clbEl('button','outline clbRowBtn','采纳 / 退回')
      rowAdoptBtn.type='button'
      rowAdoptBtn.dataset.key=`adopt-${r.squadId}/${r.runId}`
      rowAdoptBtn.onclick=async()=>{
        await present('legionAdopt',`${r.squadId}\n${r.runId}`)
        await refreshCollabState()
        renderCollabBody()
      }
      adoptStack.append(rowAdoptBtn)
      atd.append(adoptStack)
      tr.append(atd)
      tbody.append(tr)
    }
    table.append(tbody)
    wrap.append(table)
    repBlock.append(wrap)
  }
  root.append(repBlock,boundaryFold)
}

// Background refreshes redraw the panel. What the reader has open, focused or scrolled to stays put.
function renderCollabBody(){
  const body=$('collabDialogBody')
  if(!body)return
  const tab=body.dataset.tab
  const open=new Set([...body.querySelectorAll('details[open]')].map(el=>el.dataset.key))
  const at=body.contains(document.activeElement)?document.activeElement:null
  const focusId=at?.id,focusKey=at?.dataset.key||at?.parentElement?.dataset.key
  const top=body.scrollTop,left=body.querySelector('.clbTableWrap')?.scrollLeft||0
  drawCollabBody(body)
  body.dataset.tab=collabTab
  if(tab!==collabTab){body.scrollTop=0;return}
  for(const el of body.querySelectorAll('details'))if(open.has(el.dataset.key))el.open=true
  const wrap=body.querySelector('.clbTableWrap')
  if(wrap)wrap.scrollLeft=left
  body.scrollTop=top
  if(!at)return
  const next=focusId?$(focusId):[...body.querySelectorAll('[data-key]')].find(el=>el.dataset.key===focusKey)
  const target=next?.tagName==='DETAILS'?next.querySelector('summary'):next
  target?.focus({preventScroll:true})
}

function drawCollabBody(body){
  body.textContent=''
  if(collabLoading&&!collabLeadState&&!collabLegionState){
    const loading=clbEl('div','clbEmptyState')
    loading.append(clbEl('strong','','正在读取协作状态…'))
    body.append(loading)
    return
  }
  if(collabStatusMsg){
    const errBar=clbEl('div','clbAlertBar')
    errBar.append(clbEl('p','',collabStatusMsg))
    const retryBtn=clbEl('button','outline clbRowBtn','重试')
    retryBtn.type='button'
    retryBtn.onclick=async()=>{
      await refreshCollabState()
      renderCollabBody()
    }
    errBar.append(retryBtn)
    body.append(errBar)
  }
  if(!collabLeadState||!collabLegionState){
    if(!collabStatusMsg){
      const empty=clbEl('div','clbEmptyState')
      empty.append(clbEl('strong','','请先选择会话'))
      body.append(empty)
    }
    return
  }
  if(collabTab==='lead')renderLeadPanel(body)
  else renderLegionPanel(body)
}

async function openCollabDialog(initialTab='lead'){
  const dlg=$('collabDialog')
  if(!dlg)return
  collabTab=initialTab
  collabBucketFilter='all'
  // Open at once. The sheet has a fixed size, so the answer fills it without moving anything.
  const refreshed=refreshCollabState()
  setCollabTab(collabTab)
  if(!dlg.open)dlg.showModal()
  await refreshed
  renderCollabBody()
  clbSyncHeaderChrome()
  clbSyncPoll()
}

function syncCollabHeader(){
  const btn=$('openCollab')
  if(btn)btn.hidden=!!state?.tutorial||!session
  const running=!!state?.hostVerifying
  // A short run can start and finish between two polls, so the open panel is compared as well.
  if(running===collabVerifying&&running===!!collabLegionState?.verifying)return
  collabVerifying=running
  if($('collabDialog')?.open)refreshCollabState({quiet:true}).then(renderCollabBody)
}

function initCollab(){
  const btn=$('openCollab')
  if(btn)btn.onclick=()=>openCollabDialog('lead')
  const refresh=$('refreshCollabDialog')
  if(refresh)refresh.onclick=async()=>{
    await refreshCollabState()
    renderCollabBody()
  }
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
  if(dlg){
    backdropClose(dlg,()=>dlg.close())
    dlg.addEventListener('close',clbStopPoll)
  }
}
