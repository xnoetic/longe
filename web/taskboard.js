// Host R-99 · Collaboration CR-25..CR-29 · D-122 · #380.
// Host-owned trusted TaskBoard UI. Survives Workbench disable/uninstall; supports three-state ownership
// (user / agent / external), deadlines + daily ask, done criteria & completion evidence, four overdue dispositions,
// foldable void tray, legacy migration banners, and preauthorization dialog.

const COLUMNS = [
  { id: 'todo', label: '待办' },
  { id: 'doing', label: '进行中' },
  { id: 'review', label: '待验收' },
  { id: 'done', label: '完成' }
]
const OWNER_LABELS = { user: '归我', agent: '归 Agent', external: '等别人' }
const ACCESS_LABELS = { plan: '计划模式', ask: '默认权限', acceptEdits: '允许编辑', full: '完全访问' }

export function createHostTaskBoard(ctx) {
  const { api, node, button, icon, modal, close, report, onOpenSession, onChanged, onRequestNotifyPerm } = ctx
  let dialog = document.getElementById('hostTaskBoardDialog')
  if (!dialog) {
    dialog = document.createElement('dialog')
    dialog.id = 'hostTaskBoardDialog'
    dialog.setAttribute('aria-labelledby', 'htbHeading')
    document.body.append(dialog)
  }

  let snap = null
  let lastSnapKey = ''
  let statusText = ''
  let statusErr = false
  let focusCardId = null
  let pollTimer = null
  let dragCard = null

  function setStatus(text, isErr = false) {
    statusText = text || ''
    statusErr = !!isErr
    const el = dialog.querySelector('.htbStatus')
    if (el) {
      el.textContent = statusText
      el.classList.toggle('error', statusErr)
      el.hidden = !statusText
    }
  }

  function explainErr(err) {
    const code = err?.code || err?.message || ''
    const map = {
      STALE: '看板已在其他窗口更新，请核对后重试。',
      ROLE_DENIED: '仅归属 Agent 的卡片可派发执行（Agent 无权自行迁移卡片）。',
      ALREADY_DISPATCHED: '该卡片已在派发或已关联活跃会话。',
      PREAUTH_REQUIRED: '请先在「设置预授权」中确认模型和权限。',
      SILENT_FULL_ACCESS_DENIED: '禁止静默开启完全访问，请显式勾选确认。',
      QUOTA_FULL: '已达并发上限，卡片留在待办等待空位。',
      PROJECT_MISMATCH: '卡片绑定的项目与看板预授权项目不一致，未启动派发。',
      WORKBENCH_UNAVAILABLE: 'Agent 工作台未启用，不能派发给 Agent；看板仍可查看、编辑与提醒。',
      CONFIRM_REQUIRED: '把卡片交给 Agent 需要先确认模型外发范围。',
      READ_ONLY: '任务看板数据文件损坏，已切为只读，未改动原文件。'
    }
    return map[code] || (typeof err?.message === 'string' ? err.message : '操作失败')
  }

  async function refresh(quiet = false) {
    try {
      const next = await api('taskboard')
      const nextKey = JSON.stringify(next)
      const changed = nextKey !== lastSnapKey
      snap = next
      lastSnapKey = nextKey
      if (dialog.open && (!quiet || (changed && !dialog.querySelector('.htbAddWrap[open]')))) render()
      return snap
    } catch (e) {
      if (!quiet) setStatus(explainErr(e), true)
      return snap
    }
  }

  async function mutate(payload, okText = '', retried = false) {
    try {
      snap = await api('taskboard/op', payload)
      lastSnapKey = JSON.stringify(snap)
      setStatus(okText, false)
      render()
      onChanged?.()
      return snap
    } catch (e) {
      if ((e?.code === 'STALE' || e?.message === 'STALE') && !retried) {
        await refresh(true)
        const unchanged = payload.action === 'createCard' ||
          snap?.cards?.some(c => c.id === payload.cardId && c.revision === payload.expectedCardRevision)
        if (unchanged && snap && snap.boardRevision !== payload.expectedBoardRevision) {
          return mutate({ ...payload, expectedBoardRevision: snap.boardRevision }, okText, true)
        }
      }
      setStatus(explainErr(e), true)
      await refresh(true)
      return null
    }
  }

  async function promptFirstDeadlineNotification() {
    try {
      const ns = await api('notifications/settings')
      if (!ns || ns.askedOnFirstDeadline || ns.enabled) return
      await api('notifications/settings', { askedOnFirstDeadline: true })
      const msg = node('p', '你刚给任务设了期限。要不要开启系统通知？默认关闭，开启后每天全局最多 3 条（22:00–09:00 静音），且默认不带任务标题。')
      modal('开启到期系统通知？', [msg], [
        button('暂不开启', close, 'secondary'),
        button('开启通知', async () => {
          close()
          await api('notifications/settings', { enabled: true, askedOnFirstDeadline: true })
          await onRequestNotifyPerm?.()
          onChanged?.()
        }, 'primary')
      ])
    } catch { /* non-blocking */ }
  }

  function openAuthModal() {
    if (!snap) return
    if (!snap.workbenchAvailable) {
      setStatus(snap.workbenchUnavailableReason || 'Agent 工作台未启用，暂不能配置派发预授权。', true)
      return
    }
    const auth = snap.auth || {}
    const models = snap.availableModels || []
    const modelSel = node('select')
    for (const m of models) {
      const o = node('option', m.label + (m.external ? '（外部）' : '（本机）'))
      o.value = m.id
      if (m.id === auth.modelId) o.selected = true
      modelSel.append(o)
    }
    const extCheck = node('input')
    extCheck.type = 'checkbox'
    extCheck.checked = !!auth.externalConfirmed
    const modeSel = node('select')
    for (const [id, label] of Object.entries(ACCESS_LABELS)) {
      const o = node('option', label)
      o.value = id
      if (id === (auth.accessMode || 'ask')) o.selected = true
      modeSel.append(o)
    }
    const fullCheck = node('input')
    fullCheck.type = 'checkbox'
    fullCheck.checked = !!auth.allowFullAccess
    const projInput = node('input')
    projInput.value = auth.projectRoot || ''
    projInput.placeholder = '/absolute/path/to/project'
    const parInput = node('input')
    parInput.type = 'number'
    parInput.min = '1'
    parInput.max = '8'
    parInput.value = String(auth.requestedParallel || 1)

    const wrap = (label, input, row = false) => {
      const l = node('label', null, row ? 'htbCheck' : '')
      if (row) l.append(input, node('span', label))
      else l.append(node('span', label), input)
      return l
    }
    const box = node('div', null, 'htbAddForm')
    box.append(
      wrap('预授权模型', modelSel),
      wrap('访问权限', modeSel),
      wrap('关联项目目录（可选）', projInput),
      wrap('并发上限（1–8）', parInput),
      wrap('我确认向所选外部模型发送 Agent 卡片内容', extCheck, true),
      wrap('我明确授权使用「完全访问」', fullCheck, true)
    )
    modal('任务看板预授权（仅对归属 Agent 的卡片生效）', [box], [
      button('取消', close, 'secondary'),
      button('保存预授权', async () => {
        try {
          snap = await api('taskboard/auth', {
            expectedBoardRevision: snap.boardRevision,
            modelId: modelSel.value,
            externalConfirmed: extCheck.checked,
            accessMode: modeSel.value,
            allowFullAccess: fullCheck.checked,
            projectRoot: projInput.value.trim() || null,
            parallel: Number(parInput.value) || 1
          })
          close()
          setStatus('预授权已保存。')
          render()
          onChanged?.()
        } catch (e) {
          setStatus(explainErr(e), true)
        }
      }, 'primary')
    ])
  }

  function openMarkDoneModal(card) {
    const ptrInput = node('input')
    ptrInput.placeholder = '可选：longe://session/... 或其他指针，空格分隔'
    const cmdInput = node('textarea')
    cmdInput.rows = 3
    cmdInput.placeholder = '可选：粘贴验收命令输出摘要'
    const noEvCheck = node('input')
    noEvCheck.type = 'checkbox'
    noEvCheck.checked = true
    const form = node('div', null, 'htbAddForm')
    const l1 = node('label', null, 'htbFullRow'); l1.append(node('span', '凭据指针（可选）'), ptrInput)
    const l2 = node('label', null, 'htbFullRow'); l2.append(node('span', '命令结果摘录（可选）'), cmdInput)
    const l3 = node('label', null, 'htbCheck htbFullRow'); l3.append(noEvCheck, node('span', '未附凭据直接标完成（记录为「没附凭据」）'))
    form.append(l1, l2, l3)
    modal(`标记完成：${card.title}`, [form], [
      button('取消', close, 'secondary'),
      button('确认完成', async () => {
        const ptrs = ptrInput.value.trim() ? ptrInput.value.trim().split(/\s+/) : []
        const cmdOut = cmdInput.value.trim() || null
        const noEv = ptrs.length === 0 && !cmdOut ? true : noEvCheck.checked
        close()
        await mutate({
          action: 'moveCard',
          expectedBoardRevision: snap.boardRevision,
          cardId: card.id,
          expectedCardRevision: card.revision,
          targetColumn: 'done',
          evidencePointers: ptrs,
          evidenceCommandOutput: cmdOut,
          evidenceNoEvidence: noEv
        }, '已标记完成。')
      }, 'primary')
    ])
  }

  function openRescheduleModal(card, isSplit = false) {
    const dueInput = node('input')
    dueInput.value = card.dueDate || ''
    dueInput.placeholder = 'YYYY-MM-DD 或 YYYY-MM-DDTHH:mm'
    const subInput = node('input')
    subInput.value = isSplit ? card.title + '（下一步）' : ''
    subInput.placeholder = '拆分后的子任务标题'
    const form = node('div', null, 'htbAddForm')
    if (isSplit) {
      const l0 = node('label', null, 'htbFullRow'); l0.append(node('span', '拆出的子任务标题'), subInput)
      form.append(l0)
    }
    const l1 = node('label', null, 'htbFullRow'); l1.append(node('span', '新期限（本地时间）'), dueInput)
    form.append(l1)
    modal(isSplit ? `改小拆分：${card.title}` : `改期：${card.title}`, [form], [
      button('取消', close, 'secondary'),
      button('确认', async () => {
        close()
        await mutate({
          action: 'disposeOverdue',
          expectedBoardRevision: snap.boardRevision,
          cardId: card.id,
          expectedCardRevision: card.revision,
          disposition: isSplit ? 'split' : 'reschedule',
          dueDate: dueInput.value.trim() || null,
          splitSubTitle: isSplit ? subInput.value.trim() : null
        }, isSplit ? '已拆分任务。' : '已改期，将按新期限重新催问。')
      }, 'primary')
    ])
  }

  function confirmAssignAgent(card) {
    const warn = node('p', `把「${card.title}」的归属从「${OWNER_LABELS[card.owner] || card.owner}」改为「归 Agent」后，若开工派发，卡片内容与同板 Agent 标题会发送到你预授权的模型目的地。确定要交给 Agent 吗？`)
    modal('确认交给 Agent', [warn], [
      button('先不改', close, 'secondary'),
      button('确认交给 Agent', async () => {
        close()
        await mutate({
          action: 'disposeOverdue',
          expectedBoardRevision: snap.boardRevision,
          cardId: card.id,
          expectedCardRevision: card.revision,
          disposition: 'assign_agent',
          confirmExternalSwitch: true
        }, '已改为归 Agent。')
      }, 'primary')
    ])
  }

  function renderCard(c) {
    const art = node('article', null, 'htbCard')
    art.dataset.cardId = c.id
    art.dataset.owner = c.owner
    if (c.overdue) art.classList.add('overdue')
    if (c.needsYou || c.anomaly) art.classList.add('needsYou')
    if (focusCardId && focusCardId === c.id) art.dataset.focused = 'true'
    art.draggable = !snap.broken && !c.dispatching
    art.addEventListener('dragstart', e => {
      dragCard = { id: c.id, rev: c.revision, col: c.column, owner: c.owner }
      e.dataTransfer?.setData('text/plain', c.id)
    })
    art.addEventListener('dragend', () => {
      dragCard = null
      for (const n of dialog.querySelectorAll('.htbCol.dragOver')) n.classList.remove('dragOver')
    })

    art.append(node('h3', c.title, 'htbCardTitle'))
    if (c.body) art.append(node('p', c.body, 'htbCardBody'))

    const chips = node('div', null, 'htbChips')
    const ownerText = c.owner === 'external' && c.externalOwnerName ? `等 ${c.externalOwnerName}` : (OWNER_LABELS[c.owner] || c.owner)
    chips.append(node('span', ownerText, c.owner === 'agent' ? 'htbChip ownerAgent' : 'htbChip'))
    if (c.dueDate) chips.append(node('span', (c.overdue ? '已过期限 ' : '期限 ') + c.dueDate, c.overdue ? 'htbChip overdue' : 'htbChip'))
    if (c.dailyAsk) chips.append(node('span', '每天问', 'htbChip'))
    if (c.dispatching) chips.append(node('span', '派发中', 'htbChip'))
    if (c.needsYou) chips.append(node('span', '需要你确认', 'htbChip overdue'))
    if (c.anomaly) chips.append(node('span', '异常：' + (c.anomalyCode || '未正常结束'), 'htbChip overdue'))
    if (c.worktreeBranch) chips.append(node('span', c.worktreeBranch, 'htbChip'))
    art.append(chips)

    if (c.doneCriteria) art.append(node('p', '完成标准：' + c.doneCriteria, 'htbCriteria'))
    if (c.lastErrorMessage) art.append(node('p', c.lastErrorMessage, 'htbStatus error'))
    if (c.lastReply && (c.column === 'review' || c.column === 'done')) art.append(node('p', c.lastReply, 'htbEvidence'))
    if (c.column === 'done' && c.completionEvidence) {
      const ev = c.completionEvidence
      const evText = ev.noEvidence
        ? '完成凭据：没附凭据'
        : '完成凭据：' + [ev.pointers?.join(' '), ev.commandOutput].filter(Boolean).join(' · ')
      art.append(node('p', evText, 'htbEvidence'))
    }

    const actions = node('div', null, 'htbCardActions')
    const addBtn = (label, cls, fn, disabled = false) => {
      const b = button(label, fn, cls)
      b.disabled = !!snap.broken || disabled
      actions.append(b)
    }

    if (c.column === 'todo') {
      if (c.owner === 'agent') {
        addBtn('开始执行', 'primary', () => mutate({
          action: 'startCard', expectedBoardRevision: snap.boardRevision, cardId: c.id, expectedCardRevision: c.revision
        }, '已发起派发。'), !snap.workbenchAvailable)
      } else {
        addBtn('移到进行中', 'secondary', () => mutate({
          action: 'moveCard', expectedBoardRevision: snap.boardRevision, cardId: c.id, expectedCardRevision: c.revision, targetColumn: 'doing'
        }, '已移到进行中。'))
      }
      addBtn('完成', 'secondary', () => openMarkDoneModal(c))
      addBtn('作废', 'secondary', () => mutate({
        action: 'voidCard', expectedBoardRevision: snap.boardRevision, cardId: c.id, expectedCardRevision: c.revision
      }, '已收入作废栏。'))
    } else if (c.column === 'doing') {
      if (c.sessionId) addBtn(c.needsYou ? '去审批' : '打开会话', c.needsYou ? 'primary' : 'secondary', () => { dialog.close(); onOpenSession?.(c.sessionId) })
      addBtn('退回待办', 'secondary', () => mutate({
        action: 'moveCard', expectedBoardRevision: snap.boardRevision, cardId: c.id, expectedCardRevision: c.revision, targetColumn: 'todo'
      }))
      if (!c.dispatching) addBtn('完成', 'primary', () => openMarkDoneModal(c))
    } else if (c.column === 'review') {
      if (c.sessionId) addBtn('打开会话', 'secondary', () => { dialog.close(); onOpenSession?.(c.sessionId) })
      addBtn('验收完成', 'primary', () => openMarkDoneModal(c))
      if (c.sessionId) addBtn('打回返工', 'secondary', () => mutate({
        action: 'moveCard', expectedBoardRevision: snap.boardRevision, cardId: c.id, expectedCardRevision: c.revision, targetColumn: 'doing'
      }))
    } else {
      if (c.sessionId) addBtn('打开会话', 'secondary', () => { dialog.close(); onOpenSession?.(c.sessionId) })
      addBtn('退回待办', 'secondary', () => mutate({
        action: 'moveCard', expectedBoardRevision: snap.boardRevision, cardId: c.id, expectedCardRevision: c.revision, targetColumn: 'todo'
      }))
    }

    // Four explicit overdue dispositions (Host R-99 / #380): 改期 / 改小 / 交给 Agent / 作废.
    if (c.overdue && c.column !== 'done' && c.column !== 'review') {
      addBtn('改期', 'secondary', () => openRescheduleModal(c, false))
      addBtn('改小', 'secondary', () => openRescheduleModal(c, true))
      if (c.owner !== 'agent') addBtn('交给 Agent', 'secondary', () => confirmAssignAgent(c))
    }

    art.append(actions)
    return art
  }

  function render() {
    if (!dialog.open) return
    const head = node('div', null, 'htbHead')
    const headTitle = node('div', null, 'htbHeadTitle')
    const h2 = node('h2', '任务看板')
    h2.id = 'htbHeading'
    h2.tabIndex = -1
    const auth = snap?.auth || {}
    const metaLabel = snap
      ? `${auth.configuredByOwner && auth.modelId ? auth.modelId : '未预授权'} · Agent 并发 ${snap.doingCount}/${snap.effectiveParallel}`
      : '加载中…'
    headTitle.append(h2, node('span', metaLabel, 'htbMeta'))

    const headActions = node('div', null, 'htbHeadActions')
    const authBtn = button('设置预授权', () => openAuthModal(), 'secondary')
    authBtn.disabled = !snap?.workbenchAvailable
    const refreshBtn = button(null, () => refresh().catch(report), 'icon')
    refreshBtn.append(icon('refresh'))
    refreshBtn.setAttribute('aria-label', '刷新任务看板')
    const closeBtn = button(null, () => dialog.close(), 'icon')
    closeBtn.append(icon('close'))
    closeBtn.setAttribute('aria-label', '关闭任务看板')
    headActions.append(authBtn, refreshBtn, closeBtn)
    head.append(headTitle, headActions)

    const banners = node('div', null, 'htbBanners')
    if (snap?.broken) banners.append(node('div', '任务看板数据文件损坏，已切为只读展示，不会覆盖原文件。', 'htbBanner'))
    if (snap && !snap.workbenchAvailable) banners.append(node('div', snap.workbenchUnavailableReason || 'Agent 工作台未启用，不能派发给 Agent；看板仍可查看、编辑和到期提醒。', 'htbBanner'))
    if (snap?.legacyPreauthResetNotice) banners.append(node('div', snap.legacyPreauthResetNotice, 'htbBanner'))
    if (snap?.legacyCorruptPath) banners.append(node('div', `旧版看板文件损坏，未覆盖原文件（路径：${snap.legacyCorruptPath}）。`, 'htbBanner'))
    if (snap?.offlineMissedCount > 0) {
      const b = node('div', null, 'htbBanner')
      b.append(node('span', `关着的时候过了 ${snap.offlineMissedCount} 个期限，已列进「等你拍板」。`))
      b.append(button('知道了', () => mutate({ action: 'clearOfflineBanner' }), 'secondary'))
      banners.append(b)
    }
    if (snap?.legacyMergeOffer) {
      const b = node('div', null, 'htbBanner')
      b.append(node('span', `检测到旧版看板文件新增了 ${snap.legacyMergeOffer.newCardCount} 张卡片，是否补并？`))
      const acts = node('div', null, 'htbBannerActions')
      acts.append(
        button('补并新增卡片', () => mutate({ action: 'mergeLegacy', expectedBoardRevision: snap.boardRevision }, '已幂等补并旧版新增卡片。'), 'primary'),
        button('不再提示', () => mutate({ action: 'dismissLegacyMerge', expectedBoardRevision: snap.boardRevision }), 'secondary')
      )
      b.append(acts)
      banners.append(b)
    }

    const statusLine = node('div', statusText, statusErr ? 'htbStatus error' : 'htbStatus')
    statusLine.setAttribute('role', 'status')
    statusLine.hidden = !statusText

    // New card foldable form (default owner: user).
    const addDetails = node('details', null, 'htbAddWrap')
    addDetails.append(node('summary', '新建任务卡（默认归我）'))
    const form = node('div', null, 'htbAddForm')
    const titleIn = node('input'); titleIn.placeholder = '做什么（必填）'; titleIn.id = 'htbNewTitle'
    const ownerSel = node('select'); ownerSel.id = 'htbNewOwner'
    for (const [k, v] of Object.entries(OWNER_LABELS)) {
      const o = node('option', v); o.value = k; if (k === 'user') o.selected = true; ownerSel.append(o)
    }
    const extIn = node('input'); extIn.placeholder = '等谁（归属「等别人」时填写）'; extIn.id = 'htbNewExt'
    const dueIn = node('input'); dueIn.placeholder = '期限：YYYY-MM-DD 或 YYYY-MM-DDTHH:mm'; dueIn.id = 'htbNewDue'
    const critIn = node('input'); critIn.placeholder = '凭什么算完（选填）'; critIn.id = 'htbNewCriteria'
    const projIn = node('input'); projIn.placeholder = '项目目录（选填）'; projIn.id = 'htbNewProject'
    const bodyIn = node('textarea'); bodyIn.rows = 2; bodyIn.placeholder = '说明（选填）'; bodyIn.id = 'htbNewBody'
    const dailyIn = node('input'); dailyIn.type = 'checkbox'; dailyIn.id = 'htbNewDaily'
    const field = (label, el, cls = '') => { const l = node('label', null, cls); l.append(node('span', label), el); return l }
    const dailyLbl = node('label', null, 'htbCheck'); dailyLbl.append(dailyIn, node('span', '过期后每天问一次'))
    const addBtn = button('添加卡片', async () => {
      if (!snap) await refresh()
      const title = titleIn.value.trim()
      if (!title) { setStatus('请填写卡片标题。', true); return }
      const due = dueIn.value.trim() || null
      const res = await mutate({
        action: 'createCard',
        expectedBoardRevision: snap.boardRevision,
        title,
        body: bodyIn.value.trim(),
        owner: ownerSel.value,
        externalOwnerName: ownerSel.value === 'external' ? extIn.value.trim() : null,
        dueDate: due,
        dailyAsk: dailyIn.checked,
        doneCriteria: critIn.value.trim() || null,
        projectPath: projIn.value.trim() || null
      }, '已添加任务卡。')
      if (res) {
        titleIn.value = ''; bodyIn.value = ''; dueIn.value = ''; critIn.value = ''; extIn.value = ''; dailyIn.checked = false
        addDetails.open = false
        if (due) await promptFirstDeadlineNotification()
      }
    }, 'primary')
    form.append(
      field('标题', titleIn),
      field('归属', ownerSel),
      field('等谁（选填）', extIn),
      field('期限（选填）', dueIn),
      field('凭什么算完（选填）', critIn),
      field('关联项目（选填）', projIn),
      field('说明（选填）', bodyIn, 'htbFullRow'),
      dailyLbl,
      addBtn
    )
    addDetails.append(form)

    const body = node('div', null, 'htbBody')
    const activeCards = (snap?.cards || []).filter(c => !c.voided)
    const voidedCards = (snap?.cards || []).filter(c => c.voided)

    const cols = node('div', null, 'htbColumns')
    for (const col of COLUMNS) {
      const colCards = activeCards.filter(c => c.column === col.id)
      const sec = node('section', null, 'htbCol')
      sec.dataset.column = col.id
      sec.setAttribute('aria-label', col.label)
      sec.addEventListener('dragover', e => { if (!dragCard) return; e.preventDefault(); sec.classList.add('dragOver') })
      sec.addEventListener('dragleave', () => sec.classList.remove('dragOver'))
      sec.addEventListener('drop', async e => {
        e.preventDefault()
        sec.classList.remove('dragOver')
        const d = dragCard
        dragCard = null
        if (!d || d.col === col.id) return
        if (col.id === 'doing' && d.col === 'todo' && d.owner === 'agent') {
          await mutate({ action: 'startCard', expectedBoardRevision: snap.boardRevision, cardId: d.id, expectedCardRevision: d.rev }, '已发起派发。')
        } else if (col.id === 'done') {
          const targetCard = activeCards.find(x => x.id === d.id)
          if (targetCard) openMarkDoneModal(targetCard)
        } else {
          await mutate({ action: 'moveCard', expectedBoardRevision: snap.boardRevision, cardId: d.id, expectedCardRevision: d.rev, targetColumn: col.id })
        }
      })

      const ch = node('div', null, 'htbColHead')
      ch.append(node('span', col.label), node('span', String(colCards.length), 'htbColCount'))
      sec.append(ch)
      if (colCards.length === 0) sec.append(node('p', '暂无卡片', 'htbEmpty'))
      else for (const c of colCards) sec.append(renderCard(c))
      cols.append(sec)
    }
    body.append(cols)

    // Foldable voided tray with restore to todo.
    const voidTray = node('details', null, 'htbVoidTray')
    voidTray.append(node('summary', `已作废（${voidedCards.length}）`))
    if (voidedCards.length === 0) {
      voidTray.append(node('p', '暂无作废卡片。', 'htbEmpty'))
    } else {
      const vlist = node('div', null, 'htbVoidList')
      for (const vc of voidedCards) {
        const cardEl = node('article', null, 'htbCard')
        cardEl.append(node('h3', vc.title, 'htbCardTitle'))
        cardEl.append(button('恢复到待办', () => mutate({
          action: 'restoreCard', expectedBoardRevision: snap.boardRevision, cardId: vc.id, expectedCardRevision: vc.revision
        }, '已恢复到待办。'), 'secondary'))
        vlist.append(cardEl)
      }
      voidTray.append(vlist)
    }
    body.append(voidTray)

    dialog.replaceChildren(head, banners, statusLine, addDetails, body)
  }

  dialog.addEventListener('close', () => {
    if (pollTimer) { clearInterval(pollTimer); pollTimer = null }
    focusCardId = null
  })

  async function open(cardId = null) {
    focusCardId = cardId && cardId !== 'review' ? cardId : null
    statusText = ''
    statusErr = false
    await refresh(true)
    if (!dialog.open) dialog.showModal()
    render()
    dialog.querySelector('#htbHeading')?.focus({ preventScroll: true })
    if (pollTimer) clearInterval(pollTimer)
    pollTimer = setInterval(() => { if (dialog.open) refresh(true) }, 3000)
  }

  return { open, refresh, close: () => { if (dialog.open) dialog.close() } }
}
