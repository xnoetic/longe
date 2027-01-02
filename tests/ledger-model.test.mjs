// D-143 / Ledger R-1, R-5, R-7 · Pure deterministic tests for apps/ledger/model.js
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { test } from 'node:test'
import vm from 'node:vm'
import { root } from '../tools/lg/client.mjs'

function loadModel() {
  const src = readFileSync(join(root, 'apps/ledger/model.js'), 'utf8')
  const fn = new Function(`${src}; return LedgerModel;`)
  return fn()
}

const M = loadModel()

test('R-1: integer-cent monthly series excludes internal transfers, balance adjustments, and non-budget account expenses', () => {
  const ledger = {
    accounts: [
      { id: 1, glaze: 0, name: '日常账户', type: '活期', balance: 100000, alertFloor: 0, inNet: true, inBudget: true },
      { id: 2, glaze: 1, name: '储蓄账户', type: '定期', balance: 500000, alertFloor: 0, inNet: true, inBudget: false },
      { id: 3, glaze: 2, name: '代持账户', type: '其他', balance: 200000, alertFloor: 0, inNet: false, inBudget: false },
    ],
    entries: [
      { id: 1, name: '工资', cat: '工资薪金', kind: 'inc', amount: 1500000, date: '2027-01-05', acct: 1 },
      { id: 2, name: '房租', cat: '居住房租', kind: 'exp', amount: -360000, date: '2027-01-06', acct: 1 },
      { id: 3, name: '午餐', cat: '餐饮买菜', kind: 'exp', amount: -3550, date: '2027-01-07', acct: 1 },
      // Internal transfer must NOT be counted as monthly expense or income.
      { id: 4, name: '划转至储蓄', cat: '内部划转', kind: 'move', amount: -200000, date: '2027-01-08', acct: 1, peerAcct: 2 },
      // Balance adjustment must NOT be counted as monthly expense or income.
      { id: 5, name: '余额校准', cat: '余额校准', kind: 'adj', amount: -1200, date: '2027-01-09', acct: 1 },
      // Non-budget account expense must NOT count toward budget spend.
      { id: 6, name: '定期转存手续费', cat: '其他', kind: 'exp', amount: -5000, date: '2027-01-10', acct: 2 },
    ],
    budgetCap: 1000000,
    catBudgets: { ...M.DEFAULT_CAT_BUDGETS },
    goal: { name: '基金', saved: 0, target: 1000000 },
  }

  const months = M.recentSixMonths('2027-01')
  assert.equal(months.length, 6)
  assert.equal(months[5], '2027-01')
  assert.equal(months[0], '2026-08')

  const series = M.computeMonthlySeries(ledger, months)
  const jan = series[5]
  assert.equal(jan.inc, 1500000)
  assert.equal(jan.exp, 363550)
  assert.equal(jan.net, 1500000 - 363550)

  // Net worth excludes inNet=false account #3.
  assert.equal(M.computeNetWorthCents(ledger), 600000)

  // Account monthly stats reflect transfer inflow on destination peerAcct #2.
  const acct2Stats = M.computeAccountMonthStats(ledger, 2, '2027-01')
  assert.equal(acct2Stats.inflow, 200000)
  assert.equal(acct2Stats.outflow, 5000)
  assert.equal(acct2Stats.net, 195000)
  assert.equal(acct2Stats.count, 2)
})

test('D-143 / S-2: Glaze Vessel model computes savings rate, over-budget amber alert, and income vs 6-month average', () => {
  const sample = M.buildSampleLedger(new Date(2027, 0, 15)) // 2027-01
  const months = M.recentSixMonths('2027-01')
  const series = M.computeMonthlySeries(sample, months)

  // Current month (index 5) matches prototype baseline: ¥18,600 income, ¥7,840 expense, ¥10,760 net
  assert.equal(series[5].inc, 1860000)
  assert.equal(series[5].exp, 784000)
  assert.equal(series[5].net, 1076000)

  // Mode 0 (净结余): savings rate 57.8% -> 财务充裕 (tone 0)
  const gNet = M.computeGaugeModel(series, 5, 0, sample.budgetCap)
  assert.equal(gNet.metricName, '储蓄率')
  assert.equal(gNet.metricVal, '57.8%')
  assert.equal(gNet.statusText, '财务充裕')
  assert.equal(gNet.tone, 0)
  assert.equal(gNet.refLabel, '健康线 30%')
  assert.equal(gNet.refWarn, false)

  // Mode 1 (支出) on current month: 78.4% -> 控支良好
  const gExpCur = M.computeGaugeModel(series, 5, 1, sample.budgetCap)
  assert.equal(gExpCur.metricName, '预算占用')
  assert.equal(gExpCur.metricVal, '78.4%')
  assert.equal(gExpCur.statusText, '控支良好')
  assert.equal(gExpCur.refWarn, false)

  // Mode 1 (支出) on index 1 (over-budget month ¥10,850 > ¥10,000): amber alert (tone 2, refWarn true)
  const gExpOver = M.computeGaugeModel(series, 1, 1, sample.budgetCap)
  assert.equal(series[1].exp, 1085000)
  assert.equal(gExpOver.metricVal, '108.5%')
  assert.equal(gExpOver.statusText, '超预算 ¥850')
  assert.equal(gExpOver.tone, 2)
  assert.equal(gExpOver.refWarn, true)
  assert.ok(gExpOver.level > gExpOver.refVal, 'Over-budget water level must rise above dashed budget line')

  // Mode 2 (收入) on current month: above 6-month average
  const gInc = M.computeGaugeModel(series, 5, 2, sample.budgetCap)
  assert.equal(gInc.metricName, '较半年均值')
  assert.equal(gInc.statusText, '高于常态')
  assert.match(gInc.metricVal, /^\+\d+\.\d%$/)
})

test('R-7: CSV parser handles UTF-8 BOM, quoted commas, Chinese sign keywords, and counts bad rows explicitly', () => {
  const csv = [
    '\uFEFF日期,名称,分类,金额,类型',
    '2027-01-02,"山野市集, 有机蔬果",餐饮买菜,128.50,支出',
    '2027/1/3,差旅报销款,外快报销,860,收入',
    'bad-date,坏日期行,日用采买,-50,支出',
    '2027-01-04,,餐饮买菜,-20,支出',
    '2027-01-05,零金额行,餐饮买菜,0,支出',
    '2027-01-06,地铁通勤,交通出行,-12.40,',
  ].join('\r\n')

  const { items, skipped } = M.parseCsvText(csv, '2027-01-02')
  assert.equal(items.length, 3)
  assert.equal(skipped, 3)

  assert.deepEqual(items[0], { date: '2027-01-02', name: '山野市集, 有机蔬果', cat: '餐饮买菜', kind: 'exp', amount: -12850 })
  assert.deepEqual(items[1], { date: '2027-01-03', name: '差旅报销款', cat: '外快报销', kind: 'inc', amount: 86000 })
  assert.deepEqual(items[2], { date: '2027-01-06', name: '地铁通勤', cat: '交通出行', kind: 'exp', amount: -1240 })
})

test('R-7: CSV serializer neutralizes spreadsheet formula injection and escapes commas/quotes', () => {
  const ledger = M.emptyLedger()
  ledger.entries.push(
    { id: 1, name: '=cmd|"/C calc"!A0', cat: '日用采买', kind: 'exp', amount: -100, date: '2027-01-02', acct: 1 },
    { id: 2, name: '+1+1', cat: '外快报销', kind: 'inc', amount: 500, date: '2027-01-02', acct: 1 },
    { id: 3, name: '咖啡, "特调"', cat: '餐饮买菜', kind: 'exp', amount: -3250, date: '2027-01-02', acct: 1 },
  )
  const out = M.serializeCsv(ledger)
  const lines = out.split('\n')
  assert.equal(lines.length, 4)
  assert.ok(lines[1].includes("\"'=cmd|\"\"/C calc\"\"!A0\""), 'Formula prefix = must be neutralized with leading single quote: ' + lines[1])
  assert.ok(lines[2].includes("'+1+1"), 'Formula prefix + must be neutralized: ' + lines[2])
  assert.ok(lines[3].includes('"咖啡, ""特调"""'), 'Comma and double quotes must be RFC 4180 quoted: ' + lines[3])
})

test('R-5: emptyLedger starts clean with zero balance and zero entries, while buildSampleLedger stays independent', () => {
  const empty = M.emptyLedger()
  assert.equal(empty.accounts.length, 1)
  assert.equal(empty.accounts[0].balance, 0)
  assert.equal(empty.entries.length, 0)
  const g0 = M.computeGaugeModel(M.computeMonthlySeries(empty, M.recentSixMonths('2027-01')), 5, 0, empty.budgetCap)
  assert.equal(g0.statusText, '暂无记录')
})

test('R-1: an account kept out of the budget counts on neither side, and saved money stays in the total', () => {
  const ledger = M.emptyLedger()
  ledger.accounts.push({ ...ledger.accounts[0], id: 2, name: '代管', inBudget: false })
  ledger.entries.push(
    { id: 1, name: '工资', cat: '工资薪金', kind: 'inc', amount: 100000, date: '2027-01-02', acct: 1 },
    { id: 2, name: '代收', cat: '其他收入', kind: 'inc', amount: 900000, date: '2027-01-02', acct: 2 },
    { id: 3, name: '代付', cat: '日用采买', kind: 'exp', amount: -800000, date: '2027-01-02', acct: 2 },
  )
  const jan = M.computeMonthlySeries(ledger, M.recentSixMonths('2027-01'))[5]
  assert.deepEqual([jan.inc, jan.exp, jan.net], [100000, 0, 100000])
  ledger.accounts[0].balance = 70000
  ledger.goal.saved = 30000
  assert.equal(M.computeNetWorthCents(ledger), 100000)
})

test('R-6, R-7: nothing the worker would refuse gets in through an import', () => {
  const { items, skipped } = M.parseCsvText([
    '日期,名称,分类,金额,类型',
    '2027-02-31,没有这一天,日用采买,10,支出',
    '2028-02-29,"闰日\t有\n换行",日用采买,10,支出',
    '2027-01-05,十六进制,日用采买,0x10,支出',
    '2027-01-05,不足一分,日用采买,0.001,支出',
    '2027-01-05,太大,日用采买,10000000,支出',
    '2027年1月6日,中文日期,日用采买,1,支出',
  ].join('\n'), '2027-01-02')
  assert.equal(skipped, 4)
  assert.deepEqual(items.map(i => [i.date, i.name]), [['2028-02-29', '闰日 有 换行'], ['2027-01-06', '中文日期']])
  assert.equal([...M.cleanText('😀'.repeat(70), 60)].length, 60)
})

test('R-7: payment-app layouts: preamble lines, 收/支 decides the direction, neutral rows are skipped', () => {
  const wechat = [
    '微信支付账单明细,,,,,', '起始时间：[2027-01-01 00:00:00],,,,,', '共3笔记录,,,,,',
    '交易时间,交易类型,交易对方,商品,收/支,金额(元),支付方式',
    '2027-01-03 12:01:02,商户消费,面馆,/,支出,¥23.50,零钱',
    '2027-01-02 09:00:00,微信红包,老张,/,收入,¥8.80,/',
    '2027-01-01 08:00:00,零钱提现,银行,/,/,¥100.00,银行',
  ].join('\n')
  const w = M.parseCsvText(wechat)
  assert.deepEqual(w.items.map(i => [i.name, i.kind, i.amount]), [['面馆', 'exp', -2350], ['老张', 'inc', 880]])
  assert.equal(w.skipped, 1)
  const a = M.parseCsvText('导出信息：\n交易时间,交易分类,交易对方,商品说明,收/支,金额\n2027-01-03 12:01:02,餐饮美食,面馆,牛肉面,支出,23.50\n2027-01-03 12:01:02,投资理财,基金,申购,不计收支,500')
  assert.deepEqual(a.items, [{ date: '2027-01-03', name: '牛肉面', cat: '餐饮买菜', kind: 'exp', amount: -2350 }])
  assert.equal(a.skipped, 1)
  assert.equal(M.decodeCsvBytes(new Uint8Array([0xc8, 0xd5, 0xc6, 0xda])), '日期') // GBK
  assert.equal(M.decodeCsvBytes(new TextEncoder().encode('日期')), '日期')
})

test('R-7: an export keeps amounts as numbers and can be imported again unchanged', () => {
  const ledger = M.emptyLedger()
  ledger.entries.push(
    { id: 1, name: '=1+1', cat: '餐饮买菜', kind: 'exp', amount: -3250, date: '2027-01-02', acct: 1 },
    { id: 2, name: '工资', cat: '工资薪金', kind: 'inc', amount: 100000, date: '2027-01-02', acct: 1 },
    { id: 3, name: '余额校准', cat: '余额校准', kind: 'adj', amount: -120, date: '2027-01-02', acct: 1 },
  )
  const csv = M.serializeCsv(ledger)
  assert.match(csv, /,-32\.50,/)
  const back = M.parseCsvText(csv)
  assert.equal(back.skipped, 0)
  assert.deepEqual(back.items, ledger.entries.map(({ date, name, cat, kind, amount }) => ({ date, name, cat, kind, amount })))
})

test('D-150 / Ledger R-9: subscription currency conversion, monthly equivalent, and billing date clamping across short and leap months', () => {
  // Integer-cent offline conversion: $19.99 * 7.25 = ¥144.9275 -> 14493 cents; CNY untouched.
  assert.equal(M.subscriptionCnyCents({ currency: 'USD', priceCents: 1999, rateBp: 72500 }), 14493)
  assert.equal(M.subscriptionCnyCents({ currency: 'USD', priceCents: 10000, rateBp: 72500 }), 72500)
  assert.equal(M.subscriptionCnyCents({ currency: 'CNY', priceCents: 6800, rateBp: 72500 }), 6800)

  // Monthly equivalent amortization across weekly / monthly / quarterly / yearly.
  assert.equal(M.monthlyEquivalentCents({ currency: 'CNY', priceCents: 12000, cycle: 'yearly' }), 1000)
  assert.equal(M.monthlyEquivalentCents({ currency: 'CNY', priceCents: 9000, cycle: 'quarterly' }), 3000)
  assert.equal(M.monthlyEquivalentCents({ currency: 'CNY', priceCents: 1200, cycle: 'weekly' }), 5200)
  assert.equal(M.monthlyEquivalentCents({ currency: 'CNY', priceCents: 2500, cycle: 'monthly' }), 2500)

  // Month-end 31st monthly clamping: 2027-02-28 (non-leap), 2028-02-29 (leap), 2027-04-30.
  const monthly31 = { cycle: 'monthly', anchorDate: '2027-01-31' }
  assert.equal(M.isBillingDate(monthly31, '2027-01-31'), true)
  assert.equal(M.isBillingDate(monthly31, '2027-02-28'), true)
  assert.equal(M.isBillingDate(monthly31, '2027-02-27'), false)
  assert.equal(M.isBillingDate(monthly31, '2028-02-29'), true)
  assert.equal(M.isBillingDate(monthly31, '2028-02-28'), false)
  assert.equal(M.nextBillingDate(monthly31, '2027-02-01'), '2027-02-28')
  assert.equal(M.nextBillingDate(monthly31, '2028-02-01'), '2028-02-29')
  assert.equal(M.nextBillingDate(monthly31, '2027-04-01'), '2027-04-30')

  // Quarterly clamping from Jan 31 -> Apr 30 -> Jul 31 -> Oct 31.
  const quarterly31 = { cycle: 'quarterly', anchorDate: '2027-01-31' }
  assert.equal(M.isBillingDate(quarterly31, '2027-02-28'), false)
  assert.equal(M.isBillingDate(quarterly31, '2027-04-30'), true)
  assert.equal(M.nextBillingDate(quarterly31, '2027-02-01'), '2027-04-30')
  assert.equal(M.nextBillingDate(quarterly31, '2027-05-01'), '2027-07-31')

  // Yearly leap day Feb 29 -> 2029-02-28.
  const yearlyLeap = { cycle: 'yearly', anchorDate: '2028-02-29' }
  assert.equal(M.isBillingDate(yearlyLeap, '2029-02-28'), true)
  assert.equal(M.nextBillingDate(yearlyLeap, '2028-03-01'), '2029-02-28')

  // Weekly recurrence.
  const weekly = { cycle: 'weekly', anchorDate: '2027-01-01' }
  assert.equal(M.nextBillingDate(weekly, '2027-01-02'), '2027-01-08')
  assert.equal(M.isBillingDate(weekly, '2027-01-15'), true)
  assert.equal(M.isBillingDate(weekly, '2027-01-14'), false)
})

test('D-150 / Ledger R-10, A-9, A-10: managed reminder projection creates multi-offset series and clears on cancellation', () => {
  const ledger = M.emptyLedger()
  ledger.subscriptions = [
    {
      id: 'sub_claude', name: 'Claude Pro', plan: '主力编码',
      currency: 'USD', priceCents: 2000, rateBp: 72500,
      cycle: 'monthly', anchorDate: '2027-01-18', accountId: 1,
      isTrial: false, syncToCalendar: true, remindOffsets: [3, 0], remindTime: '09:30', status: 'active',
    },
    {
      id: 'sub_trial', name: 'Cursor Trial', plan: '7天试用',
      currency: 'USD', priceCents: 2000, rateBp: 72500,
      cycle: 'monthly', anchorDate: '2027-01-20', accountId: 1,
      isTrial: true, syncToCalendar: true, remindOffsets: [1], remindTime: '10:00', status: 'active',
    },
    {
      id: 'sub_nosync', name: '仅账本记录', plan: '',
      currency: 'CNY', priceCents: 3000, rateBp: 72500,
      cycle: 'monthly', anchorDate: '2027-01-22', accountId: 1,
      isTrial: false, syncToCalendar: false, remindOffsets: [3, 0], remindTime: '09:30', status: 'active',
    },
    {
      id: 'sub_cancelled_clean', name: '已停用无备忘', plan: '',
      currency: 'USD', priceCents: 2000, rateBp: 72500,
      cycle: 'monthly', anchorDate: '2027-01-19', accountId: 1,
      isTrial: false, syncToCalendar: true, remindOffsets: [3, 0], remindTime: '09:30', status: 'cancelled',
      cancelledAt: '2027-01-15',
    },
    {
      id: 'sub_cancelled_memo', name: '已停用留备忘', plan: '',
      currency: 'USD', priceCents: 2000, rateBp: 72500,
      cycle: 'monthly', anchorDate: '2027-01-25', accountId: 1,
      isTrial: false, syncToCalendar: true, remindOffsets: [3, 0], remindTime: '09:30', status: 'cancelled',
      cancelledAt: '2027-01-15', serviceEndMemo: '2027-01-25',
    },
  ]

  const summary = M.computeSubscriptionSummary(ledger, '2027-01-15')
  assert.equal(summary.activeCount, 3)
  assert.equal(summary.cancelledCount, 2)
  assert.equal(summary.reminderSeriesCount, 3) // 2 + 1 + 0 (syncToCalendar=false excluded)
  assert.equal(summary.upcoming[0].sub.id, 'sub_claude')
  assert.equal(summary.upcoming[0].daysUntil, 3)

  const items = M.buildCalendarManagedItems(ledger, '2027-01-15')
  assert.deepEqual(items.map(i => [i.externalId, i.recurrence, i.advanceDays, i.managedTarget]), [
    ['sub_claude:d3', 'monthly', 3, 'sub_claude'],
    ['sub_claude:d0', 'monthly', 0, 'sub_claude'],
    ['sub_trial:d1', 'monthly', 1, 'sub_trial'],
    ['sub_cancelled_memo:end', 'none', 0, 'sub_cancelled_memo'],
  ])
  assert.match(items[0].title, /3天后将自动续费/)
  assert.match(items[1].title, /今日续费/)
  assert.match(items[2].title, /试用结束扣款/)
  assert.match(items[3].title, /服务到期/)
  // R-9. The trial lasts until its first charge, that day included.
  const trialTitle = day => M.buildCalendarManagedItems(ledger, day).find(i => i.managedTarget === 'sub_trial').title
  assert.match(trialTitle('2027-01-20'), /试用结束扣款/)
  assert.match(trialTitle('2027-01-21'), /自动续费/)
  assert.equal(items.some(i => i.managedTarget === 'sub_cancelled_clean'), false)
  assert.equal(items.some(i => i.managedTarget === 'sub_nosync'), false)

  // Normalization clamps bad offsets/cycles/currencies and drops empty names.
  const normalized = M.normalizeLedger({
    accounts: ledger.accounts,
    entries: [],
    subscriptions: [
      { id: 'bad_1', name: '   ', priceCents: 100 },
      { id: 'ok_1', name: 'Gemini AI\nPro', currency: 'EUR', priceCents: -5, cycle: 'hourly', anchorDate: 'bad', remindOffsets: [99, 7, 7, -1, 0, 1, 3, 14], remindTime: '99:99' },
    ],
  })
  assert.equal(normalized.subscriptions.length, 1)
  assert.equal(normalized.subscriptions[0].name, 'Gemini AI Pro')
  assert.equal(normalized.subscriptions[0].currency, 'CNY')
  assert.equal(normalized.subscriptions[0].priceCents, 1)
  assert.equal(normalized.subscriptions[0].cycle, 'monthly')
  assert.deepEqual(normalized.subscriptions[0].remindOffsets, [14, 7, 3, 1])
  assert.equal(normalized.subscriptions[0].remindTime, '09:30')
})

test('D-150 / Ledger R-10: a list Calendar cannot take whole is reported, never shortened', () => {
  const ledger = M.emptyLedger()
  ledger.subscriptions = Array.from({ length: 51 }, (_, i) => ({
    id: `s${i}`, name: '长名订阅'.repeat(15), plan: '备注'.repeat(40), currency: 'USD', priceCents: 2000, rateBp: 72500,
    cycle: 'monthly', anchorDate: '2027-01-31', accountId: 1, isTrial: false, syncToCalendar: true,
    remindOffsets: [7, 3, 1, 0], remindTime: '09:30', status: 'active',
  }))
  const over = M.buildCalendarManagedItems(ledger)
  assert.equal(over.length, 204)
  assert.match(M.managedItemsProblem(over), /204 条.*200 条/)
  ledger.subscriptions.pop()
  assert.equal(M.managedItemsProblem(M.buildCalendarManagedItems(ledger)), '')
  assert.match(M.managedItemsProblem([{ notes: '字'.repeat(90_000) }]), /文字总量/)
})
