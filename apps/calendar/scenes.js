// D-121, Calendar R-2. 岁时画景：24 节气与 9 个节日，离线画在瓷面上，日间青绿设色，夜间霁蓝描金。
// 山石逐像素由确定的噪声算出墨量，画布其余处透明，露出底下的瓷面当留白；同一天永远是同一幅。
// 只在换景、换深浅色或换尺寸时画一次，不发网络请求，没有逐帧动画。
const LongeCalendarScenes = (() => {
  // 每个节气一幅：[主峰位置, 峰高, 远山起伏, 水位, 点景]，按 almanac.js 的节气顺序，从小寒起。
  const STUDIES = [
    [.62, .74, .60, .76, 'frost'],  [.70, .82, .66, .80, 'ice'],
    [.56, .60, .52, .76, 'buds'],   [.66, .64, .62, .77, 'rain'],
    [.72, .70, .56, .77, 'peach'],  [.58, .62, .54, .75, 'swallow'],
    [.66, .66, .60, .76, 'willow'], [.74, .72, .54, .78, 'petals'],
    [.60, .68, .58, .76, 'leaves'], [.70, .60, .56, .74, 'lotusbud'],
    [.64, .56, .50, .72, 'grain'],  [.70, .70, .54, .77, 'sun'],
    [.58, .58, .52, .73, 'lotus'],  [.72, .78, .64, .78, 'storm'],
    [.62, .64, .58, .76, 'clouds'], [.70, .66, .56, .76, 'sails'],
    [.60, .56, .50, .74, 'reeds'],  [.68, .60, .52, .75, 'moon'],
    [.62, .72, .60, .77, 'maple'],  [.72, .76, .62, .78, 'geese'],
    [.60, .80, .64, .79, 'pine'],   [.68, .74, .62, .78, 'snow'],
    [.62, .84, .68, .80, 'snow'],   [.70, .72, .60, .78, 'plum']
  ]
  const HOLIDAY = {
    newyear: [.60, .66, .56, .77, 'sunrise'], spring_festival: [.64, .60, .54, .78, 'lanterns'],
    lantern: [.62, .58, .52, .72, 'riverlamps'], qingming: [.64, .66, .60, .76, 'kite'],
    dragon_boat: [.70, .60, .52, .70, 'dragonboat'], qixi: [.66, .50, .46, .82, 'milkyway'],
    mid_autumn: [.58, .52, .48, .76, 'fullmoon'], chongyang: [.66, .82, .62, .80, 'chrysanthemum'],
    winter_solstice: [.68, .74, .62, .78, 'plum']
  }

  // 设色由春到冬：远山、峰顶（石青）、山腰（石绿）、山脚（赭石）。夜间用银青，山脊描金。
  const DAY = [
    { far: 0x93b4bf, top: 0x2c7a80, mid: 0x5fa287, foot: 0xd0b98a, dot: 0x1f5a58, line: 0x1f4d55 },
    { far: 0x86aebd, top: 0x1c6a80, mid: 0x3b8f79, foot: 0xc3b67c, dot: 0x17534f, line: 0x17475a },
    { far: 0xa0b3bf, top: 0x3d6d88, mid: 0xa2824f, foot: 0xdba56b, dot: 0x6b3f22, line: 0x3a4b5c },
    { far: 0xaab9c5, top: 0x46657f, mid: 0x7b94a8, foot: 0xc4ced6, dot: 0x2c4356, line: 0x2f475c }
  ]
  const NIGHT = [
    { far: 0x3f6478, top: 0x9ccbc6, mid: 0x4f8b8c, foot: 0x2b4a5c, dot: 0xb8dcd2, line: 0xe6c583 },
    { far: 0x3b6179, top: 0x93c6cf, mid: 0x43808f, foot: 0x274659, dot: 0xabd6d4, line: 0xe6c583 },
    { far: 0x465d74, top: 0xb4bfc8, mid: 0x7c7a78, foot: 0x3a4355, dot: 0xe2bd8c, line: 0xeac27c },
    { far: 0x43596f, top: 0xb4cbdb, mid: 0x647f98, foot: 0x31435a, dot: 0xd2e2ee, line: 0xe0c48c }
  ]
  const INK = {
    day: { cinnabar: '#b83a28', gold: '#bd8a34', jade: '#3f7f6d', bark: '#4b3b35', ink: '#2b4450', snow: '#ffffff', blossom: '#d4604f', moon: '#f0cf86' },
    night: { cinnabar: '#ef8069', gold: '#ebc884', jade: '#8fc9b4', bark: '#b79f86', ink: '#c9dbe6', snow: '#f2f8ff', blossom: '#f39a86', moon: '#f7e6ba' }
  }

  const clamp = (v, lo = 0, hi = 1) => v < lo ? lo : v > hi ? hi : v
  const mix = (a, b, t) => a + (b - a) * t
  const ease = (a, b, v) => { const t = clamp((v - a) / (b - a)); return t * t * (3 - 2 * t) }
  const rgb = hex => [hex >> 16, hex >> 8 & 255, hex & 255]

  function field(seed) {
    let s = seed >>> 0
    const rand = () => { s = (Math.imul(s, 1664525) + 1013904223) >>> 0; return s / 4294967296 }
    const grid = new Float32Array(256), perm = new Uint8Array(512)
    for (let i = 0; i < 256; i++) { grid[i] = rand(); perm[i] = i }
    for (let i = 255; i > 0; i--) { const j = rand() * (i + 1) | 0, t = perm[i]; perm[i] = perm[j]; perm[j] = t }
    for (let i = 0; i < 256; i++) perm[256 + i] = perm[i]
    const line = x => {
      const i = Math.floor(x), f = x - i, u = f * f * (3 - 2 * f)
      return mix(grid[perm[i & 255]], grid[perm[i + 1 & 255]], u)
    }
    const plane = (x, y) => {
      const xi = Math.floor(x), yi = Math.floor(y), fx = x - xi, fy = y - yi
      const u = fx * fx * (3 - 2 * fx), v = fy * fy * (3 - 2 * fy)
      const a = perm[xi & 255], b = perm[xi + 1 & 255], y0 = yi & 255, y1 = yi + 1 & 255
      return mix(mix(grid[perm[a + y0]], grid[perm[b + y0]], u), mix(grid[perm[a + y1]], grid[perm[b + y1]], u), v)
    }
    return { rand, line, plane }
  }

  /**
   * 画一幅。options.quiet 是左边留白的宽度比例（题款压在上面），缩略图传 0。
   * 画布按显示尺寸乘屏幕倍数取像素，未着墨处完全透明。
   */
  function paintScene(canvas, scene, dark, options = {}) {
    if (!canvas || !scene) return
    const ctx = canvas.getContext('2d')
    if (!ctx) return
    const box = canvas.getBoundingClientRect()
    const w = Math.max(64, Math.round(options.width || box.width || canvas.width / 2))
    const h = Math.max(40, Math.round(options.height || box.height || canvas.height / 2))
    const dpr = Math.min(2, window.devicePixelRatio || 2)
    const W = Math.round(w * dpr), H = Math.round(h * dpr)
    if (canvas.width !== W || canvas.height !== H) { canvas.width = W; canvas.height = H }

    const term = typeof scene.termIndex === 'number' ? scene.termIndex % 24 : 0
    const season = Math.floor((term + 22) % 24 / 6)
    const [peak, height, relief, level, motif] = scene.isHoliday && HOLIDAY[scene.key] || STUDIES[term]
    const tone = (dark ? NIGHT : DAY)[season], ink = dark ? INK.night : INK.day
    let seed = 4219 + term * 137
    for (const c of scene.key || '') seed = Math.imul(seed, 31) + c.charCodeAt(0) >>> 0
    const { rand, line, plane } = field(seed)
    const quiet = clamp(options.quiet || 0, 0, .7)
    const k = H / 150            // 笔触跟着画幅高度走，缩略图里的线不会显得粗
    const water = H * level
    const snowy = motif === 'snow' || motif === 'ice' || motif === 'frost'
    const place = t => (quiet + (1 - quiet) * t) * W   // 画面坐标 0..1 换成像素

    // 着墨缓冲，按预乘透明度累加
    const R = new Float32Array(W * H), G = new Float32Array(W * H), B = new Float32Array(W * H), A = new Float32Array(W * H)
    const lay = (i, r, g, b, a) => {
      const left = 1 - a
      R[i] = R[i] * left + r * a; G[i] = G[i] * left + g * a; B[i] = B[i] * left + b * a; A[i] = A[i] * left + a
    }

    // ---- 雪天先染天色，雪山靠留白显出来 ----
    if (snowy) {
      const [r, g, b] = rgb(dark ? 0x34506a : 0x7f9bb0)
      for (let y = 0; y < water; y++) for (let x = 0; x < W; x++) {
        const cloud = plane(x / (120 * k), y / (34 * k)) * .7 + plane(x / (44 * k) + 5, y / (15 * k)) * .3
        const a = (.16 + .30 * cloud) * (1 - ease(.34, 1, y / water) * .62)
        lay(y * W + x, r, g, b, a * (dark ? .95 : .86))
      }
    }

    // ---- 日月，画在群山后面 ----
    const orb = {
      sun: [.34, .30, 9, 0xd9583f, .82, 0xf0a068], sunrise: [.30, .52, 14, 0xd2452f, .92, 0xf0a868],
      moon: [.32, .27, 10, 0xf0d9a0, .95, 0xf0d9a0], fullmoon: [.34, .33, 19, 0xf4dca0, .97, 0xf2d79c],
      riverlamps: [.30, .24, 11, 0xf4dca0, .95, 0xf2d79c], plum: [.26, .30, 7, 0xd9583f, .62, 0xeda980]
    }[motif]
    if (orb) {
      const [cx, cy, cr, body, strength, halo] = orb
      const ox = place(cx), oy = H * cy, r = cr * k, [br, bg, bb] = rgb(dark && motif !== 'sun' && motif !== 'sunrise' && motif !== 'plum' ? 0xf8e9c2 : body), [hr, hg, hb] = rgb(halo)
      const reach = r * (motif === 'fullmoon' ? 4.6 : 4)
      for (let y = Math.max(0, oy - reach | 0); y < Math.min(H, oy + reach); y++)
        for (let x = Math.max(0, ox - reach | 0); x < Math.min(W, ox + reach); x++) {
          const d = Math.hypot(x - ox, y - oy), i = y * W + x
          const glow = Math.pow(clamp(1 - d / reach), 2.2) * (dark ? .34 : .26)
          if (glow > .002) lay(i, hr, hg, hb, glow)
          const disc = clamp(r - d + .5) * strength
          if (disc > 0) lay(i, br, bg, bb, disc * (.88 + .12 * plane(x / (7 * k), y / (7 * k))))
        }
    }

    // ---- 群山，由远及近。近山先把身后的远山遮成留白，再上色 ----
    function ridge(peaks, base, amp, rough) {
      const y = new Float32Array(W), shift = rand() * 60
      for (let x = 0; x < W; x++) {
        const t = (x / W - quiet) / (1 - quiet), span = t * (1 - quiet) * W / H   // 以画幅高度为单位的横向位置
        let lift = 0
        for (const [c, a, s] of peaks) {
          const v = a * Math.exp(-Math.pow(Math.abs(t - c) / s, 1.45) * 1.7)
          lift = Math.max(lift, v) + .22 * Math.min(lift, v)
        }
        const lump = 1 - Math.abs(2 * line(shift + span * 7.5) - 1)      // 矾头：圆顶、谷深
        const crag = line(shift + 20 + span * 17) - .5, grit = line(shift + 40 + span * 46) - .5
        lift *= 1 + rough * (.34 * (lump - .5) + .20 * crag + .07 * grit)
        y[x] = amp * (lift + .018 * (line(shift + span * 5) + .4))
      }
      // 山尖不出画幅，上面总留一段天
      const tallest = y.reduce((a, b) => Math.max(a, b), 0), room = base - H * .085, fit = tallest > room ? room / tallest : 1
      for (let x = 0; x < W; x++) y[x] = base - y[x] * fit
      return y
    }

    function mountain(edge, base, amp, { alpha, cover, far = 0, fall = 1, veil = .8 }) {
      const [tr, tg, tb] = rgb(tone.top), [mr, mg, mb] = rgb(tone.mid), [fr, fg, fb] = rgb(tone.foot)
      const [dr, dg, db] = rgb(tone.far), [lr, lg, lb] = rgb(tone.line)
      const fx = 1 / (13 * k), fy = 1 / (42 * k), lean = 3.2 * k, bank = rand() * 90
      const floor = Math.min(H, water + 2 * k)
      for (let x = 0; x < W; x++) {
        const top = edge[x], here = base - top
        if (here < .6 * k) continue
        const slope = clamp((edge[Math.min(W - 1, x + 5)] - edge[Math.max(0, x - 5)]) / (9 * k), -1, 1)
        const wide = Math.max(here, amp * .34)
        // 山脊按陡缓算覆盖率，斜线不出锯齿；快到水边的薄处化进雾里
        const steep = Math.hypot(1, (edge[Math.min(W - 1, x + 1)] - edge[Math.max(0, x - 1)]) / 2)
        const thin = ease(1 * k, 13 * k, here), sway = 20 * k * (line(x / (44 * k) + bank) - .5)
        for (let y = Math.max(0, Math.floor(top)); y < floor; y++) {
          const d = y + .5 - top
          if (d <= 0) continue
          const i = y * W + x, t = d / wide, cov = Math.min(1, d / steep) * thin
          // 遮住后面的山，露出瓷面
          const hide = cover * clamp(d / (5 * k)) * (1 - ease(.86, 1.12, t))
          if (hide > 0) { R[i] *= 1 - hide; G[i] *= 1 - hide; B[i] *= 1 - hide; A[i] *= 1 - hide }
          const body = 1 - ease(.12, fall, t)
          // 披麻皴：纹理顺着山势往下斜
          const u = x - slope * d * .55
          const fold = plane(u * fx, d * fy), hair = plane(u * fx * 2.9 + 9, d * fy * 2.1)
          const lit = plane((u - lean) * fx, d * fy) - plane((u + lean) * fx, d * fy)
          let load = snowy && !far
            ? dark ? clamp(1 - ease(.30, 1.05, t)) * clamp(.52 + (fold - .5) * 1.5 + (hair - .5) * .5 - slope * .22)
              : body * clamp((.52 - fold) * 1.7 + (.48 - hair) * .6 + slope * .20 + .12)
            : body * (.66 + .62 * (fold - .5) + .34 * (hair - .5) - lit * .72 + slope * .10)
          // 山间云气
          const mist = ease(.36, .74, plane(x / (62 * k) + bank, (y + sway) / (15 * k)) * .7 + plane(x / (24 * k) + bank, (y + sway * 1.7) / (9 * k)) * .3)
          const band = Math.exp(-Math.pow((y - (base - amp * .30)) / (amp * .30 + 6 * k), 2))
          load = clamp(load) * (1 - veil * mist * band)
          let r, g, b
          if (far) { r = dr; g = dg; b = db }
          else {
            const a1 = ease(.04, .46, t + (fold - .5) * .34), a2 = ease(.40, .96, t + (hair - .5) * .30)
            r = mix(mix(tr, mr, a1), fr, a2); g = mix(mix(tg, mg, a1), fg, a2); b = mix(mix(tb, mb, a1), fb, a2)
            const warm = clamp(lit * 1.5) * .42
            r = mix(r, fr, warm); g = mix(g, fg, warm); b = mix(b, fb, warm)
          }
          const paint = load * alpha * cov
          if (paint > .003) lay(i, r, g, b, paint)
          // 山脊一笔，有粗细；夜里是描金
          const pen = Math.exp(-d / ((.7 + .9 * line(x / (17 * k) + bank)) * k)) * (far ? .16 : dark ? .74 : .46) * (.45 + .75 * line(x / (31 * k) + 7 + bank)) * cov
          if (pen > .02) lay(i, lr, lg, lb, clamp(pen))
        }
      }
    }

    const side = peak > .64 ? -1 : 1
    const farEdge = ridge([[peak + side * .46, .62, .26], [peak + side * .24, .50, .20], [peak - side * .30, .56, .24]], water - 4 * k, H * .56 * relief, .8)
    mountain(farEdge, water - 4 * k, H * .50 * relief, { alpha: dark ? .52 : .50, cover: .5, far: 1, fall: .92, veil: .9 })
    const midEdge = ridge([[peak + side * .30, .74, .15], [peak + side * .43, .56, .12], [peak - side * .24, .52, .13]], water - 1 * k, H * .66 * relief, 1)
    mountain(midEdge, water - 1 * k, H * .62 * relief, { alpha: dark ? .60 : .62, cover: .92, fall: .98 })
    const mainEdge = ridge([[peak, 1, .115], [peak - side * .085, .74, .075], [peak + side * .10, .66, .085], [peak + side * .185, .40, .07], [peak - side * .17, .36, .08]], water + 1 * k, H * height, 1)
    mountain(mainEdge, water + 1 * k, H * height, { alpha: dark ? .86 : .92, cover: .97, fall: 1.02 })
    const frontEdge = ridge([[peak + side * .21, .84, .13], [peak + side * .04, .34, .10], [peak - side * .13, .56, .12], [peak - side * .26, .26, .10]], water + 3 * k, H * height * .50, 1.05)
    mountain(frontEdge, water + 3 * k, H * height * .46, { alpha: dark ? .84 : .9, cover: .98, fall: 1.12, veil: .72 })
    const nearAt = side > 0 ? .98 : .06
    const nearEdge = ridge([[nearAt, .70, .13], [nearAt - side * .13, .40, .08]], water + 5 * k, H * .50, 1.1)
    if (quiet < .1 || side > 0) mountain(nearEdge, water + 5 * k, H * .44, { alpha: dark ? .92 : 1, cover: .98, fall: 1.1, veil: .5 })

    // ---- 水中倒影，越往下越淡 ----
    for (let y = Math.ceil(water + 2 * k); y < H; y++) {
      const down = y - water, from = Math.round(water - down * 1.5), fade = Math.pow(1 - down / (H - water + 1), 1.4) * (dark ? .30 : .26)
      if (from < 0 || fade < .01) continue
      for (let x = 0; x < W; x++) {
        const dx = Math.round((plane(x / (26 * k), y / (2.4 * k)) - .5) * 13 * k)
        const s = from * W + clamp(x + dx, 0, W - 1), a = A[s] * fade
        if (a < .004) continue
        const i = y * W + x, inv = 1 / A[s]
        lay(i, R[s] * inv, G[s] * inv, B[s] * inv, a)
      }
    }

    // ---- 边缘化进瓷面 ----
    const image = ctx.createImageData(W, H), out = image.data
    for (let y = 0; y < H; y++) {
      const foot = 1 - ease(.84, 1, y / H)
      for (let x = 0; x < W; x++) {
        const i = y * W + x, a = A[i]
        if (a < .003) continue
        const hush = quiet ? ease(quiet - .10, quiet + .24, x / W) : snowy ? 1 : ease(0, .10, x / W) * (1 - ease(.93, 1, x / W) * .7)
        const j = i * 4, inv = 1 / a
        out[j] = R[i] * inv; out[j + 1] = G[i] * inv; out[j + 2] = B[i] * inv
        out[j + 3] = clamp(a * foot * hush) * 255
      }
    }
    ctx.setTransform(1, 0, 0, 1, 0, 0)
    ctx.clearRect(0, 0, W, H)
    ctx.putImageData(image, 0, 0)
    ctx.lineJoin = ctx.lineCap = 'round'

    // ================= 点景：以下都用笔画 =================
    const X = place, Y = t => H * t
    const dab = (x, y, rx, ry, turn, color, alpha) => {
      ctx.beginPath(); ctx.ellipse(x, y, Math.max(.2, rx), Math.max(.2, ry), turn, 0, Math.PI * 2)
      ctx.fillStyle = color; ctx.globalAlpha = alpha; ctx.fill()
    }
    const hair = (points, width, color, alpha) => {
      ctx.beginPath(); ctx.moveTo(points[0][0], points[0][1])
      for (let i = 1; i < points.length - 1; i++) {
        const mx = (points[i][0] + points[i + 1][0]) / 2, my = (points[i][1] + points[i + 1][1]) / 2
        ctx.quadraticCurveTo(points[i][0], points[i][1], mx, my)
      }
      const end = points[points.length - 1]
      ctx.lineTo(end[0], end[1])
      ctx.strokeStyle = color; ctx.lineWidth = width; ctx.globalAlpha = alpha; ctx.stroke()
    }
    // 有提按的一笔：沿曲线取点，两侧按粗细铺成一片
    const brush = (points, from, to, color, alpha) => {
      const path = [], n = 14
      for (let i = 0; i < points.length - 1; i++) {
        const p0 = points[Math.max(0, i - 1)], p1 = points[i], p2 = points[i + 1], p3 = points[Math.min(points.length - 1, i + 2)]
        for (let s = i ? 1 : 0; s <= n; s++) {
          const t = s / n, a = t * t, b = a * t
          const at = j => .5 * (2 * p1[j] + (p2[j] - p0[j]) * t + (2 * p0[j] - 5 * p1[j] + 4 * p2[j] - p3[j]) * a + (3 * p1[j] - p0[j] - 3 * p2[j] + p3[j]) * b)
          path.push([at(0), at(1)])
        }
      }
      const left = [], right = []
      for (let i = 0; i < path.length; i++) {
        const a = path[Math.max(0, i - 1)], b = path[Math.min(path.length - 1, i + 1)], t = i / (path.length - 1)
        const len = Math.hypot(b[0] - a[0], b[1] - a[1]) || 1
        const r = mix(from, to, t) * (.82 + .36 * line(i * .5 + path[0][0])) / 2
        const nx = -(b[1] - a[1]) / len * r, ny = (b[0] - a[0]) / len * r
        left.push([path[i][0] + nx, path[i][1] + ny]); right.push([path[i][0] - nx, path[i][1] - ny])
      }
      ctx.beginPath(); ctx.moveTo(left[0][0], left[0][1])
      for (const [x, y] of left) ctx.lineTo(x, y)
      for (const [x, y] of right.reverse()) ctx.lineTo(x, y)
      ctx.closePath(); ctx.fillStyle = color; ctx.globalAlpha = alpha; ctx.fill()
      return path
    }
    const css = hex => '#' + hex.toString(16).padStart(6, '0')
    const at = (edge, x) => edge[clamp(Math.round(x), 0, W - 1)]

    // 苔点沿山脊落下，树丛在近岸
    const moss = (edge, count, from, to, size, alpha) => {
      for (let i = 0; i < count; i++) {
        const x = X(mix(from, to, rand())), top = at(edge, x)
        if (water - top < 5 * k) continue
        const y = top + rand() * rand() * 16 * k
        dab(x, y, (size * .7 + rand() * size * .6) * k, (size * .5 + rand() * .3) * k, (rand() - .5) * .8, css(tone.dot), alpha * (.55 + rand() * .45))
      }
    }
    const grove = (cx, cy, size, color, count) => {
      for (let i = 0; i < count; i++) {
        const a = rand() * Math.PI * 2, r = Math.sqrt(rand())
        dab(cx + Math.cos(a) * r * size, cy + Math.sin(a) * r * size * .62, (1.1 + rand() * 1.5) * k, (.8 + rand()) * k, rand() * 3, color, dark ? .5 : .46)
      }
    }
    if (!snowy) {
      moss(mainEdge, 58, peak - .24, peak + .26, .75, dark ? .42 : .5)
      moss(frontEdge, 40, peak - .30, peak + .32, .8, dark ? .44 : .54)
      moss(midEdge, 26, .06, .96, .6, dark ? .30 : .34)
    } else moss(mainEdge, 16, peak - .2, peak + .22, .6, .34)

    const pine = (x, y, size, lean = 0) => {
      brush([[x, y], [x + lean * .4, y - size * .52], [x + lean, y - size]], 1.7 * k, .6 * k, ink.bark, .8)
      const layers = 5
      for (let i = 0; i < layers; i++) {
        const t = i / (layers - 1), cy = y - size * (.38 + .62 * t), cx = x + lean * (.38 + .62 * t), reach = size * (.40 - .27 * t)
        for (const dir of [-1, 1]) {
          const r = reach * (.8 + rand() * .4)
          brush([[cx, cy], [cx + dir * r * .55, cy - r * .12], [cx + dir * r, cy + r * .16]], 2.6 * k, .7 * k, css(tone.dot), dark ? .62 : .66)
          if (snowy) brush([[cx, cy - 1.4 * k], [cx + dir * r * .55, cy - r * .12 - 1.4 * k], [cx + dir * r * .9, cy + r * .1 - 1.2 * k]], 1.5 * k, .4 * k, ink.snow, dark ? .75 : .9)
        }
      }
    }
    const pavilion = (x, y, s) => {
      const c = dark ? ink.gold : css(tone.line)
      brush([[x - 7 * s, y - 7.4 * s], [x - 3 * s, y - 9.6 * s], [x, y - 13 * s]], 1.1 * s, 1.3 * s, c, .85)
      brush([[x + 7 * s, y - 7.4 * s], [x + 3 * s, y - 9.6 * s], [x, y - 13 * s]], 1.1 * s, 1.3 * s, c, .85)
      hair([[x - 6.4 * s, y - 7.4 * s], [x, y - 7 * s], [x + 6.4 * s, y - 7.4 * s]], .9 * s, c, .8)
      for (const dx of [-4.4, 0, 4.4]) hair([[x + dx * s, y - 7 * s], [x + dx * s, y]], .7 * s, c, .72)
      hair([[x - 6 * s, y], [x + 6 * s, y]], 1 * s, c, .72)
      dab(x, y - 13.6 * s, .9 * s, .9 * s, 0, ink.cinnabar, .9)
    }
    const boat = (x, y, s, { sail = false, man = true } = {}) => {
      const c = dark ? ink.ink : css(tone.line)
      ctx.beginPath(); ctx.moveTo(x - 11 * s, y - 1.2 * s); ctx.quadraticCurveTo(x, y + 4 * s, x + 12 * s, y - 2.2 * s)
      ctx.quadraticCurveTo(x, y + .6 * s, x - 11 * s, y - 1.2 * s); ctx.closePath()
      ctx.fillStyle = c; ctx.globalAlpha = .86; ctx.fill()
      if (sail) {
        hair([[x + 1 * s, y], [x + .6 * s, y - 20 * s]], .8 * s, c, .8)
        ctx.beginPath(); ctx.moveTo(x + 1.2 * s, y - 19.5 * s); ctx.quadraticCurveTo(x + 11 * s, y - 12 * s, x + 9 * s, y - 3 * s); ctx.lineTo(x + 1.2 * s, y - 2.6 * s); ctx.closePath()
        ctx.fillStyle = dark ? ink.gold : '#c98f57'; ctx.globalAlpha = dark ? .66 : .62; ctx.fill()
        for (const dy of [-6.5, -10.5, -14.5]) hair([[x + 1.2 * s, y + dy * s], [x + (9.6 + dy * .22) * s, y + (dy + .6) * s]], .5 * s, c, .5)
      } else if (man) {
        ctx.beginPath(); ctx.moveTo(x - 5 * s, y); ctx.quadraticCurveTo(x - 4.4 * s, y - 5.4 * s, x + .4 * s, y - 5 * s); ctx.quadraticCurveTo(x + 2 * s, y - 3 * s, x + 2 * s, y); ctx.closePath()
        ctx.fillStyle = c; ctx.globalAlpha = .62; ctx.fill()
        dab(x + 5.6 * s, y - 4.6 * s, 1 * s, 1.9 * s, .1, c, .9)
        dab(x + 5.7 * s, y - 7 * s, 1.7 * s, .7 * s, .1, c, .9)
        hair([[x + 6 * s, y - 5 * s], [x + 12 * s, y - 8.6 * s], [x + 16 * s, y + 1.4 * s]], .5 * s, c, .55)
      }
      for (let i = 0; i < 3; i++) hair([[x - (13 - i * 2) * s, y + (4 + i * 2.4) * s], [x + (12 - i * 3) * s, y + (4 + i * 2.4) * s]], .55 * s, c, .26 - i * .06)
    }
    const bird = (x, y, s, color, alpha, tilt = 0) => {
      brush([[x - 5.4 * s, y - 1.6 * s + tilt], [x - 2.4 * s, y - 2.2 * s], [x, y]], .5 * s, 1.35 * s, color, alpha)
      brush([[x + 5.4 * s, y - 2.6 * s - tilt], [x + 2.2 * s, y - 2.4 * s], [x, y]], .5 * s, 1.35 * s, color, alpha)
    }
    const flower = (x, y, r, color, core, alpha) => {
      const turn = rand() * 2, squash = .74 + rand() * .26
      for (let p = 0; p < 5; p++) {
        const a = turn + p * Math.PI * .4
        dab(x + Math.cos(a) * r * .62, y + Math.sin(a) * r * .62 * squash, r * .56, r * .5 * squash, a, color, alpha * (.78 + rand() * .22))
      }
      dab(x, y, r * .24, r * .22, 0, core, .95)
    }
    // 从右上角探进来的一枝，花朵长在枝上
    const bough = (color, core, { size = 1, leaf = '', y0 = .20, blooms = 16 } = {}) => {
      const s = k * size, x0 = W + 6 * k, top = Y(y0)
      const twigs = [
        brush([[x0, top - 8 * s], [x0 - 34 * s, top + 3 * s], [x0 - 70 * s, top - 2 * s], [x0 - 116 * s, top + 15 * s]], 4 * s, .9 * s, ink.bark, .88),
        brush([[x0 - 38 * s, top + 3 * s], [x0 - 56 * s, top + 21 * s], [x0 - 84 * s, top + 32 * s]], 2.1 * s, .6 * s, ink.bark, .82),
        brush([[x0 - 68 * s, top - 2 * s], [x0 - 86 * s, top - 15 * s], [x0 - 108 * s, top - 17 * s]], 1.8 * s, .5 * s, ink.bark, .8),
        brush([[x0 - 20 * s, top - 1 * s], [x0 - 30 * s, top + 22 * s], [x0 - 42 * s, top + 36 * s]], 1.7 * s, .5 * s, ink.bark, .78)
      ]
      for (let i = 0; i < blooms; i++) {
        const twig = twigs[i % twigs.length], spot = twig[Math.floor(twig.length * (.22 + .76 * rand()))]
        const x = spot[0] + (rand() - .5) * 5 * s, y = spot[1] + (rand() - .5) * 5 * s
        if (leaf && rand() < .55) for (let q = 0; q < 3; q++) dab(x + (rand() - .5) * 9 * s, y + (rand() - .5) * 8 * s, 3.6 * s, 1.5 * s, rand() * 3, leaf, .6)
        if (rand() < .26) dab(x, y, 1.5 * s, 1.6 * s, 0, color, .92)
        else flower(x, y, (3 + rand() * 1.5) * s, color, core, .86)
      }
    }
    const willow = strands => {
      const c = ink.jade
      brush([[W + 4 * k, Y(-.04)], [W - 30 * k, Y(.05)], [W - 84 * k, Y(.02)]], 4.4 * k, 1 * k, ink.bark, .82)
      for (let i = 0; i < strands; i++) {
        const bunch = i % 5, x = W - (4 + Math.floor(i / 5) * 86 / Math.max(1, strands / 5 - 1) + bunch * 3.2 + rand() * 5) * k
        const long = H * (.20 + .46 * Math.pow(rand(), .8)), sway = (6 + rand() * 9 + long / H * 16) * k, soft = .34 + rand() * .34
        const path = [[x, Y(.015) + rand() * 6 * k], [x - sway * .10, long * .5], [x - sway, long]]
        hair(path, .55 * k, c, soft + .12)
        for (let t = .16 + rand() * .08; t < 1; t += .042 + rand() * .03) {
          const a = 1 - t, px = a * a * path[0][0] + 2 * a * t * path[1][0] + t * t * path[2][0], py = a * a * path[0][1] + 2 * a * t * path[1][1] + t * t * path[2][1]
          const dir = rand() < .5 ? -1 : 1, leaf = (1.5 + rand() * 1.1) * k
          dab(px + dir * leaf * .62, py + leaf * .7, leaf, .52 * k, dir > 0 ? 1.12 + rand() * .2 : 2.02 - rand() * .2, c, soft + .16)
        }
      }
    }
    const reeds = (from, to, count, head) => {
      for (let i = 0; i < count; i++) {
        const x = X(mix(from, to, (i + rand()) / count)), foot = H * (.93 + rand() * .08), long = H * (.15 + rand() * .22), sway = -(4 + rand() * 13) * k
        brush([[x, foot], [x + sway * .25, foot - long * .55], [x + sway, foot - long]], 1.2 * k, .5 * k, ink.jade, .6)
        if (head) for (let q = 0; q < 7; q++) dab(x + sway - q * .95 * k, foot - long + q * q * .22 * k - 1 * k, 1.7 * k, .95 * k, .5 + q * .06, head, dark ? .74 : .7)
        else if (rand() < .6) brush([[x + sway * .3, foot - long * .5], [x + sway * .3 - 7 * k, foot - long * .72], [x + sway * .3 - 13 * k, foot - long * .58]], 1.3 * k, .3 * k, ink.jade, .5)
      }
    }
    const pads = (spots, bud) => {
      for (const [t, y, s, open] of spots) {
        const x = X(t), cy = Y(y), r = s * k
        ctx.beginPath(); ctx.ellipse(x, cy, r, r * .34, 0, .28, Math.PI * 1.94); ctx.lineTo(x, cy); ctx.closePath()
        ctx.fillStyle = ink.jade; ctx.globalAlpha = dark ? .52 : .56; ctx.fill()
        for (let a = .5; a < 6; a += .72) hair([[x, cy], [x + Math.cos(a) * r * .86, cy + Math.sin(a) * r * .28]], .45 * k, dark ? ink.ink : '#ffffff', .34)
        if (!open) continue
        const fx = x + r * .42, fy = cy - open * k
        brush([[x + r * .3, cy], [fx + 1 * k, (cy + fy) / 2], [fx, fy]], 1.1 * k, .8 * k, ink.jade, .7)
        if (bud) { dab(fx, fy - 3 * k, 2.3 * k, 4.4 * k, .12, bud, .84); dab(fx - .7 * k, fy - 3.6 * k, .8 * k, 3 * k, .1, '#ffffff', .4) }
        else for (const [a, l] of [[-1.15, 7], [-.6, 8.4], [0, 9], [.6, 8.4], [1.15, 7]]) dab(fx + Math.sin(a) * l * .55 * k, fy - Math.cos(a) * l * .5 * k, 1.9 * k, l * .55 * k, a, ink.blossom, .74)
      }
    }
    const lantern = (x, y, r) => {
      const glow = ctx.createRadialGradient(x, y, r * .2, x, y, r * 3)
      glow.addColorStop(0, ink.cinnabar + (dark ? '66' : '33')); glow.addColorStop(1, ink.cinnabar + '00')
      ctx.beginPath(); ctx.arc(x, y, r * 3, 0, Math.PI * 2); ctx.fillStyle = glow; ctx.globalAlpha = 1; ctx.fill()
      hair([[x, 0], [x, y - r * 1.1]], .8 * k, ink.gold, .8)
      dab(x, y, r * 1.12, r * .92, 0, ink.cinnabar, .92)
      for (const q of [-.62, 0, .62]) { ctx.beginPath(); ctx.ellipse(x, y, Math.abs(q) * r * 1.12 || .3 * k, r * .9, 0, 0, Math.PI * 2); ctx.strokeStyle = ink.gold; ctx.lineWidth = .6 * k; ctx.globalAlpha = .5; ctx.stroke() }
      for (const q of [-1, 1]) hair([[x - r * .46, y + q * r * .94], [x + r * .46, y + q * r * .94]], 1.9 * k, ink.gold, .95)
      for (const q of [-1.6, 0, 1.6]) hair([[x + q * k * .5, y + r], [x + q * k, y + r * 1.95]], .8 * k, ink.cinnabar, .8)
      dab(x - r * .4, y - r * .36, r * .22, r * .3, .5, '#ffffff', .24)
    }
    // 飘的东西不落在题款上，越靠近文字越疏；缩略图没有题款，满幅都落
    const falling = (count, draw) => { for (let i = 0; i < count; i++) draw(X(quiet ? .08 + rand() ** .85 * .94 : -.08 + rand() * 1.1), rand() * H * .9) }

    // 水纹：几道极细的横线
    for (let i = 0; i < 15; i++) {
      const y = water + (H - water) * (.10 + .72 * rand()), x = X(rand()), long = (10 + rand() * 34) * k
      hair([[x, y], [x + long * .5, y + (rand() - .5) * 1.4 * k], [x + long, y]], .6 * k, dark ? ink.ink : css(tone.top), dark ? .22 : .24)
    }

    const shore = nearAt > .5 ? .80 : .22
    switch (motif) {
      case 'frost':
        reeds(.70, .99, 16); for (let i = 0; i < 26; i++) dab(X(.68 + rand() * .32), Y(.70 + rand() * .24), 1 * k, 1 * k, 0, ink.snow, .9)
        pine(X(.92), at(nearEdge, X(.92)) + 4 * k, 30 * k, -5 * k); break
      case 'ice':
        for (let i = 0; i < 6; i++) { const x = X(.14 + i * .15), y = Y(.86 + rand() * .07); hair([[x - 15 * k, y], [x - 3 * k, y - 2.4 * k], [x + 6 * k, y + 1.4 * k], [x + 18 * k, y - .8 * k]], .8 * k, dark ? ink.snow : css(tone.top), .4) }
        pine(X(.90), at(nearEdge, X(.90)) + 4 * k, 34 * k, 4 * k); pine(X(.96), at(nearEdge, X(.96)) + 5 * k, 25 * k, -3 * k); break
      case 'buds':
        reeds(.66, .98, 9); bough(ink.gold, ink.cinnabar, { size: .72, blooms: 13, y0: .16 })
        for (let i = 0; i < 3; i++) bird(X(.30 + i * .07), Y(.26 + i * .045), k * .9, ink.ink, .7); break
      case 'rain':
        falling(64, (x, y) => hair([[x, y], [x - 3.2 * k, y + (9 + rand() * 8) * k]], .55 * k, dark ? ink.ink : css(tone.line), dark ? .30 : .26))
        boat(X(.34), Y(.90), k * .95); reeds(.76, .99, 11); break
      case 'peach':
        bough(ink.blossom, ink.gold, { blooms: 26, leaf: ink.jade, y0: .22 })
        for (let i = 0; i < 2; i++) bird(X(.32 + i * .10), Y(.24 + i * .09), k * 1.1, ink.ink, .78, 1.4 * k); break
      case 'swallow':
        willow(25); for (const [x, y, s] of [[.30, .22, 1.35], [.42, .36, 1], [.22, .42, .85]]) {
          bird(X(x), Y(y), k * s, ink.ink, .86, -1.6 * k); brush([[X(x), Y(y)], [X(x) - 3 * k * s, Y(y) + 4 * k * s]], 1.3 * k * s, .3 * k, ink.ink, .8); brush([[X(x), Y(y)], [X(x) + .8 * k * s, Y(y) + 5 * k * s]], 1.3 * k * s, .3 * k, ink.ink, .8)
        } break
      case 'willow': willow(40); boat(X(.30), Y(.89), k * .95); break
      case 'petals':
        bough(ink.blossom, ink.gold, { blooms: 20, size: .92, leaf: ink.jade, y0: .14 })
        falling(22, (x, y) => dab(x, y, 2 * k, 1.2 * k, rand() * 3, ink.blossom, .56)); break
      case 'leaves':
        grove(X(shore), at(nearEdge, X(shore)) - 1 * k, 15 * k, ink.jade, 60); pavilion(X(.36), water + 1.5 * k, k * .95)
        reeds(.70, .99, 12); break
      case 'lotusbud': pads([[.30, .90, 13], [.46, .95, 10], [.66, .90, 16, 20], [.82, .94, 14, 15], [.94, .88, 11]], ink.blossom); break
      case 'grain':
        for (let i = 0; i < 34; i++) {
          const x = X(.40 + i * .0185), foot = H * 1.02, long = H * (.19 + rand() * .16), tip = x + (6 + rand() * 7) * k
          brush([[x, foot], [x + 1 * k, foot - long * .6], [tip, foot - long]], 1 * k, .5 * k, ink.gold, .66)
          for (let q = 0; q < 6; q++) dab(tip - q * .9 * k, foot - long + q * 1.9 * k, 1.05 * k, 2 * k, -.5, ink.gold, .84)
        } break
      case 'sun': grove(X(shore), at(nearEdge, X(shore)) - 1 * k, 17 * k, ink.jade, 74); boat(X(.48), Y(.90), k, { sail: true }); break
      case 'lotus': pads([[.20, .92, 11], [.36, .88, 15, 24], [.52, .95, 13], [.68, .89, 19, 30], [.84, .95, 16, 20], [.96, .88, 13]]); break
      case 'storm':
        for (const [x, y, s] of [[.16, .18, 1], [.34, .10, 1.3], [.52, .22, .9]]) for (let i = 0; i < 9; i++) dab(X(x) + (rand() - .5) * 52 * k * s, Y(y) + (rand() - .5) * 11 * k * s, (11 + rand() * 9) * k * s, (4 + rand() * 3) * k * s, 0, dark ? '#4c6478' : css(tone.top), .09)
        falling(40, (x, y) => hair([[x, y], [x - 6 * k, y + 14 * k]], .6 * k, dark ? ink.ink : css(tone.line), .26))
        grove(X(shore), at(nearEdge, X(shore)) - 1 * k, 16 * k, ink.jade, 64); break
      case 'clouds':
        for (const [x, y, s] of [[.22, .20, 1], [.44, .12, .8], [.30, .36, .7]]) for (const [dy, l] of [[0, 1], [3.4, .72], [6.4, .44]])
          hair([[X(x) - 34 * k * s * l, Y(y) + dy * k], [X(x) - 10 * k * s * l, Y(y) + (dy - 4) * k * s], [X(x) + 12 * k * s * l, Y(y) + (dy - 2.6) * k * s], [X(x) + 36 * k * s * l, Y(y) + dy * k]], 1.1 * k, dark ? ink.gold : css(tone.top), dark ? .42 : .34)
        falling(7, (x, y) => dab(x, y, 2.4 * k, 1.3 * k, rand() * 3, ink.gold, .7)); break
      case 'sails': boat(X(.28), Y(.87), k * .8, { sail: true }); boat(X(.48), Y(.92), k * 1.1, { sail: true }); break
      case 'reeds': reeds(.52, .99, 30, dark ? '#e9dcc2' : '#c9a77c'); for (let i = 0; i < 2; i++) bird(X(.24 + i * .09), Y(.24 + i * .07), k * 1.1, ink.ink, .74); break
      case 'moon': boat(X(.36), Y(.89), k * .95); reeds(.76, .99, 10, dark ? '#e9dcc2' : '#c9a77c'); break
      case 'maple':
        bough(ink.cinnabar, ink.gold, { size: .9, blooms: 0, y0: .15 })
        for (let i = 0; i < 74; i++) { const a = rand(), x = W - (4 + a * 112) * k, y = Y(.06) + (4 + rand() * 40 * (1 - a * .35)) * k; dab(x, y, (1.8 + rand() * 1.8) * k, (1.2 + rand()) * k, rand() * 3, [ink.cinnabar, ink.gold, ink.blossom][rand() * 3 | 0], .78) }
        falling(8, (x, y) => dab(x, y, 2 * k, 1.2 * k, rand() * 3, ink.cinnabar, .66)); break
      case 'geese':
        for (let i = 0; i < 9; i++) { const q = i - 4; bird(X(.30) + q * 10 * k, Y(.16) + Math.abs(q) * 4.6 * k, k * .82, ink.ink, .8) }
        for (let i = 0; i < 46; i++) dab(X(shore) + (rand() - .5) * 60 * k, at(nearEdge, X(shore)) + (rand() - .6) * 15 * k, (1.4 + rand() * 1.5) * k, (1 + rand()) * k, rand() * 3, rand() < .5 ? ink.cinnabar : ink.gold, .68); break
      case 'pine': pine(X(.88), at(nearEdge, X(.88)) + 4 * k, 46 * k, -8 * k); pine(X(.96), at(nearEdge, X(.96)) + 5 * k, 33 * k, 4 * k); pavilion(X(.36), water + 1.5 * k, k * .9); break
      case 'snow':
        pine(X(.90), at(nearEdge, X(.90)) + 4 * k, 38 * k, -5 * k); boat(X(.36), Y(.90), k * .95)
        falling(term === 22 ? 78 : 46, (x, y) => { const r = (.7 + rand() * 1.3) * k; if (!dark) dab(x, y, r + .5 * k, r + .5 * k, 0, css(tone.far), .34); dab(x, y, r, r, 0, ink.snow, .95) }); break
      case 'plum': case 'sunrise': bough(ink.cinnabar, ink.gold, { size: motif === 'plum' ? 1.12 : .94, blooms: motif === 'plum' ? 28 : 20, y0: .19 })
        if (motif === 'sunrise') for (let i = 0; i < 9; i++) hair([[X(.30) - (22 - i * 2) * k, water + (4 + i * 3) * k], [X(.30) + (22 - i * 2) * k, water + (4 + i * 3) * k]], 1 * k, ink.gold, .7 - i * .06)
        break
      case 'lanterns':
        lantern(X(.70), Y(.30), 10 * k); lantern(X(.84), Y(.22), 12.5 * k); lantern(X(.96), Y(.36), 9 * k)
        for (const [cx, cy, s] of [[.30, .24, 1], [.48, .14, .66]]) for (let i = 0; i < 18; i++) {
          const a = i / 18 * Math.PI * 2, r1 = 6 * k * s, r2 = (i % 2 ? 24 : 17) * k * s
          brush([[X(cx) + Math.cos(a) * r1, Y(cy) + Math.sin(a) * r1], [X(cx) + Math.cos(a) * r2, Y(cy) + Math.sin(a) * r2]], .4 * k, 1.1 * k, i % 3 ? ink.gold : ink.cinnabar, .8); dab(X(cx) + Math.cos(a) * (r2 + 3 * k), Y(cy) + Math.sin(a) * (r2 + 3 * k), .9 * k, .9 * k, 0, ink.gold, .85)
        } break
      case 'riverlamps':
        lantern(X(.90), Y(.24), 11 * k)
        for (const [t, y, s] of [[.18, .84, .7], [.30, .91, 1], [.46, .86, .8], [.58, .94, 1.1], [.72, .87, .85], [.86, .93, 1]]) {
          const x = X(t), cy = Y(y), glow = ctx.createRadialGradient(x, cy, 0, x, cy, 13 * k * s)
          glow.addColorStop(0, ink.gold + (dark ? '99' : '66')); glow.addColorStop(1, ink.gold + '00')
          ctx.beginPath(); ctx.arc(x, cy, 13 * k * s, 0, Math.PI * 2); ctx.fillStyle = glow; ctx.globalAlpha = 1; ctx.fill()
          for (const a of [-.9, -.3, .3, .9]) dab(x + Math.sin(a) * 4 * k * s, cy - Math.cos(a) * 2 * k * s, 1.7 * k * s, 3.6 * k * s, a, ink.blossom, .84)
          dab(x, cy - 2.4 * k * s, 1 * k * s, 2 * k * s, 0, ink.moon, 1); hair([[x - 7 * k * s, cy + 3 * k * s], [x + 7 * k * s, cy + 3 * k * s]], .7 * k, ink.gold, .6)
        } break
      case 'kite': {
        willow(32); const x = X(.26), y = Y(.24), c = ink.cinnabar
        for (const d of [-1, 1]) { ctx.beginPath(); ctx.moveTo(x, y - 3 * k); ctx.quadraticCurveTo(x + d * 8 * k, y - 9 * k, x + d * 14 * k, y - 1 * k); ctx.quadraticCurveTo(x + d * 7 * k, y + 1 * k, x, y + 3 * k); ctx.closePath(); ctx.fillStyle = c; ctx.globalAlpha = .84; ctx.fill(); brush([[x, y + 2 * k], [x + d * 3 * k, y + 9 * k], [x + d * 6 * k, y + 14 * k]], 2 * k, .4 * k, ink.gold, .85) }
        hair([[x, y], [x + 8 * k, Y(.52)], [X(.40), water]], .5 * k, ink.ink, .5); dab(X(.40), water - 3 * k, 1.1 * k, 2.6 * k, 0, ink.ink, .85); dab(X(.40), water - 6.4 * k, 1.1 * k, 1.1 * k, 0, ink.ink, .85); break }
      case 'dragonboat': {
        const x = X(.42), y = Y(.86), c = dark ? ink.gold : css(tone.line), s = k * 1.12
        ctx.beginPath(); ctx.moveTo(x - 46 * s, y - 6 * s); ctx.quadraticCurveTo(x - 6 * s, y + 8 * s, x + 44 * s, y - 5 * s); ctx.quadraticCurveTo(x, y + 2 * s, x - 46 * s, y - 6 * s); ctx.closePath(); ctx.fillStyle = ink.cinnabar; ctx.globalAlpha = .92; ctx.fill()
        brush([[x + 42 * s, y - 4 * s], [x + 50 * s, y - 10 * s], [x + 56 * s, y - 18 * s], [x + 62 * s, y - 16 * s]], 3 * s, 2.2 * s, ink.cinnabar, .95); dab(x + 60 * s, y - 17.4 * s, 3.4 * s, 2.1 * s, .3, ink.cinnabar, .95); dab(x + 61 * s, y - 18 * s, .8 * s, .8 * s, 0, ink.gold, 1)
        brush([[x - 45 * s, y - 6 * s], [x - 53 * s, y - 13 * s], [x - 50 * s, y - 20 * s]], 2.4 * s, .7 * s, ink.cinnabar, .92)
        for (let i = 0; i < 7; i++) { const px = x + (-30 + i * 10) * s; dab(px, y - 5.4 * s, 1.4 * s, 3 * s, .2, c, .92); dab(px + .6 * s, y - 9.4 * s, 1.25 * s, 1.25 * s, 0, c, .92); hair([[px + 1 * s, y - 6 * s], [px + 6.5 * s, y + 7 * s]], .8 * s, c, .72) }
        reeds(.80, .99, 14); for (let i = 0; i < 5; i++) hair([[x - (52 - i * 5) * s, y + (9 + i * 2.6) * s], [x + (46 - i * 6) * s, y + (9 + i * 2.6) * s]], .7 * s, dark ? ink.ink : css(tone.top), .34 - i * .05); break }
      case 'milkyway': {
        for (let i = 0; i < 210; i++) { const t = rand(), spread = (rand() + rand() - 1) * 26 * k, x = X(-.10 + t * 1.12), y = Y(.62 - t * .56) + spread, r = (.35 + rand() * rand() * 1.5) * k; dab(x, y, r, r, 0, dark ? (rand() < .3 ? ink.gold : ink.snow) : (rand() < .3 ? ink.gold : css(tone.top)), dark ? .4 + rand() * .55 : .3 + rand() * .45) }
        for (let i = 0; i < 11; i++) { const t = i / 10; bird(X(.20 + t * .50), Y(.58 - Math.sin(t * Math.PI) * .22), k * 1.05, dark ? ink.ink : ink.ink, .86, (i % 2 ? 1 : -1) * k) }
        break }
      case 'fullmoon':
        bough(ink.gold, ink.cinnabar, { size: .96, blooms: 26, leaf: ink.jade, y0: .20 })
        for (let i = 0; i < 9; i++) hair([[X(.34) - (28 - i * 2.4) * k, water + (4 + i * 3.1) * k], [X(.34) + (28 - i * 2.4) * k, water + (4 + i * 3.1) * k]], 1.1 * k, ink.gold, .7 - i * .06)
        break
      case 'chrysanthemum':
        for (let i = 0; i < 7; i++) { const q = i - 3; bird(X(.28) + q * 9 * k, Y(.16) + Math.abs(q) * 4.2 * k, k * .8, ink.ink, .78) }
        for (const [t, y, s] of [[.82, .80, 1], [.92, .72, 1.25], [.97, .88, .95], [.74, .90, .8]]) {
          const x = X(t), cy = Y(y), r = 9 * k * s
          brush([[x + 2 * k, H], [x + 1 * k, (cy + H) / 2], [x, cy]], 1.5 * k, 1 * k, ink.jade, .8)
          for (let q = 0; q < 3; q++) dab(x + (q - 1) * 6 * k * s, cy + r * (1.2 + q * .2), 5 * k * s, 2.2 * k * s, q - 1, ink.jade, .66)
          for (const [ring, n] of [[1, 17], [.66, 13], [.34, 8]]) for (let q = 0; q < n; q++) { const a = q / n * Math.PI * 2 + ring; dab(x + Math.cos(a) * r * ring * .66, cy + Math.sin(a) * r * ring * .56, r * .34, r * .12, a, ring > .9 ? ink.gold : dark ? '#f6dfa4' : '#dba63f', .86) }
          dab(x, cy, r * .16, r * .14, 0, ink.cinnabar, .8)
        } break
    }
    ctx.globalAlpha = 1
  }

  return Object.freeze({ paintScene })
})()
globalThis.LongeCalendarScenes = LongeCalendarScenes
if (typeof module !== 'undefined' && module.exports) module.exports = LongeCalendarScenes
