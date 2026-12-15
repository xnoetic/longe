import { byKey } from './terms.js'

// 每个词生成一个 <button class="term" data-fx>：字逐个包进 <i>，
// 需要的再加一层装饰（.fx）。动效只在出现时、悬停或聚焦时播一次。
const NS = 'http://www.w3.org/2000/svg'
const svg = (w, h, inner, cls = '') =>
  `<svg class="fx ${cls}" viewBox="0 0 ${w} ${h}" aria-hidden="true" preserveAspectRatio="none">${inner}</svg>`

// 六爻：自下而上，1 阳 0 阴。
function hexLines(lines, cls) {
  return lines.map((yang, i) => {
    const y = 20 - i * 3.6
    return yang
      ? `<rect class="${cls} l${i}" x="0" y="${y}" width="12" height="2"/>`
      : `<rect class="${cls} l${i}" x="0" y="${y}" width="5" height="2"/><rect class="${cls} l${i}" x="7" y="${y}" width="5" height="2"/>`
  }).join('')
}
const base = [1, 0, 1, 1, 0, 1]
const hex = (b) => `<svg class="fx hexa" viewBox="0 -1 12 24" aria-hidden="true"><g class="a">${hexLines(base, 'y')}</g>${b ? `<g class="b">${hexLines(b, 'y')}</g>` : ''}</svg>`

function dial() {
  let ticks = ''
  for (let i = 0; i < 24; i++)
    ticks += `<path d="${i === 20 ? 'M9 1v3.4' : 'M9 1.2v1.6'}" transform="rotate(${i * 15} 9 9)" ${i === 20 ? 'class="now"' : ''}/>`
  return `<svg class="fx dial" viewBox="0 0 18 18" aria-hidden="true"><g class="rot">${ticks}</g><circle cx="9" cy="9" r="2.2"/></svg>`
}

const deco = {
  focus: () => '<b class="fx corners"></b>',
  feed: () => '<b class="fx seed"></b>',
  check: () => '<b class="fx strike"></b>',
  twin: () => svg(60, 12, '<path class="p1" d="M2 2 C 20 12, 40 12, 58 4"/><path class="p2" d="M2 10 C 20 0, 40 0, 58 8"/>', 'under'),
  season: () => '<b class="fx wash"></b>',
  recoil: () => svg(60, 16, '<path d="M56 12 C 50 -2, 10 -2, 5 10"/><path class="tip" d="M2 6 L5 11 L10 8"/>', 'over'),
  hidden: () => '<b class="fx floor"></b>',
  hostguest: () => '<b class="fx dots"><s></s><s></s></b>',
  tiyong: () => '<b class="fx anchor"></b>',
  'hex-ben': () => hex(),
  'hex-hu': () => hex(),
  'hex-bian': () => hex([1, 0, 0, 1, 0, 1]),
  'hex-cuo': () => hex(base.map(v => 1 - v)),
  'hex-zong': () => hex(),
  nomore: () => '<b class="fx ghosts"><s></s><s></s></b>',
  uprise: () => '<b class="fx riser"></b>',
  pair: () => '<b class="fx pairs"><s></s><s></s></b>',
  depth: () => '<b class="fx gauge"><s></s><s></s><s></s><s></s><s></s></b>',
  remote: () => svg(80, 18, '<path d="M2 16 C 20 -4, 60 -4, 78 12"/>', 'far'),
  still: () => '<b class="fx echo"></b>',
  nine: () => '<b class="fx grid9">' + '<s></s>'.repeat(9) + '</b>',
  press: () => '<b class="fx jaws"><s></s><s></s></b>',
  entomb: () => '<b class="fx tomb"></b>',
  spark: () => '<b class="fx sparks"><s></s><s></s><s></s></b>',
  swap: () => '<b class="fx dots"><s></s><s></s></b>',
  eight: () => svg(16, 16, '<path d="M5 1h6l4 4v6l-4 4H5l-4-4V5z"/><path class="gate" d="M8 1v3"/>', 'octa'),
  ridge: () => svg(60, 10, '<path d="M0 9 L8 6 L13 7 L21 2 L27 5 L33 3 L40 7 L47 4 L53 6 L60 8"/>', 'under'),
  path: () => svg(70, 10, '<path d="M0 8 C 18 8, 22 2, 40 4 S 62 7, 70 5"/>', 'trail'),
  clearing: () => '<b class="fx halo"></b>',
  yiji: () => '<b class="fx yj"><s>宜</s><s>忌</s></b>',
  seal: () => '<b class="fx stamp">禁</b>',
  pardon: () => '<b class="fx strike"></b>',
  dial: () => dial(),
  remedy: () => '<b class="fx strike"></b>',
  balance: () => '<b class="fx beam"><s></s></b>',
  bridge: () => svg(60, 14, '<path d="M2 13 C 14 -2, 46 -2, 58 13"/>', 'over'),
  necessary: () => '<b class="fx pin"></b>',
  sufficient: () => '<b class="fx double"></b>',
  grid: () => '<b class="fx grid4"><s></s><s></s><s></s><s></s></b>',
  name: () => '<b class="fx brackets"><s>「</s><s>」</s></b>',
  tally: () => '',
  tally3: () => '',
  twohandles: () => '<b class="fx handles"><s></s><s></s></b>',
  trace: () => '<b class="fx echoes"></b>',
  tide: () => '<b class="fx water"><s></s></b>',
  four: () => '<b class="fx quad"><s></s><s></s><s></s><s></s></b>',
  octet: () => '<b class="fx ring8">' + '<s></s>'.repeat(8) + '</b>',
  layers: () => '<b class="fx under-layer"></b>',
  probe: () => '<b class="fx ripple"><s></s><s></s></b>',
  probe2: () => '<b class="fx ripple small"><s></s></b>',
  ground: () => '<b class="fx footing"></b>',
  reframe: () => '<b class="fx frame"></b>',
  blade: () => '<b class="fx edge"></b>',
  sequence: () => '<b class="fx steps3"><s></s><s></s><s></s></b>',
  reins: () => svg(60, 20, Array.from({ length: 6 }, (_, i) => `<path d="M${2 + i * 2} ${2 + i * 3} C 20 ${2 + i * 3}, 40 10, 58 10"/>`).join(''), 'reins'),
  abstain: () => '<b class="fx hollow"></b>'
}

// 首字带标记的（八步的序号、卦形、刻度）放在字前。
const prefix = new Set(['hex-ben', 'hex-hu', 'hex-bian', 'hex-cuo', 'hex-zong', 'dial', 'eight'])

export function term(key, opts = {}) {
  const t = byKey[key]
  const el = document.createElement(opts.tag || 'button')
  if (el.tagName === 'BUTTON') el.type = 'button'
  el.className = 'term'
  el.dataset.fx = t ? t.fx : 'plain'
  el.dataset.term = key
  if (t) el.dataset.school = t.school
  const chars = [...key].map((c, i) => `<i style="--i:${i}" data-c="${c}">${c}</i>`).join('')
  const step = t && t.fx.startsWith('step-') ? `<b class="fx num">${t.fx.slice(5)}</b>` : ''
  const extra = t && deco[t.fx] ? deco[t.fx]() : ''
  el.style.setProperty('--n', [...key].length)
  el.innerHTML = prefix.has(t?.fx) ? extra + `<span class="w">${chars}</span>`
    : step + `<span class="w">${chars}</span>` + extra
  if (t) el.setAttribute('aria-label', `${key}：${t.plain}`)
  return el
}

// 重播：去掉再加回 play，强制重排一次。
const timers = new WeakMap()
export function play(el) {
  if (matchMedia('(prefers-reduced-motion: reduce)').matches) return
  el.classList.remove('play')
  void el.offsetWidth
  el.classList.add('play')
  clearTimeout(timers.get(el))
  timers.set(el, setTimeout(() => el.classList.remove('play'), 2400))
}

export function wire(root) {
  root.addEventListener('pointerover', e => {
    const t = e.target.closest?.('.term')
    if (t && !t.contains(e.relatedTarget)) play(t)
  })
  root.addEventListener('focusin', e => {
    const t = e.target.closest?.('.term')
    if (t) play(t)
  })
}

export { NS }

// —— 绚烂入场：字先在卦名、干支、卦符间乱跳，四散季色碎光，一圈光环荡开，
//    约 0.6 秒后落定，再接上这个词自己的稳健动效。悬停只放稳健的那一段。 ——
const pool = [...'乾坤震巽坎离艮兑甲乙丙丁戊己庚辛壬癸子丑寅卯辰巳午未申酉戌亥元亨利贞'].concat(
  Array.from({ length: 64 }, (_, i) => String.fromCodePoint(0x4DC0 + i)))
const pick = a => a[Math.floor(Math.random() * a.length)]
let layer
function sparkLayer() {
  if (layer?.isConnected) return layer
  layer = document.createElement('div')
  layer.className = 'sparkLayer'
  layer.setAttribute('aria-hidden', 'true')
  document.body.append(layer)
  return layer
}
function seasonColors() {
  const cs = getComputedStyle(document.documentElement)
  const v = n => cs.getPropertyValue(n).trim()
  const tone = v('--tone'), ochre = v('--ochre'), mist = v('--mist')
  // 季色为底，再向金、青、紫三方推出几分艳色，只亮这一瞬。
  return [v('--term'), tone, ochre, mist,
    `color-mix(in oklch,${ochre} 55%,#ffc21a)`, `color-mix(in oklch,${tone} 50%,#1ec8e0)`,
    `color-mix(in oklch,${tone} 45%,#c04ee8)`, `color-mix(in oklch,${ochre} 50%,#ff4f6a)`]
}
const burstState = new WeakMap()
function cancelBurst(el) {
  const prev = burstState.get(el)
  if (!prev) return
  for (const id of prev.timeouts) clearTimeout(id)
  for (const id of prev.intervals) clearInterval(id)
  for (const c of el.querySelectorAll('.w i')) {
    if (c.dataset.c) c.textContent = c.dataset.c
    c.classList.remove('scramble')
    c.style.color = c.style.width = c.style.textAlign = ''
  }
  burstState.delete(el)
}
export function burst(el, delay = 0) {
  cancelBurst(el)
  const reduce = matchMedia('(prefers-reduced-motion: reduce)').matches
  if (reduce || document.documentElement.dataset.entrance === 'calm' || !el.isConnected) {
    const id = setTimeout(() => { if (el.isConnected) play(el) }, delay)
    burstState.set(el, { timeouts: [id], intervals: [] })
    return
  }
  const state = { timeouts: [], intervals: [] }
  burstState.set(el, state)
  const startId = setTimeout(() => {
    if (!el.isConnected || burstState.get(el) !== state) return
    const r = el.getBoundingClientRect()
    if (!r.width || r.bottom < 0 || r.top > innerHeight) { play(el); return }
    const colors = seasonColors()
    // 1. 字：乱跳后逐个落定。原字取自 data-c，连续触发不会把乱跳卦符锁成正文。
    const chars = [...el.querySelectorAll('.w i')]
    chars.forEach((c, i) => {
      const real = c.dataset.c || c.textContent
      c.dataset.c = real
      c.textContent = real
      // 乱跳时锁住字宽，免得整行跟着抖。
      c.style.width = c.getBoundingClientRect().width + 'px'
      c.style.textAlign = 'center'
      let n = 0
      const stop = 5 + i * 2
      const tick = setInterval(() => {
        if (!el.isConnected || burstState.get(el) !== state || ++n >= stop) {
          clearInterval(tick)
          c.textContent = real
          c.classList.remove('scramble')
          return
        }
        c.textContent = pick(pool)
        c.classList.add('scramble')
        c.style.color = pick(colors)
      }, 42)
      state.intervals.push(tick)
      const endChar = setTimeout(() => {
        clearInterval(tick)
        c.textContent = real
        c.classList.remove('scramble')
        c.style.color = c.style.width = c.style.textAlign = ''
      }, 42 * stop + 30)
      state.timeouts.push(endChar)
    })
    // 2. 整词：放大、旋、色相流转，回弹落定。
    el.animate([
      { transform: 'scale(1.7) rotate(-7deg)', filter: 'blur(1.5px) hue-rotate(0deg) saturate(2.2)', opacity: 0 },
      { transform: 'scale(1.25) rotate(4deg)', filter: 'blur(0) hue-rotate(140deg) saturate(2)', opacity: 1, offset: .35 },
      { transform: 'scale(.94) rotate(-1deg)', filter: 'hue-rotate(300deg) saturate(1.4)', offset: .7 },
      { transform: 'none', filter: 'none', opacity: 1 }
    ], { duration: 560, easing: 'cubic-bezier(.2,.9,.25,1)' })
    el.animate([
      { textShadow: `0 0 10px ${colors[2]}, 0 0 2px #fff` },
      { textShadow: `0 0 8px ${colors[3]}, 0 0 1px #fff`, offset: .5 },
      { textShadow: '0 0 0 transparent' }
    ], { duration: 640, easing: 'ease-out' })
    // 3. 碎光与卦符四散。
    const box = sparkLayer(), cx = r.left + r.width / 2, cy = r.top + r.height / 2
    const ring = document.createElement('i')
    ring.className = 'spark ring'
    ring.style.cssText = `left:${cx}px;top:${cy}px;border-color:${colors[1]}`
    box.append(ring)
    ring.animate([{ transform: 'translate(-50%,-50%) scale(.2)', opacity: .9 }, { transform: 'translate(-50%,-50%) scale(3.6)', opacity: 0 }],
      { duration: 620, easing: 'cubic-bezier(.1,.7,.3,1)' }).onfinish = () => ring.remove()
    const ring2 = document.createElement('i')
    ring2.className = 'spark ring dashed'
    ring2.style.cssText = `left:${cx}px;top:${cy}px;border-color:${colors[4]}`
    box.append(ring2)
    ring2.animate([{ transform: 'translate(-50%,-50%) scale(.4) rotate(0)', opacity: 1 }, { transform: 'translate(-50%,-50%) scale(2.6) rotate(120deg)', opacity: 0 }],
      { duration: 700, delay: 70, easing: 'cubic-bezier(.2,.7,.3,1)', fill: 'backwards' }).onfinish = () => ring2.remove()
    const count = 26 + Math.round(Math.random() * 8)
    for (let k = 0; k < count; k++) {
      const p = document.createElement('i')
      const glyph = k % 4 === 0
      p.className = 'spark ' + (glyph ? 'glyph' : k % 3 ? 'dot' : 'line')
      if (glyph) p.textContent = pick(pool)
      const color = pick(colors)
      p.style.cssText = `left:${cx}px;top:${cy}px;${glyph ? 'color' : 'background'}:${color}`
      box.append(p)
      const a = (k / count) * Math.PI * 2 + Math.random() * .5
      const d = 26 + Math.random() * 54 + r.width * .4
      const dx = Math.cos(a) * d, dy = Math.sin(a) * d * .7
      const rot = a * 180 / Math.PI
      p.animate([
        { transform: `translate(-50%,-50%) rotate(${rot}deg) scale(.4)`, opacity: 1 },
        { transform: `translate(calc(-50% + ${dx * .7}px),calc(-50% + ${dy * .7}px)) rotate(${rot + 90}deg) scale(1.1)`, opacity: 1, offset: .45 },
        { transform: `translate(calc(-50% + ${dx}px),calc(-50% + ${dy + 6}px)) rotate(${rot + 160}deg) scale(.3)`, opacity: 0 }
      ], { duration: 520 + Math.random() * 260, easing: 'cubic-bezier(.15,.8,.3,1)', delay: Math.random() * 60 }).onfinish = () => p.remove()
    }
    // 4. 落定后，播这个词自己的章法动效。
    const playId = setTimeout(() => { if (el.isConnected && burstState.get(el) === state) play(el) }, 560)
    state.timeouts.push(playId)
  }, delay)
  state.timeouts.push(startId)
}
