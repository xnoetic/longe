// D-150 / Ledger S-8..S-10, R-9..R-10 · 周期 AI 订阅管理、自研白瓷弹窗与日历续费提醒联动
const createSubscriptionsController = ({ M, ui, storeState, byId, escHtml, markDirty, nextEntryId, animateAcctBalance, refreshAllStats, showToast, switchTab, noRoom, storeSettled, freshenFromDisk }) => {
  const calState = {
    ready: false,
    state: 'unknown', // ready | disabled | not_installed | wiring_missing | wiring_reconfirm | provider_stopped | unavailable | unknown
    detail: '',
    pendingSync: false,
    syncing: false,
    lastSyncedCount: 0,
    lastError: '',
  }

  let listHtml = ''

  const subUi = {
    filter: 'active', // active | cancelled
    flashId: null,
    editingId: null,
    cancellingId: null,
    keepEndMemo: false,
    form: {
      currency: 'USD',
      rateStr: '7.25',
      accountId: 1,
      cycle: 'monthly',
      anchorDate: M.todayIso(),
      isTrial: false,
      syncToCalendar: true,
      remindOffsets: [3, 0],
      remindTime: '09:30',
      recordFirst: true,
      pickerYear: Number(M.todayIso().slice(0, 4)),
      pickerMonth: Number(M.todayIso().slice(5, 7)),
    },
  }

  const weekdayText = iso => {
    const dt = M.parseIsoUtc(iso)
    return dt ? '星期' + ['日', '一', '二', '三', '四', '五', '六'][dt.getUTCDay()] : ''
  }

  const subGlyph = name => {
    const trimmed = String(name || '').trim()
    if (!trimmed) return '订'
    if (/^[A-Za-z]{2,}/.test(trimmed)) return trimmed.slice(0, 2)
    return [...trimmed][0]
  }

  const subToneClass = name => {
    const n = String(name || '').toLowerCase()
    if (n.includes('claude') || n.includes('anthropic')) return 't-claude'
    if (n.includes('cursor') || n.includes('github') || n.includes('copilot')) return 't-cursor'
    if (n.includes('perplexity')) return 't-perplexity'
    if (n.includes('midjourney')) return 't-mj'
    return 't-openai'
  }

  // ---- 日历接线探测与托管提醒同步 (R-10) ----

  async function probeCalendarStatus(autoSyncIfReady = false) {
    if (typeof Longe === 'undefined' || typeof Longe.ledgerCalendarStatus !== 'function' || Longe.checking) {
      calState.ready = false
      calState.state = 'unavailable'
      calState.detail = '当前为离线预览环境，暂未连接日历。'
      renderSubscriptionsView()
      renderOverviewSubCard()
      return calState
    }
    const wasDown = !calState.ready && calState.state !== 'unknown'
    try {
      const res = await Longe.ledgerCalendarStatus()
      calState.state = res?.state || 'unavailable'
      calState.ready = !!res?.ready
      calState.detail = res?.detail || ''
      if (calState.ready) calState.lastError = ''
      renderSubscriptionsView()
      renderOverviewSubCard()
      if (autoSyncIfReady && calState.ready && calState.pendingSync) {
        await syncNow({ silent: !wasDown })
      }
    } catch {
      calState.ready = false
      calState.state = 'unavailable'
      calState.detail = '暂时无法获取日历接线状态。'
      renderSubscriptionsView()
      renderOverviewSubCard()
    }
    return calState
  }

  // R-10. Counts every change Calendar has to hear about, so a sync that began earlier cannot mark a later one as done.
  let syncGen = 0, syncedDay = ''

  function markSyncNeeded() {
    syncGen++
    calState.pendingSync = true
  }

  // R-9. The wording of a trial changes once its first charge has passed.
  function markIfDayChanged() {
    if (syncedDay && syncedDay !== M.todayIso()) markSyncNeeded()
  }

  async function syncNow({ silent = true } = {}) {
    if (typeof Longe === 'undefined' || typeof Longe.ledgerCalendarSync !== 'function' || Longe.checking) {
      return { ok: false, skipped: true }
    }
    // The run in progress sees the newer generation and goes round again.
    if (calState.syncing) return { ok: false, busy: true }
    if (!storeSettled()) {
      calState.pendingSync = true
      if (!silent) showToast('账本还没存好', '保存成功后会自动同步到日历')
      return { ok: false, deferred: true }
    }
    calState.syncing = true
    renderSubscriptionsView()
    try {
      for (;;) {
        // R-10. Only what is on disk may replace Calendar's list. Another window may have saved since.
        if (!await freshenFromDisk()) { calState.pendingSync = true; return { ok: false, deferred: true } }
        const gen = syncGen, day = M.todayIso()
        const items = M.buildCalendarManagedItems(ui.ledger, day)
        const problem = M.managedItemsProblem(items)
        if (problem) {
          calState.pendingSync = true
          calState.lastError = problem
          if (!silent) showToast('日历暂未同步', problem)
          return { ok: false, detail: problem }
        }
        const res = await Longe.ledgerCalendarSync({ items })
        if (!res?.ok) {
          calState.pendingSync = true
          calState.lastError = res?.detail || '日历暂未接受同步。'
          if (!silent) showToast('日历暂未同步', calState.lastError)
          return { ok: false, detail: calState.lastError }
        }
        calState.ready = true
        calState.state = 'ready'
        calState.detail = ''
        calState.lastSyncedCount = Number(res.synced || 0)
        calState.lastError = ''
        syncedDay = day
        if (gen !== syncGen) {
          // Not saved yet: the save starts the next sync.
          if (!storeSettled()) return { ok: false, deferred: true }
          continue
        }
        calState.pendingSync = false
        if (!silent) showToast('已同步到日历', `日历当前生效 ${calState.lastSyncedCount} 条账本托管提醒`)
        return { ok: true, synced: calState.lastSyncedCount, removed: Number(res.removed || 0) }
      }
    } catch (err) {
      calState.pendingSync = true
      const code = err?.code || err?.error || ''
      if (code === 'STORAGE_PAUSED') {
        calState.lastError = '磁盘空间受限，日历暂停写入。'
      } else {
        await probeCalendarStatus(false)
        calState.lastError = calState.detail || '日历暂未联动，恢复接线后可重新同步。'
      }
      if (!silent) showToast('日历暂未同步', calState.lastError)
      return { ok: false, code, detail: calState.lastError }
    } finally {
      calState.syncing = false
      renderSubscriptionsView()
      renderOverviewSubCard()
    }
  }

  async function openCalendarOnDate(dateStr) {
    if (typeof Longe === 'undefined' || typeof Longe.ledgerOpenCalendar !== 'function') return
    try {
      await Longe.ledgerOpenCalendar(dateStr || '')
    } catch {
      showToast('无法打开日历', '请先在应用管理中确认日历已启用。')
    }
  }

  // ---- 总览右侧「即将续费」紧凑卡片 ----

  function renderOverviewSubCard() {
    const slab = byId('overviewSubsSlab')
    if (!slab) return
    const today = M.todayIso()
    const sum = M.computeSubscriptionSummary(ui.ledger, today)
    const countBadge = byId('overviewSubsBadge')
    const metaEl = byId('overviewSubsMeta')
    const listEl = byId('overviewSubsList')

    if (!sum.activeCount) {
      countBadge.className = 'tag'
      countBadge.textContent = '未登记'
      metaEl.textContent = '记录 AI 等周期订阅，自动联动日历续费提醒'
      listEl.innerHTML = `<div class="sub-empty-inline"><button type="button" class="btn btn-sm" id="overviewAddSubBtn">+ 记录首笔 AI 订阅</button></div>`
      listEl.querySelector('#overviewAddSubBtn')?.addEventListener('click', () => { switchTab(4); openSubModal(null, M.AI_SUB_PRESETS[0]) })
      return
    }

    const soonCount = sum.upcoming.filter(u => u.daysUntil >= 0 && u.daysUntil <= 7).length
    countBadge.className = soonCount > 0 ? 'tag warn' : 'tag good'
    countBadge.textContent = soonCount > 0 ? `${soonCount} 项 7 天内扣款` : `${sum.activeCount} 项生效`
    metaEl.textContent = `折合月度固定 ${M.fmtYuanInt(sum.monthlyCents)} · ${calState.ready ? '日历联动中' : '日历未联动'}`

    const top3 = sum.upcoming.slice(0, 3)
    listEl.innerHTML = top3.map(u => {
      const s = u.sub
      const cm = M.subCycleMeta(s.cycle)
      const orig = M.fmtOriginCents(s.priceCents, s.currency)
      const dueTxt = u.daysUntil === 0 ? '今日扣款' : `${u.daysUntil} 天后 · ${M.shortDateLabel(u.nextDate, today)}`
      return `
        <button type="button" class="ov-sub-row" data-ov-sub="${escHtml(s.id)}">
          <span class="ov-sub-glyph ${subToneClass(s.name)}">${escHtml(subGlyph(s.name))}</span>
          <span class="ov-sub-main">
            <b>${escHtml(s.name)}</b>
            <small>${escHtml(dueTxt)} · ${escHtml(cm.short)}</small>
          </span>
          <span class="ov-sub-amt money">${escHtml(orig)}</span>
        </button>
      `
    }).join('')
    listEl.querySelectorAll('[data-ov-sub]').forEach(btn => btn.addEventListener('click', () => focusSubscription(btn.dataset.ovSub)))
  }

  // ---- 视图 4：订阅页主渲染 ----

  function renderSubscriptionsView() {
    const view = byId('view-4')
    if (!view) return
    const today = M.todayIso()
    const sum = M.computeSubscriptionSummary(ui.ledger, today)
    const subs = Array.isArray(ui.ledger.subscriptions) ? ui.ledger.subscriptions : []
    const acctMap = new Map(ui.ledger.accounts.map(a => [a.id, a]))

    byId('subKpiActive').textContent = `${sum.activeCount} 项`
    byId('subKpiRemCount').textContent = `${calState.ready && !calState.pendingSync ? '日历已挂' : '待同步'} ${sum.reminderSeriesCount} 条周期提醒`
    byId('subKpiMonthly').textContent = M.fmtCents(sum.monthlyCents)
    byId('subKpiYearly').textContent = M.fmtCents(sum.yearlyCents)
    byId('subKpiSoon').textContent = M.fmtCents(sum.soonCents)
    const soonFirst = sum.upcoming.find(u => u.daysUntil >= 0 && u.daysUntil <= 7)
    byId('subKpiSoonSub').textContent = soonFirst
      ? `${soonFirst.sub.name}（${soonFirst.daysUntil === 0 ? '今日' : `${soonFirst.daysUntil}天后`}）`
      : '未来 7 天暂无扣款'
    byId('subKpiSoonCell').classList.toggle('is-warn', sum.soonCents > 0)

    byId('subCntActive').textContent = String(sum.activeCount)
    byId('subCntCancelled').textContent = String(sum.cancelledCount)

    // 日历同步状态条
    const statusBox = byId('subCalStatusBar')
    const statusMsg = byId('subCalStatusMsg')
    const syncRetryBtn = byId('subCalRetryBtn')
    if (calState.ready && !calState.pendingSync && !calState.lastError) {
      statusBox.dataset.state = 'ready'
      statusMsg.textContent = calState.syncing
        ? '正在将订阅续费提醒同步至日历…'
        : `已通过 longe.calendar.reminder@1 联动日历 · 生效 ${sum.reminderSeriesCount} 条托管周期提醒`
      syncRetryBtn.textContent = '重新同步'
      syncRetryBtn.hidden = false
    } else {
      statusBox.dataset.state = 'warn'
      statusMsg.textContent = calState.syncing ? '正在将订阅续费提醒同步至日历…' : calState.lastError || calState.detail || '日历暂未联动：订阅已在账本本地保存，恢复接线后自动对齐。'
      syncRetryBtn.textContent = calState.syncing ? '同步中…' : '重试同步'
      syncRetryBtn.hidden = false
    }
    syncRetryBtn.disabled = calState.syncing

    document.querySelectorAll('#subFilterTray button').forEach(b => {
      b.setAttribute('aria-pressed', String(b.dataset.sfilter === subUi.filter))
    })

    const shown = subs.filter(s => (subUi.filter === 'active' ? s.status === 'active' : s.status === 'cancelled'))
    const listEl = byId('subList')
    // A status change must not replace a button between press and release: the click would be lost.
    const paint = html => {
      if (html !== listHtml) listEl.innerHTML = listHtml = html
      const linked = calState.ready && !calState.pendingSync ? '日历自动循环' : '待日历同步'
      listEl.querySelectorAll('[data-sub-linked]').forEach(el => { if (el.textContent !== linked) el.textContent = linked })
      listEl.querySelectorAll('[data-sub-card]').forEach(el => el.classList.toggle('is-flash', el.dataset.subCard === subUi.flashId))
    }
    if (!shown.length) {
      paint(`
        <div class="sub-empty">
          <strong>${subUi.filter === 'active' ? '还没有生效中的周期订阅' : '没有已取消的订阅记录'}</strong>
          <p>${subUi.filter === 'active'
            ? '点击右上角「记录 AI 订阅」，填好账单周期与提醒节点后会自动同步到日历，直至手动取消。'
            : '取消订阅后记录会归档到这里，历史流水完整保留，随时可以一键重新订阅。'}</p>
        </div>`)
      return
    }

    paint(shown.map(s => {
      const acctName = acctMap.get(s.accountId)?.name || '默认账户'
      const cnyCents = M.subscriptionCnyCents(s)
      const orig = M.fmtOriginCents(s.priceCents, s.currency)
      const cm = M.subCycleMeta(s.cycle)
      const nextD = M.nextBillingDate(s, today)
      const gap = M.diffDaysIso(today, nextD)
      const isCancelled = s.status === 'cancelled'
      const isBooked = s.lastBookedCycle === nextD

      let dueTag = ''
      if (isCancelled) {
        dueTag = `<span class="tag">已于 ${escHtml(s.cancelledAt || today)} 取消</span>`
      } else if (gap === 0) {
        dueTag = `<span class="tag bad">今日扣款 · ${escHtml(M.shortDateLabel(nextD, today))}</span>`
      } else if (gap <= 3) {
        dueTag = `<span class="tag warn">${gap} 天后扣款 · ${escHtml(M.shortDateLabel(nextD, today))}</span>`
      } else {
        dueTag = `<span class="tag good">${gap} 天后扣款 · ${escHtml(M.shortDateLabel(nextD, today))}</span>`
      }

      let calRow = ''
      if (isCancelled) {
        calRow = `
          <div class="sub-cal-bar">
            <span class="sub-cal-label">日历未来续费提醒已停止${s.serviceEndMemo ? ` · 已保留 ${escHtml(M.shortDateLabel(s.serviceEndMemo, today))} 到期备忘` : ''}</span>
            ${s.serviceEndMemo ? `<button type="button" class="sub-node-pill is-end" data-sub-jump="${escHtml(s.serviceEndMemo)}">在日历查看 ${escHtml(M.shortDateLabel(s.serviceEndMemo, today))}</button>` : ''}
          </div>`
      } else if (!s.syncToCalendar || !s.remindOffsets?.length) {
        calRow = `
          <div class="sub-cal-bar">
            <span class="sub-cal-label">未开启日历续费提醒</span>
            <button type="button" class="btn btn-sm" data-sub-edit="${escHtml(s.id)}">开启联动</button>
          </div>`
      } else {
        const pills = [...s.remindOffsets].sort((a, b) => b - a).map(off => {
          const trigger = M.addDaysIso(nextD, -off)
          const cls = off > 0 ? 'is-warn' : 'is-due'
          const lbl = off > 0 ? `${M.shortDateLabel(trigger, today)}（提前${off}天）` : `${M.shortDateLabel(trigger, today)}（扣款日）`
          return `<button type="button" class="sub-node-pill ${cls}" data-sub-jump="${escHtml(trigger)}" title="打开日历定位这一天"><i class="sub-ndot"></i>${escHtml(lbl)}</button>`
        }).join('')
        calRow = `
          <div class="sub-cal-bar">
            <span class="sub-cal-label"><b data-sub-linked></b></span>
            <div class="sub-node-pills">${pills}</div>
          </div>`
      }

      const actions = isCancelled
        ? `<div class="sub-card-foot">
             <span class="sec-sub">已记历史流水与过往记录完好保留</span>
             <div class="sub-card-acts">
               <button type="button" class="btn btn-sm" data-sub-resume="${escHtml(s.id)}">重新订阅并恢复提醒</button>
             </div>
           </div>`
        : `<div class="sub-card-foot">
             <div class="sub-card-tags">${dueTag}${M.inTrial(s, today) ? '<span class="tag">试用期</span>' : ''}</div>
             <div class="sub-card-acts">
               ${gap <= 5 && !isBooked
                 ? `<button type="button" class="btn btn-sm" data-sub-book="${escHtml(s.id)}">记本期账（${escHtml(M.fmtCents(cnyCents))}）</button>`
                 : isBooked ? '<span class="tag good">本期已入账</span>' : ''}
               <button type="button" class="btn btn-sm" data-sub-edit="${escHtml(s.id)}">调整</button>
               <button type="button" class="btn btn-sm sub-btn-cancel" data-sub-cancel="${escHtml(s.id)}">取消订阅</button>
             </div>
           </div>`

      return `
        <article class="slab sub-card ${isCancelled ? 'is-cancelled' : ''}" data-sub-card="${escHtml(s.id)}">
          <div class="sub-card-top">
            <div class="sub-ident">
              <span class="sub-glyph ${subToneClass(s.name)}">${escHtml(subGlyph(s.name))}</span>
              <div class="sub-name-wrap">
                <div class="sub-name-line">
                  <strong>${escHtml(s.name)}</strong>
                  <span class="tag">${escHtml(cm.label)}</span>
                </div>
                <div class="sub-meta-line">
                  <span>${escHtml(s.plan || '周期订阅服务')}</span>
                  <span>·</span>
                  <span>${escHtml(acctName)}</span>
                </div>
              </div>
            </div>
            <div class="sub-price">
              <strong class="money">${escHtml(orig)}<small> / ${escHtml(cm.unit)}</small></strong>
              <span class="money">${s.currency === 'USD' ? `约 ${escHtml(M.fmtCents(cnyCents))}` : `折合 ${escHtml(M.fmtCents(M.monthlyEquivalentCents(s)))}/月`}</span>
            </div>
          </div>
          ${calRow}
          ${actions}
        </article>`
    }).join(''))
  }

  // ---- 自研浮层（position: fixed，防滚动裁切） ----

  function closeFloatingPops() {
    const ids = ['subAcctMenu', 'subCycleMenu', 'subDatePop']
    ids.forEach(id => { const el = byId(id); if (el) el.hidden = true })
    ;['subFormAcctBtn', 'subFormCycleBtn', 'subFormDateBtn'].forEach(id => {
      const btn = byId(id)
      if (btn) btn.setAttribute('aria-expanded', 'false')
    })
  }

  function placeFloatingPop(anchor, pop, opts = {}) {
    pop.hidden = false
    const ar = anchor.getBoundingClientRect()
    const vw = window.innerWidth, vh = window.innerHeight, pad = 12
    const popW = opts.matchWidth ? ar.width : Math.min(opts.width || pop.offsetWidth || 268, vw - pad * 2)
    pop.style.width = opts.matchWidth ? `${Math.round(ar.width)}px` : ''
    const popH = pop.offsetHeight || 220
    let left = opts.alignRight ? ar.right - popW : ar.left
    if (left + popW > vw - pad) left = vw - pad - popW
    if (left < pad) left = pad
    let top = ar.bottom + 6
    if (top + popH > vh - pad && ar.top - 6 - popH >= pad) top = ar.top - 6 - popH
    else if (top + popH > vh - pad) top = Math.max(pad, vh - pad - popH)
    pop.style.left = `${Math.round(left)}px`
    pop.style.top = `${Math.round(top)}px`
  }

  function renderSubDatePop() {
    const pop = byId('subDatePop')
    const f = subUi.form
    const y = f.pickerYear, m = f.pickerMonth
    const first = new Date(Date.UTC(y, m - 1, 1))
    const offset = (first.getUTCDay() + 6) % 7
    const start = new Date(Date.UTC(y, m - 1, 1 - offset))
    let grid = ''
    for (let i = 0; i < 42; i++) {
      const dt = new Date(start.getTime() + i * 86400000)
      const iso = M.formatIsoUtc(dt)
      const out = (dt.getUTCMonth() + 1) !== m
      grid += `<button type="button" class="sub-mini-day ${out ? 'is-out' : ''} ${iso === f.anchorDate ? 'is-sel' : ''}" data-pick-sub-date="${iso}">${dt.getUTCDate()}</button>`
    }
    pop.innerHTML = `
      <div class="sub-date-head">
        <strong>${y} 年 ${m} 月</strong>
        <div class="inline-actions">
          <button type="button" class="btn btn-sm" data-sub-date-nav="-1" aria-label="上一月">‹</button>
          <button type="button" class="btn btn-sm" data-sub-date-nav="1" aria-label="下一月">›</button>
        </div>
      </div>
      <div class="sub-weekdays"><span>一</span><span>二</span><span>三</span><span>四</span><span>五</span><span>六</span><span>日</span></div>
      <div class="sub-mini-grid">${grid}</div>`
  }

  // ---- 新增 / 编辑订阅弹窗 ----

  function openSubModal(sub = null, preset = null) {
    closeFloatingPops()
    const f = subUi.form
    const defaultAcctId = ui.ledger.accounts[ui.activeAcct]?.id || ui.ledger.accounts[0]?.id || 1
    if (sub) {
      subUi.editingId = sub.id
      f.currency = sub.currency
      f.rateStr = ((sub.rateBp || M.DEFAULT_USD_RATE_BP) / 10000).toFixed(2)
      f.accountId = ui.ledger.accounts.some(a => a.id === sub.accountId) ? sub.accountId : defaultAcctId
      f.cycle = sub.cycle
      f.anchorDate = sub.anchorDate
      f.isTrial = M.inTrial(sub)
      f.syncToCalendar = sub.syncToCalendar !== false
      f.remindOffsets = [...(sub.remindOffsets || [3, 0])]
      f.remindTime = sub.remindTime || '09:30'
      f.recordFirst = false
      byId('subFormName').value = sub.name
      byId('subFormPlan').value = sub.plan || ''
      byId('subFormPrice').value = (sub.priceCents / 100).toFixed(sub.priceCents % 100 === 0 ? 0 : 2)
      byId('subModalTitle').textContent = `调整订阅 · ${sub.name}`
      byId('subPresetField').hidden = true
      byId('subRecordFirstRow').hidden = true
      byId('subModalSaveBtn').textContent = '保存修改并同步日历'
    } else {
      const p = preset || M.AI_SUB_PRESETS[0]
      subUi.editingId = null
      f.currency = p.currency
      f.rateStr = (M.DEFAULT_USD_RATE_BP / 10000).toFixed(2)
      f.accountId = defaultAcctId
      f.cycle = p.cycle
      f.anchorDate = M.addDaysIso(M.todayIso(), 14) || M.todayIso()
      f.isTrial = false
      f.syncToCalendar = true
      f.remindOffsets = [...p.offsets]
      f.remindTime = '09:30'
      f.recordFirst = false
      byId('subFormName').value = p.name
      byId('subFormPlan').value = p.plan
      byId('subFormPrice').value = (p.priceCents / 100).toFixed(p.priceCents % 100 === 0 ? 0 : 2)
      byId('subModalTitle').textContent = '记录 AI 订阅'
      byId('subPresetField').hidden = false
      byId('subRecordFirstRow').hidden = false
      byId('subModalSaveBtn').textContent = '保存并同步到日历'
    }
    const [py, pm] = f.anchorDate.split('-').map(Number)
    f.pickerYear = py
    f.pickerMonth = pm
    renderSubForm()
    byId('subModalBackdrop').classList.add('is-open')
  }

  function closeSubModal() {
    closeFloatingPops()
    byId('subModalBackdrop').classList.remove('is-open')
  }

  function renderSubForm() {
    const f = subUi.form
    const curName = byId('subFormName').value.trim()
    byId('subPresetsGrid').innerHTML = M.AI_SUB_PRESETS.map((p, idx) =>
      `<button type="button" class="sub-chip" data-sub-preset="${idx}" aria-pressed="${curName === p.name}">${escHtml(p.name)} · ${escHtml(M.fmtOriginCents(p.priceCents, p.currency))}</button>`
    ).join('')

    document.querySelectorAll('#subCurSeg button').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.cur === f.currency)))
    byId('subCurSym').textContent = f.currency === 'USD' ? '$' : '¥'
    byId('subRateRow').hidden = f.currency !== 'USD'
    byId('subFormRate').value = f.rateStr
    const rawPrice = Number(byId('subFormPrice').value)
    const priceCents = Number.isFinite(rawPrice) && rawPrice > 0 ? Math.round(rawPrice * 100) : 0
    const rateVal = Number(f.rateStr)
    const rateBp = Number.isFinite(rateVal) && rateVal >= 0.01 ? Math.round(rateVal * 10000) : M.DEFAULT_USD_RATE_BP
    const estCny = f.currency === 'USD' ? Math.round((priceCents * rateBp) / 10000) : priceCents
    byId('subCnyHint').textContent = f.currency === 'USD' ? `约 ${M.fmtCents(estCny)}` : '人民币入账'

    const acct = ui.ledger.accounts.find(a => a.id === f.accountId) || ui.ledger.accounts[0]
    byId('subFormAcctLbl').textContent = acct ? acct.name : '默认账户'
    byId('subFormCycleLbl').textContent = M.subCycleMeta(f.cycle).label
    byId('subFormDateLbl').textContent = `${f.anchorDate}（${weekdayText(f.anchorDate)}）`
    byId('subFormDateTitle').textContent = f.isTrial ? '试用结束 / 首次扣款日' : '下次扣款日（账单锚定日）'

    byId('subTrialSwitch').setAttribute('aria-checked', String(f.isTrial))
    byId('subSyncSwitch').setAttribute('aria-checked', String(f.syncToCalendar))
    const rfSw = byId('subRecordFirstSwitch')
    rfSw.setAttribute('aria-checked', String(f.recordFirst && !f.isTrial))
    rfSw.disabled = f.isTrial
    byId('subRemindConfig').hidden = !f.syncToCalendar

    byId('subOffsetsGrid').innerHTML = M.SUB_OFFSET_OPTIONS.map(o =>
      `<button type="button" class="sub-chip is-jade" data-sub-offset="${o.days}" aria-pressed="${f.remindOffsets.includes(o.days)}">${escHtml(o.label)}</button>`
    ).join('')
    byId('subTimesGrid').innerHTML = M.SUB_TIME_OPTIONS.map(t =>
      `<button type="button" class="sub-chip" data-sub-rtime="${t}" aria-pressed="${f.remindTime === t}">${t}</button>`
    ).join('')

    const previewEl = byId('subFormPreview')
    const sorted = [...f.remindOffsets].sort((a, b) => b - a)
    if (!sorted.length) {
      previewEl.innerHTML = `<div class="sub-preview-title">请至少选择一个提醒节点</div><div class="sub-preview-lines">未选节点时不会在日历中生成提醒。</div>`
    } else {
      const anchorDay = Number(f.anchorDate.slice(8, 10))
      const clampNote = anchorDay >= 29 && (f.cycle === 'monthly' || f.cycle === 'quarterly')
        ? `<div class="sub-preview-line">· 遇小月无 ${anchorDay} 日时，自动落在月末并按实际日期倒推预警。</div>` : ''
      const lines = sorted.map(off => {
        const triggerD = M.addDaysIso(f.anchorDate, -off)
        return off > 0
          ? `<div class="sub-preview-line">· <strong>${escHtml(triggerD)} ${escHtml(f.remindTime)}</strong>：提前 ${off} 天退订预警（扣款日 ${escHtml(M.shortDateLabel(f.anchorDate))}）</div>`
          : `<div class="sub-preview-line">· <strong>${escHtml(triggerD)} ${escHtml(f.remindTime)}</strong>：扣款当日续费提醒</div>`
      }).join('')
      previewEl.innerHTML = `
        <div class="sub-preview-title">将在日历自动挂出 ${sorted.length} 条周期提醒（${escHtml(M.subCycleMeta(f.cycle).label)}，直至取消订阅）</div>
        <div class="sub-preview-lines">${lines}${clampNote}</div>`
    }
  }

  // R-10. Says so before saving, while the owner can still change the reminders.
  function noReminderRoom(sub) {
    const others = (ui.ledger.subscriptions || []).filter(x => x.id !== sub.id)
    const problem = M.managedItemsProblem(M.buildCalendarManagedItems({ accounts: ui.ledger.accounts, subscriptions: [sub, ...others] }))
    const adds = M.buildCalendarManagedItems({ accounts: ui.ledger.accounts, subscriptions: [sub] }).length > 0
    if (!problem || !adds) return false
    showToast('日历提醒已达上限', problem)
    return true
  }

  function saveSubForm() {
    const f = subUi.form
    const name = M.cleanText(byId('subFormName').value, 60)
    const plan = M.cleanText(byId('subFormPlan').value, 80)
    const rawPrice = Number(byId('subFormPrice').value)
    const priceCents = Number.isFinite(rawPrice) ? Math.round(rawPrice * 100) : 0
    if (!name) { showToast('请填写订阅名称', '例如 Claude Pro、Cursor Pro'); return }
    if (!(priceCents > 0 && priceCents <= M.MAX_AMOUNT)) { showToast('金额无效', '请输入 0.01 至 9,999,999 之间的金额'); return }
    if (f.syncToCalendar && !f.remindOffsets.length) { showToast('请至少选择一个提醒节点', '或关闭「联动日历提醒」开关'); return }
    if (!M.parseIsoUtc(f.anchorDate)) { showToast('请选择有效扣款日期', ''); return }

    const rateVal = Number(byId('subFormRate').value || f.rateStr)
    const rateBp = f.currency === 'USD'
      ? Math.min(10000000, Math.max(100, Math.round((Number.isFinite(rateVal) && rateVal > 0 ? rateVal : 7.25) * 10000)))
      : M.DEFAULT_USD_RATE_BP
    const offsets = [...f.remindOffsets].sort((a, b) => b - a)
    if (M.subscriptionCnyCents({ currency: f.currency, priceCents, rateBp }) > M.MAX_AMOUNT) {
      showToast('折合人民币金额过大', '单笔最多 9,999,999 元')
      return
    }

    if (!Array.isArray(ui.ledger.subscriptions)) ui.ledger.subscriptions = []
    if (subUi.editingId) {
      const target = ui.ledger.subscriptions.find(x => x.id === subUi.editingId)
      if (!target) { closeSubModal(); showToast('这笔订阅已不在账本里', '可能已在另一窗口改动'); return }
      const next = {
        name, plan, currency: f.currency, priceCents, rateBp,
        cycle: f.cycle, anchorDate: f.anchorDate, accountId: f.accountId,
        isTrial: f.isTrial, syncToCalendar: f.syncToCalendar,
        remindOffsets: offsets, remindTime: f.remindTime,
      }
      if (noReminderRoom({ ...target, ...next })) return
      Object.assign(target, next)
      closeSubModal()
      markSyncNeeded()
      markDirty(true)
      refreshAllStats()
      showToast(`已更新订阅 ${name}`, f.syncToCalendar ? `正在将 ${offsets.length} 条周期提醒同步至日历` : '已保存本地订阅设置')
      return
    }

    if (ui.ledger.subscriptions.length >= M.MAX_SUBSCRIPTIONS) {
      showToast('订阅数量已达上限', `最多保存 ${M.MAX_SUBSCRIPTIONS} 条周期订阅`)
      return
    }
    if (f.recordFirst && !f.isTrial && noRoom(1)) return

    const id = `sub_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 6)}`
    const newSub = {
      id, name, plan, currency: f.currency, priceCents, rateBp,
      cycle: f.cycle, anchorDate: f.anchorDate, accountId: f.accountId,
      isTrial: f.isTrial, syncToCalendar: f.syncToCalendar,
      remindOffsets: offsets, remindTime: f.remindTime, status: 'active',
    }
    if (noReminderRoom(newSub)) return
    ui.ledger.subscriptions.unshift(newSub)

    if (f.recordFirst && !f.isTrial) {
      const cnyCents = M.subscriptionCnyCents(newSub)
      const acct = ui.ledger.accounts.find(a => a.id === newSub.accountId) || ui.ledger.accounts[0]
      if (acct && cnyCents > 0 && cnyCents <= M.MAX_AMOUNT) {
        const oldBal = acct.balance
        acct.balance -= cnyCents
        animateAcctBalance(acct.id, oldBal, acct.balance)
        ui.ledger.entries.unshift({
          id: nextEntryId(),
          name: `${name}（首期订阅）`,
          cat: '订阅医疗',
          kind: 'exp',
          amount: -cnyCents,
          date: M.todayIso(),
          acct: acct.id,
        })
        // R-9. Charged today: this is the current cycle, and it cannot be booked a second time.
        if (M.nextBillingDate(newSub, M.todayIso()) === M.todayIso()) newSub.lastBookedCycle = M.todayIso()
      }
    }

    subUi.filter = 'active'
    subUi.flashId = id
    closeSubModal()
    markSyncNeeded()
    markDirty(true)
    refreshAllStats()
    showToast(`已记录 ${name}`, f.syncToCalendar ? `已保存并联动日历 ${offsets.length} 条周期提醒` : '已保存至账本订阅')
    setTimeout(() => { subUi.flashId = null; renderSubscriptionsView() }, 1600)
  }

  // ---- 取消订阅弹窗 ----

  function openCancelModal(subId) {
    const s = (ui.ledger.subscriptions || []).find(x => x.id === subId)
    if (!s) return
    subUi.cancellingId = subId
    subUi.keepEndMemo = false
    const today = M.todayIso()
    const nextD = M.nextBillingDate(s, today)
    byId('subCancelTitle').textContent = `取消订阅 · ${s.name}`
    byId('subCancelSummary').innerHTML = `
      <div><strong>将立即停止日历上关联的 ${s.syncToCalendar ? (s.remindOffsets?.length || 0) : 0} 条未来续费提醒</strong>（自 ${escHtml(M.shortDateLabel(nextD, today))} 起不再提醒）。</div>
      <div>账本中既有的历史流水与已取消档案完整保留，随时可在「已取消」分组里一键重新订阅。</div>`
    byId('subCancelEndHint').textContent = `在 ${M.shortDateLabel(nextD, today)} 留一条一次性「服务到期」备忘（不会再提示续费）`
    byId('subCancelKeepSwitch').setAttribute('aria-checked', 'false')
    byId('subCancelBackdrop').classList.add('is-open')
  }

  function closeCancelModal() {
    subUi.cancellingId = null
    byId('subCancelBackdrop').classList.remove('is-open')
  }

  function confirmCancelSub() {
    const s = (ui.ledger.subscriptions || []).find(x => x.id === subUi.cancellingId)
    if (!s) return
    const today = M.todayIso()
    const nextD = M.nextBillingDate(s, today)
    s.status = 'cancelled'
    s.cancelledAt = today
    if (subUi.keepEndMemo) s.serviceEndMemo = nextD
    else delete s.serviceEndMemo
    closeCancelModal()
    markSyncNeeded()
    markDirty(true)
    refreshAllStats()
    showToast(`已取消订阅 ${s.name}`, subUi.keepEndMemo ? `未来续费提醒已停止，仅保留 ${M.shortDateLabel(nextD, today)} 到期备忘` : '日历上的未来续费提醒已全部停止')
  }

  function resumeSub(subId) {
    const s = (ui.ledger.subscriptions || []).find(x => x.id === subId)
    if (!s || noReminderRoom({ ...s, status: 'active' })) return
    // R-9. The anchor day stays: taking the next date would turn the 31st into the 28th for good.
    s.status = 'active'
    delete s.cancelledAt
    delete s.serviceEndMemo
    subUi.filter = 'active'
    subUi.flashId = s.id
    markSyncNeeded()
    markDirty(true)
    refreshAllStats()
    showToast(`已重新订阅 ${s.name}`, '日历周期续费提醒将重新同步生效')
    setTimeout(() => { subUi.flashId = null; renderSubscriptionsView() }, 1600)
  }

  function bookCurrentCycle(subId) {
    const s = (ui.ledger.subscriptions || []).find(x => x.id === subId)
    if (!s || noRoom(1)) return
    const today = M.todayIso()
    const nextD = M.nextBillingDate(s, today)
    if (s.lastBookedCycle === nextD) return
    const cnyCents = M.subscriptionCnyCents(s)
    if (!(cnyCents > 0 && cnyCents <= M.MAX_AMOUNT)) return
    const acct = ui.ledger.accounts.find(a => a.id === s.accountId) || ui.ledger.accounts[0]
    if (!acct) return
    const oldBal = acct.balance
    acct.balance -= cnyCents
    animateAcctBalance(acct.id, oldBal, acct.balance)
    s.lastBookedCycle = nextD
    const entry = {
      id: nextEntryId(),
      name: `${s.name}（${M.subCycleMeta(s.cycle).short}续费）`,
      cat: '订阅医疗',
      kind: 'exp',
      amount: -cnyCents,
      date: today,
      acct: acct.id,
    }
    ui.ledger.entries.unshift(entry)
    ui.newEntryIds.add(entry.id)
    setTimeout(() => ui.newEntryIds.delete(entry.id), 520)
    markDirty(true)
    refreshAllStats()
    showToast(`已记本期账 ${M.fmtCents(cnyCents)}`, `${s.name} 已计入「订阅医疗」支出并扣减「${acct.name}」`)
  }

  function focusSubscription(subId) {
    const subs = Array.isArray(ui.ledger.subscriptions) ? ui.ledger.subscriptions : []
    const hit = subId ? subs.find(s => s.id === subId) : null
    if (hit) subUi.filter = hit.status === 'cancelled' ? 'cancelled' : 'active'
    switchTab(4)
    if (hit) {
      subUi.flashId = hit.id
      renderSubscriptionsView()
      requestAnimationFrame(() => {
        document.querySelector(`[data-sub-card="${CSS.escape(hit.id)}"]`)?.scrollIntoView({ behavior: 'smooth', block: 'center' })
      })
      setTimeout(() => { subUi.flashId = null; renderSubscriptionsView() }, 1800)
    }
  }

  // ---- 事件绑定 ----

  function bindEvents() {
    byId('openNewSubBtn')?.addEventListener('click', () => openSubModal(null, M.AI_SUB_PRESETS[0]))
    byId('subCalRetryBtn')?.addEventListener('click', async () => {
      await probeCalendarStatus(false)
      await syncNow({ silent: false })
    })
    document.querySelectorAll('#subFilterTray button').forEach(b => b.addEventListener('click', () => {
      subUi.filter = b.dataset.sfilter
      renderSubscriptionsView()
      if (typeof updatePlate === 'function') updatePlate(byId('subFilterTray'))
    }))

    byId('subList')?.addEventListener('click', e => {
      const jump = e.target.closest('[data-sub-jump]')
      if (jump) { openCalendarOnDate(jump.dataset.subJump); return }
      const edit = e.target.closest('[data-sub-edit]')
      if (edit) {
        const s = (ui.ledger.subscriptions || []).find(x => x.id === edit.dataset.subEdit)
        if (s) openSubModal(s)
        return
      }
      const cancel = e.target.closest('[data-sub-cancel]')
      if (cancel) { openCancelModal(cancel.dataset.subCancel); return }
      const resume = e.target.closest('[data-sub-resume]')
      if (resume) { resumeSub(resume.dataset.subResume); return }
      const book = e.target.closest('[data-sub-book]')
      if (book) { bookCurrentCycle(book.dataset.subBook) }
    })

    // 新增/编辑弹窗
    byId('subModalCloseBtn')?.addEventListener('click', closeSubModal)
    byId('subModalCancelBtn')?.addEventListener('click', closeSubModal)
    byId('subModalSaveBtn')?.addEventListener('click', saveSubForm)
    byId('subModalBackdrop')?.addEventListener('click', e => {
      if (e.target === e.currentTarget) closeSubModal()
      else closeFloatingPops()
    })
    byId('subModalBody')?.addEventListener('scroll', closeFloatingPops)

    byId('subPresetsGrid')?.addEventListener('click', e => {
      const b = e.target.closest('[data-sub-preset]')
      if (!b) return
      const p = M.AI_SUB_PRESETS[Number(b.dataset.subPreset)]
      if (!p) return
      subUi.form.currency = p.currency
      subUi.form.cycle = p.cycle
      subUi.form.remindOffsets = [...p.offsets]
      byId('subFormName').value = p.name
      byId('subFormPlan').value = p.plan
      byId('subFormPrice').value = (p.priceCents / 100).toFixed(p.priceCents % 100 === 0 ? 0 : 2)
      renderSubForm()
    })
    byId('subFormName')?.addEventListener('input', renderSubForm)
    byId('subFormPrice')?.addEventListener('input', renderSubForm)
    byId('subFormRate')?.addEventListener('input', e => { subUi.form.rateStr = e.target.value; renderSubForm() })
    byId('subCurSeg')?.addEventListener('click', e => {
      const b = e.target.closest('[data-cur]')
      if (!b) return
      subUi.form.currency = b.dataset.cur
      renderSubForm()
    })

    byId('subFormAcctBtn')?.addEventListener('click', e => {
      e.stopPropagation()
      const btn = e.currentTarget, menu = byId('subAcctMenu')
      const open = menu.hidden
      closeFloatingPops()
      if (open) {
        menu.innerHTML = ui.ledger.accounts.map(a =>
          `<button type="button" class="sub-pop-opt" data-pick-acct="${a.id}" aria-selected="${a.id === subUi.form.accountId}">${escHtml(a.name)}</button>`
        ).join('')
        placeFloatingPop(btn, menu, { matchWidth: true })
        btn.setAttribute('aria-expanded', 'true')
      }
    })
    byId('subAcctMenu')?.addEventListener('click', e => {
      e.stopPropagation()
      const opt = e.target.closest('[data-pick-acct]')
      if (!opt) return
      subUi.form.accountId = Number(opt.dataset.pickAcct)
      closeFloatingPops()
      renderSubForm()
    })

    byId('subFormCycleBtn')?.addEventListener('click', e => {
      e.stopPropagation()
      const btn = e.currentTarget, menu = byId('subCycleMenu')
      const open = menu.hidden
      closeFloatingPops()
      if (open) {
        menu.innerHTML = M.SUB_CYCLES.map(c =>
          `<button type="button" class="sub-pop-opt" data-pick-cycle="${c.id}" aria-selected="${c.id === subUi.form.cycle}">${escHtml(c.label)}</button>`
        ).join('')
        placeFloatingPop(btn, menu, { matchWidth: true })
        btn.setAttribute('aria-expanded', 'true')
      }
    })
    byId('subCycleMenu')?.addEventListener('click', e => {
      e.stopPropagation()
      const opt = e.target.closest('[data-pick-cycle]')
      if (!opt) return
      subUi.form.cycle = opt.dataset.pickCycle
      if (subUi.form.cycle === 'yearly' && !subUi.form.remindOffsets.includes(7)) subUi.form.remindOffsets = [7, 1, 0]
      closeFloatingPops()
      renderSubForm()
    })

    byId('subFormDateBtn')?.addEventListener('click', e => {
      e.stopPropagation()
      const btn = e.currentTarget, pop = byId('subDatePop')
      const open = pop.hidden
      closeFloatingPops()
      if (open) {
        renderSubDatePop()
        placeFloatingPop(btn, pop, { width: 274, alignRight: true })
        btn.setAttribute('aria-expanded', 'true')
      }
    })
    byId('subDatePop')?.addEventListener('click', e => {
      e.stopPropagation()
      const nav = e.target.closest('[data-sub-date-nav]')
      if (nav) {
        subUi.form.pickerMonth += Number(nav.dataset.subDateNav)
        if (subUi.form.pickerMonth < 1) { subUi.form.pickerMonth = 12; subUi.form.pickerYear-- }
        if (subUi.form.pickerMonth > 12) { subUi.form.pickerMonth = 1; subUi.form.pickerYear++ }
        renderSubDatePop()
        placeFloatingPop(byId('subFormDateBtn'), byId('subDatePop'), { width: 274, alignRight: true })
        return
      }
      const dayBtn = e.target.closest('[data-pick-sub-date]')
      if (dayBtn) {
        subUi.form.anchorDate = dayBtn.dataset.pickSubDate
        closeFloatingPops()
        renderSubForm()
      }
    })

    byId('subTrialSwitch')?.addEventListener('click', () => { subUi.form.isTrial = !subUi.form.isTrial; renderSubForm() })
    byId('subSyncSwitch')?.addEventListener('click', () => { subUi.form.syncToCalendar = !subUi.form.syncToCalendar; renderSubForm() })
    byId('subRecordFirstSwitch')?.addEventListener('click', () => {
      if (subUi.form.isTrial) return
      subUi.form.recordFirst = !subUi.form.recordFirst
      renderSubForm()
    })
    byId('subOffsetsGrid')?.addEventListener('click', e => {
      const b = e.target.closest('[data-sub-offset]')
      if (!b) return
      const v = Number(b.dataset.subOffset)
      if (subUi.form.remindOffsets.includes(v)) subUi.form.remindOffsets = subUi.form.remindOffsets.filter(x => x !== v)
      else subUi.form.remindOffsets.push(v)
      renderSubForm()
    })
    byId('subTimesGrid')?.addEventListener('click', e => {
      const b = e.target.closest('[data-sub-rtime]')
      if (!b) return
      subUi.form.remindTime = b.dataset.subRtime
      renderSubForm()
    })

    // 取消弹窗
    byId('subCancelCloseBtn')?.addEventListener('click', closeCancelModal)
    byId('subCancelBackBtn')?.addEventListener('click', closeCancelModal)
    byId('subCancelConfirmBtn')?.addEventListener('click', confirmCancelSub)
    byId('subCancelBackdrop')?.addEventListener('click', e => { if (e.target === e.currentTarget) closeCancelModal() })
    byId('subCancelKeepSwitch')?.addEventListener('click', () => {
      subUi.keepEndMemo = !subUi.keepEndMemo
      byId('subCancelKeepSwitch').setAttribute('aria-checked', String(subUi.keepEndMemo))
    })

    document.addEventListener('click', closeFloatingPops)
    window.addEventListener('resize', closeFloatingPops)
  }

  function hasOpenModal() {
    return byId('subModalBackdrop')?.classList.contains('is-open') || byId('subCancelBackdrop')?.classList.contains('is-open')
  }

  function closeAnyModal() {
    closeSubModal()
    closeCancelModal()
  }

  bindEvents()

  return {
    calState,
    probeCalendarStatus,
    markSyncNeeded,
    markIfDayChanged,
    syncNow,
    renderOverviewSubCard,
    renderSubscriptionsView,
    openSubModal,
    focusSubscription,
    hasOpenModal,
    closeAnyModal,
  }
}
