// D-143 · 账本主交互、渲染与持久化协调
const M = LedgerModel
const byId = id => document.getElementById(id)
const escHtml = s => String(s == null ? '' : s)
  .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
  .replace(/"/g, '&quot;').replace(/'/g, '&#39;')
const reducedMotion = () => matchMedia('(prefers-reduced-motion: reduce)').matches

const ACCT_SWITCH_META = [
  { key: 'inNet',    title: '计入总净资产',     desc: '关闭后该账户余额不计入顶部净资产合计' },
  { key: 'inBudget', title: '计入月度预算统计', desc: '关闭后该账户的收支不计入月度收支与预算' },
]

const ui = {
  tab: 0,
  anchorYm: M.todayIso().slice(0, 7),
  months: M.recentSixMonths(M.todayIso().slice(0, 7)),
  monthIdx: 5,
  mode: 0,
  earn: false,
  period: 2,
  highlightCat: -1,
  activeAcct: 0,
  flipped: false,
  dark: false,
  style: 'qingliu',
  privateMode: false,
  entrySeal: null,
  entryAmount: 50,
  entryNote: '午餐',
  entryCommitted: false,
  ledgerFilter: 'all',
  ledgerQuery: '',
  ledgerShown: 200,
  acctPanel: null,
  ledger: M.emptyLedger(),
  displayBalances: new Map(),
  newEntryIds: new Set(),
}

const vessel = createGlazeVessel({
  vesselEl: byId('glazeVessel'),
  canvasEl: byId('glazeCanvas'),
  svgEl: byId('vesselSvg'),
  onSelectMonth: idx => setMonth(idx),
})

let subsCtrl = null

// ---- 保存状态、自动保存、多窗冲突与故障保护 (R-2..R-5) ----

let savedDelayTimer = 0

function renderSavedStatus() {
  const box = byId('saved')
  const { closed, problem, dirty, running } = storeState
  const waiting = !closed && !problem && (dirty || !!running)
  const set = (stateName, label, retryBtn = false) => {
    box.dataset.state = stateName
    if (box.dataset.key === `${stateName}|${label}|${retryBtn}`) return
    box.dataset.key = `${stateName}|${label}|${retryBtn}`
    box.innerHTML = ''
    const span = document.createElement('span')
    span.textContent = label
    box.appendChild(span)
    if (retryBtn) {
      const btn = document.createElement('button')
      btn.type = 'button'
      btn.textContent = '再试一次'
      btn.addEventListener('click', () => { storeState.problem = null; saveNow() })
      box.appendChild(btn)
    }
  }
  if (!waiting) { clearTimeout(savedDelayTimer); savedDelayTimer = 0 }
  if (closed) set('failed', '未打开', false)
  else if (problem) set('failed', `没存上：${reasonText(problem)}`, problem.code !== 'conflict')
  else if (!waiting) set('saved', '已保存', false)
  else {
    box.dataset.state = 'saving'
    if (!savedDelayTimer) savedDelayTimer = setTimeout(() => set('saving', '正在保存…', false), 600)
  }
}

function renderBanner() {
  const banner = byId('banner')
  const closedBox = byId('closedState')
  const content = byId('workspaceContent')

  if (storeState.closed) {
    banner.hidden = true
    content.hidden = true
    closedBox.hidden = false
    const c = storeState.closed
    const canRestore = c.code === 'unreadable' && storeState.copies.length > 0
    closedBox.innerHTML = `
      <h2>${escHtml(c.code === 'newer' ? '请升级 Longe 后再打开账本' : '无法打开本地账本')}</h2>
      <p>${escHtml(c.message)}</p>
      <div class="closed-actions">
        ${c.code !== 'newer' ? '<button type="button" class="btn btn-seal" id="closedRetryBtn">重试读取</button>' : ''}
        ${canRestore ? `<button type="button" class="btn" id="closedRestoreBtn">从最近副本恢复（${escHtml(storeState.copies[0].day)}）</button>` : ''}
      </div>
    `
    closedBox.querySelector('#closedRetryBtn')?.addEventListener('click', () => bootFromWorker())
    closedBox.querySelector('#closedRestoreBtn')?.addEventListener('click', () => restoreBackupDay(storeState.copies[0].day))
    return
  }

  closedBox.hidden = true
  content.hidden = false

  if (storeState.problem?.code === 'conflict') {
    banner.hidden = false
    banner.className = 'banner'
    banner.innerHTML = `
      <span>账本已在另一个窗口被修改，这里的改动尚未覆盖原文件。请选择保留哪一份：</span>
      <div class="banner-actions">
        <button type="button" class="btn btn-sm" id="conflictReloadBtn">重新载入最新账本</button>
        <button type="button" class="btn btn-seal btn-sm" id="conflictKeepBtn">用当前画面覆盖保存</button>
      </div>
    `
    banner.querySelector('#conflictReloadBtn').addEventListener('click', () => reloadLatestFromDisk())
    banner.querySelector('#conflictKeepBtn').addEventListener('click', () => forceSaveOverConflict())
    return
  }

  if (storeState.problem) {
    banner.hidden = false
    banner.className = 'banner'
    banner.innerHTML = `
      <span>没存上：${escHtml(reasonText(storeState.problem))}（当前修改已保留在屏幕上）</span>
      <div class="banner-actions"><button type="button" class="btn btn-sm" id="bannerRetryBtn">再试一次</button></div>
    `
    banner.querySelector('#bannerRetryBtn').addEventListener('click', () => { storeState.problem = null; saveNow() })
    return
  }

  banner.hidden = true
}

function markDirty(immediate = false) {
  if (storeState.closed || (typeof Longe !== 'undefined' && Longe.checking)) return
  storeState.dirty = true
  storeState.since ||= Date.now()
  if (storeState.problem?.code === 'conflict') { renderSavedStatus(); renderBanner(); return }
  clearTimeout(storeState.timer)
  if (immediate) saveNow()
  else storeState.timer = setTimeout(saveNow, Math.max(0, Math.min(350, storeState.since + 1500 - Date.now())))
  renderSavedStatus()
}

function saveNow() {
  clearTimeout(storeState.timer)
  if (storeState.closed || storeState.problem?.code === 'conflict') return Promise.resolve(false)
  if (typeof Longe !== 'undefined' && Longe.checking) return Promise.resolve(true)
  return storeState.running ||= Promise.resolve().then(flushSaves).finally(() => {
    storeState.running = null
    renderSavedStatus()
    renderBanner()
    if (subsCtrl?.calState.pendingSync && storeSettled()) void subsCtrl.syncNow({ silent: true })
  })
}

async function flushSaves() {
  while (storeState.dirty && !storeState.closed) {
    const baseRev = storeState.revision
    const bytes = serializeForDisk(ui.ledger)
    storeState.dirty = false
    storeState.since = 0
    renderSavedStatus()
    try {
      const saved = await sendChunked('saveLedger', { base: baseRev }, bytes)
      storeState.revision = saved.revision
      storeState.updatedAt = saved.updatedAt || ''
      storeState.hasData = true
      storeState.problem = null
      storeState.retry = 0
    } catch (err) {
      storeState.dirty = true
      storeState.problem = err
      if (err.code !== 'conflict' && !['too_large', 'too_many', 'bad_ledger', 'bad_name', 'newer', 'unreadable'].includes(err.code)) {
        storeState.timer = setTimeout(saveNow, [4, 10, 30][Math.min(storeState.retry++, 2)] * 1000)
      }
      return false
    }
  }
  return true
}

async function reloadLatestFromDisk() {
  clearTimeout(storeState.timer)
  storeState.dirty = false
  storeState.problem = null
  storeState.retry = 0
  await bootFromWorker()
  if (!storeState.closed) showToast('已载入最新账本', `当前修订 #${storeState.revision}`)
}

async function forceSaveOverConflict() {
  try {
    const meta = await askWorker('meta')
    storeState.revision = meta.revision
    storeState.problem = null
    storeState.dirty = true
    await saveNow()
    if (!storeState.problem) showToast('已覆盖保存当前账本', `新修订 #${storeState.revision}`)
  } catch (err) {
    storeState.problem = err
    renderSavedStatus()
    renderBanner()
  }
}

async function restoreBackupDay(day) {
  try {
    clearTimeout(storeState.timer)
    await storeState.running
    clearTimeout(storeState.timer)
    const res = await askWorker('restoreCopy', { day })
    storeState.revision = res.revision
    storeState.closed = null
    storeState.problem = null
    storeState.dirty = false
    await bootFromWorker()
    if (!storeState.closed) {
      showToast(`已从 ${day} 每日副本恢复`, `新修订 #${storeState.revision}`)
    }
  } catch (err) {
    showToast('副本恢复失败', reasonText(err))
  }
}

// Longe stays open for days. The six months end with the current one, not with the one it was opened in.
function rollMonths() {
  const nowYm = M.todayIso().slice(0, 7)
  if (nowYm === ui.anchorYm) return false
  const shown = ui.months[ui.monthIdx], wasLatest = ui.monthIdx === ui.months.length - 1
  ui.anchorYm = nowYm
  ui.months = M.recentSixMonths(nowYm)
  ui.monthIdx = wasLatest ? ui.months.length - 1 : Math.max(0, ui.months.indexOf(shown))
  return true
}

const storeSettled = () => !storeState.closed && !storeState.dirty && !storeState.running && !storeState.problem

/** R-4, R-10. True once the screen shows the revision on disk and nothing waits to be saved. */
async function freshenFromDisk() {
  if (!storeSettled()) return false
  const meta = await askWorker('meta')
  storeState.copies = meta.copies || []
  if (!storeSettled()) return false
  if (meta.revision === storeState.revision) return true
  const loaded = await readLedgerRemote()
  // Something was recorded here while the other copy was being read: keep it, and let the save report the conflict.
  if (!storeSettled()) return false
  applyLoadedLedger(loaded)
  return true
}

let waitingFocus = null

async function refreshOnFocus() {
  if (rollMonths()) refreshAllStats()
  if (typeof Longe !== 'undefined' && Longe.checking) return
  subsCtrl?.markIfDayChanged()
  let fresh = false
  try { fresh = await freshenFromDisk() } catch { /* ignore transient focus probe */ }
  void subsCtrl?.probeCalendarStatus(fresh)
}

function applyLoadedLedger(loaded) {
  storeState.revision = loaded.revision
  storeState.updatedAt = loaded.updatedAt
  storeState.hasData = loaded.hasData
  storeState.closed = null
  storeState.problem = null
  ui.ledger = loaded.ledger
  ui.activeAcct = M.clamp(ui.activeAcct, 0, Math.max(0, ui.ledger.accounts.length - 1))
  ui.displayBalances.clear()
  for (const a of ui.ledger.accounts) ui.displayBalances.set(a.id, a.balance)
  // Reset card DOM cache for clean re-mount when accounts list changes
  for (const [id, el] of [...cardElMap.entries()]) {
    if (!ui.ledger.accounts.some(a => a.id === id)) { el.remove(); cardElMap.delete(id) }
  }
  mountCardsForTab(false)
  renderDeckDots()
  // R-10. What an earlier window could not deliver is on no list. Loading always compares the whole again.
  subsCtrl?.markSyncNeeded()
  refreshAllStats()
  renderSavedStatus()
  renderBanner()
  storeState.loaded = true
  if (waitingFocus !== null) {
    const id = waitingFocus
    waitingFocus = null
    subsCtrl?.focusSubscription(id)
  }
}

async function bootFromWorker() {
  byId('saved').dataset.state = 'saving'
  byId('saved').textContent = '正在打开…'
  delete byId('saved').dataset.key
  // R-3. Until the file is read the page shows an empty ledger. Nothing may be recorded into it.
  byId('appRoot').inert = true
  try {
    let copies = []
    try {
      const meta = await askWorker('meta')
      copies = meta.copies || []
    } catch (metaErr) {
      if (metaErr.code === 'newer' || metaErr.code === 'unreadable') {
        storeState.copies = metaErr.code === 'unreadable' ? (metaErr.copies || []) : []
        storeState.closed = { code: metaErr.code, message: reasonText(metaErr) }
        renderSavedStatus()
        renderBanner()
        return
      }
    }
    storeState.copies = copies
    const loaded = await readLedgerRemote()
    applyLoadedLedger(loaded)
    void subsCtrl?.probeCalendarStatus(true)
  } catch (err) {
    storeState.closed = { code: err.code || 'silent', message: reasonText(err) }
    renderSavedStatus()
    renderBanner()
  } finally {
    byId('appRoot').inert = false
  }
}

// ---- 公共控件与动效 ----

const allTrays = new Set()
function updatePlate(tray, instant = false) {
  if (!tray) return
  allTrays.add(tray)
  const plate = tray.querySelector('.plate')
  const active = tray.querySelector('[aria-selected="true"], [aria-pressed="true"], [aria-checked="true"]')
  if (!plate || !active || !active.offsetWidth) return
  if (instant) plate.style.transition = 'none'
  plate.style.opacity = '1'
  plate.style.width = active.offsetWidth + 'px'
  plate.style.height = active.offsetHeight + 'px'
  plate.style.transform = `translate(${active.offsetLeft}px, ${active.offsetTop}px)`
  if (instant) { void plate.offsetWidth; plate.style.transition = '' }
}
window.addEventListener('resize', () => { allTrays.forEach(tr => updatePlate(tr, true)); vessel.redrawOverlay() })

const drumEl = byId('balanceDrums')
let drumCells = []
function updateDrums(cents) {
  const absCents = Math.abs(Math.round(cents))
  const whole = Math.floor(absCents / 100)
  const frac = absCents % 100
  byId('balanceCents').textContent = '.' + M.pad2(frac)
  const chars = [...(cents < 0 ? '−' : '') + whole.toLocaleString('en-US')]
  const makeCell = ch => {
    if (!/\d/.test(ch)) { const u = document.createElement('u'); u.textContent = ch; return u }
    const d = document.createElement('span')
    d.className = 'drum'
    const inner = document.createElement('i')
    for (let k = 0; k < 10; k++) { const b = document.createElement('b'); b.textContent = String(k); inner.appendChild(b) }
    d.appendChild(inner)
    return d
  }
  while (drumCells.length > chars.length) drumCells.shift().remove()
  while (drumCells.length < chars.length) {
    const c = makeCell(chars[chars.length - drumCells.length - 1])
    drumCells.unshift(c)
    drumEl.prepend(c)
  }
  chars.forEach((ch, idx) => {
    const isNum = /\d/.test(ch)
    if (isNum !== (drumCells[idx].tagName === 'SPAN')) {
      const rep = makeCell(ch)
      drumCells[idx].replaceWith(rep)
      drumCells[idx] = rep
    }
    if (isNum) drumCells[idx].firstChild.style.setProperty('--d', ch)
    else drumCells[idx].textContent = ch
  })
}

// ---- 白瓷账户叠卡与 FLIP ----

const cardElMap = new Map()
function ensureCardEl(acct) {
  if (cardElMap.has(acct.id)) return cardElMap.get(acct.id)
  const btn = document.createElement('button')
  btn.type = 'button'
  btn.className = 'p-card'
  btn.dataset.acctId = String(acct.id)
  btn.dataset.glaze = String(((acct.glaze || 0) % 3 + 3) % 3)
  btn.setAttribute('aria-label', acct.name)
  btn.innerHTML = `
    <div class="p-card-inner">
      <div class="p-card-face">
        <div class="p-card-top">
          <div class="p-card-name"><b class="a-name"></b><span class="a-kind"></span></div>
          <span class="p-card-chip a-chip"></span>
        </div>
        <div class="p-card-mid"><small>账面余额</small><div class="p-card-bal money a-bal"></div></div>
        <div class="p-card-foot"><span class="a-rec"></span><span class="a-cnt"></span></div>
      </div>
      <div class="p-card-face p-card-back">
        <div class="p-card-top">
          <div class="p-card-name"><b class="a-bname"></b><span>本月汇总</span></div>
          <span class="p-card-chip">点此翻回</span>
        </div>
        <div class="back-grid">
          <div class="back-cell"><small>本月流入</small><strong class="money a-bin"></strong></div>
          <div class="back-cell"><small>本月流出</small><strong class="money a-bout"></strong></div>
          <div class="back-cell"><small>净变动</small><strong class="money a-bnet"></strong></div>
          <div class="back-cell"><small>记账笔数</small><strong class="a-bcnt"></strong></div>
        </div>
        <div class="p-card-foot"><span class="a-bscope"></span><span class="a-bfloor"></span></div>
      </div>
    </div>
  `
  btn.addEventListener('click', () => {
    const idx = ui.ledger.accounts.findIndex(a => a.id === acct.id)
    if (idx < 0) return
    if (ui.tab === 2) {
      if (idx === ui.activeAcct) { ui.flipped = !ui.flipped; syncAccountCardsUI() }
      else selectAcctWithFlip(idx)
    } else {
      cycleOverviewAcct(idx === ui.activeAcct ? (ui.activeAcct + 1) % ui.ledger.accounts.length : idx)
    }
  })
  cardElMap.set(acct.id, btn)
  return btn
}

function syncCardFaces() {
  const accts = ui.ledger.accounts, n = accts.length
  const curYm = ui.months[ui.monthIdx]
  accts.forEach((a, idx) => {
    const el = ensureCardEl(a)
    const rank = (idx - ui.activeAcct + n) % n
    el.dataset.rank = String(Math.min(rank, 2))
    el.style.display = ui.tab !== 2 && rank > 2 ? 'none' : ''
    el.classList.toggle('is-flipped', ui.tab === 2 && idx === ui.activeAcct && ui.flipped)

    const disp = ui.displayBalances.has(a.id) ? ui.displayBalances.get(a.id) : a.balance
    const low = a.alertFloor > 0 && a.balance < a.alertFloor
    const stats = M.computeAccountMonthStats(ui.ledger, a.id, curYm)

    el.setAttribute('aria-label', a.name)
    el.querySelector('.a-name').textContent = a.name
    el.querySelector('.a-kind').textContent = a.type
    const chip = el.querySelector('.a-chip')
    chip.className = 'p-card-chip a-chip' + (low ? ' is-warn' : '')
    chip.textContent = low ? '低于提醒线' : (a.inNet ? '计入净资产' : '不计净资产')
    el.querySelector('.a-bal').textContent = M.fmtCents(disp)
    el.querySelector('.a-rec').textContent = a.lastReconciled
    el.querySelector('.a-cnt').textContent = `本月 ${stats.count} 笔`

    el.querySelector('.a-bname').textContent = a.name
    el.querySelector('.a-bin').textContent = '+' + M.fmtCents(stats.inflow, true)
    el.querySelector('.a-bout').textContent = '−' + M.fmtCents(stats.outflow, true)
    el.querySelector('.a-bnet').textContent = (stats.net >= 0 ? '+' : '−') + M.fmtCents(Math.abs(stats.net), true)
    el.querySelector('.a-bcnt').textContent = `${stats.count} 笔`
    el.querySelector('.a-bscope').textContent = a.inBudget ? '计入预算' : '不计入预算'
    el.querySelector('.a-bfloor').textContent = a.alertFloor > 0 ? `提醒线 ${M.fmtYuanInt(a.alertFloor)}` : '未设提醒线'
  })
}

function mountCardsForTab(withFlip = false) {
  const els = ui.ledger.accounts.map(a => ensureCardEl(a))
  const rectsBefore = withFlip && !reducedMotion() ? els.map(el => el.getBoundingClientRect()) : null
  const overviewDeck = byId('overviewDeck'), heroSlot = byId('heroCardSlot'), miniCol = byId('miniCardsCol')

  if (ui.tab === 2) {
    els.forEach((el, idx) => {
      el.classList.remove('is-lifting')
      if (idx === ui.activeAcct) { el.classList.remove('is-mini'); heroSlot.appendChild(el) }
      else { el.classList.add('is-mini'); miniCol.appendChild(el) }
    })
  } else {
    els.forEach(el => { el.classList.remove('is-mini'); overviewDeck.appendChild(el) })
  }
  syncCardFaces()

  if (rectsBefore) {
    els.forEach((el, idx) => {
      const before = rectsBefore[idx], after = el.getBoundingClientRect()
      if (!before.width || !after.width) return
      const dx = before.left - after.left, dy = before.top - after.top
      const sx = before.width / after.width, sy = before.height / after.height
      if (Math.abs(dx) < 1 && Math.abs(dy) < 1 && Math.abs(sx - 1) < 0.01) return
      el.style.transition = 'none'
      el.style.transform = `translate(${dx}px, ${dy}px) scale(${sx}, ${sy})`
      void el.offsetWidth
      el.style.transition = 'transform 0.52s cubic-bezier(0.16, 1, 0.3, 1)'
      el.style.transform = ''
      setTimeout(() => { el.style.transition = '' }, 540)
    })
  }
}

function cycleOverviewAcct(nextIdx) {
  if (nextIdx === ui.activeAcct || !ui.ledger.accounts.length) return
  ui.activeAcct = nextIdx
  ui.flipped = false
  const lifted = ensureCardEl(ui.ledger.accounts[nextIdx])
  lifted.classList.remove('is-lifting')
  void lifted.offsetWidth
  if (!reducedMotion()) lifted.classList.add('is-lifting')
  syncCardFaces()
  renderDeckDots()
  syncEntryAccountLabel()
}

function selectAcctWithFlip(nextIdx) {
  if (nextIdx === ui.activeAcct) return
  ui.activeAcct = nextIdx
  ui.flipped = false
  ui.acctPanel = null
  mountCardsForTab(true)
  renderAccountControls()
  renderDeckDots()
  syncEntryAccountLabel()
}

function animateAcctBalance(acctId, fromCents, toCents) {
  if (reducedMotion()) { ui.displayBalances.set(acctId, toCents); syncCardFaces(); return }
  const t0 = performance.now()
  function step(now) {
    const p = M.clamp((now - t0) / 520)
    const shown = p < 1 ? Math.round(fromCents + (toCents - fromCents) * (1 - (1 - p) ** 3)) : toCents
    ui.displayBalances.set(acctId, shown)
    // Only the number moves. Counting every entry again on each frame would stall a long ledger.
    const el = cardElMap.get(acctId)?.querySelector('.a-bal')
    if (el) el.textContent = M.fmtCents(shown)
    if (p < 1) requestAnimationFrame(step)
  }
  requestAnimationFrame(step)
}

// ---- 四视图单源渲染 (R-1) ----

function currentSeries() { return M.computeMonthlySeries(ui.ledger, ui.months) }

function remainingDaysNote(ym) {
  const today = new Date()
  const todayYm = M.todayIso(today).slice(0, 7)
  const totalDays = M.daysInMonth(ym)
  if (ym === todayYm) {
    const rem = Math.max(1, totalDays - today.getDate() + 1)
    return { remDays: rem, pacePct: Math.round((today.getDate() / totalDays) * 100) }
  }
  return { remDays: 1, pacePct: ym < todayYm ? 100 : 0 }
}

// R-5. Nothing of the owner's would be lost by replacing it.
function untouched() {
  const { accounts, entries, goal, subscriptions } = ui.ledger
  return !entries.length && !(subscriptions && subscriptions.length) && accounts.length === 1 && !accounts[0].balance && !goal.saved && !storeState.copies.length
}

function renderHeaderAndContext() {
  const series = currentSeries()
  const cur = series[ui.monthIdx]
  const curYm = ui.months[ui.monthIdx]
  const cap = ui.ledger.budgetCap
  const over = cur.exp - cap
  const nw = M.fmtCents(M.computeNetWorthCents(ui.ledger), true)
  const subSum = M.computeSubscriptionSummary(ui.ledger)
  const titles = ['总览', '明细', '账户', '预算', '订阅']
  const subs = [
    ui.ledger.entries.length === 0
      ? `${M.fullMonthLabel(curYm)} · 当前为空账本，可直接记一笔或载入示例数据`
      : over > 0
        ? `${M.fullMonthLabel(curYm)} · 净资产 ${nw} · 本月支出已超预算 ${M.fmtYuanInt(over)}`
        : `${M.fullMonthLabel(curYm)} · 净资产 ${nw} · 本月预算余量 ${M.fmtYuanInt(-over)}`,
    `${M.fullMonthLabel(curYm)} · 共 ${ui.ledger.entries.length} 条本地流水，支持筛选、导入与删除回滚`,
    `共 ${ui.ledger.accounts.length} 个记账账户 · 计入净资产合计 ${nw}`,
    `${M.fullMonthLabel(curYm)} · 分项预算上限与存钱计划进度`,
    subSum.activeCount > 0
      ? `生效中 ${subSum.activeCount} 项 · 折合月度固定 ${M.fmtCents(subSum.monthlyCents)} · 与日历联动提醒`
      : '登记周期 AI 订阅与账单周期，自动联动日历续费提醒直至取消',
  ]
  byId('pageTitle').textContent = titles[ui.tab]
  byId('pageSub').textContent = subs[ui.tab]
  byId('monthLabel').textContent = M.fullMonthLabel(curYm)
  byId('prevMonthBtn').disabled = ui.monthIdx === 0
  byId('nextMonthBtn').disabled = ui.monthIdx === ui.months.length - 1
  byId('sampleBtn').textContent = untouched() ? '载入示例数据' : '重置与恢复'
}

function renderBalanceSlab() {
  const series = currentSeries()
  const cur = series[ui.monthIdx]
  const prev = series[Math.max(0, ui.monthIdx - 1)]
  const labels = ui.months.map(M.shortMonthLabel)
  const vals = [cur.net, cur.exp, cur.inc]
  const prevVals = [prev.net, prev.exp, prev.inc]
  const delta = prevVals[ui.mode] ? ((vals[ui.mode] - prevVals[ui.mode]) / Math.abs(prevVals[ui.mode])) * 100 : 0

  const gModel = M.computeGaugeModel(series, ui.monthIdx, ui.mode, ui.ledger.budgetCap)
  vessel.update(gModel, { monthIdx: ui.monthIdx, mode: ui.mode, labels, dark: ui.dark, withRipple: true })

  byId('balanceLabel').textContent = [`${labels[ui.monthIdx]}净结余`, `${labels[ui.monthIdx]}总支出`, `${labels[ui.monthIdx]}总收入`][ui.mode]
  const badge = byId('balanceDelta')
  if (ui.monthIdx === 0 || prevVals[ui.mode] === 0) {
    badge.textContent = ui.monthIdx === 0 ? '起始基准月' : '暂无上月对比'
    badge.className = 'tag'
  } else {
    badge.textContent = `较上月 ${delta >= 0 ? '+' : ''}${delta.toFixed(1)}%`
    badge.className = 'tag ' + (ui.mode === 1 ? (delta > 5 ? 'warn' : 'good') : (delta >= 0 ? 'good' : 'warn'))
  }

  updateDrums(vals[ui.mode])
  byId('ioInVal').textContent = M.fmtYuanInt(cur.inc)
  byId('ioOutVal').textContent = M.fmtYuanInt(cur.exp)
  byId('ioInBox').classList.toggle('is-dim', ui.mode === 1)
  byId('ioOutBox').classList.toggle('is-dim', ui.mode === 2)

  const maxV = Math.max(100, ...series.flatMap(s => [s.inc, s.exp, Math.max(0, s.net)])) * 1.08
  const flute = byId('fluteChart')
  flute.innerHTML = series.map((s, i) => {
    const m = ui.mode
    return `
      <button type="button" class="month-col ${i === ui.monthIdx ? 'is-selected' : ''}" data-month="${i}" aria-label="${escHtml(M.fullMonthLabel(s.ym))}">
        <div class="month-bars">
          <i class="bar-seg bar-inc ${m === 1 ? 'is-muted' : ''}" style="height:${Math.round((s.inc / maxV) * 100)}%"></i>
          <i class="bar-seg bar-exp ${m === 2 ? 'is-muted' : ''}" style="height:${Math.round((s.exp / maxV) * 100)}%"></i>
          <i class="bar-seg bar-net ${m === 1 || m === 2 ? 'is-muted' : ''}" style="height:${Math.round((Math.max(0, s.net) / maxV) * 100)}%"></i>
        </div>
        <span class="month-lbl">${escHtml(labels[i])}</span>
      </button>
    `
  }).join('')
  flute.querySelectorAll('[data-month]').forEach(btn => btn.addEventListener('click', () => setMonth(Number(btn.dataset.month))))
  document.querySelectorAll('[data-legend-mode]').forEach(btn => btn.classList.toggle('is-on', Number(btn.dataset.legendMode) === ui.mode))
}

function renderBudgetSlab() {
  const series = currentSeries(), cur = series[ui.monthIdx], cap = Math.max(100, ui.ledger.budgetCap)
  const over = Math.max(0, cur.exp - cap), ratio = cur.exp / cap
  const badge = byId('budgetBadge')
  if (over > 0) { badge.className = 'tag bad'; badge.textContent = `超 ${M.fmtYuanInt(over)}` }
  else if (ratio > 0.85) { badge.className = 'tag warn'; badge.textContent = '接近上限' }
  else { badge.className = 'tag good'; badge.textContent = '进度正常' }

  byId('budgetSpent').innerHTML = `${escHtml(M.fmtYuanInt(cur.exp))}<small>/ ${escHtml(M.fmtYuanInt(cap))}</small>`
  byId('budgetAvailLbl').textContent = over > 0 ? '超出预算' : '剩余可用'
  const availEl = byId('budgetAvail')
  availEl.textContent = over > 0 ? `+${M.fmtYuanInt(over)}` : M.fmtYuanInt(cap - cur.exp)
  availEl.classList.toggle('over-val', over > 0)

  const dom = Math.max(cur.exp, cap)
  byId('budgetGut').style.flex = `0 1 ${(cap / dom) * 100}%`
  byId('budgetPool').style.width = `calc((100% - 4px) * ${Math.min(1, cur.exp / cap)})`
  const brim = byId('budgetBrim')
  brim.style.flex = `0 1 ${(over / dom) * 100}%`
  brim.style.opacity = over > 0 ? '1' : '0'
  const { remDays, pacePct } = remainingDaysNote(ui.months[ui.monthIdx])
  byId('budgetPaceTick').style.left = `${pacePct}%`
  byId('budgetPctNote').textContent = over > 0 ? `已达上限 ${Math.round(ratio * 100)}%（橙釉为超出）` : `已用 ${(ratio * 100).toFixed(1)}%`
  byId('budgetDailyNote').textContent = over > 0 ? '本月预算已用尽' : `剩余 ${remDays} 天 · 日均可用 ${M.fmtYuanInt(Math.round((cap - cur.exp) / remDays))}`
}

function renderBreakdownSlab() {
  const { items, total } = M.computeCategoryBreakdown(ui.ledger, ui.months, ui.monthIdx, ui.earn, ui.period)
  const curYm = ui.months[ui.monthIdx]
  byId('periodCaption').textContent = [
    '按当月折算日均', '按当月折算周均', M.fullMonthLabel(curYm),
    `${M.shortMonthLabel(ui.months[0])}–${M.shortMonthLabel(ui.months[5])}合计`,
  ][ui.period]

  const svg = byId('donutSvg')
  if (total <= 0) {
    svg.innerHTML = `<circle cx="80" cy="80" r="64" fill="none" stroke="var(--cut)" stroke-width="21" opacity="0.45"/>`
  } else {
    let offset = 0
    svg.innerHTML = items.map((c, idx) => {
      if (c.val <= 0) return ''
      const len = (c.val / total) * 100, start = offset; offset += len
      const hi = ui.highlightCat === idx, dim = ui.highlightCat >= 0 && !hi
      return `<circle class="ring-seg" data-cat="${idx}" cx="80" cy="80" r="64" pathLength="100" fill="none" stroke="${c.color}" stroke-width="${hi ? 25 : 21}" stroke-dasharray="${Math.max(0.4, len - 0.8)} 100" stroke-dashoffset="${-start}" opacity="${dim ? 0.34 : 1}" transform="rotate(-90 80 80)"/>`
    }).join('')
  }

  const pcts = items.map(() => 0)
  if (total > 0) {
    const rawPcts = items.map(c => (c.val / total) * 100)
    rawPcts.forEach((x, idx) => { pcts[idx] = Math.floor(x) })
    const rem = 100 - pcts.reduce((s, x) => s + x, 0)
    rawPcts.map((x, idx) => ({ idx, frac: x - Math.floor(x) })).sort((a, b) => b.frac - a.frac).slice(0, rem).forEach(({ idx }) => { pcts[idx] += 1 })
  }

  const hi = ui.highlightCat >= 0 ? items[ui.highlightCat] : null
  const curExp = currentSeries()[ui.monthIdx].exp
  byId('ringLabel').textContent = hi ? hi.name : (ui.earn ? '总收入' : '总支出')
  byId('ringTotal').textContent = M.fmtYuanInt(hi ? hi.val : total)
  byId('ringNote').textContent = total <= 0
    ? (ui.earn ? '暂无收入' : '暂无支出')
    : hi ? `占比 ${pcts[ui.highlightCat]}%` : (ui.earn ? '5 项来源' : `占预算 ${Math.round((curExp / Math.max(100, ui.ledger.budgetCap)) * 100)}%`)

  const list = byId('catList')
  list.innerHTML = items.map((c, idx) => {
    const isHi = ui.highlightCat === idx, isDim = ui.highlightCat >= 0 && !isHi
    return `<button type="button" class="cat-row ${isHi ? 'is-hi' : ''} ${isDim ? 'is-dim' : ''}" data-cat="${idx}"><i class="cat-swatch" style="background:${c.color}"></i><span class="cat-name">${escHtml(c.name)}</span><span class="cat-val money">${escHtml(M.fmtYuanInt(c.val))}</span><span class="cat-pct">${pcts[idx]}%</span></button>`
  }).join('')

  const bindCat = el => {
    const idx = Number(el.dataset.cat)
    el.addEventListener('mouseenter', () => { ui.highlightCat = idx; renderBreakdownSlab() })
    el.addEventListener('mouseleave', () => { ui.highlightCat = -1; renderBreakdownSlab() })
    el.addEventListener('click', () => { ui.highlightCat = ui.highlightCat === idx ? -1 : idx; renderBreakdownSlab() })
  }
  svg.querySelectorAll('[data-cat]').forEach(bindCat)
  list.querySelectorAll('[data-cat]').forEach(bindCat)
}

function renderGoalSlabs() {
  const g = ui.ledger.goal
  const pct = Math.min(100, Math.round((g.saved / Math.max(100, g.target)) * 100))
  const left = Math.max(0, g.target - g.saved)
  const titleText = `存钱计划 · ${g.name}`
  byId('goalTitle').textContent = titleText
  byId('bvGoalTitle').textContent = titleText
  byId('goalMeta').textContent = `${M.fmtYuanInt(g.saved)} / ${M.fmtYuanInt(g.target)} · ${pct}%`
  byId('goalFill').style.width = `calc((100% - 4px) * ${pct / 100})`
  byId('bvGoalPct').textContent = pct >= 100 ? '已达成' : `${pct}%`
  byId('bvGoalDesc').textContent = left > 0
    ? `目标 ${M.fmtYuanInt(g.target)}，已划入 ${M.fmtYuanInt(g.saved)}，还差 ${M.fmtYuanInt(left)}。`
    : `目标 ${M.fmtYuanInt(g.target)} 已全部达成。`
  byId('bvGoalFill').style.width = `calc((100% - 4px) * ${pct / 100})`
  document.querySelectorAll('[data-goal-add]').forEach(b => { b.disabled = g.saved >= g.target })
}

function renderDeckDots() {
  const dots = byId('deckDots')
  dots.innerHTML = ui.ledger.accounts.map((a, idx) =>
    `<button type="button" class="${idx === ui.activeAcct ? 'is-active' : ''}" data-dot="${idx}" aria-label="切换到${escHtml(a.name)}"></button>`
  ).join('')
  dots.querySelectorAll('[data-dot]').forEach(b => b.addEventListener('click', () => cycleOverviewAcct(Number(b.dataset.dot))))
  const cur = ui.ledger.accounts[ui.activeAcct]
  byId('activeCardHint').textContent = cur
    ? `当前账户：${cur.name}${ui.ledger.accounts.length > 1 ? ' · 点卡面切换' : ''}`
    : ''
}

function renderQuickSeals() {
  const row = byId('sealsRow')
  row.innerHTML = M.QUICK_SEALS.map((s, idx) => `
    <button type="button" class="seal-btn" data-seal="${idx}" aria-label="记一笔${escHtml(s.short)}">
      <span class="seal-badge" style="--av:${s.color}">${escHtml(s.glyph)}</span>
      <span>${escHtml(s.short)}</span>
    </button>
  `).join('')
  row.querySelectorAll('[data-seal]').forEach(btn =>
    btn.addEventListener('click', () => openQuickEntry(Number(btn.dataset.seal), btn.querySelector('.seal-badge')))
  )
}

function txRowHTML(tx, isAcctView = false, allowDelete = false) {
  const plus = tx.amount > 0, isMove = tx.kind === 'move' || tx.kind === 'adj'
  const acctName = ui.ledger.accounts.find(a => a.id === tx.acct)?.name || '账户'
  const vis = M.catVisual(tx.cat, tx.kind)
  const sub = isAcctView ? `${tx.cat} · ${tx.date}` : `${tx.cat} · ${acctName}`
  const style = `style="background:color-mix(in oklab,${vis.color} 20%,var(--well));color:var(--ink)"`
  const amtCls = isMove ? 'is-neutral' : (plus ? 'is-plus' : '')
  const sign = tx.amount === 0 ? '' : (plus ? '+' : '−')
  const isNew = ui.newEntryIds.has(tx.id)
  return `
    <div class="tx-row ${isNew ? 'is-new' : ''}">
      <span class="tx-ico ${plus && !isMove ? 'is-plus' : ''}" ${style}>${escHtml(vis.glyph)}</span>
      <div class="tx-main"><b>${escHtml(tx.name)}</b><small>${escHtml(sub)}</small></div>
      <div class="tx-amt"><b class="money ${amtCls}">${sign}${escHtml(M.fmtCents(Math.abs(tx.amount)))}</b>${isAcctView ? '' : `<small>${escHtml(tx.date)}</small>`}</div>
      ${allowDelete ? `<button type="button" class="tx-del" data-del-tx="${tx.id}" title="删除该记录并回滚账面" aria-label="删除记录 ${escHtml(tx.name)}"><svg class="ic ic-sm" viewBox="0 0 24 24"><path d="M18 6 6 18"/><path d="m6 6 12 12"/></svg></button>` : '<span></span>'}
    </div>
  `
}

function deleteTransaction(txId) {
  const idx = ui.ledger.entries.findIndex(t => t.id === txId)
  if (idx < 0) return
  const tx = ui.ledger.entries[idx]
  ui.ledger.entries.splice(idx, 1)
  const acct = ui.ledger.accounts.find(a => a.id === tx.acct)
  if (acct) {
    const oldBal = acct.balance
    acct.balance -= tx.amount
    animateAcctBalance(acct.id, oldBal, acct.balance)
  }
  if (tx.kind === 'move' && !tx.peerAcct && tx.cat === M.GOAL_CAT) ui.ledger.goal.saved = Math.max(0, ui.ledger.goal.saved + tx.amount)
  if (tx.kind === 'move' && tx.peerAcct) {
    const peer = ui.ledger.accounts.find(a => a.id === tx.peerAcct)
    if (peer) {
      const oldPeer = peer.balance
      peer.balance += tx.amount
      animateAcctBalance(peer.id, oldPeer, peer.balance)
    }
  }
  markDirty()
  refreshAllStats()
  showToast('已删除该笔记录', `${tx.name} · 账户余额与月度统计已回滚`)
}

function renderLedgers() {
  const bindDel = container => container.querySelectorAll('[data-del-tx]').forEach(b => b.addEventListener('click', () => deleteTransaction(Number(b.dataset.delTx))))
  const ov = byId('overviewLedger')
  ov.innerHTML = ui.ledger.entries.length
    ? ui.ledger.entries.slice(0, 4).map(tx => txRowHTML(tx, false, true)).join('')
    : '<p class="empty-note">暂无流水，点上方分类印章记下第一笔</p>'
  bindDel(ov)

  if (ui.tab === 1) renderFullLedger(bindDel)
  if (ui.tab !== 2) return
  const activeId = ui.ledger.accounts[ui.activeAcct]?.id
  const acctTxs = ui.ledger.entries.filter(tx => tx.acct === activeId || (tx.kind === 'move' && tx.peerAcct === activeId))
  byId('cardTxCount').textContent = `${acctTxs.length} 笔`
  const cl = byId('cardLedger')
  cl.innerHTML = acctTxs.length
    ? acctTxs.slice(0, 6).map(tx => txRowHTML(tx, true, true)).join('')
    : '<p class="empty-note">本账户暂无流水记录</p>'
  bindDel(cl)
}

function renderFullLedger(bindDel) {
  const names = new Map(ui.ledger.accounts.map(a => [a.id, a.name]))
  const q = ui.ledgerQuery.trim().toLowerCase()
  const filtered = ui.ledger.entries.filter(tx => {
    if (ui.ledgerFilter === 'exp' && tx.kind !== 'exp') return false
    if (ui.ledgerFilter === 'inc' && tx.kind !== 'inc') return false
    if (ui.ledgerFilter === 'move' && tx.kind !== 'move' && tx.kind !== 'adj') return false
    return !q || `${tx.name} ${tx.cat} ${names.get(tx.acct) || ''} ${tx.date}`.toLowerCase().includes(q)
  }).sort((a, b) => b.date.localeCompare(a.date) || b.id - a.id)
  byId('ledgerCount').textContent = `共 ${filtered.length} 笔`
  const fl = byId('fullLedger')
  fl.innerHTML = filtered.length
    ? filtered.slice(0, ui.ledgerShown).map(tx => txRowHTML(tx, false, true)).join('')
      + (filtered.length > ui.ledgerShown ? `<button type="button" class="btn btn-sm" id="ledgerMoreBtn">再显示 200 笔（还有 ${filtered.length - ui.ledgerShown} 笔）</button>` : '')
    : '<p class="empty-note">没有匹配的流水记录</p>'
  bindDel(fl)
  fl.querySelector('#ledgerMoreBtn')?.addEventListener('click', () => { ui.ledgerShown += 200; renderLedgers() })
}

function renderCashflowView() {
  const series = currentSeries(), cur = series[ui.monthIdx]
  byId('cfSummaryMonth').textContent = M.fullMonthLabel(cur.ym)
  byId('cfInc').textContent = M.fmtYuanInt(cur.inc)
  byId('cfExp').textContent = M.fmtYuanInt(cur.exp)
  byId('cfNet').textContent = M.fmtYuanInt(cur.net)

  const nets = series.map(s => s.net / 100)
  const W = 460, H = 176, L = 46, R = 16, T = 14, B = 28
  const lo = Math.min(0, Math.floor(Math.min(...nets) / 2000) * 2000)
  const hi = Math.max(4000, Math.ceil(Math.max(...nets) / 4000) * 4000)
  const span = Math.max(1, hi - lo)
  const X = i => L + (i * (W - L - R)) / (nets.length - 1)
  const Y = v => T + ((hi - v) / span) * (H - T - B)
  const pts = nets.map((v, i) => `${X(i).toFixed(1)} ${Y(v).toFixed(1)}`).join(' L ')
  const baseY = Y(0).toFixed(1)
  const area = `M ${X(0).toFixed(1)} ${baseY} L ${pts} L ${X(nets.length - 1).toFixed(1)} ${baseY} Z`
  const labels = series.map(s => M.shortMonthLabel(s.ym))

  const svg = byId('netLineSvg')
  svg.innerHTML = `
    <defs><linearGradient id="netGlaze" x1="0" y1="0" x2="0" y2="1"><stop offset="0%" stop-color="var(--g2)" stop-opacity="0.34"/><stop offset="100%" stop-color="var(--g2)" stop-opacity="0.03"/></linearGradient></defs>
    ${[lo, lo + span / 3, lo + (span * 2) / 3, hi].map(y => {
      const py = Math.round(Y(y))
      const txt = Math.abs(y) >= 1000 ? `${Math.round(y / 1000)}k` : String(Math.round(y))
      return `<line class="gl" x1="${L}" x2="${W - R}" y1="${py + 0.5}" y2="${py + 0.5}"/><line class="gh" x1="${L}" x2="${W - R}" y1="${py + 1.5}" y2="${py + 1.5}"/><text x="${L - 8}" y="${py + 4}" text-anchor="end">${escHtml(txt)}</text>`
    }).join('')}
    <path d="${area}" fill="url(#netGlaze)"/><path class="edge" d="M ${pts}"/>
    ${labels.map((m, i) => `<text x="${X(i)}" y="${H - 6}" text-anchor="middle">${escHtml(m)}</text>`).join('')}
    <line class="hair" id="netHair" x1="${X(ui.monthIdx)}" x2="${X(ui.monthIdx)}" y1="${T}" y2="${Y(lo)}"/>
    <circle class="bead" id="netBead" cx="${X(ui.monthIdx)}" cy="${Y(nets[ui.monthIdx])}" r="5.5"/>
  `
  const showAt = idx => {
    const s = series[idx]
    byId('lineHoverVal').textContent = M.fmtYuanInt(s.net)
    byId('lineHoverMonth').textContent = M.fullMonthLabel(s.ym)
    byId('lineHoverRate').textContent = `储蓄率 ${s.inc > 0 ? ((s.net / s.inc) * 100).toFixed(1) : '0.0'}%`
    const hair = byId('netHair'), bead = byId('netBead')
    hair.setAttribute('x1', X(idx)); hair.setAttribute('x2', X(idx))
    bead.setAttribute('cx', X(idx)); bead.setAttribute('cy', Y(nets[idx]))
  }
  showAt(ui.monthIdx)
  svg.onpointermove = svg.onpointerdown = e => {
    const rect = svg.getBoundingClientRect(), px = ((e.clientX - rect.left) / rect.width) * W
    let best = 0
    nets.forEach((_, i) => { if (Math.abs(X(i) - px) < Math.abs(X(best) - px)) best = i })
    showAt(best)
  }
}

function renderAccountControls() {
  const a = ui.ledger.accounts[ui.activeAcct]
  if (!a) return
  byId('reconcileBtn').classList.toggle('is-on', ui.acctPanel === 'reconcile')
  byId('moveBtn').classList.toggle('is-on', ui.acctPanel === 'move')
  byId('moveBtn').disabled = ui.ledger.accounts.length < 2
  byId('flipStatsBtn').classList.toggle('is-on', ui.flipped)
  byId('flipStatsLbl').textContent = ui.flipped ? '返回正面' : '本月统计'
  byId('reconcilePanel').classList.toggle('is-open', ui.acctPanel === 'reconcile')
  byId('movePanel').classList.toggle('is-open', ui.acctPanel === 'move')

  const floorYuan = Math.round(a.alertFloor / 100)
  const slider = byId('alertFloorSlider')
  slider.value = String(Math.min(30000, floorYuan))
  slider.style.setProperty('--p', M.clamp(floorYuan / 30000))
  byId('alertFloorVal').textContent = a.alertFloor > 0 ? M.fmtYuanInt(a.alertFloor) : '已关闭'

  const swWrap = byId('acctSwitches')
  swWrap.innerHTML = ACCT_SWITCH_META.map(item => `
    <button type="button" class="switch-row" role="switch" aria-checked="${a[item.key]}" data-asw="${item.key}">
      <div><b>${escHtml(item.title)}</b><small>${escHtml(item.desc)}</small></div>
      <i class="sw-pill" aria-hidden="true"></i>
    </button>
  `).join('')
  swWrap.querySelectorAll('[data-asw]').forEach(btn =>
    btn.addEventListener('click', () => {
      a[btn.dataset.asw] = !a[btn.dataset.asw]
      markDirty()
      refreshAllStats()
    })
  )

  byId('moveTargetSelect').innerHTML = ui.ledger.accounts
    .filter(x => x.id !== a.id)
    .map(x => `<option value="${x.id}">${escHtml(x.name)}（当前 ${escHtml(M.fmtCents(x.balance, true))}）</option>`).join('')
  renderLedgers()
}

function renderBudgetView() {
  const curYm = ui.months[ui.monthIdx]
  const { items } = M.computeCategoryBreakdown(ui.ledger, ui.months, ui.monthIdx, false, 2)
  const cap = Math.max(100, ui.ledger.budgetCap)
  const capRatio = cap / 1000000
  const rows = items.map(c => {
    const baseCap = ui.ledger.catBudgets[c.name] ?? c.cap
    const catCap = Math.max(100, Math.round(baseCap * capRatio))
    return { name: c.name, v: c.val, cap: catCap, over: Math.max(0, c.val - catCap) }
  })
  const totalExp = currentSeries()[ui.monthIdx].exp

  const maxScale = Math.max(...rows.map(r => Math.max(r.v, r.cap)), 100)
  byId('capLanes').innerHTML = rows.map(r => `
    <div class="cap-item">
      <div class="cap-head">
        <span class="name">${escHtml(r.name)}</span>
        <span class="nums"><b class="money">${escHtml(M.fmtYuanInt(r.v))}</b><i class="money">/ ${escHtml(M.fmtYuanInt(r.cap))}</i>${r.over > 0 ? `<span class="over-tag">超 ${escHtml(M.fmtYuanInt(r.over))}</span>` : ''}</span>
      </div>
      <div class="baici-lane">
        <div class="baici-gut" style="flex:0 1 ${(r.cap / maxScale) * 100}%"><i class="baici-pool" style="width:calc((100% - 4px) * ${Math.min(1, r.v / Math.max(100, r.cap))})"></i></div>
        ${r.over > 0 ? `<i class="baici-brim" style="flex:0 1 ${(r.over / maxScale) * 100}%"></i>` : ''}
      </div>
    </div>
  `).join('')

  const overList = rows.filter(r => r.over > 0), totalOver = totalExp - cap
  const status = byId('budgetViewStatus')
  if (totalOver > 0) { status.className = 'tag bad'; status.textContent = `总支出超 ${M.fmtYuanInt(totalOver)}` }
  else if (overList.length) { status.className = 'tag warn'; status.textContent = `${overList.length} 项超分项预算` }
  else { status.className = 'tag good'; status.textContent = '全部在槽内' }

  byId('budgetSummaryMonth').textContent = M.fullMonthLabel(curYm)
  byId('bvSpent').textContent = M.fmtYuanInt(totalExp)
  byId('bvRemainLbl').textContent = totalOver > 0 ? '总预算超出' : '距上限余量'
  const rem = byId('bvRemain')
  rem.textContent = totalOver > 0 ? `+${M.fmtYuanInt(totalOver)}` : M.fmtYuanInt(-totalOver)
  rem.classList.toggle('is-over', totalOver > 0)
  rem.classList.toggle('is-accent', totalOver <= 0)
  const { remDays } = remainingDaysNote(curYm)
  byId('bvDaily').textContent = totalOver > 0 ? '¥0' : M.fmtYuanInt(Math.round(-totalOver / remDays))
  byId('bvTip').textContent = overList.length
    ? `${overList.map(r => `「${r.name}」超 ${M.fmtYuanInt(r.over)}`).join('，')}，其余项目均在预算槽内。`
    : '本月五项支出均在各自预算槽内，节奏平稳。'

  const capYuan = Math.round(cap / 100)
  const capSlider = byId('budgetCapSlider')
  capSlider.value = String(M.clamp(capYuan, 3000, 30000))
  capSlider.style.setProperty('--p', M.clamp((capYuan - 3000) / (30000 - 3000)))
  byId('budgetCapSliderVal').textContent = M.fmtYuanInt(cap)
}

function refreshAllStats() {
  renderHeaderAndContext()
  renderBalanceSlab()
  renderBudgetSlab()
  renderBreakdownSlab()
  renderGoalSlabs()
  syncCardFaces()
  renderLedgers()
  subsCtrl?.renderOverviewSubCard()
  if (ui.tab === 1) renderCashflowView()
  if (ui.tab === 2) renderAccountControls()
  if (ui.tab === 3) renderBudgetView()
  if (ui.tab === 4) {
    subsCtrl?.renderSubscriptionsView()
    requestAnimationFrame(() => updatePlate(byId('subFilterTray'), true))
  }
}

// ---- 快速记一笔抽屉 ----

const entrySlab = byId('entrySlab')
const slideTrack = byId('slideTrack')
const slideFill = byId('slideFill')
const slideKnob = byId('slideKnob')
const slideLabel = byId('slideLabel')
const amountInput = byId('enAmountInput')
const memoInput = byId('enMemoInput')
const dateInput = byId('enDateInput')

function syncEntryAccountLabel() {
  if (ui.entrySeal === null) return
  const s = M.QUICK_SEALS[ui.entrySeal], a = ui.ledger.accounts[ui.activeAcct]
  byId('enAcctLabel').textContent = `记入 ${a.name} · ${s.isIncome ? '收入' : '支出'}`
  const valid = Math.round(Number(ui.entryAmount) * 100) > 0 && Number(ui.entryAmount) <= 9999999
  const msg = byId('enStatusMsg')
  if (ui.entryCommitted) { msg.textContent = '已写入本地账本'; msg.classList.remove('is-blocked') }
  else if (!valid) { msg.textContent = '请输入 0.01 至 9,999,999 之间的金额'; msg.classList.add('is-blocked') }
  else { msg.textContent = s.isIncome ? '收入金额（元）' : '支出金额（元）'; msg.classList.remove('is-blocked') }
  slideTrack.disabled = ui.entryCommitted || !valid
}

function resetSlideVisual() {
  slideTrack.classList.remove('is-sent', 'is-dragging')
  slideFill.style.width = '46px'
  slideLabel.style.opacity = '1'
  slideLabel.textContent = '右滑确认入账'
  slideKnob.innerHTML = '<svg class="ic" viewBox="0 0 24 24"><path d="M5 12h14"/><path d="m13 6 6 6-6 6"/></svg>'
}

function openQuickEntry(sealIdx, sourceSealEl = null) {
  if (ui.tab !== 0) switchTab(0)
  const beforeRect = sourceSealEl && !reducedMotion() ? sourceSealEl.getBoundingClientRect() : null
  const s = M.QUICK_SEALS[sealIdx]
  ui.entrySeal = sealIdx
  ui.entryCommitted = false
  ui.entryAmount = s.def
  ui.entryNote = s.notes[0]
  amountInput.value = String(s.def)
  memoInput.value = ''
  dateInput.value = ui.monthIdx === 5 ? M.todayIso() : `${ui.months[ui.monthIdx]}-15`
  resetSlideVisual()

  const badge = byId('enSeal')
  badge.textContent = s.glyph
  badge.style.setProperty('--av', s.color)
  byId('enCatName').textContent = s.catName

  const presetsWrap = byId('enPresets')
  presetsWrap.innerHTML = s.presets.map(n => `<button type="button" data-amt="${n}" class="${n === s.def ? 'is-on' : ''}">¥${n}</button>`).join('')
  presetsWrap.querySelectorAll('button').forEach(b => b.addEventListener('click', () => {
    if (ui.entryCommitted) return
    ui.entryAmount = Number(b.dataset.amt)
    amountInput.value = String(ui.entryAmount)
    presetsWrap.querySelectorAll('button').forEach(x => x.classList.toggle('is-on', x === b))
    syncEntryAccountLabel()
  }))

  const notesWrap = byId('enNotes')
  notesWrap.innerHTML = s.notes.map((n, i) => `<button type="button" data-note="${escHtml(n)}" aria-pressed="${i === 0}">${escHtml(n)}</button>`).join('')
  notesWrap.querySelectorAll('button').forEach(b => b.addEventListener('click', () => {
    if (ui.entryCommitted) return
    ui.entryNote = b.dataset.note
    notesWrap.querySelectorAll('button').forEach(x => x.setAttribute('aria-pressed', String(x === b)))
  }))

  syncEntryAccountLabel()
  entrySlab.classList.add('is-open')
  if (beforeRect) {
    requestAnimationFrame(() => {
      const afterRect = badge.getBoundingClientRect()
      badge.style.transition = 'none'
      badge.style.transform = `translate(${beforeRect.left - afterRect.left}px, ${beforeRect.top - afterRect.top}px)`
      void badge.offsetWidth
      badge.style.transition = 'transform 0.42s cubic-bezier(0.16, 1, 0.3, 1)'
      badge.style.transform = ''
    })
  }
}

function closeQuickEntry() { ui.entrySeal = null; entrySlab.classList.remove('is-open') }

let toastTimer = 0
function showToast(title, sub) {
  const t = byId('toast')
  byId('toastTitle').textContent = title
  byId('toastSub').textContent = sub
  t.classList.add('is-show')
  clearTimeout(toastTimer)
  toastTimer = setTimeout(() => t.classList.remove('is-show'), 3200)
}

function nextEntryId() {
  return Math.max(Date.now(), ui.ledger.entries.reduce((m, e) => Math.max(m, e.id || 0), 0) + 1)
}

// R-6. Past a limit the worker refuses the whole ledger, and everything recorded afterwards with it. Say so first.
function noRoom(count) {
  if (ui.ledger.entries.length + count <= M.MAX_ENTRIES) return false
  showToast('记录条数已达上限', `一本账最多 ${M.MAX_ENTRIES.toLocaleString('en-US')} 条，现有 ${ui.ledger.entries.length.toLocaleString('en-US')} 条`)
  return true
}
/** Cents from a typed amount, or null after telling the owner why it was not taken. */
function typedCents(input, min) {
  const cents = input.value.trim() === '' ? NaN : Math.round(Number(input.value) * 100)
  if (cents >= min && cents <= M.MAX_AMOUNT) return cents
  showToast('金额没有记入', min > 0 ? '请输入 0.01 至 9,999,999.99 之间的金额' : '请输入不超过 9,999,999.99 的金额')
  return null
}

function commitQuickEntry() {
  if (ui.entryCommitted || ui.entrySeal === null) return
  const amtYuan = Number(ui.entryAmount)
  if (!(Math.round(amtYuan * 100) > 0 && amtYuan <= 9999999) || noRoom(1)) { resetSlideVisual(); return }

  const s = M.QUICK_SEALS[ui.entrySeal], acct = ui.ledger.accounts[ui.activeAcct]
  const cents = Math.round(amtYuan * 100), signed = s.isIncome ? cents : -cents
  const dateStr = /^\d{4}-\d{2}-\d{2}$/.test(dateInput.value) ? dateInput.value : M.todayIso()
  ui.entryCommitted = true
  const oldBal = acct.balance
  acct.balance += signed

  slideTrack.classList.remove('is-dragging')
  slideTrack.classList.add('is-sent')
  slideTrack.disabled = true
  slideFill.style.width = '100%'
  slideLabel.style.opacity = '1'
  slideLabel.textContent = '已入账'
  slideKnob.innerHTML = '<svg class="ic" viewBox="0 0 24 24"><path d="M5 13l4 4L19 7"/></svg>'
  syncEntryAccountLabel()
  animateAcctBalance(acct.id, oldBal, acct.balance)

  const title = M.cleanText(memoInput.value, 60) || ui.entryNote
  const entry = {
    id: nextEntryId(), name: title, cat: s.catName, kind: s.isIncome ? 'inc' : 'exp',
    amount: signed, date: dateStr, acct: acct.id,
  }
  ui.ledger.entries.unshift(entry)
  ui.newEntryIds.add(entry.id)
  setTimeout(() => ui.newEntryIds.delete(entry.id), 520)

  rollMonths()
  const ym = dateStr.slice(0, 7)
  const hitIdx = ui.months.indexOf(ym)
  if (hitIdx >= 0) ui.monthIdx = hitIdx
  markDirty()
  refreshAllStats()
  showToast(`已记一笔${s.isIncome ? '收入' : '支出'} ${M.fmtCents(cents)}`, `${title} · ${s.catName} · ${acct.name}`)
  setTimeout(() => { if (ui.entryCommitted) closeQuickEntry() }, 900)
}

let dragId = null
function slideProgress(e) {
  const r = slideTrack.getBoundingClientRect(), pad = r.height * 0.5
  return M.clamp((e.clientX - r.left - pad) / Math.max(1, r.width - 2 * pad))
}
slideTrack.addEventListener('pointerdown', e => {
  if (slideTrack.disabled || e.button !== 0 || slideProgress(e) > 0.24) return
  dragId = e.pointerId
  slideTrack.classList.add('is-dragging')
  slideTrack.setPointerCapture(e.pointerId)
})
slideTrack.addEventListener('pointermove', e => {
  if (dragId !== e.pointerId) return
  const p = slideProgress(e)
  slideFill.style.width = `calc(46px + (100% - 46px) * ${p})`
  slideLabel.style.opacity = String(Math.max(0, 1 - p * 1.45))
})
slideTrack.addEventListener('pointerup', e => {
  if (dragId !== e.pointerId) return
  dragId = null
  slideTrack.classList.remove('is-dragging')
  if (slideProgress(e) >= 0.85) commitQuickEntry()
  else resetSlideVisual()
})
slideTrack.addEventListener('pointercancel', () => { dragId = null; resetSlideVisual() })
slideTrack.addEventListener('click', e => { if (e.detail === 0 && !slideTrack.disabled) commitQuickEntry() })

// ---- 切换标签与月份 ----

function switchTab(next) {
  if (next === ui.tab) return
  const prev = ui.tab
  const flipCards = (prev === 0 && next === 2) || (prev === 2 && next === 0)
  const els = ui.ledger.accounts.map(a => ensureCardEl(a))
  const rectsBefore = flipCards && !reducedMotion() ? els.map(el => el.getBoundingClientRect()) : null

  ui.tab = next
  ui.flipped = false
  ui.acctPanel = null
  if (next !== 0) closeQuickEntry()
  document.querySelectorAll('.view').forEach(v => v.classList.toggle('is-active', v.id === 'view-' + next))
  document.querySelectorAll('#mainNav [data-tab]').forEach(b => b.setAttribute('aria-selected', String(Number(b.dataset.tab) === next)))
  updatePlate(byId('mainNav'))
  if (next === 4) void subsCtrl?.probeCalendarStatus(true)
  renderHeaderAndContext()

  mountCardsForTab(false)
  if (rectsBefore) {
    els.forEach((el, idx) => {
      const before = rectsBefore[idx], after = el.getBoundingClientRect()
      if (!before.width || !after.width) return
      el.style.transition = 'none'
      el.style.transform = `translate(${before.left - after.left}px, ${before.top - after.top}px) scale(${before.width / after.width}, ${before.height / after.height})`
      void el.offsetWidth
      el.style.transition = 'transform 0.54s cubic-bezier(0.16, 1, 0.3, 1)'
      el.style.transform = ''
      setTimeout(() => { el.style.transition = '' }, 560)
    })
  }

  vessel.setVisible(next === 0)
  if (next === 1) { renderCashflowView(); renderLedgers(); requestAnimationFrame(() => updatePlate(byId('ledgerFilterTray'), true)) }
  else if (next === 2) renderAccountControls()
  else if (next === 3) renderBudgetView()
}

function setMonth(idx) {
  ui.monthIdx = M.clamp(idx, 0, ui.months.length - 1)
  refreshAllStats()
}
function syncAccountCardsUI() { syncCardFaces(); renderAccountControls() }

function useTheme(theme) {
  if (theme !== 'dark' && theme !== 'light') return
  ui.dark = theme === 'dark'
  document.documentElement.dataset.theme = theme
  vessel.setDark(ui.dark)
}

const UI_STYLES = ['qingliu', 'baici']
function useUiStyle(style, persist = false) {
  const next = style === 'baici' ? 'baici' : 'qingliu'
  ui.style = next
  document.documentElement.dataset.style = next
  const box = byId('uiStyleSwitch')
  if (box) {
    box.querySelectorAll('[data-ui-style]').forEach(btn => {
      const active = btn.dataset.uiStyle === next
      btn.setAttribute('aria-checked', String(active))
      btn.tabIndex = active ? 0 : -1
    })
    updatePlate(box)
  }
  allTrays.forEach(tr => { if (tr !== box) updatePlate(tr, true) })
  vessel.setStyle(next)
  if (persist && typeof Longe !== 'undefined' && !Longe.checking && typeof Longe.setUiStyle === 'function') {
    // D-151. Longe puts the page back to the saved style; this only says why.
    void Longe.setUiStyle(next).catch(err => showToast('界面风格没有存上', reasonText(err)))
  }
}

function togglePrivacy() {
  ui.privateMode = !ui.privateMode
  document.body.classList.toggle('is-private', ui.privateMode)
  byId('privacyBtn').classList.toggle('is-active', ui.privateMode)
  byId('privacyIcon').innerHTML = ui.privateMode
    ? '<path d="M10.6 5.2A9.8 9.8 0 0 1 12 5.1c6.2 0 10 6.9 10 6.9a17.6 17.6 0 0 1-3.2 4"/><path d="M6.6 6.6A17.7 17.7 0 0 0 2 12s3.8 6.9 10 6.9a9.8 9.8 0 0 0 5.4-1.6"/><path d="M3 3l18 18"/>'
    : '<path d="M2 12s3.8-6.5 10-6.5S22 12 22 12s-3.8 6.5-10 6.5S2 12 2 12Z"/><circle cx="12" cy="12" r="3"/>'
}

// ---- 弹窗：搜索 / 月份 / CSV 导入 / CSV 导出 / 新建账户 / 载入示例确认 ----

const modalBackdrop = byId('modalBackdrop')
const modalTitle = byId('modalTitle')
const modalBody = byId('modalBody')

function openModal(type) {
  modalBody.innerHTML = ''
  if (type === 'search') {
    modalTitle.textContent = '搜索账本明细'
    modalBody.innerHTML = `
      <label class="ledger-search"><svg class="ic ic-soft" viewBox="0 0 24 24"><circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg><input type="text" id="modalSearchInput" placeholder="输入备注、分类、日期或账户名称…" /></label>
      <div class="tx-list" id="modalSearchRes"></div>
    `
    const input = byId('modalSearchInput'), res = byId('modalSearchRes')
    const update = () => {
      const q = input.value.trim().toLowerCase()
      const hits = ui.ledger.entries.filter(tx => {
        const aName = ui.ledger.accounts.find(a => a.id === tx.acct)?.name || ''
        return (tx.name + ' ' + tx.cat + ' ' + aName + ' ' + tx.date).toLowerCase().includes(q)
      })
      res.innerHTML = hits.length ? hits.slice(0, 50).map(tx => txRowHTML(tx)).join('') : '<p class="empty-note">未找到相关记录</p>'
    }
    input.addEventListener('input', update)
    update()
    setTimeout(() => input.focus(), 40)
  } else if (type === 'month') {
    modalTitle.textContent = '选择账期月份'
    modalBody.innerHTML = `<div class="month-grid">${ui.months.map((ym, i) => `<button type="button" class="btn ${i === ui.monthIdx ? 'btn-seal' : ''}" data-pick-m="${i}">${escHtml(M.fullMonthLabel(ym))}</button>`).join('')}</div>`
    modalBody.querySelectorAll('[data-pick-m]').forEach(b => b.addEventListener('click', () => { setMonth(Number(b.dataset.pickM)); closeModal() }))
  } else if (type === 'import') {
    modalTitle.textContent = '导入 CSV 账单'
    modalBody.innerHTML = `
      <div class="file-row">
        <span class="sec-sub">选择本地 CSV 文件，或直接粘贴表格文本</span>
        <div class="inline-actions">
          <button type="button" class="btn btn-sm" id="impFillSampleBtn">填入样例 CSV</button>
          <button type="button" class="btn btn-sm" id="impChooseFileBtn">选择 CSV 文件</button>
          <input type="file" accept=".csv,.txt,text/csv,text/plain" class="file-input-hidden" id="impFileInput" />
        </div>
      </div>
      <div class="field-box">
        <label for="impAcctSelect">记入目标账户</label>
        <select class="in-box" id="impAcctSelect">${ui.ledger.accounts.map((a, i) => `<option value="${a.id}" ${i === ui.activeAcct ? 'selected' : ''}>${escHtml(a.name)}</option>`).join('')}</select>
      </div>
      <div class="field-box">
        <label for="impCsvArea">CSV 内容（支持列：日期、名称、分类、金额、类型）</label>
        <textarea class="in-area" id="impCsvArea" placeholder="日期,名称,分类,金额,类型&#10;2027-01-02,盒马鲜生,餐饮买菜,-128.50,支出"></textarea>
      </div>
      <div class="notice-box" id="impSummaryBox"><span>请先粘贴或选择 CSV 文件以预览解析结果。</span></div>
      <div class="import-list" id="impPreviewList"></div>
      <div class="panel-actions">
        <button type="button" class="btn btn-sm" id="impCancelBtn">取消</button>
        <button type="button" class="btn btn-seal btn-sm" id="impCommitBtn" disabled>确认导入</button>
      </div>
    `
    const area = byId('impCsvArea'), summary = byId('impSummaryBox'), listEl = byId('impPreviewList'), commitBtn = byId('impCommitBtn')
    let parsedItems = []
    const refreshPreview = () => {
      const { items, skipped } = M.parseCsvText(area.value, M.todayIso())
      parsedItems = items
      if (!items.length) {
        summary.innerHTML = `<span>${skipped ? `未能识别有效记录（跳过 ${skipped} 行无法识别或不计收支的内容）。` : '请粘贴或选择 CSV 文件以预览解析结果。'}</span>`
        listEl.innerHTML = ''
        commitBtn.disabled = true
        return
      }
      const expSum = items.filter(x => x.kind === 'exp').reduce((s, x) => s + Math.abs(x.amount), 0)
      const incSum = items.filter(x => x.kind === 'inc').reduce((s, x) => s + x.amount, 0)
      summary.innerHTML = `<span>解析出 <b>${items.length}</b> 条有效记录（支出 ${escHtml(M.fmtCents(expSum))}，收入 ${escHtml(M.fmtCents(incSum))}${skipped ? `，已跳过 ${skipped} 行无法识别或不计收支的内容` : ''}）。</span>`
      listEl.innerHTML = items.map((r, i) => `
        <label class="import-row">
          <input type="checkbox" data-imp="${i}" checked />
          <div><b class="import-row-title">${escHtml(r.name)}</b><small class="sec-sub">${escHtml(r.cat)} · ${escHtml(r.date)}</small></div>
          <strong class="money import-row-amt ${r.amount > 0 ? 'is-plus' : ''}">${r.amount > 0 ? '+' : '−'}${escHtml(M.fmtCents(Math.abs(r.amount)))}</strong>
        </label>
      `).join('')
      commitBtn.disabled = false
    }
    area.addEventListener('input', refreshPreview)
    byId('impFillSampleBtn').addEventListener('click', () => { area.value = M.SAMPLE_CSV_TEMPLATE(M.todayIso()); refreshPreview() })
    byId('impChooseFileBtn').addEventListener('click', () => byId('impFileInput').click())
    byId('impFileInput').addEventListener('change', e => {
      const file = e.target.files?.[0]
      if (!file) return
      const reader = new FileReader()
      reader.onload = () => { area.value = M.decodeCsvBytes(new Uint8Array(reader.result)); refreshPreview() }
      reader.readAsArrayBuffer(file)
    })
    byId('impCancelBtn').addEventListener('click', closeModal)
    commitBtn.addEventListener('click', () => {
      const picked = [...modalBody.querySelectorAll('[data-imp]:checked')].map(el => parsedItems[Number(el.dataset.imp)]).filter(Boolean)
      if (!picked.length) return closeModal()
      if (noRoom(picked.length)) return
      // Oldest first, so the newest of the batch ends up on top whichever way the file was sorted.
      picked.sort((a, b) => a.date.localeCompare(b.date))
      const acctId = Number(byId('impAcctSelect').value)
      const acct = ui.ledger.accounts.find(a => a.id === acctId) || ui.ledger.accounts[0]
      const oldBal = acct.balance
      let baseId = nextEntryId()
      picked.forEach(r => {
        acct.balance += r.amount
        const entry = { id: ++baseId, name: r.name, cat: r.cat, kind: r.kind, amount: r.amount, date: r.date, acct: acct.id }
        ui.ledger.entries.unshift(entry)
        ui.newEntryIds.add(entry.id)
        setTimeout(() => ui.newEntryIds.delete(entry.id), 520)
      })
      animateAcctBalance(acct.id, oldBal, acct.balance)
      markDirty()
      refreshAllStats()
      closeModal()
      showToast(`已导入 ${picked.length} 笔账单`, `已记入「${acct.name}」并同步重算统计`)
    })
  } else if (type === 'export') {
    modalTitle.textContent = '导出账本数据'
    const csvText = M.serializeCsv(ui.ledger)
    modalBody.innerHTML = `
      <div class="notice-box"><span>可直接复制标准 CSV 文本粘贴到表格软件；要整包带走原始账本、CSV 与汇总 Markdown，请前往 Longe「应用管理 → 账本 → 导出数据」。</span></div>
      <textarea class="in-area" id="expCsvArea" readonly></textarea>
      <div class="panel-actions">
        <button type="button" class="btn btn-sm" id="expCloseBtn">关闭</button>
        <button type="button" class="btn btn-seal btn-sm" id="expCopyBtn">复制 CSV</button>
      </div>
    `
    const area = byId('expCsvArea')
    area.value = csvText
    byId('expCloseBtn').addEventListener('click', closeModal)
    byId('expCopyBtn').addEventListener('click', async () => {
      try {
        await navigator.clipboard.writeText(csvText)
        showToast('已复制 CSV 账单', `共 ${ui.ledger.entries.length} 条记录`)
      } catch {
        area.focus(); area.select()
        showToast('已选中 CSV 文本', '请按 ⌘C / Ctrl+C 复制')
      }
    })
  } else if (type === 'newAcct') {
    modalTitle.textContent = '新建本地记账账户'
    modalBody.innerHTML = `
      <div class="field-box"><label for="naName">账户名称</label><input class="in-box" id="naName" maxlength="60" placeholder="例如：现金钱包、公积金、备用金" /></div>
      <div class="field-row">
        <div class="field-box"><label for="naKind">账户说明</label><input class="in-box" id="naKind" maxlength="60" value="活期记账户" /></div>
        <div class="field-box"><label for="naBal">初始余额（元）</label><input type="number" step="0.01" class="in-box money" id="naBal" value="0" /></div>
      </div>
      <div class="panel-actions">
        <button type="button" class="btn btn-sm" id="naCancelBtn">取消</button>
        <button type="button" class="btn btn-seal btn-sm" id="naCreateBtn">创建账户</button>
      </div>
    `
    byId('naCancelBtn').addEventListener('click', closeModal)
    byId('naCreateBtn').addEventListener('click', () => {
      if (ui.ledger.accounts.length >= 50) { showToast('账户数已达上限', '最多创建 50 个本地账户'); return }
      const name = M.cleanText(byId('naName').value, 60) || '新建账户'
      const typeLabel = M.cleanText(byId('naKind').value, 60) || '本地记账户'
      const bal = typedCents(byId('naBal'), -M.MAX_AMOUNT)
      if (bal === null) return
      const id = ui.ledger.accounts.reduce((m, a) => Math.max(m, a.id), 0) + 1
      ui.ledger.accounts.push({ id, glaze: id % 3, name, type: typeLabel, balance: bal, alertFloor: 0, inNet: true, inBudget: true, lastReconciled: '刚创建' })
      ui.displayBalances.set(id, bal)
      ui.activeAcct = ui.ledger.accounts.length - 1
      markDirty()
      mountCardsForTab(false)
      renderDeckDots()
      refreshAllStats()
      closeModal()
      showToast(`已新建账户「${name}」`, `初始余额 ${M.fmtCents(bal)}`)
    })
    setTimeout(() => byId('naName').focus(), 40)
  } else if (type === 'reset') {
    // R-5, T-9. Each of these replaces the whole ledger, so each asks once more on its own button.
    modalTitle.textContent = '重置与恢复'
    const days = storeState.copies.map(c => `
      <div class="file-row"><span class="sec-sub">${escHtml(c.day)} 的副本 · ${c.accountCount} 个账户 · ${c.entryCount} 条记录</span>
        <button type="button" class="btn btn-sm" data-reset="copy" data-day="${escHtml(c.day)}">恢复</button></div>`).join('')
    modalBody.innerHTML = `
      <div class="notice-box"><span>当前账本有 ${ui.ledger.accounts.length} 个账户、${ui.ledger.entries.length} 条记录。下面每一项都会整份替换它，今天的改动找不回来，需要时先导出。</span></div>
      ${days || '<p class="sec-sub">还没有每日副本。从第二天起，首次保存前会自动留下前一天的账本，保留最近 7 份。</p>'}
      <div class="panel-actions">
        <button type="button" class="btn btn-sm" id="resetCancelBtn">取消</button>
        <button type="button" class="btn btn-sm" data-reset="sample">载入示例数据</button>
        <button type="button" class="btn btn-sm" data-reset="empty">清空账本</button>
      </div>
    `
    byId('resetCancelBtn').addEventListener('click', closeModal)
    const choices = [...modalBody.querySelectorAll('[data-reset]')]
    const labels = new Map(choices.map(b => [b, b.textContent]))
    choices.forEach(b => b.addEventListener('click', () => {
      if (!b.classList.contains('btn-seal')) {
        choices.forEach(x => { x.classList.toggle('btn-seal', x === b); x.textContent = x === b ? `确认${labels.get(x)}` : labels.get(x) })
        return
      }
      closeModal()
      if (b.dataset.reset === 'copy') restoreBackupDay(b.dataset.day)
      else if (b.dataset.reset === 'sample') loadSampleNow()
      else { replaceLedger(M.emptyLedger()); showToast('已清空账本', '现在是一本空账，可以直接记一笔') }
    }))
  }
  modalBackdrop.classList.add('is-open')
}

function closeModal() { modalBackdrop.classList.remove('is-open') }

function replaceLedger(next) {
  ui.ledger = next
  rollMonths()
  ui.activeAcct = 0
  ui.monthIdx = 5
  ui.displayBalances.clear()
  for (const a of ui.ledger.accounts) ui.displayBalances.set(a.id, a.balance)
  for (const [id, el] of [...cardElMap.entries()]) { el.remove(); cardElMap.delete(id) }
  subsCtrl?.markSyncNeeded()
  markDirty()
  mountCardsForTab(false)
  renderDeckDots()
  refreshAllStats()
}

function loadSampleNow() {
  replaceLedger(M.buildSampleLedger(new Date()))
  showToast('已载入 6 个月示例账本', '可体验影青釉池趋势、账户叠卡与预算联动')
}

// ---- 事件绑定 ----

byId('brandBtn').addEventListener('click', () => switchTab(0))
document.querySelectorAll('#uiStyleSwitch [data-ui-style]').forEach(btn => {
  btn.addEventListener('click', () => useUiStyle(btn.dataset.uiStyle, true))
})
byId('uiStyleSwitch')?.addEventListener('keydown', e => {
  const i = UI_STYLES.indexOf(ui.style), n = UI_STYLES.length
  const to = { ArrowRight: (i + 1) % n, ArrowDown: (i + 1) % n, ArrowLeft: (i + n - 1) % n, ArrowUp: (i + n - 1) % n, Home: 0, End: n - 1 }[e.key]
  if (to == null) return
  e.preventDefault()
  useUiStyle(UI_STYLES[to], true)
  byId('uiStyleSwitch').querySelector(`[data-ui-style="${UI_STYLES[to]}"]`)?.focus()
})
document.querySelectorAll('#mainNav [data-tab]').forEach(b => b.addEventListener('click', () => switchTab(Number(b.dataset.tab))))
document.querySelectorAll('[data-goto]').forEach(b => b.addEventListener('click', () => switchTab(Number(b.dataset.goto))))

const setMode = next => {
  if (next === ui.mode) return
  ui.mode = next
  document.querySelectorAll('#modeTray button').forEach(b => b.setAttribute('aria-pressed', String(Number(b.dataset.mode) === next)))
  updatePlate(byId('modeTray'))
  renderBalanceSlab()
}
document.querySelectorAll('#modeTray button').forEach(b => b.addEventListener('click', () => setMode(Number(b.dataset.mode))))
document.querySelectorAll('[data-legend-mode]').forEach(b => b.addEventListener('click', () => setMode(Number(b.dataset.legendMode))))

document.querySelectorAll('#earnTray button').forEach(b => b.addEventListener('click', () => {
  ui.earn = b.dataset.earn === '1'
  ui.highlightCat = -1
  document.querySelectorAll('#earnTray button').forEach(x => x.setAttribute('aria-pressed', String(x === b)))
  updatePlate(byId('earnTray'))
  renderBreakdownSlab()
}))
document.querySelectorAll('#periodTray button').forEach(b => b.addEventListener('click', () => {
  ui.period = Number(b.dataset.period)
  document.querySelectorAll('#periodTray button').forEach(x => x.setAttribute('aria-pressed', String(x === b)))
  updatePlate(byId('periodTray'))
  renderBreakdownSlab()
}))

document.querySelectorAll('[data-goal-add]').forEach(b => b.addEventListener('click', () => {
  const addCents = Math.min(ui.ledger.goal.target - ui.ledger.goal.saved, Number(b.dataset.goalAdd) * 100)
  if (addCents <= 0 || noRoom(1)) return
  ui.ledger.goal.saved += addCents
  const acct = ui.ledger.accounts.find(a => a.inNet) || ui.ledger.accounts[0]
  const oldBal = acct.balance
  acct.balance -= addCents
  animateAcctBalance(acct.id, oldBal, acct.balance)
  const entry = {
    id: nextEntryId(), name: `划入·${ui.ledger.goal.name}`, cat: M.GOAL_CAT, kind: 'move',
    amount: -addCents, date: M.todayIso(), acct: acct.id,
  }
  ui.ledger.entries.unshift(entry)
  ui.newEntryIds.add(entry.id)
  setTimeout(() => ui.newEntryIds.delete(entry.id), 520)
  markDirty()
  refreshAllStats()
  showToast(`已记入存钱计划 ${M.fmtYuanInt(addCents)}`, `从「${acct.name}」划出 · 达成 ${Math.round((ui.ledger.goal.saved / ui.ledger.goal.target) * 100)}%`)
}))

byId('prevMonthBtn').addEventListener('click', () => setMonth(ui.monthIdx - 1))
byId('nextMonthBtn').addEventListener('click', () => setMonth(ui.monthIdx + 1))
byId('monthPickerBtn').addEventListener('click', () => openModal('month'))
byId('searchBtn').addEventListener('click', () => openModal('search'))
byId('importBtn').addEventListener('click', () => openModal('import'))
byId('cfImportBtn').addEventListener('click', () => openModal('import'))
byId('exportBtn').addEventListener('click', () => openModal('export'))
byId('privacyBtn').addEventListener('click', togglePrivacy)
byId('newAcctBtn').addEventListener('click', () => openModal('newAcct'))
byId('acctPageNewBtn').addEventListener('click', () => openModal('newAcct'))
byId('primaryRecordBtn').addEventListener('click', () => openQuickEntry(0))
byId('sampleBtn').addEventListener('click', () => {
  if (untouched()) loadSampleNow()
  else openModal('reset')
})

byId('enCloseBtn').addEventListener('click', closeQuickEntry)
byId('enCycleAcctBtn').addEventListener('click', () => cycleOverviewAcct((ui.activeAcct + 1) % ui.ledger.accounts.length))
amountInput.addEventListener('input', () => {
  ui.entryAmount = Math.max(0, Number(amountInput.value) || 0)
  document.querySelectorAll('#enPresets button').forEach(b => b.classList.toggle('is-on', Number(b.dataset.amt) === ui.entryAmount))
  syncEntryAccountLabel()
})
memoInput.addEventListener('keydown', e => { if (e.key === 'Enter' && !slideTrack.disabled) { e.preventDefault(); commitQuickEntry() } })
amountInput.addEventListener('keydown', e => { if (e.key === 'Enter' && !slideTrack.disabled) { e.preventDefault(); commitQuickEntry() } })

const recInput = byId('recActualInput')
const updateRecPreview = () => {
  const a = ui.ledger.accounts[ui.activeAcct]
  const diff = Math.round((Number(recInput.value) || 0) * 100) - a.balance
  const prev = byId('recDeltaPreview')
  prev.textContent = diff === 0 ? '账实相符（¥0.00）' : `${diff > 0 ? '+' : '−'}${M.fmtCents(Math.abs(diff))}`
  prev.style.color = diff === 0 ? 'var(--soft)' : (diff > 0 ? 'var(--g1)' : 'var(--over)')
}
recInput.addEventListener('input', updateRecPreview)

byId('reconcileBtn').addEventListener('click', () => {
  ui.acctPanel = ui.acctPanel === 'reconcile' ? null : 'reconcile'
  if (ui.acctPanel === 'reconcile') {
    recInput.value = (ui.ledger.accounts[ui.activeAcct].balance / 100).toFixed(2)
    updateRecPreview()
  }
  renderAccountControls()
})
byId('recCancelBtn').addEventListener('click', () => { ui.acctPanel = null; renderAccountControls() })
byId('recConfirmBtn').addEventListener('click', () => {
  const a = ui.ledger.accounts[ui.activeAcct]
  const targetCents = typedCents(recInput, -M.MAX_AMOUNT)
  if (targetCents === null) return
  const diff = targetCents - a.balance
  if (Math.abs(diff) > M.MAX_AMOUNT) { showToast('差额过大，没有校准', '单笔差额不能超过 9,999,999.99 元'); return }
  if (diff !== 0 && noRoom(1)) return
  if (diff === 0) {
    a.lastReconciled = `${M.todayIso()} 已对账`
    ui.acctPanel = null
    markDirty()
    refreshAllStats()
    showToast(`${a.name} 账实相符`, '已更新对账日期')
    return
  }
  const oldBal = a.balance
  a.balance = targetCents
  a.lastReconciled = `${M.todayIso()} 已对账`
  animateAcctBalance(a.id, oldBal, targetCents)
  const entry = {
    id: nextEntryId(), name: `余额校准 · ${a.name}`, cat: '余额校准', kind: 'adj',
    amount: diff, date: M.todayIso(), acct: a.id,
  }
  ui.ledger.entries.unshift(entry)
  ui.newEntryIds.add(entry.id)
  setTimeout(() => ui.newEntryIds.delete(entry.id), 520)
  ui.acctPanel = null
  markDirty()
  refreshAllStats()
  showToast(`${a.name} 余额已校准`, `补记差额 ${diff > 0 ? '+' : '−'}${M.fmtCents(Math.abs(diff))}`)
})

byId('moveBtn').addEventListener('click', () => {
  if (ui.ledger.accounts.length < 2) return
  ui.acctPanel = ui.acctPanel === 'move' ? null : 'move'
  renderAccountControls()
})
byId('moveCancelBtn').addEventListener('click', () => { ui.acctPanel = null; renderAccountControls() })
byId('moveConfirmBtn').addEventListener('click', () => {
  const src = ui.ledger.accounts[ui.activeAcct]
  const dstId = Number(byId('moveTargetSelect').value)
  const dst = ui.ledger.accounts.find(x => x.id === dstId)
  const amtCents = typedCents(byId('moveAmtInput'), 1)
  if (!dst || amtCents === null || noRoom(1)) return
  const oldSrc = src.balance, oldDst = dst.balance
  src.balance -= amtCents
  dst.balance += amtCents
  animateAcctBalance(src.id, oldSrc, src.balance)
  animateAcctBalance(dst.id, oldDst, dst.balance)
  const entry = {
    id: nextEntryId(), name: `划转至 ${dst.name}`, cat: '内部划转', kind: 'move',
    amount: -amtCents, date: M.todayIso(), acct: src.id, peerAcct: dst.id,
  }
  ui.ledger.entries.unshift(entry)
  ui.newEntryIds.add(entry.id)
  setTimeout(() => ui.newEntryIds.delete(entry.id), 520)
  ui.acctPanel = null
  markDirty()
  refreshAllStats()
  showToast(`已记录内部划转 ${M.fmtCents(amtCents)}`, `${src.name} → ${dst.name}（不计入月度支出）`)
})

byId('flipStatsBtn').addEventListener('click', () => { ui.flipped = !ui.flipped; syncAccountCardsUI() })
byId('alertFloorSlider').addEventListener('input', e => {
  ui.ledger.accounts[ui.activeAcct].alertFloor = Number(e.target.value) * 100
  markDirty()
  syncAccountCardsUI()
})

document.querySelectorAll('#ledgerFilterTray button').forEach(b => b.addEventListener('click', () => {
  ui.ledgerFilter = b.dataset.lfilter
  ui.ledgerShown = 200
  document.querySelectorAll('#ledgerFilterTray button').forEach(x => x.setAttribute('aria-pressed', String(x === b)))
  updatePlate(byId('ledgerFilterTray'))
  renderLedgers()
}))
byId('ledgerQuery').addEventListener('input', e => { ui.ledgerQuery = e.target.value; ui.ledgerShown = 200; renderLedgers() })

byId('budgetCapSlider').addEventListener('input', e => {
  ui.ledger.budgetCap = Number(e.target.value) * 100
  markDirty()
  renderBudgetView()
  renderBudgetSlab()
  renderBreakdownSlab()
  renderHeaderAndContext()
  renderBalanceSlab()
})

byId('modalCloseBtn').addEventListener('click', closeModal)
modalBackdrop.addEventListener('click', e => { if (e.target === modalBackdrop) closeModal() })
document.addEventListener('keydown', e => {
  if (e.key === 'Escape') {
    if (subsCtrl?.hasOpenModal()) subsCtrl.closeAnyModal()
    else if (modalBackdrop.classList.contains('is-open')) closeModal()
    else if (ui.entrySeal !== null) closeQuickEntry()
    else if (ui.tab !== 0) switchTab(0)
  }
  if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') { e.preventDefault(); openModal('search') }
})

// ---- Longe 宿主生命周期、主题联动与刷盘 ----

document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'hidden') { if (storeState.dirty && !storeState.problem) saveNow() }
  else refreshOnFocus()
})
addEventListener('pagehide', () => { if (storeState.dirty && !storeState.problem) saveNow() })
addEventListener('focus', refreshOnFocus)
addEventListener('longe:workspace', event => {
  useTheme(event.detail?.preferences?.theme)
  if (event.detail?.preferences?.uiStyle) useUiStyle(event.detail.preferences.uiStyle, false)
  if (event.detail?.ledgerFocus && typeof event.detail.ledgerFocus.openSubscription === 'string') {
    // Opened from Calendar: the subscription is there only after the ledger has been read.
    if (storeState.loaded) subsCtrl?.focusSubscription(event.detail.ledgerFocus.openSubscription)
    else waitingFocus = event.detail.ledgerFocus.openSubscription
  }
})

subsCtrl = createSubscriptionsController({
  M, ui, storeState, byId, escHtml, markDirty, nextEntryId, animateAcctBalance, refreshAllStats, showToast, switchTab, noRoom,
  storeSettled, freshenFromDisk,
})

renderQuickSeals()
mountCardsForTab(false)
renderDeckDots()
refreshAllStats()
requestAnimationFrame(() => {
  ;['uiStyleSwitch', 'mainNav', 'modeTray', 'earnTray', 'periodTray'].forEach(id => updatePlate(byId(id), true))
})

if (typeof Longe !== 'undefined') {
  useTheme(Longe.theme)
  useUiStyle(Longe.uiStyle || document.documentElement.dataset.style || 'qingliu', false)
  if (Longe.checking) {
    renderSavedStatus()
    Longe.ready()
  } else {
    Longe.ready()
    bootFromWorker()
  }
} else {
  useUiStyle(document.documentElement.dataset.style || 'qingliu', false)
  renderSavedStatus()
}
