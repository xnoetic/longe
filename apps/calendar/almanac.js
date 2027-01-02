// D-121, Calendar R-2. Offline Chinese Almanac (2000-2050):
// Exact lunar dates (verified against .NET ChineseLunisolarCalendar), GanZhi, 24 solar terms
// (aligned with web/season.js HKO-checked boundaries), 72 pentads, China statutory holidays & workdays (2026-2028),
// and seasonal/holiday scene resolution. Zero network requests.
const LongeAlmanac = (() => {
  // Packed 2000..2050 lunar year records: (nyMonth << 22) | (nyDay << 17) | (leapMonth << 13) | month30Bitmask
  const LUNAR_BASE = 2000
  const LUNAR_TABLE = [
    0x08a0693,0x070952b,0x098052b,0x0820a5b,0x06c555a,0x092056a,0x07afb55,0x0a40ba4,
    0x08e0b49,0x074ba93,0x09c0a95,0x086052d,0x06e8aad,0x0940ab5,0x07f35aa,0x0a605d2,
    0x0900da5,0x078dd4a,0x0a00d4a,0x08a0c95,0x072952e,0x0980556,0x0820ab5,0x06c55b2,
    0x09406d2,0x07acea5,0x0a20725,0x08c064b,0x074ac97,0x09a0cab,0x086055a,0x06e6ad6,
    0x0960b69,0x07f7752,0x0a60b52,0x0900b25,0x078da4b,0x09e0a4b,0x08804ab,0x070a55b,
    0x09805ad,0x0820b6a,0x06c5b52,0x0940d92,0x07cfd25,0x0a20d25,0x08c0a55,0x074b4ad,
    0x09c04b6,0x08405b5,0x06e6daa
  ]

  const STEMS = '甲乙丙丁戊己庚辛壬癸'
  const BRANCHES = '子丑寅卯辰巳午未申酉戌亥'
  const ZODIAC = '鼠牛虎兔龙蛇马羊猴鸡狗猪'
  const WEEKDAYS = ['日','一','二','三','四','五','六']
  const LUNAR_MONTHS = ['','正','二','三','四','五','六','七','八','九','十','冬','腊']
  const LUNAR_DAYS = [
    '','初一','初二','初三','初四','初五','初六','初七','初八','初九','初十',
    '十一','十二','十三','十四','十五','十六','十七','十八','十九','二十',
    '廿一','廿二','廿三','廿四','廿五','廿六','廿七','廿八','廿九','三十'
  ]

  // 24 solar terms aligned with web/season.js (2024-2036 checked against HKO)
  const TERM_NAMES = '小寒 大寒 立春 雨水 惊蛰 春分 清明 谷雨 立夏 小满 芒种 夏至 小暑 大暑 立秋 处暑 白露 秋分 寒露 霜降 立冬 小雪 大雪 冬至'.split(' ')
  const TERM_COEFF = [
    5.4055,20.12,3.87,18.73,5.63,20.646,4.81,20.1,5.52,21.04,5.678,21.37,
    7.108,22.83,7.5,23.13,7.646,23.042,8.318,23.438,7.438,22.36,7.18,21.94
  ]
  const TERM_PENTADS = [
    ['雁北乡','鹊始巢','雉始雊'], ['鸡乳','征鸟厉疾','水泽腹坚'],
    ['东风解冻','蛰虫始振','鱼陟负冰'], ['獭祭鱼','鸿雁来','草木萌动'],
    ['桃始华','仓庚鸣','鹰化为鸠'], ['玄鸟至','雷乃发声','始电'],
    ['桐始华','田鼠化为鴽','虹始见'], ['萍始生','鸣鸠拂其羽','戴胜降于桑'],
    ['蝼蝈鸣','蚯蚓出','王瓜生'], ['苦菜秀','靡草死','麦秋至'],
    ['螳螂生','鵙始鸣','反舌无声'], ['鹿角解','蜩始鸣','半夏生'],
    ['温风至','蟋蟀居宇','鹰始鸷'], ['腐草为萤','土润溽暑','大雨时行'],
    ['凉风至','白露降','寒蝉鸣'], ['鹰乃祭鸟','天地始肃','禾乃登'],
    ['鸿雁来','玄鸟归','群鸟养羞'], ['雷始收声','蛰虫坯户','水始涸'],
    ['鸿雁来宾','雀入大水为蛤','菊有黄华'], ['豺乃祭兽','草木黄落','蛰虫咸俯'],
    ['水始冰','地始冻','雉入大水为蜃'], ['虹藏不见','天气上升地气下降','闭塞而成冬'],
    ['鹖鴠不鸣','虎始交','荔挺出'], ['蚯蚓结','麋角解','水泉动']
  ]
  const TERM_NOTES = [
    '冷气积久而寒，梅蕊初绽。', '岁暮天寒，炉火可亲。',
    '东风解冻，新岁由此开卷。', '好雨知时，草木初萌。',
    '春雷轻动，蛰虫苏醒。', '昼夜平分，风物正好。',
    '气清景明，踏青折柳。', '雨生百谷，春深渐暖。',
    '万物繁茂，初夏清和。', '物至于此，小得盈满。',
    '有芒可种，风吹麦浪。', '日长至极，蝉声初起。',
    '温风已至，荷影渐深。', '盛夏当令，宜静心纳凉。',
    '一叶知秋，清风渐来。', '暑气至此而止，天高云淡。',
    '露凝而白，蒹葭苍苍。', '秋色平分，丹桂飘香。',
    '露气寒冷，霜叶初红。', '草木黄落，秋意渐深。',
    '万物收藏，宜温补静养。', '寒气渐浓，微雪初临。',
    '仲冬雪盛，天地素洁。', '一阳初生，静候春归。'
  ]

  // China statutory holidays ('off') and adjusted workdays ('work'), 2026-2028.
  // 2026 follows official schedule; 2027-2028 cover statutory dates & typical contiguous breaks.
  const STATUTORY = {
    // 2026
    '2026-01-01':'off','2026-01-02':'off','2026-01-03':'off','2026-01-04':'work',
    '2026-02-14':'work','2026-02-15':'off','2026-02-16':'off','2026-02-17':'off','2026-02-18':'off',
    '2026-02-19':'off','2026-02-20':'off','2026-02-21':'off','2026-02-22':'off','2026-02-23':'off','2026-02-28':'work',
    '2026-04-04':'off','2026-04-05':'off','2026-04-06':'off',
    '2026-05-01':'off','2026-05-02':'off','2026-05-03':'off','2026-05-04':'off','2026-05-05':'off','2026-05-09':'work',
    '2026-06-19':'off','2026-06-20':'off','2026-06-21':'off',
    '2026-09-20':'work','2026-09-25':'off','2026-09-26':'off','2026-09-27':'off',
    '2026-10-01':'off','2026-10-02':'off','2026-10-03':'off','2026-10-04':'off','2026-10-05':'off','2026-10-06':'off','2026-10-07':'off','2026-10-10':'work',
    // 2027 (元旦 1.1-1.3, 春节 2.5-2.11, 清明 4.3-4.5, 劳动节 5.1-5.5, 端午 6.9, 中秋 9.15, 国庆 10.1-10.7)
    '2027-01-01':'off','2027-01-02':'off','2027-01-03':'off',
    '2027-02-05':'off','2027-02-06':'off','2027-02-07':'off','2027-02-08':'off','2027-02-09':'off','2027-02-10':'off','2027-02-11':'off','2027-02-14':'work',
    '2027-04-03':'off','2027-04-04':'off','2027-04-05':'off',
    '2027-05-01':'off','2027-05-02':'off','2027-05-03':'off','2027-05-04':'off','2027-05-05':'off',
    '2027-06-09':'off',
    '2027-09-15':'off',
    '2027-10-01':'off','2027-10-02':'off','2027-10-03':'off','2027-10-04':'off','2027-10-05':'off','2027-10-06':'off','2027-10-07':'off',
    // 2028
    '2028-01-01':'off','2028-01-02':'off','2028-01-03':'off',
    '2028-01-25':'off','2028-01-26':'off','2028-01-27':'off','2028-01-28':'off','2028-01-29':'off','2028-01-30':'off','2028-01-31':'off',
    '2028-04-04':'off','2028-05-01':'off','2028-05-28':'off','2028-10-01':'off','2028-10-02':'off','2028-10-03':'off'
  }

  const SOLAR_FESTIVALS = {
    '01-01':'元旦', '03-08':'妇女节', '05-01':'劳动节', '05-04':'青年节',
    '06-01':'儿童节', '09-10':'教师节', '10-01':'国庆节'
  }

  const HOLIDAY_SCENES = {
    newyear:         { key:'newyear',         badge:'元旦',     title:'岁朝初日', note:'新岁启封，万象更新。' },
    spring_festival: { key:'spring_festival', badge:'春节',     title:'岁夜华灯', note:'爆竹声里迎新岁，万户千门入暖春。' },
    lantern:         { key:'lantern',         badge:'元宵',     title:'上元灯月', note:'东风夜放花千树，火树银花合。' },
    qingming:        { key:'qingming',        badge:'清明',     title:'烟雨纸鸢', note:'梨花风起正清明，柳丝轻拂远山青。' },
    dragon_boat:     { key:'dragon_boat',     badge:'端午',     title:'蒲艾竞渡', note:'轻汗微微透碧纨，粽香十里水云宽。' },
    qixi:            { key:'qixi',            badge:'七夕',     title:'银汉鹊桥', note:'天阶夜色凉如水，卧看牵牛织女星。' },
    mid_autumn:      { key:'mid_autumn',      badge:'中秋',     title:'桂魄满月', note:'海上生明月，天涯共此时。' },
    chongyang:       { key:'chongyang',       badge:'重阳',     title:'登高秋菊', note:'遥知兄弟登高处，霜菊满山秋意长。' },
    winter_solstice: { key:'winter_solstice', badge:'冬至',     title:'寒梅一阳', note:'天时人事日相催，冬至阳生春又来。' }
  }

  const pad2 = n => String(n).padStart(2, '0')
  const formatDate = (y, m, d) => `${y}-${pad2(m)}-${pad2(d)}`

  function parseDateStr(str) {
    const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(str)
    if (!m) return null
    return { year: +m[1], month: +m[2], day: +m[3] }
  }

  function todayStr() {
    const d = new Date()
    return formatDate(d.getFullYear(), d.getMonth() + 1, d.getDate())
  }

  function dayNumber(y, m, d) {
    return Math.floor(Date.UTC(y, m - 1, d) / 86400000)
  }

  function termBoundary(year, index) {
    const y = year - 2000
    const correction = year === 2026 && index === 3 ? -1 : 0
    const day = Math.floor(y * 0.2422 + TERM_COEFF[index]) - Math.floor((index < 4 ? y - 1 : y) / 4) + correction
    return { year, month: (index >> 1) + 1, day }
  }

  function solarTermForDate(y, m, d) {
    const target = dayNumber(y, m, d)
    let index = 23
    while (index >= 0) {
      const b = termBoundary(y, index)
      if (target >= dayNumber(b.year, b.month, b.day)) break
      index--
    }
    let termYear = y
    if (index < 0) { index = 23; termYear = y - 1 }
    const start = termBoundary(termYear, index)
    const next = index === 23 ? termBoundary(termYear + 1, 0) : termBoundary(termYear, index + 1)
    const startNum = dayNumber(start.year, start.month, start.day)
    const offset = target - startNum
    const pentadIdx = Math.min(2, Math.floor(offset / 5))
    return {
      index,
      name: TERM_NAMES[index],
      year: termYear,
      startDate: formatDate(start.year, start.month, start.day),
      nextDate: formatDate(next.year, next.month, next.day),
      dayOfTerm: offset + 1,
      isTermDay: offset === 0,
      pentadIndex: pentadIdx,
      pentadLabel: ['初候','二候','三候'][pentadIdx],
      pentadName: TERM_PENTADS[index][pentadIdx],
      note: TERM_NOTES[index]
    }
  }

  function solarTermDatesInYear(year) {
    return TERM_NAMES.map((name, index) => {
      const b = termBoundary(year, index)
      return { index, name, date: formatDate(b.year, b.month, b.day), note: TERM_NOTES[index] }
    })
  }

  function unpackLunarYear(ly) {
    const idx = ly - LUNAR_BASE
    if (idx < 0 || idx >= LUNAR_TABLE.length) return null
    const v = LUNAR_TABLE[idx]
    const nyMonth = (v >>> 22) & 0xf
    const nyDay = (v >>> 17) & 0x1f
    const leapMonth = (v >>> 13) & 0xf
    const mask = v & 0x1fff
    const monthCount = leapMonth > 0 ? 13 : 12
    const months = []
    let totalDays = 0
    for (let i = 0; i < monthCount; i++) {
      const days = (mask & (1 << i)) ? 30 : 29
      let monthNum = i + 1
      let isLeap = false
      if (leapMonth > 0) {
        if (i === leapMonth) { isLeap = true; monthNum = leapMonth }
        else if (i > leapMonth) { monthNum = i }
      }
      months.push({ month: monthNum, isLeap, days })
      totalDays += days
    }
    return { year: ly, nyNum: dayNumber(ly, nyMonth, nyDay), leapMonth, months, totalDays }
  }

  function sexagenary(offset) {
    const idx = ((offset % 60) + 60) % 60
    return STEMS[idx % 10] + BRANCHES[idx % 12]
  }

  function ganZhiYear(lunarYear) {
    return sexagenary(lunarYear - 4)
  }

  // R-2, S-2. Traditional GanZhi (stem-branch) calendar:
  // - Year pillar turns on 立春 (solar term index 2).
  // - Month pillar turns on the 12 节 (even solar term indices, 寅月 from 立春) via 五虎遁.
  // - Day pillar follows the unbroken 60-day cycle (1970-01-01 = 辛巳, index 17; 2024-01-01 = 甲子, index 0).
  function ganZhiForDate(y, m, d, term = solarTermForDate(y, m, d)) {
    const gzYear = term.index < 2 ? term.year - 1 : term.year
    const yearIndex = ((gzYear - 4) % 60 + 60) % 60
    const monthOrder = ((term.index >> 1) + 11) % 12
    const monthIndex = (((gzYear - 4) * 12 + 2 + monthOrder) % 60 + 60) % 60
    const dayIndex = ((dayNumber(y, m, d) + 17) % 60 + 60) % 60
    const year = sexagenary(yearIndex)
    const month = sexagenary(monthIndex)
    const day = sexagenary(dayIndex)
    return {
      year,
      month,
      day,
      yearIndex,
      monthIndex,
      dayIndex,
      fullLabel: `${year}年 ${month}月 ${day}日`
    }
  }

  function zodiacYear(lunarYear) {
    const offset = ((lunarYear - 4) % 12 + 12) % 12
    return ZODIAC[offset]
  }

  // R-3, S-8. An annual lunar reminder carries its own month/day, separate from its start date.
  function lunarLabel({ lunarMonth, lunarDay, lunarLeap }) {
    if (!LUNAR_MONTHS[lunarMonth] || !LUNAR_DAYS[lunarDay]) return ''
    return (lunarLeap ? '闰' : '') + LUNAR_MONTHS[lunarMonth] + '月' + LUNAR_DAYS[lunarDay]
  }

  function matchesLunar({ lunarMonth, lunarDay, lunarLeap }, lunar) {
    return !!lunar && lunar.month === lunarMonth && lunar.isLeap === !!lunarLeap &&
      lunar.day === Math.min(lunarDay, lunar.daysInMonth)
  }

  function lunarForDate(y, m, d) {
    const target = dayNumber(y, m, d)
    let ly = y
    let info = unpackLunarYear(ly)
    if (!info) return null
    if (target < info.nyNum) {
      ly = y - 1
      info = unpackLunarYear(ly)
      if (!info) return null
    }
    let rem = target - info.nyNum
    if (rem < 0 || rem >= info.totalDays) return null
    for (let i = 0; i < info.months.length; i++) {
      const mo = info.months[i]
      if (rem < mo.days) {
        const day = rem + 1
        const isLastDayOfYear = i === info.months.length - 1 && day === mo.days
        const monthText = (mo.isLeap ? '闰' : '') + LUNAR_MONTHS[mo.month] + '月'
        const dayText = LUNAR_DAYS[day]
        return {
          year: ly,
          month: mo.month,
          day,
          isLeap: mo.isLeap,
          daysInMonth: mo.days,
          isLastDayOfYear,
          ganZhi: ganZhiYear(ly),
          zodiac: zodiacYear(ly),
          monthText,
          dayText,
          shortLabel: day === 1 ? monthText : dayText,
          fullLabel: `${ganZhiYear(ly)}年${monthText}${dayText}`
        }
      }
      rem -= mo.days
    }
    return null
  }

  function lunarFestival(lunar) {
    if (!lunar || lunar.isLeap) return ''
    if (lunar.isLastDayOfYear) return '除夕'
    const key = `${lunar.month}-${lunar.day}`
    const map = {
      '1-1':'春节', '1-15':'元宵节', '2-2':'龙抬头', '5-5':'端午节',
      '7-7':'七夕', '7-15':'中元节', '8-15':'中秋节', '9-9':'重阳节',
      '12-8':'腊八节', '12-23':'小年'
    }
    return map[key] || ''
  }

  function sceneForDate(y, m, d, term, lunar, festName) {
    const md = `${pad2(m)}-${pad2(d)}`
    if (md === '01-01') return { ...HOLIDAY_SCENES.newyear, isHoliday: true, termIndex: term.index }
    if (lunar && !lunar.isLeap) {
      if (lunar.isLastDayOfYear || (lunar.month === 1 && lunar.day >= 1 && lunar.day <= 3)) {
        return {
          ...HOLIDAY_SCENES.spring_festival,
          badge: lunar.isLastDayOfYear ? '除夕' : (lunar.day === 1 ? '春节' : `正月初${'一二三'[lunar.day - 1]}`),
          isHoliday: true,
          termIndex: term.index
        }
      }
      if (lunar.month === 1 && lunar.day === 15) return { ...HOLIDAY_SCENES.lantern, isHoliday: true, termIndex: term.index }
      if (lunar.month === 5 && lunar.day === 5) return { ...HOLIDAY_SCENES.dragon_boat, isHoliday: true, termIndex: term.index }
      if (lunar.month === 7 && lunar.day === 7) return { ...HOLIDAY_SCENES.qixi, isHoliday: true, termIndex: term.index }
      if (lunar.month === 8 && lunar.day === 15) return { ...HOLIDAY_SCENES.mid_autumn, isHoliday: true, termIndex: term.index }
      if (lunar.month === 9 && lunar.day === 9) return { ...HOLIDAY_SCENES.chongyang, isHoliday: true, termIndex: term.index }
    }
    if (term.isTermDay && term.name === '清明') return { ...HOLIDAY_SCENES.qingming, isHoliday: true, termIndex: term.index }
    if (term.isTermDay && term.name === '冬至') return { ...HOLIDAY_SCENES.winter_solstice, isHoliday: true, termIndex: term.index }
    return {
      key: 'term_' + term.index,
      badge: term.name,
      title: `${term.name} · ${term.pentadLabel} · ${term.pentadName}`,
      note: term.note,
      isHoliday: false,
      termIndex: term.index,
      festival: festName || ''
    }
  }

  function dayInfo(dateStr) {
    const p = parseDateStr(dateStr)
    if (!p) return null
    const { year, month, day } = p
    const dt = new Date(year, month - 1, day)
    const weekday = dt.getDay()
    const term = solarTermForDate(year, month, day)
    const lunar = lunarForDate(year, month, day)
    const ganZhi = ganZhiForDate(year, month, day, term)
    const md = `${pad2(month)}-${pad2(day)}`
    const sFest = SOLAR_FESTIVALS[md] || ''
    const lFest = lunarFestival(lunar)
    const festival = lFest || sFest || (term.isTermDay ? term.name : '')
    const statutory = STATUTORY[dateStr] || ''
    const isWeekend = weekday === 0 || weekday === 6
    const scene = sceneForDate(year, month, day, term, lunar, festival)

    // Compact cell sub-label priority: lunar/solar festival > exact solar term > lunar day
    const cellLabel = lFest || sFest || (term.isTermDay ? term.name : (lunar ? lunar.shortLabel : ''))
    const cellLabelKind = (lFest || sFest) ? 'festival' : (term.isTermDay ? 'term' : 'lunar')

    return {
      date: dateStr,
      year, month, day,
      weekday,
      weekdayText: '星期' + WEEKDAYS[weekday],
      isWeekend,
      statutory, // 'off' | 'work' | ''
      term,
      lunar,
      ganZhi,
      festival,
      solarFestival: sFest,
      lunarFestival: lFest,
      cellLabel,
      cellLabelKind,
      scene
    }
  }

  function monthGrid(year, month) {
    const first = new Date(year, month - 1, 1)
    // Monday-first grid (0 = Mon ... 6 = Sun)
    const lead = (first.getDay() + 6) % 7
    const daysInMonth = new Date(year, month, 0).getDate()
    const totalCells = lead + daysInMonth > 35 ? 42 : 35
    const cells = []
    for (let i = 0; i < totalCells; i++) {
      const dt = new Date(year, month - 1, 1 - lead + i)
      const ds = formatDate(dt.getFullYear(), dt.getMonth() + 1, dt.getDate())
      const info = dayInfo(ds)
      cells.push({ ...info, inMonth: dt.getMonth() + 1 === month && dt.getFullYear() === year })
    }
    return cells
  }

  return Object.freeze({
    TERM_NAMES,
    TERM_NOTES,
    formatDate,
    parseDateStr,
    todayStr,
    solarTermForDate,
    solarTermDatesInYear,
    ganZhiForDate,
    lunarForDate,
    lunarLabel,
    matchesLunar,
    dayInfo,
    monthGrid
  })
})()
globalThis.LongeAlmanac = LongeAlmanac
if (typeof module !== 'undefined' && module.exports) module.exports = LongeAlmanac
