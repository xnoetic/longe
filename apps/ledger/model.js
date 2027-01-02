// D-143 · 账本核心计算与 CSV 导入导出模型（纯整数分运算，单源派生，零 DOM 依赖）
const LedgerModel = (() => {
  const SPEND_CATS = [
    { id: 'home',   name: '居住房租', glyph: '居', cap: 360000, color: 'var(--q1)' },
    { id: 'food',   name: '餐饮买菜', glyph: '食', cap: 180000, color: 'var(--q2)' },
    { id: 'shop',   name: '日用采买', glyph: '物', cap: 200000, color: 'var(--q3)' },
    { id: 'travel', name: '交通出行', glyph: '行', cap: 100000, color: 'var(--q4)' },
    { id: 'health', name: '订阅医疗', glyph: '医', cap: 160000, color: 'var(--q5)' },
  ]
  const EARN_CATS = [
    { id: 'salary',   name: '工资薪金', glyph: '薪', color: 'var(--q1)' },
    { id: 'consult',  name: '外快报销', glyph: '入', color: 'var(--q4)' },
    { id: 'dividend', name: '理财分红', glyph: '利', color: 'var(--q5)' },
    { id: 'interest', name: '存款利息', glyph: '息', color: 'var(--q2)' },
    { id: 'otherin',  name: '其他收入', glyph: '他', color: 'var(--q3)' },
  ]
  const QUICK_SEALS = [
    { catName: '餐饮买菜', isIncome: false, short: '餐饮', glyph: '食', color: 'var(--q2)', notes: ['午餐', '咖啡', '买菜', '聚餐'], presets: [25, 50, 120, 300], def: 50 },
    { catName: '交通出行', isIncome: false, short: '交通', glyph: '行', color: 'var(--q4)', notes: ['地铁', '打车', '高铁', '加油'], presets: [10, 35, 100, 300], def: 35 },
    { catName: '日用采买', isIncome: false, short: '日用', glyph: '物', color: 'var(--q3)', notes: ['日用', '衣物', '家居', '数码'], presets: [40, 100, 260, 500], def: 100 },
    { catName: '居住房租', isIncome: false, short: '居住', glyph: '居', color: 'var(--q1)', notes: ['水电', '物业', '宽带', '房租'], presets: [100, 300, 800, 3600], def: 300 },
    { catName: '订阅医疗', isIncome: false, short: '订阅', glyph: '医', color: 'var(--q5)', notes: ['订阅', '购药', '书籍', '挂号'], presets: [30, 80, 200, 500], def: 80 },
    { catName: '外快报销', isIncome: true,  short: '入账', glyph: '入', color: 'var(--g1)', notes: ['报销', '兼职', '利息', '薪资'], presets: [200, 500, 1000, 3000], def: 500 },
  ]
  const DEFAULT_CAT_BUDGETS = Object.fromEntries(SPEND_CATS.map(c => [c.name, c.cap]))

  // R-6. One entry holds at most this many cents. The ledger holds at most this many entries.
  const MAX_AMOUNT = 999999999
  const MAX_ENTRIES = 20000
  const MAX_SUBSCRIPTIONS = 200
  // R-10. What Calendar takes in one sync.
  const MAX_MANAGED_REMINDERS = 200, MAX_MANAGED_BYTES = 256 * 1024
  const DEFAULT_USD_RATE_BP = 72500
  // R-7. What a money plan put aside is a `move` with this category and no second account.
  const GOAL_CAT = '存钱划转'

  // D-150 / R-9: Recurring AI & service subscriptions catalog & cycle definitions.
  const SUB_CYCLES = [
    { id: 'monthly',   label: '每月续费', short: '月付', unit: '月' },
    { id: 'quarterly', label: '每季续费（3个月）', short: '季付', unit: '季' },
    { id: 'yearly',    label: '每年续费', short: '年付', unit: '年' },
    { id: 'weekly',    label: '每周续费', short: '周付', unit: '周' },
  ]
  const SUB_OFFSET_OPTIONS = [
    { days: 7, label: '提前 7 天预警' },
    { days: 3, label: '提前 3 天预警' },
    { days: 1, label: '提前 1 天预警' },
    { days: 0, label: '扣款当日提醒' },
  ]
  const SUB_TIME_OPTIONS = ['09:00', '09:30', '10:00', '14:00', '20:00']
  const AI_SUB_PRESETS = [
    { name: 'Gemini AI Pro',  glyph: 'G',  currency: 'USD', priceCents: 1999,  cycle: 'monthly', plan: 'Google AI 订阅',     offsets: [3, 0] },
    { name: 'Claude Pro',     glyph: 'C',  currency: 'USD', priceCents: 2000,  cycle: 'monthly', plan: 'Anthropic 个人版',   offsets: [3, 0] },
    { name: 'Claude Max 5x',  glyph: 'C',  currency: 'USD', priceCents: 10000, cycle: 'monthly', plan: '高额度深度编码',     offsets: [3, 0] },
    { name: 'ChatGPT Plus',   glyph: 'O',  currency: 'USD', priceCents: 2000,  cycle: 'monthly', plan: 'OpenAI 个人订阅',    offsets: [3, 0] },
    { name: 'Cursor Pro',     glyph: 'Cu', currency: 'USD', priceCents: 2000,  cycle: 'monthly', plan: 'AI 编辑器月付套餐',  offsets: [3, 0] },
    { name: 'GitHub Copilot', glyph: 'Gh', currency: 'USD', priceCents: 1000,  cycle: 'monthly', plan: '代码补全',           offsets: [3] },
    { name: 'Midjourney',     glyph: 'M',  currency: 'USD', priceCents: 3000,  cycle: 'monthly', plan: 'Standard 图像生成',  offsets: [3, 0] },
    { name: 'Perplexity Pro', glyph: 'P',  currency: 'USD', priceCents: 20000, cycle: 'yearly',  plan: '年付研究检索',       offsets: [7, 1, 0] },
  ]

  /** R-6: what the worker accepts as a name. One control character left in would refuse every later save. */
  function cleanText(raw, max) {
    return [...String(raw == null ? '' : raw).replace(/[\u0000-\u001f\u007f-\u009f]+/g, ' ').trim()].slice(0, max).join('').trim()
  }

  /** A day that exists, as YYYY-MM-DD, or '' (2027-02-31 is refused by the worker, so it must not get in). */
  function realDate(y, m, d) {
    if (!(y >= 1 && m >= 1 && m <= 12 && d >= 1)) return ''
    const at = new Date(Date.UTC(2000, 0, 1))
    at.setUTCFullYear(y, m - 1, d)
    return at.getUTCMonth() === m - 1 && at.getUTCDate() === d ? `${String(y).padStart(4, '0')}-${pad2(m)}-${pad2(d)}` : ''
  }

  const clamp = (x, a = 0, b = 1) => Math.max(a, Math.min(b, x))
  const pad2 = n => String(n).padStart(2, '0')
  const todayIso = (now = new Date()) => `${now.getFullYear()}-${pad2(now.getMonth() + 1)}-${pad2(now.getDate())}`
  const yearMonthOf = (dateStr) => (typeof dateStr === 'string' && dateStr.length >= 7) ? dateStr.slice(0, 7) : todayIso().slice(0, 7)

  function shiftMonth(ym, delta) {
    const [y, m] = ym.split('-').map(Number)
    const d = new Date(y, m - 1 + delta, 1)
    return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}`
  }

  function recentSixMonths(anchorYm) {
    const out = []
    for (let i = -5; i <= 0; i++) out.push(shiftMonth(anchorYm, i))
    return out
  }

  function shortMonthLabel(ym) {
    const m = Number(ym.split('-')[1])
    return `${m}月`
  }

  function fullMonthLabel(ym) {
    const [y, m] = ym.split('-').map(Number)
    return `${y} 年 ${m} 月`
  }

  function daysInMonth(ym) {
    const [y, m] = ym.split('-').map(Number)
    return new Date(y, m, 0).getDate()
  }

  function daysInYearMonth(y, m) {
    return new Date(Date.UTC(y, m, 0)).getUTCDate()
  }

  function parseIsoUtc(iso) {
    const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(iso || ''))
    if (!m) return null
    const y = Number(m[1]), mo = Number(m[2]), d = Number(m[3])
    const dt = new Date(Date.UTC(y, mo - 1, d))
    return dt.getUTCFullYear() === y && dt.getUTCMonth() === mo - 1 && dt.getUTCDate() === d ? dt : null
  }

  function formatIsoUtc(dt) {
    return `${String(dt.getUTCFullYear()).padStart(4, '0')}-${pad2(dt.getUTCMonth() + 1)}-${pad2(dt.getUTCDate())}`
  }

  function addDaysIso(iso, delta) {
    const dt = parseIsoUtc(iso)
    if (!dt) return ''
    dt.setUTCDate(dt.getUTCDate() + Math.trunc(delta))
    return formatIsoUtc(dt)
  }

  function diffDaysIso(fromIso, toIso) {
    const a = parseIsoUtc(fromIso), b = parseIsoUtc(toIso)
    if (!a || !b) return 0
    return Math.round((b.getTime() - a.getTime()) / 86400000)
  }

  function shortDateLabel(iso, refIso = todayIso()) {
    const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(iso || ''))
    if (!m) return String(iso || '')
    const refYear = String(refIso || '').slice(0, 4)
    return m[1] === refYear ? `${Number(m[2])}月${Number(m[3])}日` : `${Number(m[1])}年${Number(m[2])}月${Number(m[3])}日`
  }

  function subCycleMeta(cycle) {
    return SUB_CYCLES.find(c => c.id === cycle) || SUB_CYCLES[0]
  }

  function fmtOriginCents(priceCents, currency) {
    const abs = Math.abs(Math.round(Number(priceCents) || 0))
    const whole = abs % 100 === 0
    const num = (abs / 100).toLocaleString('en-US', { minimumFractionDigits: whole ? 0 : 2, maximumFractionDigits: 2 })
    return (currency === 'USD' ? '$' : '¥') + num
  }

  /** D-150 / R-9: Offline integer-cent CNY conversion using basis-point exchange rate (rateBp = 72500 => 7.25). */
  function subscriptionCnyCents(sub) {
    const pc = Math.max(0, Math.round(Number(sub?.priceCents) || 0))
    if (sub?.currency !== 'USD') return pc
    const bp = Math.max(100, Math.round(Number(sub?.rateBp) || DEFAULT_USD_RATE_BP))
    return Math.round((pc * bp) / 10000)
  }

  function monthlyEquivalentCents(sub) {
    const c = subscriptionCnyCents(sub)
    if (sub?.cycle === 'yearly') return Math.round(c / 12)
    if (sub?.cycle === 'quarterly') return Math.round(c / 3)
    if (sub?.cycle === 'weekly') return Math.round((c * 52) / 12)
    return c
  }

  /** D-150 / R-9: Whether `targetIso` is a billing date for `sub` (month-end 29..31 clamps to short-month end). */
  function isBillingDate(sub, targetIso) {
    const anchor = parseIsoUtc(sub?.anchorDate), target = parseIsoUtc(targetIso)
    if (!anchor || !target || target < anchor) return false
    if (target.getTime() === anchor.getTime()) return true
    const ay = anchor.getUTCFullYear(), am = anchor.getUTCMonth() + 1, ad = anchor.getUTCDate()
    const ty = target.getUTCFullYear(), tm = target.getUTCMonth() + 1, td = target.getUTCDate()
    if (sub.cycle === 'weekly') {
      const diff = Math.round((target.getTime() - anchor.getTime()) / 86400000)
      return diff >= 0 && diff % 7 === 0
    }
    if (sub.cycle === 'monthly' || sub.cycle === 'quarterly') {
      const step = sub.cycle === 'quarterly' ? 3 : 1
      const mdiff = (ty - ay) * 12 + (tm - am)
      if (mdiff < 0 || mdiff % step !== 0) return false
      return td === Math.min(ad, daysInYearMonth(ty, tm))
    }
    if (sub.cycle === 'yearly') {
      return tm === am && ty >= ay && td === Math.min(ad, daysInYearMonth(ty, tm))
    }
    return false
  }

  function nextBillingDate(sub, fromIso = todayIso()) {
    const anchor = parseIsoUtc(sub?.anchorDate), from = parseIsoUtc(fromIso)
    if (!anchor || !from) return String(sub?.anchorDate || fromIso)
    if (anchor >= from) return formatIsoUtc(anchor)
    if (sub.cycle === 'weekly') {
      const diff = Math.round((from.getTime() - anchor.getTime()) / 86400000)
      const rem = diff % 7
      return addDaysIso(fromIso, rem === 0 ? 0 : 7 - rem)
    }
    const ay = anchor.getUTCFullYear(), am = anchor.getUTCMonth() + 1, ad = anchor.getUTCDate()
    const fy = from.getUTCFullYear(), fm = from.getUTCMonth() + 1
    const step = sub.cycle === 'yearly' ? 12 : sub.cycle === 'quarterly' ? 3 : 1
    let mdiff = Math.max(0, (fy - ay) * 12 + (fm - am))
    let k = Math.floor(mdiff / step) * step
    for (let i = 0; i < 64; i++) {
      const totalM = ay * 12 + (am - 1) + k
      const y = Math.floor(totalM / 12)
      const m = (totalM % 12) + 1
      const cand = `${String(y).padStart(4, '0')}-${pad2(m)}-${pad2(Math.min(ad, daysInYearMonth(y, m)))}`
      if (cand >= fromIso) return cand
      k += step
    }
    return formatIsoUtc(anchor)
  }

  /** R-9. A trial lasts until its first charge. Afterwards the same series is an ordinary renewal. */
  function inTrial(sub, today = todayIso()) {
    return sub?.isTrial === true && String(sub.anchorDate) >= today
  }

  function normalizeSubscription(raw, accounts, idx = 0) {
    if (!raw || typeof raw !== 'object') return null
    const id = cleanText(raw.id, 64) || `sub_${idx + 1}`
    const name = cleanText(raw.name, 60)
    if (!name) return null
    const plan = cleanText(raw.plan, 80)
    const currency = raw.currency === 'USD' ? 'USD' : 'CNY'
    const priceCents = Math.min(MAX_AMOUNT, Math.max(1, Math.round(Number(raw.priceCents) || 0)))
    const rateBp = Math.min(10000000, Math.max(100, Math.round(Number(raw.rateBp) || DEFAULT_USD_RATE_BP)))
    const cycle = ['weekly', 'monthly', 'quarterly', 'yearly'].includes(raw.cycle) ? raw.cycle : 'monthly'
    const anchorDate = parseIsoUtc(raw.anchorDate) ? String(raw.anchorDate) : todayIso()
    const fallbackAcct = accounts[0]?.id || 1
    const rawAcct = Number(raw.accountId)
    const accountId = Number.isInteger(rawAcct) && accounts.some(a => a.id === rawAcct) ? rawAcct : fallbackAcct
    const status = raw.status === 'cancelled' ? 'cancelled' : 'active'
    const remindOffsets = Array.isArray(raw.remindOffsets)
      ? [...new Set(raw.remindOffsets.map(n => Math.round(Number(n))).filter(n => Number.isInteger(n) && n >= 0 && n <= 30))].sort((a, b) => b - a).slice(0, 4)
      : [3, 0]
    const rt = typeof raw.remindTime === 'string' && /^(?:[01]\d|2[0-3]):[0-5]\d$/.test(raw.remindTime.trim()) ? raw.remindTime.trim() : '09:30'
    const item = {
      id,
      name,
      plan,
      currency,
      priceCents,
      rateBp,
      cycle,
      anchorDate,
      accountId,
      isTrial: raw.isTrial === true,
      syncToCalendar: raw.syncToCalendar !== false,
      remindOffsets,
      remindTime: rt,
      status,
    }
    if (parseIsoUtc(raw.cancelledAt)) item.cancelledAt = String(raw.cancelledAt)
    if (parseIsoUtc(raw.serviceEndMemo)) item.serviceEndMemo = String(raw.serviceEndMemo)
    if (parseIsoUtc(raw.lastBookedCycle)) item.lastBookedCycle = String(raw.lastBookedCycle)
    return item
  }

  function computeSubscriptionSummary(ledger, fromIso = todayIso()) {
    const subs = Array.isArray(ledger?.subscriptions) ? ledger.subscriptions : []
    const active = subs.filter(s => s.status === 'active')
    const cancelled = subs.filter(s => s.status === 'cancelled')
    let monthlyCents = 0, soonCents = 0, reminderSeriesCount = 0
    const upcoming = []
    for (const s of active) {
      monthlyCents += monthlyEquivalentCents(s)
      if (s.syncToCalendar) reminderSeriesCount += (s.remindOffsets?.length || 0)
      const nextDate = nextBillingDate(s, fromIso)
      const daysUntil = diffDaysIso(fromIso, nextDate)
      const cnyCents = subscriptionCnyCents(s)
      if (daysUntil >= 0 && daysUntil <= 7) soonCents += cnyCents
      upcoming.push({ sub: s, nextDate, daysUntil, cnyCents })
    }
    upcoming.sort((a, b) => a.daysUntil - b.daysUntil || a.sub.name.localeCompare(b.sub.name, 'zh-CN'))
    return {
      activeCount: active.length,
      cancelledCount: cancelled.length,
      reminderSeriesCount,
      monthlyCents,
      yearlyCents: monthlyCents * 12,
      soonCents,
      upcoming,
    }
  }

  /** D-150 / R-10: Deterministically project all Ledger subscriptions into Calendar `syncManagedReminders` items. */
  function buildCalendarManagedItems(ledger, today = todayIso()) {
    const subs = Array.isArray(ledger?.subscriptions) ? ledger.subscriptions : []
    const acctMap = new Map((ledger?.accounts || []).map(a => [a.id, a.name]))
    const out = []
    for (const s of subs) {
      const acctName = acctMap.get(s.accountId) || '默认账户'
      const cm = subCycleMeta(s.cycle)
      const cnyText = fmtCents(subscriptionCnyCents(s))
      const origText = fmtOriginCents(s.priceCents, s.currency)
      const priceDesc = s.currency === 'USD' ? `${origText}（约 ${cnyText}）` : cnyText

      if (s.status === 'active' && s.syncToCalendar) {
        const offsets = [...new Set((s.remindOffsets || []).filter(n => Number.isInteger(n) && n >= 0 && n <= 30))].sort((a, b) => b - a)
        for (const off of offsets) {
          const isWarn = off > 0
          const title = cleanText(
            isWarn
              ? `[续费预警] ${s.name} ${off}天后将${inTrial(s, today) ? '试用结束扣款' : '自动续费'}`
              : `[今日续费] ${s.name} · ${origText}/${cm.unit}`,
            160
          )
          const notes = isWarn
            ? `账本订阅 · ${cm.label} · 预计扣款 ${priceDesc}（${acctName}）。如不再使用请提前退订并在账本取消。`
            : `账本订阅 · ${cm.label} · 账单金额 ${priceDesc}（${acctName}）。${s.plan ? '备注：' + s.plan : ''}`.trim()
          out.push({
            externalId: `${s.id}:d${off}`,
            title,
            date: s.anchorDate,
            time: s.remindTime || '09:30',
            notes,
            recurrence: s.cycle,
            advanceDays: off,
            source: 'ledger',
            sourceLabel: '来自账本',
            managedTarget: s.id,
          })
        }
      } else if (s.status === 'cancelled' && s.serviceEndMemo && parseIsoUtc(s.serviceEndMemo)) {
        out.push({
          externalId: `${s.id}:end`,
          title: cleanText(`[服务到期] ${s.name} 当期权益今日到期`, 160),
          date: s.serviceEndMemo,
          time: '10:00',
          notes: `该订阅已在账本取消，不会再续费扣款；此条为一次性到期备忘（原账户：${acctName}）。`,
          recurrence: 'none',
          advanceDays: 0,
          source: 'ledger',
          sourceLabel: '来自账本',
          managedTarget: s.id,
        })
      }
    }
    return out
  }

  /** R-10. Why this list cannot be synced whole, or ''. A shortened list would drop reminders without a word. */
  function managedItemsProblem(items) {
    if (items.length > MAX_MANAGED_REMINDERS) return `续费提醒共 ${items.length} 条，超过日历 ${MAX_MANAGED_REMINDERS} 条的上限，请减少提醒节点。`
    if (new TextEncoder().encode(JSON.stringify({ items })).length > MAX_MANAGED_BYTES) return '续费提醒的文字总量超过日历的上限，请减少提醒节点或缩短备注。'
    return ''
  }

  function fmtCents(cents, whole = false) {
    const sign = cents < 0 ? '−' : ''
    const yuan = Math.abs(cents) / 100
    return sign + '¥' + yuan.toLocaleString('zh-CN', { minimumFractionDigits: whole ? 0 : 2, maximumFractionDigits: whole ? 0 : 2 })
  }

  function fmtYuanInt(cents) {
    return fmtCents(cents, true)
  }

  function catVisual(cat, kind) {
    const sp = SPEND_CATS.find(c => c.name === cat)
    if (sp) return { glyph: sp.glyph, color: sp.color }
    const ea = EARN_CATS.find(c => c.name === cat)
    if (ea) return { glyph: ea.glyph, color: ea.color }
    if (kind === 'move') return { glyph: '转', color: 'var(--q4)' }
    if (kind === 'adj') return { glyph: '校', color: 'var(--q6)' }
    if (kind === 'inc') return { glyph: '入', color: 'var(--g1)' }
    return { glyph: (cat && [...cat][0]) || '记', color: 'var(--q6)' }
  }

  /** R-5: Clean empty initial ledger with 1 zero-balance starter account. */
  function emptyLedger() {
    return {
      accounts: [
        { id: 1, glaze: 0, name: '日常储蓄', type: '活期 · 默认账户', balance: 0, alertFloor: 0, inNet: true, inBudget: true, lastReconciled: '尚未对账' },
      ],
      entries: [],
      budgetCap: 1000000,
      catBudgets: { ...DEFAULT_CAT_BUDGETS },
      goal: { name: '年度旅行基金', saved: 0, target: 1200000 },
      subscriptions: [],
    }
  }

  /** R-5: Optional synthetic 6-month sample anchored to `anchorDate` (only loaded when user clicks). */
  function buildSampleLedger(anchorDate = new Date()) {
    const curYm = todayIso(anchorDate).slice(0, 7)
    const months = recentSixMonths(curYm)
    const dayOf = (ym, d) => `${ym}-${pad2(Math.min(d, daysInMonth(ym)))}`
    let idSeq = 1000
    const entries = []
    const add = (ym, day, name, cat, kind, amount, acct, peerAcct) => {
      const e = { id: ++idSeq, name, cat, kind, amount, date: dayOf(ym, day), acct }
      if (peerAcct) e.peerAcct = peerAcct
      entries.push(e)
    }

    // 5 prior months with realistic rhythm including month[1] over budget (¥10,850 > ¥10,000) and month[4] over budget (¥10,420)
    const hist = [
      { inc: [[1420000, '工资薪金', '月度薪资'], [120000, '理财分红', '货基分红']],
        exp: [[360000, '居住房租', '月度房租'], [224000, '餐饮买菜', '日常餐饮采买'], [152000, '日用采买', '家居日用'], [96000, '交通出行', '通勤与出行'], [60000, '订阅医疗', '软件与体检']] },
      { inc: [[1420000, '工资薪金', '月度薪资'], [200000, '外快报销', '项目顾问费']],
        exp: [[360000, '居住房租', '月度房租'], [265000, '餐饮买菜', '夏日聚餐买菜'], [240000, '日用采买', '换季购置'], [138000, '交通出行', '暑期高铁机票'], [82000, '订阅医疗', '牙科与订阅']] },
      { inc: [[1420000, '工资薪金', '月度薪资'], [90000, '存款利息', '定期利息']],
        exp: [[360000, '居住房租', '月度房租'], [198000, '餐饮买菜', '餐饮买菜'], [132000, '日用采买', '秋装日用'], [84000, '交通出行', '城市交通'], [72000, '订阅医疗', '云服务与购书']] },
      { inc: [[1420000, '工资薪金', '月度薪资'], [210000, '外快报销', '差旅报销'], [120000, '理财分红', '季度分红']],
        exp: [[360000, '居住房租', '月度房租'], [238000, '餐饮买菜', '假日餐饮'], [172000, '日用采买', '数码配件'], [126000, '交通出行', '长假出行'], [72000, '订阅医疗', '医疗与订阅']] },
      { inc: [[1420000, '工资薪金', '月度薪资'], [132000, '理财分红', '货基分红'], [128000, '存款利息', '购汇返现与利息']],
        exp: [[360000, '居住房租', '月度房租'], [246000, '餐饮买菜', '生鲜买菜'], [268000, '日用采买', '大促囤货'], [94000, '交通出行', '高铁通勤'], [74000, '订阅医疗', '青松医疗']] },
    ]
    hist.forEach((m, idx) => {
      const ym = months[idx]
      m.inc.forEach(([amt, cat, name], k) => add(ym, 10 + k * 6, name, cat, 'inc', amt, k === 2 ? 2 : 1))
      m.exp.forEach(([amt, cat, name], k) => add(ym, 3 + k * 5, name, cat, 'exp', -amt, k === 3 ? 2 : 1))
    })

    // Current month (months[5]) detailed itemized entries matching ¥18,600 income / ¥7,840 expense
    const cm = months[5]
    add(cm, 1, '澄境物业房租', '居住房租', 'exp', -360000, 1)
    add(cm, 5, '月度薪资入账', '工资薪金', 'inc', 1420000, 1)
    add(cm, 6, '日常买菜与午餐', '餐饮买菜', 'exp', -189360, 1)
    add(cm, 8, '家居与日用采买', '日用采买', 'exp', -106000, 1)
    add(cm, 9, '季度理财分红', '理财分红', 'inc', 128000, 1)
    add(cm, 11, '存款利息结息', '存款利息', 'inc', 62000, 1)
    add(cm, 10, '划转至 稳健储蓄', '内部划转', 'move', -300000, 1, 3)
    add(cm, 12, '其他退税收入', '其他收入', 'inc', 40000, 1)
    add(cm, 14, '稿费与外快', '外快报销', 'inc', 90000, 1)
    add(cm, 15, '城市通勤卡', '交通出行', 'exp', -6700, 1)
    add(cm, 16, '会员与健康体检', '订阅医疗', 'exp', -43200, 1)
    add(cm, 18, '京沪高铁往返', '交通出行', 'exp', -55300, 2)
    add(cm, 19, '山野市集买菜', '餐饮买菜', 'exp', -18640, 1)
    add(cm, 20, '稿费尾款入账', '外快报销', 'inc', 120000, 1)
    add(cm, 21, '云溪书店购书', '订阅医疗', 'exp', -4800, 1)

    entries.sort((a, b) => b.date.localeCompare(a.date) || b.id - a.id)
    return {
      accounts: [
        { id: 1, glaze: 0, name: '日常账户', type: '活期 · 零钱/常用卡', balance: 1486240, alertFloor: 300000, inNet: true, inBudget: true, lastReconciled: `${months[5].slice(5)}月1日已对账` },
        { id: 2, glaze: 1, name: '旅行专项', type: '出行与外币记账户', balance: 621590,  alertFloor: 200000, inNet: true, inBudget: true, lastReconciled: `${months[4].slice(5)}月28日已对账` },
        { id: 3, glaze: 2, name: '稳健储蓄', type: '定期与货基记账户', balance: 8430000, alertFloor: 2000000, inNet: true, inBudget: false, lastReconciled: `${months[4].slice(5)}月25日已对账` },
      ],
      entries,
      budgetCap: 1000000,
      catBudgets: { ...DEFAULT_CAT_BUDGETS },
      goal: { name: '五月京都之行', saved: 780000, target: 1200000 },
      subscriptions: [
        {
          id: 'sub_sample_claude', name: 'Claude Max 5x', plan: 'Anthropic 主力编程',
          currency: 'USD', priceCents: 10000, rateBp: DEFAULT_USD_RATE_BP,
          cycle: 'monthly', anchorDate: addDaysIso(todayIso(anchorDate), 3), accountId: 1,
          isTrial: false, syncToCalendar: true, remindOffsets: [3, 0], remindTime: '09:30', status: 'active',
        },
        {
          id: 'sub_sample_cursor', name: 'Cursor Pro', plan: 'AI 编辑器月付',
          currency: 'USD', priceCents: 2000, rateBp: DEFAULT_USD_RATE_BP,
          cycle: 'monthly', anchorDate: addDaysIso(todayIso(anchorDate), 13), accountId: 1,
          isTrial: false, syncToCalendar: true, remindOffsets: [3, 0], remindTime: '09:30', status: 'active',
        },
        {
          id: 'sub_sample_pplx', name: 'Perplexity Pro', plan: '年付研究检索',
          currency: 'USD', priceCents: 20000, rateBp: DEFAULT_USD_RATE_BP,
          cycle: 'yearly', anchorDate: dayOf(shiftMonth(curYm, 2), 10), accountId: 2,
          isTrial: false, syncToCalendar: true, remindOffsets: [7, 1, 0], remindTime: '09:00', status: 'active',
        },
      ],
    }
  }

  /** Normalizes loaded ledger data cleanly without dropping valid entries. */
  function normalizeLedger(raw) {
    const base = emptyLedger()
    if (!raw || typeof raw !== 'object') return base
    const accounts = Array.isArray(raw.accounts) && raw.accounts.length
      ? raw.accounts.map((a, idx) => ({
          id: Number.isInteger(a.id) && a.id > 0 ? a.id : idx + 1,
          glaze: Number.isInteger(a.glaze) ? ((a.glaze % 3) + 3) % 3 : idx % 3,
          name: cleanText(a.name, 60) || `账户 ${idx + 1}`,
          type: cleanText(a.type, 60) || '本地记账户',
          balance: Math.round(Number(a.balance) || 0),
          alertFloor: Math.max(0, Math.round(Number(a.alertFloor) || 0)),
          inNet: a.inNet !== false,
          inBudget: a.inBudget !== false,
          lastReconciled: String(a.lastReconciled || '尚未对账'),
        }))
      : base.accounts
    const entries = Array.isArray(raw.entries)
      ? raw.entries.map((e, idx) => {
          const item = {
            id: Number.isFinite(Number(e.id)) ? Number(e.id) : idx + 1,
            name: cleanText(e.name, 60) || '未命名',
            cat: cleanText(e.cat, 40) || '日用采买',
            kind: ['exp', 'inc', 'move', 'adj'].includes(e.kind) ? e.kind : (Number(e.amount) >= 0 ? 'inc' : 'exp'),
            amount: Math.round(Number(e.amount) || 0),
            date: /^\d{4}-\d{2}-\d{2}$/.test(String(e.date || '')) ? String(e.date) : todayIso(),
            acct: Number.isInteger(e.acct) && e.acct > 0 ? e.acct : accounts[0].id,
          }
          if (Number.isInteger(e.peerAcct) && e.peerAcct > 0) item.peerAcct = e.peerAcct
          if (typeof e.note === 'string' && e.note.trim()) item.note = e.note.trim().slice(0, 120)
          return item
        })
      : []
    const budgetCap = Number.isFinite(Number(raw.budgetCap)) && Number(raw.budgetCap) >= 0
      ? Math.round(Number(raw.budgetCap)) : base.budgetCap
    const catBudgets = { ...DEFAULT_CAT_BUDGETS }
    if (raw.catBudgets && typeof raw.catBudgets === 'object') {
      for (const [k, v] of Object.entries(raw.catBudgets)) {
        if (Number.isFinite(Number(v)) && Number(v) >= 0) catBudgets[k] = Math.round(Number(v))
      }
    }
    const goalRaw = raw.goal && typeof raw.goal === 'object' ? raw.goal : base.goal
    const goal = {
      name: String(goalRaw.name || base.goal.name).slice(0, 40),
      saved: Math.max(0, Math.round(Number(goalRaw.saved) || 0)),
      target: Math.max(10000, Math.round(Number(goalRaw.target) || base.goal.target)),
    }
    const subscriptions = []
    if (Array.isArray(raw.subscriptions)) {
      const seen = new Set()
      for (let i = 0; i < raw.subscriptions.length && subscriptions.length < MAX_SUBSCRIPTIONS; i++) {
        const sub = normalizeSubscription(raw.subscriptions[i], accounts, i)
        if (sub && !seen.has(sub.id)) { seen.add(sub.id); subscriptions.push(sub) }
      }
    }
    return { accounts, entries, budgetCap, catBudgets, goal, subscriptions }
  }

  /** R-1: Single-source 6-month cashflow aggregation (cents). T-5: internal transfers, balance adjustments and accounts kept out of the budget count on neither side. */
  function computeMonthlySeries(ledger, months) {
    const acctMap = new Map(ledger.accounts.map(a => [a.id, a]))
    const buckets = new Map(months.map(ym => [ym, { ym, inc: 0, exp: 0, net: 0 }]))
    for (const e of ledger.entries) {
      if (e.kind === 'move' || e.kind === 'adj') continue
      const ym = yearMonthOf(e.date)
      const b = buckets.get(ym)
      if (!b) continue
      const acct = acctMap.get(e.acct)
      if (acct && !acct.inBudget) continue
      if (e.kind === 'inc' && e.amount > 0) b.inc += e.amount
      else if (e.kind === 'exp' && e.amount < 0) b.exp += -e.amount
    }
    return months.map(ym => {
      const b = buckets.get(ym)
      b.net = b.inc - b.exp
      return b
    })
  }

  /** R-1: Single-source category breakdown (cents) for day/week/month/6-month period. */
  function computeCategoryBreakdown(ledger, months, selectedIdx, earn, period) {
    const acctMap = new Map(ledger.accounts.map(a => [a.id, a]))
    const baseList = earn ? EARN_CATS : SPEND_CATS
    const sums = new Map(baseList.map(c => [c.name, 0]))
    const targetMonths = period === 3 ? new Set(months) : new Set([months[selectedIdx]])
    const div = period === 0 ? daysInMonth(months[selectedIdx]) : (period === 1 ? daysInMonth(months[selectedIdx]) / 7 : 1)

    for (const e of ledger.entries) {
      if (e.kind === 'move' || e.kind === 'adj') continue
      if (!targetMonths.has(yearMonthOf(e.date))) continue
      const acct = acctMap.get(e.acct)
      if (acct && !acct.inBudget) continue
      if (earn) {
        if (e.kind !== 'inc' || e.amount <= 0) continue
        const key = sums.has(e.cat) ? e.cat : '其他收入'
        sums.set(key, sums.get(key) + e.amount)
      } else {
        if (e.kind !== 'exp' || e.amount >= 0) continue
        const key = sums.has(e.cat) ? e.cat : '日用采买'
        sums.set(key, sums.get(key) + (-e.amount))
      }
    }

    const items = baseList.map(c => ({
      ...c,
      val: Math.round((sums.get(c.name) || 0) / div),
    }))
    const total = items.reduce((s, x) => s + x.val, 0)
    return { items, total }
  }

  /** T-6: money put aside for the plan left an account but is still the owner's, so the total does not drop. */
  function computeNetWorthCents(ledger) {
    return (ledger.goal?.saved || 0) + ledger.accounts.filter(a => a.inNet).reduce((s, a) => s + a.balance, 0)
  }

  function computeAccountMonthStats(ledger, acctId, ym) {
    let count = 0, inflow = 0, outflow = 0
    for (const e of ledger.entries) {
      if (yearMonthOf(e.date) !== ym) continue
      if (e.acct === acctId) {
        count++
        if (e.amount > 0) inflow += e.amount
        else if (e.amount < 0) outflow += -e.amount
      } else if (e.kind === 'move' && e.peerAcct === acctId && e.amount < 0) {
        count++
        inflow += -e.amount
      }
    }
    return { count, inflow, outflow, net: inflow - outflow }
  }

  /** D-143: Glaze Vessel (影青釉池) gauge model for all 3 modes (0=净结余, 1=支出, 2=收入). */
  function computeGaugeModel(series, monthIdx, mode, budgetCapCents) {
    const cur = series[monthIdx] || { ym: '', inc: 0, exp: 0, net: 0 }
    const cap = Math.max(100, budgetCapCents)
    const labels = series.map(s => shortMonthLabel(s.ym))

    if (mode === 0) {
      const hasAny = series.some(s => s.inc > 0 || s.exp > 0)
      const rates = series.map(s => (s.inc > 0 ? (s.inc - s.exp) / s.inc : (s.exp > 0 ? -1 : 0)))
      const curRate = rates[monthIdx]
      const mapVal = r => clamp(r / 0.85, 0.04, 0.94)
      let status
      if (!hasAny && cur.inc === 0 && cur.exp === 0) status = ['暂无记录', '', 0]
      else if (curRate >= 0.40) status = ['财务充裕', 'good', 0]
      else if (curRate >= 0.20) status = ['收支平稳', 'good', 0]
      else if (curRate >= 0) status = ['结余偏紧', 'warn', 2]
      else status = ['当月透支', 'bad', 2]
      return {
        metricName: '储蓄率',
        metricVal: `${(curRate * 100).toFixed(1)}%`,
        metricTone: !hasAny ? '' : (curRate < 0.20 ? 'is-over' : 'is-good'),
        statusText: status[0], statusCls: status[1], tone: status[2],
        level: mapVal(curRate), refVal: mapVal(0.30), refLabel: '健康线 30%', refWarn: hasAny && curRate < 0.30,
        pts: rates.map(mapVal),
        fmtPoint: i => `${labels[i]}储蓄率 ${(rates[i] * 100).toFixed(1)}%（净结余 ${fmtYuanInt(series[i].net)}）`,
      }
    }
    if (mode === 1) {
      const ratios = series.map(s => s.exp / cap)
      const curRatio = ratios[monthIdx]
      const maxScale = Math.max(1.22, ...ratios.map(r => r * 1.08))
      const mapVal = r => clamp(r / maxScale, 0.05, 0.96)
      const over = cur.exp - cap
      const status = over > 0
        ? [`超预算 ${fmtYuanInt(over)}`, 'bad', 2]
        : curRatio > 0.85 ? ['接近上限', 'warn', 2]
        : cur.exp === 0 ? ['尚无支出', 'good', 0] : ['控支良好', 'good', 1]
      return {
        metricName: '预算占用',
        metricVal: `${(curRatio * 100).toFixed(1)}%`,
        metricTone: over > 0 || curRatio > 0.85 ? 'is-over' : '',
        statusText: status[0], statusCls: status[1], tone: status[2],
        level: mapVal(curRatio), refVal: mapVal(1.0), refLabel: `预算线 ${fmtYuanInt(cap)}`, refWarn: over > 0,
        pts: ratios.map(mapVal),
        fmtPoint: i => `${labels[i]}支出 ${fmtYuanInt(series[i].exp)}（占预算 ${Math.round(ratios[i] * 100)}%）`,
      }
    }
    const incs = series.map(s => s.inc)
    const avg = incs.reduce((a, b) => a + b, 0) / Math.max(1, incs.length)
    const hi = Math.max(100, ...incs) * 1.15
    const mapVal = v => clamp(v / hi, 0.08, 0.94)
    const diffPct = avg > 0 ? ((cur.inc - avg) / avg) * 100 : 0
    return {
      metricName: '较半年均值',
      metricVal: `${diffPct >= 0 ? '+' : ''}${diffPct.toFixed(1)}%`,
      metricTone: avg === 0 ? '' : (diffPct >= 0 ? 'is-good' : 'is-over'),
      statusText: avg === 0 ? '暂无收入' : (diffPct >= 5 ? '高于常态' : diffPct >= -5 ? '收入平稳' : '低于常态'),
      statusCls: avg === 0 ? '' : (diffPct >= -5 ? 'good' : 'warn'),
      tone: avg > 0 && diffPct < -5 ? 2 : 0,
      level: mapVal(cur.inc), refVal: mapVal(avg), refLabel: `半年均值 ${fmtYuanInt(Math.round(avg))}`, refWarn: false,
      pts: incs.map(mapVal),
      fmtPoint: i => {
        const pct = avg > 0 ? (((incs[i] - avg) / avg) * 100).toFixed(1) : '0.0'
        return `${labels[i]}收入 ${fmtYuanInt(incs[i])}（${Number(pct) >= 0 ? '+' : ''}${pct}%）`
      },
    }
  }

  // Other programs name categories their own way. Without this 餐饮美食 would be drawn as 日用采买 (R-1, R-7).
  const KNOWN_CATS = {
    exp: [[/餐|饮食|美食|买菜|外卖|food/i, '餐饮买菜'], [/房租|住房|居住|物业|水电|燃气/, '居住房租'], [/交通|出行|打车|地铁|加油|travel/i, '交通出行'],
      [/医|药|健康|订阅|会员|书/, '订阅医疗']],
    inc: [[/工资|薪|salary/i, '工资薪金'], [/利息/, '存款利息'], [/分红|理财|投资/, '理财分红'], [/报销|外快|兼职/, '外快报销']],
  }
  function importedCat(raw, kind) {
    if (kind === 'move') return raw && raw !== GOAL_CAT ? raw : '内部划转'
    if (kind === 'adj') return raw || '余额校准'
    const own = kind === 'inc' ? EARN_CATS : SPEND_CATS
    if (!raw || own.some(c => c.name === raw)) return raw || (kind === 'inc' ? '外快报销' : '日用采买')
    return KNOWN_CATS[kind].find(([rx]) => rx.test(raw))?.[1] || raw
  }

  /** R-7: Chinese payment apps and banks often save CSV as GBK. Read as UTF-8 it would be unreadable. */
  function decodeCsvBytes(bytes) {
    try { return new TextDecoder('utf-8', { fatal: true }).decode(bytes) }
    catch { return new TextDecoder('gb18030').decode(bytes) }
  }

  /** R-7: RFC 4180 CSV parser with UTF-8 BOM stripping, flexible column inference, and explicit bad-row accounting. */
  function parseCsvText(rawText, defaultDate = todayIso()) {
    const text = String(rawText || '').replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').replace(/\r/g, '\n')
    const rows = []
    let row = [], cell = '', inQuotes = false
    for (let i = 0; i < text.length; i++) {
      const ch = text[i]
      if (inQuotes) {
        if (ch === '"') {
          if (text[i + 1] === '"') { cell += '"'; i++ }
          else inQuotes = false
        } else cell += ch
      } else {
        if (ch === '"') inQuotes = true
        else if (ch === ',') { row.push(cell); cell = '' }
        else if (ch === '\n') { row.push(cell); rows.push(row); row = []; cell = '' }
        else cell += ch
      }
    }
    if (cell.length || row.length) { row.push(cell); rows.push(row) }
    const nonEmpty = rows.filter(r => r.some(c => c.trim() !== ''))
    if (!nonEmpty.length) return { items: [], skipped: 0 }

    // WeChat, Alipay and bank files put a few lines about the account above the real header.
    const has = (row, rx) => row.some(c => rx.test(c.trim()))
    const headerAt = nonEmpty.slice(0, 60).findIndex(r => has(r, /日期|时间|date/i) && has(r, /金额|数额|amount/i))
    let colDate = 0, colName = 1, colPeer = -1, colCat = 2, colAmt = 3, colType = -1
    if (headerAt >= 0) {
      const header = nonEmpty[headerAt].map(c => c.trim())
      const findCol = (...list) => {
        for (const rx of list) { const at = header.findIndex(h => rx.test(h)); if (at >= 0) return at }
        return -1
      }
      colDate = findCol(/日期|时间|date/i)
      colName = findCol(/名称|商户$|摘要|说明|商品|name|title/i, /交易对方|对方/)
      colPeer = findCol(/交易对方|对方户名|商户$/)
      colCat = findCol(/分类|类别|category|^cat$/i)
      colAmt = findCol(/金额|数额|amount/i)
      // 收/支 says which way the money went. 交易类型 (商户消费, 转账…) only says how, so it comes last.
      colType = findCol(/^收\s*\/?\s*支/, /方向|借贷/, /^(类型|收支类型|kind|type)$/i, /类型/)
    }

    const at = (r, col) => col >= 0 ? (r[col] || '').trim() : ''
    // Our own export puts ' before text that a spreadsheet would run as a formula.
    const unguard = s => s.replace(/^'(?=[=+\-@])/, '')
    const items = []
    let skipped = 0
    for (let i = headerAt + 1; i < nonEmpty.length; i++) {
      const r = nonEmpty[i]
      const rawDate = at(r, colDate)
      const named = [at(r, colName), at(r, colPeer)].map(s => cleanText(unguard(s), 60)).find(s => s && s !== '/') || ''
      const rawAmt = unguard(at(r, colAmt)).replace(/[¥￥,\s元]/g, '').replace('−', '-')
      const rawType = at(r, colType)
      if (!named || !/^[+-]?(\d+(\.\d*)?|\.\d+)$/.test(rawAmt)) { skipped++; continue }

      let date = defaultDate
      if (rawDate) {
        const dm = /^(\d{4})\s*[-/.年]\s*(\d{1,2})\s*[-/.月]\s*(\d{1,2})(?!\d)/.exec(rawDate)
        date = dm ? realDate(Number(dm[1]), Number(dm[2]), Number(dm[3])) : ''
        if (!date) { skipped++; continue }
      }

      let cents = Math.round(Number(rawAmt) * 100)
      if (!cents || Math.abs(cents) > MAX_AMOUNT) { skipped++; continue }
      // 不计收支 and / are neither income nor spending. Guessing by the sign would count them as income.
      if (rawType === '/' || /不计/.test(rawType)) { skipped++; continue }
      let kind = cents > 0 ? 'inc' : 'exp'
      if (/校准/.test(rawType)) kind = 'adj'
      else if (/支出|消费|^(out|exp|expense|debit)$/i.test(rawType)) { kind = 'exp'; cents = -Math.abs(cents) }
      else if (/收入|入账|退款|^(in|inc|income|credit)$/i.test(rawType)) { kind = 'inc'; cents = Math.abs(cents) }
      else if (/划转|转账|^(move|transfer)$/i.test(rawType)) { kind = 'move'; cents = -Math.abs(cents) }

      items.push({ date, name: named, cat: importedCat(cleanText(unguard(at(r, colCat)), 40), kind), kind, amount: cents })
    }
    return { items, skipped }
  }

  /** R-7: Safe CSV serializer with formula-injection neutralization. */
  function serializeCsv(ledger) {
    const acctMap = new Map(ledger.accounts.map(a => [a.id, a.name]))
    const esc = (raw) => {
      let s = String(raw == null ? '' : raw)
      if (s.length && /^[=+\-@\t\r]/.test(s)) s = "'" + s
      return /[",\n\r]/.test(s) ? '"' + s.replace(/"/g, '""') + '"' : s
    }
    const fmtNum = (cents) => {
      const sign = cents < 0 ? '-' : ''
      const abs = Math.abs(cents)
      return `${sign}${Math.floor(abs / 100)}.${pad2(abs % 100)}`
    }
    const lines = ['日期,名称,类型,分类,金额(元),账户']
    for (const e of ledger.entries) {
      const kindLbl = e.kind === 'inc' ? '收入' : e.kind === 'move' ? '内部划转' : e.kind === 'adj' ? '余额校准' : '支出'
      lines.push([
        esc(e.date), esc(e.name), esc(kindLbl), esc(e.cat), fmtNum(e.amount), esc(acctMap.get(e.acct) || `#${e.acct}`)
      ].join(','))
    }
    return lines.join('\n')
  }

  const SAMPLE_CSV_TEMPLATE = (dateStr = todayIso()) => [
    '日期,名称,分类,金额,类型',
    `${dateStr},盒马鲜生,餐饮买菜,-128.50,支出`,
    `${dateStr},滴滴出行,交通出行,-42.00,支出`,
    `${dateStr},差旅报销款,外快报销,860.00,收入`,
  ].join('\n')

  return {
    SPEND_CATS, EARN_CATS, QUICK_SEALS, DEFAULT_CAT_BUDGETS,
    SUB_CYCLES, SUB_OFFSET_OPTIONS, SUB_TIME_OPTIONS, AI_SUB_PRESETS,
    MAX_SUBSCRIPTIONS, MAX_MANAGED_REMINDERS, DEFAULT_USD_RATE_BP,
    clamp, pad2, todayIso, yearMonthOf, shiftMonth, recentSixMonths,
    shortMonthLabel, fullMonthLabel, daysInMonth, daysInYearMonth,
    parseIsoUtc, formatIsoUtc, addDaysIso, diffDaysIso, shortDateLabel,
    fmtCents, fmtYuanInt, fmtOriginCents, catVisual,
    subCycleMeta, subscriptionCnyCents, monthlyEquivalentCents,
    isBillingDate, nextBillingDate, normalizeSubscription,
    computeSubscriptionSummary, buildCalendarManagedItems, managedItemsProblem, inTrial,
    MAX_AMOUNT, MAX_ENTRIES, GOAL_CAT, cleanText, decodeCsvBytes,
    emptyLedger, buildSampleLedger, normalizeLedger,
    computeMonthlySeries, computeCategoryBreakdown, computeNetWorthCents,
    computeAccountMonthStats, computeGaugeModel,
    parseCsvText, serializeCsv, SAMPLE_CSV_TEMPLATE,
  }
})()
if (typeof globalThis !== 'undefined') globalThis.LongeLedgerModel = LedgerModel
