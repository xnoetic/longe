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

// R-2, S-2, A-2. Traditional GanZhi calendar: year turns at 立春, month turns at the 12 节 (五虎遁),
// day follows the unbroken 60-day sexagenary cycle.
test('R-2: GanZhi year, month and day pillars match known anchors and 立春/春节 boundaries', () => {
  const cases = [
    ['2000-01-01', '己卯', '丙子', '戊午', '己卯年 丙子月 戊午日'],
    ['2024-01-01', '癸卯', '甲子', '甲子', '癸卯年 甲子月 甲子日'],
    ['2026-12-06', '丙午', '己亥', '甲寅', '丙午年 己亥月 甲寅日'],
    ['2026-12-07', '丙午', '庚子', '乙卯', '丙午年 庚子月 乙卯日'], // 大雪换子月
    ['2026-12-31', '丙午', '庚子', '己卯', '丙午年 庚子月 己卯日'],
    ['2027-01-01', '丙午', '庚子', '庚辰', '丙午年 庚子月 庚辰日'],
    ['2027-01-03', '丙午', '庚子', '壬午', '丙午年 庚子月 壬午日'],
    ['2027-01-04', '丙午', '庚子', '癸未', '丙午年 庚子月 癸未日'],
    ['2027-01-05', '丙午', '辛丑', '甲申', '丙午年 辛丑月 甲申日'], // 小寒换丑月，仍在丙午年
    ['2027-02-03', '丙午', '辛丑', '癸丑', '丙午年 辛丑月 癸丑日'], // 立春前一日
    ['2027-02-04', '丁未', '壬寅', '甲寅', '丁未年 壬寅月 甲寅日'], // 立春换年换月（农历仍为丙午年腊月廿八）
    ['2027-02-05', '丁未', '壬寅', '乙卯', '丁未年 壬寅月 乙卯日'], // 除夕（立春后，干支年已入丁未）
    ['2027-02-06', '丁未', '壬寅', '丙辰', '丁未年 壬寅月 丙辰日'], // 春节
    ['2028-01-26', '丁未', '癸丑', '庚戌', '丁未年 癸丑月 庚戌日'], // 春节早于立春：农历入戊申，干支仍属丁未年癸丑月
    ['2028-02-04', '戊申', '甲寅', '己未', '戊申年 甲寅月 己未日']  // 立春换戊申年甲寅月
  ]
  for (const [dateStr, y, m, d, full] of cases) {
    const info = Almanac.dayInfo(dateStr)
    assert.ok(info?.ganZhi, `missing ganZhi for ${dateStr}`)
    assert.equal(info.ganZhi.year, y, `${dateStr} ganZhi year`)
    assert.equal(info.ganZhi.month, m, `${dateStr} ganZhi month`)
    assert.equal(info.ganZhi.day, d, `${dateStr} ganZhi day`)
    assert.equal(info.ganZhi.fullLabel, full, `${dateStr} ganZhi fullLabel`)
  }
})

test('R-2: GanZhi year, month and day cycles stay strictly continuous across 2000-2050', () => {
  const start = Date.UTC(2000, 0, 1)
  const end = Date.UTC(2050, 11, 31)
  let prev = null
  let days = 0
  for (let ms = start; ms <= end; ms += 86400000) {
    const dt = new Date(ms)
    const ds = Almanac.formatDate(dt.getUTCFullYear(), dt.getUTCMonth() + 1, dt.getUTCDate())
    const info = Almanac.dayInfo(ds)
    assert.ok(info?.ganZhi, `missing ganZhi for ${ds}`)
    const { ganZhi, term } = info
    // Five Tigers invariant: Yin month stem is ((yearStem % 5) * 2 + 2) % 10, advancing with month branch.
    const monthBranch = ganZhi.monthIndex % 12
    const monthOrder = (monthBranch + 10) % 12
    const expectedMonthStem = (((ganZhi.yearIndex % 10) % 5) * 2 + 2 + monthOrder) % 10
    assert.equal(ganZhi.monthIndex % 10, expectedMonthStem, `${ds} 五虎遁 invariant`)

    if (prev) {
      assert.equal(ganZhi.dayIndex, (prev.ganZhi.dayIndex + 1) % 60, `${ds} day cycle step`)
      const isJieBoundary = term.isTermDay && term.index % 2 === 0
      assert.equal(
        ganZhi.monthIndex,
        isJieBoundary ? (prev.ganZhi.monthIndex + 1) % 60 : prev.ganZhi.monthIndex,
        `${ds} month cycle step (term=${term.name}, isTermDay=${term.isTermDay})`
      )
      const isLichun = term.isTermDay && term.index === 2
      assert.equal(
        ganZhi.yearIndex,
        isLichun ? (prev.ganZhi.yearIndex + 1) % 60 : prev.ganZhi.yearIndex,
        `${ds} year cycle step`
      )
    }
    prev = info
    days++
  }
  assert.equal(days, 18628)
})

// S-8, R-3. A lunar birthday on the 30th moves to the 29th in a short month.
test('lunar reminders follow the actual month length and leap flag', () => {
  const reminder = { lunarMonth: 3, lunarDay: 30, lunarLeap: false }
  assert.equal(Almanac.lunarLabel(reminder), '三月三十')
  assert.equal(Almanac.lunarLabel({ lunarMonth: 1, lunarDay: 1 }), '正月初一')
  for (const [date, expected] of [['2026-05-15', false], ['2026-05-16', true], ['2027-05-04', false], ['2027-05-05', true], ['2027-05-06', false]]) {
    const { lunar } = Almanac.dayInfo(date)
    assert.equal(Almanac.matchesLunar(reminder, lunar), expected, date)
    assert.equal(Almanac.matchesLunar({ ...reminder, lunarLeap: true }, lunar), false)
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

// R-2. A canvas stand-in that knows only the calls the painter makes, so a misspelt one fails here.
// It keeps the pixels, which is what tells one painting from another.
const paint = (key, dark, { ratio = 1, quiet = 0.34, width = 360, height = 120, termIndex = 0, isHoliday = true } = {}) => {
  let pixels = null, strokes = 0
  const ctx = {
    globalAlpha: 1, fillStyle: '', strokeStyle: '', lineWidth: 1, lineCap: '', lineJoin: '',
    setTransform() {}, clearRect() {}, beginPath() {}, closePath() {}, moveTo() {}, lineTo() {}, quadraticCurveTo() {}, arc() {}, ellipse() {},
    fill() { strokes++ }, stroke() { strokes++ },
    createRadialGradient: () => ({ addColorStop() {} }),
    createImageData: (w, h) => ({ width: w, height: h, data: new Uint8ClampedArray(w * h * 4) }),
    putImageData(image) { pixels = image }
  }
  Object.preventExtensions(ctx)
  const canvas = { width: 0, height: 0, getBoundingClientRect: () => ({ width, height }), getContext: () => ctx }
  const before = globalThis.window
  globalThis.window = { devicePixelRatio: ratio }
  try { Scenes.paintScene(canvas, { key, isHoliday, termIndex }, dark, { quiet, width, height }) }
  finally { globalThis.window = before }
  return { canvas, pixels, strokes }
}
const HOLIDAYS = ['newyear', 'spring_festival', 'lantern', 'qingming', 'dragon_boat', 'qixi', 'mid_autumn', 'chongyang', 'winter_solstice']
const EVERY = [...Array(24).keys()].map(i => ['term_' + i, { termIndex: i, isHoliday: false }]).concat(HOLIDAYS.map(key => [key, {}]))

test('R-2: all 24 solar terms and 9 holidays paint a scene of their own in both light and dark themes', () => {
  const seen = new Set()
  for (const [key, scene] of EVERY) {
    for (const dark of [false, true]) {
      const { pixels, strokes } = paint(key, dark, scene), { data, width, height } = pixels
      let ink = 0, spill = 0
      for (let i = 3; i < data.length; i += 4) {
        if (!data[i]) continue
        ink++
        if ((i >> 2) % width < width * 0.2) spill++
      }
      assert.ok(ink > width * height * 0.12, `${key} (dark=${dark}) should lay ink on the glaze, got ${ink} pixels`)
      assert.equal(spill, 0, `${key} (dark=${dark}) must leave the inscription side blank`)
      assert.ok(strokes >= 15, `${key} (dark=${dark}) should add its own motif, got ${strokes} strokes`)
      seen.add(Buffer.from(data).toString('base64'))
    }
  }
  assert.equal(seen.size, EVERY.length * 2, 'no two scenes share a painting')
})

test('R-2: the same day is always the same painting, sized to the screen it is shown on', () => {
  const [a, b] = [paint('qixi', true), paint('qixi', true)]
  assert.deepEqual(a.pixels.data, b.pixels.data)
  assert.equal(a.strokes, b.strokes)
  const { canvas } = paint('qixi', true, { ratio: 2 })
  assert.deepEqual([canvas.width, canvas.height], [720, 240])
})

test('R-3: a typed time is read the way people write it, and anything else is refused', () => {
  const quiet = { addEventListener() {}, querySelectorAll: () => [] }
  const before = [globalThis.document, globalThis.addEventListener]
  globalThis.document = quiet
  globalThis.addEventListener = () => {}
  try { require('../apps/calendar/controls.js') }
  finally { [globalThis.document, globalThis.addEventListener] = before }
  const { readTime } = globalThis.LongeCalendarControls
  for (const [typed, expected] of [
    ['', ''], ['全天', ''], ['15:00', '15:00'], ['9', '09:00'], ['930', '09:30'], ['1530', '15:30'], ['9：05', '09:05'], ['9.30', '09:30'],
    ['9点', '09:00'], ['9 点半', '09:30'], ['下午3点', '15:00'], ['下午 3 点 20 分', '15:20'], ['晚上8点', '20:00'], ['中午12点', '12:00'], ['中午1点', '13:00'],
    ['傍晚六点半', '18:30'], ['凌晨2点', '02:00'], ['0:00', '00:00'], ['23:59', '23:59']
  ]) assert.equal(readTime(typed), expected, `「${typed}」`)
  // 用中文写的、全角的也认
  for (const [typed, expected] of [
    ['九点', '09:00'], ['九点半', '09:30'], ['下午三点一刻', '15:15'], ['晚上十点', '22:00'], ['二十点三十', '20:30'], ['两点零五分', '02:05'], ['十点整', '10:00'], ['3点钟', '03:00'], ['９：３０', '09:30'],
    ['凌晨12点', '00:00'], ['中午十二点', '12:00'], ['中午1点', '13:00'], ['下午12点半', '12:30']
  ]) assert.equal(readTime(typed), expected, `「${typed}」`)
  for (const typed of ['24:00', '9:60', '明天', '12345', '-1', '9:3:1', '9点分', '早上23点', '中午9点', '六十', '十十', '傍晚一点', '傍晚12点', '下午0点', '中午0点']) assert.equal(readTime(typed), null, `「${typed}」`)
  // 夜里十二点到四点说不准是今晚还是明天，宁可说没看懂
  for (const typed of ['晚上12点', '晚上0点半', '晚上1点']) assert.equal(readTime(typed), null, `「${typed}」`)
})
