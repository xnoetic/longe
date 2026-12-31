import test from 'node:test'
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'

const require = createRequire(import.meta.url)
const Almanac = require('../apps/calendar/almanac.js')
const Scenes = require('../apps/calendar/scenes.js')

// D-121, Calendar A-2, R-2. Offline almanac exactness: lunar dates (2026-2028 verified against .NET ChineseLunisolarCalendar),
// GanZhi, 24 solar terms, statutory holidays, and all 9 holiday scenes.

test('2026-2028 key lunar dates, GanZhi and traditional festivals match astronomical calendar', () => {
  const cases = [
    ['2026-12-31', 2026, 11, 23, '丙午', '冬月廿三', ''],
    ['2027-01-01', 2026, 11, 24, '丙午', '冬月廿四', '元旦'],
    ['2027-02-05', 2026, 12, 29, '丙午', '腊月廿九', '除夕'],
    ['2027-02-06', 2027, 1, 1, '丁未', '正月初一', '春节'],
    ['2027-02-20', 2027, 1, 15, '丁未', '正月十五', '元宵节'],
    ['2027-06-09', 2027, 5, 5, '丁未', '五月初五', '端午节'],
    ['2027-08-08', 2027, 7, 7, '丁未', '七月初七', '七夕'],
    ['2027-09-15', 2027, 8, 15, '丁未', '八月十五', '中秋节'],
    ['2027-10-08', 2027, 9, 9, '丁未', '九月初九', '重阳节'],
    ['2028-01-26', 2028, 1, 1, '戊申', '正月初一', '春节']
  ]
  for (const [dateStr, ly, lm, ld, gz, label, fest] of cases) {
    const info = Almanac.dayInfo(dateStr)
    assert.ok(info, `missing dayInfo for ${dateStr}`)
    assert.equal(info.lunar.year, ly, `${dateStr} lunar year`)
    assert.equal(info.lunar.month, lm, `${dateStr} lunar month`)
    assert.equal(info.lunar.day, ld, `${dateStr} lunar day`)
    assert.equal(info.lunar.ganZhi, gz, `${dateStr} ganZhi`)
    assert.equal(info.lunar.monthText + info.lunar.dayText, label, `${dateStr} lunar label`)
    if (fest) assert.equal(info.festival, fest, `${dateStr} festival`)
  }
})

test('all 24 solar terms in 2027 resolve in order with valid dates and pentads', () => {
  const terms = Almanac.solarTermDatesInYear(2027)
  assert.equal(terms.length, 24)
  for (let i = 0; i < 24; i++) {
    const info = Almanac.dayInfo(terms[i].date)
    assert.equal(info.term.name, Almanac.TERM_NAMES[i])
    assert.equal(info.term.isTermDay, true)
    assert.equal(info.term.pentadLabel, '初候')
    assert.ok(info.term.pentadName.length >= 2)
    if (i > 0) assert.ok(terms[i].date > terms[i - 1].date, `monotonic term ${i}`)
  }
  assert.equal(Almanac.dayInfo('2027-03-21').term.name, '春分')
  assert.equal(Almanac.dayInfo('2027-04-05').term.name, '清明')
  assert.equal(Almanac.dayInfo('2027-12-22').term.name, '冬至')
})

test('all 9 major holiday scenes resolve to bespoke holiday scene keys', () => {
  const holidayDates = [
    ['2027-01-01', 'newyear'],
    ['2027-02-05', 'spring_festival'],
    ['2027-02-06', 'spring_festival'],
    ['2027-02-20', 'lantern'],
    ['2027-04-05', 'qingming'],
    ['2027-06-09', 'dragon_boat'],
    ['2027-08-08', 'qixi'],
    ['2027-09-15', 'mid_autumn'],
    ['2027-10-08', 'chongyang'],
    ['2027-12-22', 'winter_solstice']
  ]
  for (const [ds, expectedKey] of holidayDates) {
    const info = Almanac.dayInfo(ds)
    assert.equal(info.scene.key, expectedKey, `${ds} scene key`)
    assert.equal(info.scene.isHoliday, true, `${ds} isHoliday`)
  }
  // Ordinary day uses its 24 solar term scene
  const ordinary = Almanac.dayInfo('2027-03-10')
  assert.equal(ordinary.scene.isHoliday, false)
  assert.match(ordinary.scene.key, /^term_\d+$/)
})

test('2027 statutory holidays and Monday-first monthGrid work cleanly', () => {
  assert.equal(Almanac.dayInfo('2027-01-01').statutory, 'off')
  assert.equal(Almanac.dayInfo('2027-02-14').statutory, 'work')
  const jan2027 = Almanac.monthGrid(2027, 1)
  assert.ok(jan2027.length === 35 || jan2027.length === 42)
  // 2027-01-01 is Friday (weekday 5) -> Monday-first index 4
  assert.equal(jan2027[4].date, '2027-01-01')
  assert.equal(jan2027[4].inMonth, true)
})

test('all 24 solar terms and 9 holiday scenes paint cleanly in both light and dark themes', () => {
  const makeCanvas = () => {
    let ops = 0
    const grad = { addColorStop() {} }
    const ctx = {
      setTransform() {}, clearRect() {}, save() {}, restore() {}, translate() {}, rotate() {},
      beginPath() {}, closePath() {}, moveTo() {}, lineTo() {}, bezierCurveTo() {}, quadraticCurveTo() {},
      arc() {}, ellipse() {},
      fill() { ops++ }, stroke() { ops++ }, fillRect() { ops++ },
      createLinearGradient: () => grad,
      createRadialGradient: () => grad
    }
    return {
      width: 1600, height: 280,
      getBoundingClientRect: () => ({ width: 800, height: 140 }),
      getContext: () => ctx,
      ops: () => ops
    }
  }
  const origWindow = globalThis.window
  globalThis.window = { devicePixelRatio: 2 }
  try {
    for (let i = 0; i < 24; i++) {
      for (const dark of [false, true]) {
        const c = makeCanvas()
        Scenes.paintScene(c, { key: 'term_' + i, isHoliday: false, termIndex: i }, dark)
        assert.ok(c.ops() >= 10, `term_${i} (dark=${dark}) should execute >= 10 draw ops, got ${c.ops()}`)
      }
    }
    for (const hKey of ['newyear', 'spring_festival', 'lantern', 'qingming', 'dragon_boat', 'qixi', 'mid_autumn', 'chongyang', 'winter_solstice']) {
      for (const dark of [false, true]) {
        const c = makeCanvas()
        Scenes.paintScene(c, { key: hKey, isHoliday: true, termIndex: 0 }, dark)
        assert.ok(c.ops() >= 15, `holiday ${hKey} (dark=${dark}) should execute >= 15 draw ops, got ${c.ops()}`)
      }
    }
  } finally {
    globalThis.window = origWindow
  }
})
