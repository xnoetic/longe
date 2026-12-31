// Host R-102 · D-122 · #376. Taiwei bundled application page (zero approval/authority controls here).
(() => {
  const OFFICE_LABELS = { tianguan: '天官冢宰', dongguan: '冬官司空', qiuguan: '秋官司寇' }
  const TRACK_LABELS = { dev: '研发', writing: '写作' }

  const $ = id => document.getElementById(id)
  let activeTab = 'briefing'

  function applyTheme(t) {
    if (t === 'dark' || t === 'light') document.documentElement.dataset.theme = t
  }

  function setStatus(msg) {
    $('twStatus').textContent = msg || ''
  }

  async function callWorker(operation, input = {}) {
    const res = await window.Longe.worker(operation, input)
    if (res && res.refused) throw new Error(res.detail || res.refused)
    return res
  }

  window.addEventListener('longe:workspace', ({ detail }) => {
    if (detail?.preferences?.theme) applyTheme(detail.preferences.theme)
  })
  window.Longe?.signal?.addEventListener('abort', () => {
    for (const item of document.querySelectorAll('button,input,textarea')) item.disabled = true
  })

  function switchTab(tab) {
    activeTab = tab
    for (const [id, key] of [['tabBriefing', 'briefing'], ['tabOffices', 'offices'], ['tabDuties', 'duties'], ['tabLedger', 'ledger']]) {
      $(id).setAttribute('aria-selected', String(tab === key))
    }
    $('viewBriefing').hidden = tab !== 'briefing'
    $('viewOffices').hidden = tab !== 'offices'
    $('viewDuties').hidden = tab !== 'duties'
    $('viewLedger').hidden = tab !== 'ledger'
  }

  $('tabBriefing').onclick = () => switchTab('briefing')
  $('tabOffices').onclick = () => switchTab('offices')
  $('tabDuties').onclick = () => switchTab('duties')
  $('tabLedger').onclick = () => switchTab('ledger')
  $('twRefreshBtn').onclick = () => loadAll().catch(err => setStatus(err.message))
  $('twResetDutiesBtn').onclick = async () => {
    setStatus('恢复默认职责中…')
    await callWorker('resetDuties', {})
    await loadAll()
    setStatus('已恢复默认职责表。')
  }

  function renderBriefing(st, br) {
    const metrics = $('twMetrics')
    metrics.replaceChildren()
    for (const [val, label] of [
      [`${st.enabledDutyCount}/${st.totalDutyCount}`, '已启用职责'],
      [String(st.eventsHandled24h || 0), '已巡看事件'],
      [String(st.proposalsEmitted || 0), '已呈报条目'],
      [String(st.proposalsWithdrawn || 0), '已自动撤回']
    ]) {
      const box = document.createElement('div')
      box.className = 'twMetric'
      const b = document.createElement('b')
      b.textContent = val
      const s = document.createElement('span')
      s.textContent = label
      box.append(b, s)
      metrics.append(box)
    }

    $('twBriefingSummary').textContent = br.summary || '今日暂无巡看动态。'
    const pend = $('twPendingBox')
    pend.replaceChildren()
    for (const ptr of br.pendingReviews || []) {
      const sp = document.createElement('span')
      sp.className = 'twBadge'
      sp.textContent = '待复查审查：' + ptr
      pend.append(sp)
    }
    for (const ptr of br.pendingTypesets || []) {
      const sp = document.createElement('span')
      sp.className = 'twBadge'
      sp.textContent = '待核对排版：' + ptr
      pend.append(sp)
    }

    renderLedgerRows($('twBriefingList'), br.highlights || [], '过去 24 小时暂无动态。')
  }

  function renderLedgerRows(ul, rows, emptyText) {
    ul.replaceChildren()
    if (!rows.length) {
      const li = document.createElement('li')
      li.textContent = emptyText
      ul.append(li)
      return
    }
    for (const r of rows) {
      const li = document.createElement('li')
      const left = document.createElement('span')
      left.textContent = `[${OFFICE_LABELS[r.officeId] || r.officeId}] ${r.summary}`
      const right = document.createElement('span')
      right.className = 'twMono'
      right.textContent = `${new Date(r.atMs).toLocaleTimeString('zh-CN')} ${r.pointer || ''}`
      li.append(left, right)
      ul.append(li)
    }
  }

  function renderDuties(doc) {
    const host = $('twDutiesList')
    host.replaceChildren()
    for (const d of doc.duties || []) {
      const card = document.createElement('article')
      card.className = 'twDutyCard'
      card.dataset.dutyId = d.id

      const top = document.createElement('div')
      top.className = 'twDutyTop'
      const lbl = document.createElement('label')
      const cb = document.createElement('input')
      cb.type = 'checkbox'
      cb.checked = !!d.enabled
      const nameSpan = document.createElement('span')
      nameSpan.textContent = `${d.name}`
      lbl.append(cb, nameSpan)
      const badge = document.createElement('span')
      badge.className = 'twBadge'
      badge.textContent = `${TRACK_LABELS[d.track] || d.track} · ${OFFICE_LABELS[d.officeId] || d.officeId}`
      top.append(lbl, badge)

      const desc = document.createElement('p')
      desc.className = 'twHint'
      desc.textContent = d.description

      const fields = document.createElement('div')
      fields.className = 'twDutyFields'
      const delayInput = document.createElement('input')
      delayInput.type = 'number'
      delayInput.min = '0'
      delayInput.max = '43200'
      delayInput.value = String(d.delayMinutes || 0)
      const delayLbl = document.createElement('label')
      delayLbl.append('等待分钟数（0 表示立即）', delayInput)

      const titleInput = document.createElement('input')
      titleInput.type = 'text'
      titleInput.maxLength = 80
      titleInput.value = d.proposalTitle || ''
      const titleLbl = document.createElement('label')
      titleLbl.append('呈报标题', titleInput)

      const draftArea = document.createElement('textarea')
      draftArea.rows = 2
      draftArea.value = d.proposalDraft || ''
      const draftLbl = document.createElement('label')
      draftLbl.append('默认建议草案', draftArea)

      fields.append(delayLbl, titleLbl, draftLbl)

      const foot = document.createElement('div')
      foot.className = 'twDutyFoot'
      const idSpan = document.createElement('span')
      idSpan.className = 'twMono'
      idSpan.textContent = `${d.id} → ${d.destination}`
      const saveBtn = document.createElement('button')
      saveBtn.type = 'button'
      saveBtn.className = 'primary'
      saveBtn.textContent = '保存职责'
      saveBtn.onclick = async () => {
        saveBtn.disabled = true
        try {
          await callWorker('saveDuty', {
            id: d.id,
            enabled: cb.checked,
            delayMinutes: Number(delayInput.value) || 0,
            proposalTitle: titleInput.value.trim(),
            proposalDraft: draftArea.value
          })
          setStatus(`已保存「${d.name}」。`)
          await loadAll(true)
        } catch (e) {
          setStatus(e.message)
        } finally {
          saveBtn.disabled = false
        }
      }
      foot.append(idSpan, saveBtn)
      card.append(top, desc, fields, foot)
      host.append(card)
    }
  }

  async function loadAll(preserveStatus = false) {
    const [st, br, duties, ledger] = await Promise.all([
      callWorker('state', {}),
      callWorker('briefing', {}),
      callWorker('duties', {}),
      callWorker('ledger', { limit: 60 })
    ])
    renderBriefing(st, br)
    renderDuties(duties)
    renderLedgerRows($('twLedgerList'), ledger.entries || [], '暂无内部账本记录。')
    if (!preserveStatus) setStatus('已同步')
  }

  window.Longe?.ready?.()
  if (!window.Longe?.checking) {
    loadAll().catch(err => setStatus(err.message))
  }
})()
