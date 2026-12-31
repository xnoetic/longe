// D-121, Calendar R-2. 2x Retina Song-dynasty seasonal & holiday ink-wash painting engine.
// Covers all 24 solar terms + 9 bespoke holiday compositions in both light (宣纸清琉) and dark (月夜青墨).
// Renders once per date/theme/resize, zero external images, zero per-frame animation burn.
const LongeCalendarScenes = (() => {
  const STUDIES = [
    [.84,.76,.72,'frost'],  [.90,.88,.76,'ice'],     // 小寒 大寒
    [.74,.52,.70,'buds'],   [.62,.48,.69,'rain'],    // 立春 雨水
    [.88,.64,.74,'birds'],  [.74,.58,.72,'sails'],   // 惊蛰 春分
    [.82,.62,.71,'willow'], [.92,.52,.75,'blossom'], // 清明 谷雨
    [.68,.64,.70,'reeds'],  [.80,.58,.74,'lotus'],   // 立夏 小满
    [.92,.72,.72,'grain'],  [.86,.64,.75,'sun'],     // 芒种 夏至
    [.72,.58,.70,'lotus'],  [.90,.76,.73,'birds'],   // 小暑 大暑
    [.78,.60,.74,'clouds'], [.68,.68,.70,'sails'],   // 立秋 处暑
    [.90,.62,.75,'reeds'],  [.80,.56,.71,'moon'],    // 白露 秋分
    [.86,.70,.74,'maple'],  [.70,.72,.71,'maple'],   // 寒露 霜降
    [.92,.80,.75,'pine'],   [.66,.72,.69,'snow'],    // 立冬 小雪
    [.88,.84,.74,'snow'],   [.78,.64,.70,'plum']     // 大雪 冬至
  ]

  // [dayInk, nightInk, warmAccent, daySkyTop, daySkyBot, nightSkyTop, nightSkyBot]
  const PALETTES = [
    ['#4a7066','#8eb3a5','#bf7e64','#f7f6f1','#edf2ee','#141c24','#1d2933'], // spring celadon
    ['#34615d','#7aa9a2','#b1874f','#f6f6f2','#eaf2f0','#131b22','#1b2a30'], // summer malachite
    ['#755c47','#bda48b','#ba5b38','#f8f5ef','#f3ece2','#191b22','#24242c'], // autumn umber
    ['#425a6c','#8ea7b9','#b85842','#f6f7f8','#eaedf2','#131820','#1c2531']  // winter slate
  ]

  function paintScene(canvas, scene, dark) {
    if (!canvas || !scene) return
    const ctx = canvas.getContext('2d')
    if (!ctx) return
    const rect = canvas.getBoundingClientRect()
    const w = Math.max(320, Math.round(rect.width || canvas.width / 2 || 800))
    const h = Math.max(110, Math.round(rect.height || canvas.height / 2 || 160))
    const dpr = Math.min(2, window.devicePixelRatio || 2)
    if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
      canvas.width = Math.round(w * dpr)
      canvas.height = Math.round(h * dpr)
    }
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0)
    ctx.clearRect(0, 0, w, h)
    ctx.lineJoin = ctx.lineCap = 'round'

    const termIdx = typeof scene.termIndex === 'number' ? scene.termIndex : 0
    const season = Math.floor(((termIdx + 22) % 24) / 6)
    const [dayInk, nightInk, accent, dTop, dBot, nTop, nBot] = PALETTES[season]
    const ink = dark ? nightInk : dayInk
    const cinnabar = dark ? '#df705c' : '#b8422e'
    const gold = dark ? '#e5be78' : '#c68f3c'
    const jade = dark ? '#8ec0ac' : '#4a7a6c'
    const light = dark ? '#d8e1ea' : '#fffdf8'
    const [peak, relief, waterLevel, motif] = STUDIES[termIdx % 24]

    let seed = 4219 + termIdx * 137 + (scene.isHoliday ? 911 : 0)
    for (let i = 0; i < (scene.key || '').length; i++) seed = (seed * 31 + scene.key.charCodeAt(i)) >>> 0
    const rand = () => { seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0; return seed / 4294967296 }

    // 1. Atmospheric rice-paper / moonlit sky gradient
    const sky = ctx.createLinearGradient(0, 0, 0, h)
    if (scene.key === 'spring_festival') {
      sky.addColorStop(0, dark ? '#1f161a' : '#fbf4ee')
      sky.addColorStop(1, dark ? '#2a1d22' : '#f4e6dc')
    } else if (scene.key === 'newyear') {
      sky.addColorStop(0, dark ? '#161c28' : '#fbf6ee')
      sky.addColorStop(1, dark ? '#24222c' : '#f3e8da')
    } else if (scene.key === 'qixi') {
      sky.addColorStop(0, dark ? '#111626' : '#eef1f7')
      sky.addColorStop(1, dark ? '#1d2238' : '#e5eaf4')
    } else if (scene.key === 'mid_autumn') {
      sky.addColorStop(0, dark ? '#141924' : '#f9f5ec')
      sky.addColorStop(1, dark ? '#212635' : '#f1e9d8')
    } else {
      sky.addColorStop(0, dark ? nTop : dTop)
      sky.addColorStop(1, dark ? nBot : dBot)
    }
    ctx.fillStyle = sky
    ctx.fillRect(0, 0, w, h)

    const water = h * waterLevel

    // Helpers
    const dot = (x, y, r, color, a) => {
      ctx.beginPath()
      ctx.arc(x, y, r, 0, Math.PI * 2)
      ctx.fillStyle = color
      ctx.globalAlpha = a
      ctx.fill()
    }
    const strokePath = (pts, color, lw, a) => {
      if (pts.length < 2) return
      ctx.beginPath()
      ctx.moveTo(pts[0][0], pts[0][1])
      for (let i = 1; i < pts.length; i++) ctx.lineTo(pts[i][0], pts[i][1])
      ctx.strokeStyle = color
      ctx.lineWidth = lw
      ctx.globalAlpha = a
      ctx.stroke()
    }

    // 2. Layered Song-dynasty ridges (right-weighted so left title text stays airy & readable!)
    function ridge(center, base, amp, span, depth, snowCap = false) {
      const phases = Array.from({ length: 4 }, () => rand() * Math.PI * 2)
      const prof = x => {
        const at = (x / w - center) / span
        const t = Math.abs(at)
        let ht = 0.86 * Math.exp(-Math.pow(t, 1.35) * 1.7) + 0.06
        for (let k = 0; k < phases.length; k++) ht += Math.sin(phases[k] + at * 4.2 * (2 ** k)) * 0.11 / (1.85 ** k)
        return base - amp * Math.max(0.01, ht) * Math.exp(-at * at * 0.12)
      }
      const grad = ctx.createLinearGradient(0, base - amp * 1.15, 0, base + 4)
      grad.addColorStop(0, ink)
      grad.addColorStop(0.62, ink + '88')
      grad.addColorStop(1, ink + '00')
      ctx.beginPath()
      ctx.moveTo(0, base + 6)
      const edge = []
      for (let x = 0; x <= w; x += 3) {
        const y = prof(x)
        edge.push([x, y])
        ctx.lineTo(x, y)
      }
      ctx.lineTo(w, base + 6)
      ctx.closePath()
      ctx.fillStyle = grad
      ctx.globalAlpha = depth
      ctx.fill()

      // Delicate crest line
      strokePath(edge, ink, 0.9, depth * 0.55)
      if (snowCap) {
        ctx.save()
        ctx.beginPath()
        for (let i = 0; i < edge.length; i++) {
          const [x, y] = edge[i]
          if (i === 0) ctx.moveTo(x, y)
          else ctx.lineTo(x, y)
        }
        for (let i = edge.length - 1; i >= 0; i--) {
          const [x, y] = edge[i]
          const drop = Math.max(0, (base - y) * 0.22)
          ctx.lineTo(x, y + drop)
        }
        ctx.closePath()
        ctx.fillStyle = light
        ctx.globalAlpha = dark ? 0.24 : 0.65
        ctx.fill()
        ctx.restore()
      }
    }

    const snowy = motif === 'snow' || motif === 'ice' || scene.key === 'winter_solstice'
    // Celestial backdrop before near mountains
    if (scene.key === 'newyear') {
      // Vermilion sunrise orb rising behind distant peaks with golden water shimmer
      const sx = w * 0.78, sy = water - h * 0.24
      const halo = ctx.createRadialGradient(sx, sy, 4, sx, sy, 58)
      halo.addColorStop(0, cinnabar + '66')
      halo.addColorStop(0.5, gold + '30')
      halo.addColorStop(1, gold + '00')
      ctx.fillStyle = halo
      ctx.globalAlpha = 1
      ctx.beginPath()
      ctx.arc(sx, sy, 58, 0, Math.PI * 2)
      ctx.fill()
      dot(sx, sy, 18, cinnabar, dark ? 0.85 : 0.78)
    } else if (scene.key === 'mid_autumn' || scene.key === 'lantern' || motif === 'moon') {
      const mx = w * 0.79, my = h * 0.34
      const r = scene.key === 'mid_autumn' ? 22 : 16
      const halo = ctx.createRadialGradient(mx, my, 4, mx, my, r * 3.1)
      halo.addColorStop(0, gold + (dark ? '58' : '44'))
      halo.addColorStop(1, gold + '00')
      ctx.fillStyle = halo
      ctx.globalAlpha = 1
      ctx.beginPath()
      ctx.arc(mx, my, r * 3.1, 0, Math.PI * 2)
      ctx.fill()
      dot(mx, my, r, dark ? '#f5e7c2' : '#f2d99b', dark ? 0.9 : 0.85)
    } else if (scene.key === 'qixi') {
      // Milky Way starry band arcing across right sky
      ctx.save()
      const mw = ctx.createLinearGradient(w * 0.42, h * 0.1, w * 0.96, h * 0.78)
      mw.addColorStop(0, (dark ? '#7fa0db' : '#6c84b3') + '00')
      mw.addColorStop(0.5, (dark ? '#93b2eb' : '#6c84b3') + (dark ? '34' : '1d'))
      mw.addColorStop(1, (dark ? '#7fa0db' : '#6c84b3') + '00')
      ctx.strokeStyle = mw
      ctx.lineWidth = 34
      ctx.globalAlpha = 1
      ctx.beginPath()
      ctx.moveTo(w * 0.42, h * 0.85)
      ctx.quadraticCurveTo(w * 0.72, h * 0.18, w * 0.98, h * 0.08)
      ctx.stroke()
      for (let i = 0; i < 36; i++) {
        const t = rand()
        const bx = w * (0.44 + t * 0.54) + (rand() - 0.5) * 44
        const by = h * (0.78 - t * 0.68) + (rand() - 0.5) * 30
        dot(bx, by, 0.7 + rand() * 1.4, dark ? '#eef3ff' : '#566d9e', dark ? 0.65 : 0.35)
      }
      ctx.restore()
    } else if (motif === 'sun' || scene.key === 'winter_solstice') {
      const sx = w * 0.80, sy = h * 0.30
      const halo = ctx.createRadialGradient(sx, sy, 3, sx, sy, 46)
      halo.addColorStop(0, cinnabar + '44')
      halo.addColorStop(1, cinnabar + '00')
      ctx.fillStyle = halo
      ctx.globalAlpha = 1
      ctx.beginPath()
      ctx.arc(sx, sy, 46, 0, Math.PI * 2)
      ctx.fill()
      dot(sx, sy, 13, cinnabar, dark ? 0.72 : 0.62)
    }

    // Distant & midground mountain ridges
    ridge(0.62, water + 4, h * 0.42 * relief, 0.34, dark ? 0.18 : 0.15, snowy)
    ridge(0.84, water + 8, h * 0.56 * peak, 0.28, dark ? 0.28 : 0.23, snowy)
    ridge(0.36, water + 10, h * 0.22 * relief, 0.30, dark ? 0.10 : 0.08, false)

    // Soft horizontal valley mist veil
    const mist = ctx.createLinearGradient(0, water - 18, 0, water + 20)
    mist.addColorStop(0, (dark ? nBot : dBot) + '00')
    mist.addColorStop(0.5, (dark ? nBot : dBot) + 'cc')
    mist.addColorStop(1, (dark ? nBot : dBot) + '00')
    ctx.fillStyle = mist
    ctx.globalAlpha = 0.82
    ctx.fillRect(0, water - 18, w, 38)

    // Subtle water ripples
    ctx.globalAlpha = dark ? 0.16 : 0.14
    ctx.strokeStyle = ink
    ctx.lineWidth = 0.8
    for (let i = 0; i < 6; i++) {
      const rx = w * (0.50 + rand() * 0.42)
      const ry = water + 8 + rand() * (h - water - 14)
      const len = 18 + rand() * 38
      ctx.beginPath()
      ctx.moveTo(rx, ry)
      ctx.lineTo(rx + len, ry)
      ctx.stroke()
    }

    // 3. Holiday & Seasonal Foreground Motifs
    function drawPlumBranch(x0, y0, scale, blossomColor) {
      ctx.save()
      ctx.strokeStyle = dark ? '#8e847d' : '#4a3d36'
      ctx.lineWidth = 2.1 * scale
      ctx.globalAlpha = dark ? 0.55 : 0.48
      ctx.beginPath()
      ctx.moveTo(x0, y0)
      ctx.bezierCurveTo(x0 - 44 * scale, y0 + 10 * scale, x0 - 78 * scale, y0 - 8 * scale, x0 - 122 * scale, y0 + 14 * scale)
      ctx.stroke()
      ctx.lineWidth = 1.3 * scale
      ctx.beginPath()
      ctx.moveTo(x0 - 52 * scale, y0 + 3 * scale)
      ctx.quadraticCurveTo(x0 - 74 * scale, y0 - 22 * scale, x0 - 94 * scale, y0 - 24 * scale)
      ctx.stroke()
      const blooms = [
        [x0 - 32 * scale, y0 + 6 * scale, 4.2],
        [x0 - 62 * scale, y0 - 4 * scale, 4.8],
        [x0 - 80 * scale, y0 - 17 * scale, 3.8],
        [x0 - 98 * scale, y0 - 22 * scale, 3.2],
        [x0 - 108 * scale, y0 + 9 * scale, 4.0],
        [x0 - 48 * scale, y0 + 14 * scale, 2.8]
      ]
      for (const [bx, by, br] of blooms) {
        for (let p = 0; p < 5; p++) {
          const a = (p * Math.PI * 2) / 5
          dot(bx + Math.cos(a) * br * 0.6, by + Math.sin(a) * br * 0.6, br * 0.52, blossomColor, dark ? 0.78 : 0.72)
        }
        dot(bx, by, br * 0.28, gold, 0.85)
      }
      ctx.restore()
    }

    function drawLantern(cx, cy, r) {
      ctx.save()
      // Warm glow
      const gl = ctx.createRadialGradient(cx, cy, 2, cx, cy, r * 2.8)
      gl.addColorStop(0, cinnabar + (dark ? '55' : '30'))
      gl.addColorStop(1, cinnabar + '00')
      ctx.fillStyle = gl
      ctx.globalAlpha = 1
      ctx.beginPath()
      ctx.arc(cx, cy, r * 2.8, 0, Math.PI * 2)
      ctx.fill()
      // Cord
      strokePath([[cx, 0], [cx, cy - r * 1.15]], gold, 1, 0.6)
      // Body
      ctx.beginPath()
      ctx.ellipse(cx, cy, r * 1.1, r * 0.9, 0, 0, Math.PI * 2)
      ctx.fillStyle = cinnabar
      ctx.globalAlpha = dark ? 0.88 : 0.82
      ctx.fill()
      // Ribs & caps
      ctx.fillStyle = gold
      ctx.globalAlpha = 0.85
      ctx.fillRect(cx - r * 0.45, cy - r * 1.05, r * 0.9, 2.4)
      ctx.fillRect(cx - r * 0.45, cy + r * 0.82, r * 0.9, 2.4)
      // Tassel
      strokePath([[cx, cy + r * 0.95], [cx, cy + r * 1.85]], cinnabar, 1.4, 0.75)
      ctx.restore()
    }

    if (scene.key === 'newyear') {
      // Water golden sunrise reflection + plum branch + auspicious cloud ribbon
      for (let i = 0; i < 9; i++) {
        const ry = water + 4 + i * 3.8
        const rw = Math.max(6, 36 - i * 3.2)
        strokePath([[w * 0.78 - rw, ry], [w * 0.78 + rw, ry]], gold, 1.3, (0.42 - i * 0.035))
      }
      drawPlumBranch(w - 6, h * 0.28, 1.0, cinnabar)
    } else if (scene.key === 'spring_festival') {
      drawLantern(w * 0.74, 34, 11)
      drawLantern(w * 0.86, 26, 9)
      drawLantern(w * 0.94, 38, 10)
      // Delicate golden starburst firework arcs
      const fx = w * 0.64, fy = h * 0.34
      for (let k = 0; k < 12; k++) {
        const ang = (k / 12) * Math.PI * 2
        const r1 = 8, r2 = 22 + (k % 2) * 8
        strokePath([[fx + Math.cos(ang) * r1, fy + Math.sin(ang) * r1], [fx + Math.cos(ang) * r2, fy + Math.sin(ang) * r2]], gold, 1.1, dark ? 0.62 : 0.42)
      }
      drawPlumBranch(w - 4, h * 0.78, 0.85, cinnabar)
    } else if (scene.key === 'lantern') {
      drawLantern(w * 0.91, 30, 10)
      // Floating river lanterns with gentle reflections
      for (const [rx, ry, sz] of [[w * 0.64, water + 14, 5], [w * 0.74, water + 22, 6], [w * 0.84, water + 12, 4.5]]) {
        dot(rx, ry, sz * 1.9, gold, dark ? 0.28 : 0.2)
        dot(rx, ry, sz * 0.75, cinnabar, 0.8)
        strokePath([[rx - sz * 2, ry + sz], [rx + sz * 2, ry + sz]], gold, 1.2, 0.45)
      }
    } else if (scene.key === 'qingming' || motif === 'willow') {
      // Sweeping willow tendrils from top right + swallow kite on qingming
      ctx.save()
      for (let i = 0; i < 7; i++) {
        const x0 = w * (0.72 + i * 0.042)
        const len = h * (0.48 + (i % 3) * 0.14)
        ctx.strokeStyle = jade
        ctx.lineWidth = 1.1
        ctx.globalAlpha = dark ? 0.38 : 0.32
        ctx.beginPath()
        ctx.moveTo(x0, 0)
        ctx.quadraticCurveTo(x0 - 12, len * 0.55, x0 - 22, len)
        ctx.stroke()
        for (let y = 14; y < len; y += 13) {
          const t = y / len
          const lx = x0 - 22 * t * t
          dot(lx + (y % 26 === 0 ? 3 : -3), y, 1.7, jade, dark ? 0.42 : 0.35)
        }
      }
      if (scene.key === 'qingming') {
        const kx = w * 0.60, ky = h * 0.28
        strokePath([[kx - 10, ky + 3], [kx, ky - 5], [kx + 11, ky + 2]], ink, 1.5, 0.55)
        strokePath([[kx, ky - 1], [kx - 28, h * 0.88]], ink, 0.7, 0.24)
      }
      ctx.restore()
    } else if (scene.key === 'dragon_boat') {
      // Minimalist dragon boat silhouette on river + calamus reeds
      const bx = w * 0.68, by = water + 10
      strokePath([[bx - 36, by - 4], [bx - 22, by + 3], [bx + 26, by + 3], [bx + 38, by - 6]], ink, 2.2, 0.68)
      strokePath([[bx + 38, by - 6], [bx + 42, by - 12]], cinnabar, 2.0, 0.78)
      for (let o = -16; o <= 18; o += 9) strokePath([[bx + o, by], [bx + o - 3, by + 8]], ink, 1.2, 0.45)
      strokePath([[bx - 48, by + 9], [bx + 44, by + 9]], jade, 1.0, 0.35)
    } else if (scene.key === 'qixi') {
      // Magpie silhouettes arcing across the Milky Way
      for (let i = 0; i < 6; i++) {
        const bx = w * (0.56 + i * 0.062), by = h * (0.54 - Math.sin((i / 5) * Math.PI) * 0.24)
        strokePath([[bx - 6, by + 2], [bx, by - 2], [bx + 6, by + 2]], dark ? '#dbe7ff' : '#3d4f73', 1.3, 0.65)
      }
    } else if (scene.key === 'mid_autumn') {
      // Osmanthus branch with golden clusters in corner + moon water reflection
      drawPlumBranch(w - 6, h * 0.34, 0.92, gold)
      for (let i = 0; i < 6; i++) {
        const ry = water + 6 + i * 4.5
        strokePath([[w * 0.79 - (24 - i * 3), ry], [w * 0.79 + (24 - i * 3), ry]], gold, 1.2, 0.34 - i * 0.04)
      }
    } else if (scene.key === 'chongyang' || motif === 'maple') {
      // Autumn maple/chrysanthemum accents + wild geese V-formation
      for (let i = 0; i < 5; i++) {
        const gx = w * (0.55 + i * 0.032), gy = h * (0.24 + Math.abs(i - 2) * 0.045)
        strokePath([[gx - 5, gy + 2], [gx, gy - 1.5], [gx + 5, gy + 2]], ink, 1.2, 0.48)
      }
      for (let i = 0; i < 14; i++) {
        dot(w * (0.72 + rand() * 0.25), h * (0.14 + rand() * 0.62), 2.2 + rand() * 2.4, i % 3 === 0 ? gold : cinnabar, dark ? 0.55 : 0.42)
      }
    } else if (scene.key === 'winter_solstice' || motif === 'plum') {
      drawPlumBranch(w - 6, h * 0.32, 0.98, cinnabar)
    } else if (motif === 'rain') {
      for (let i = 0; i < 28; i++) {
        const rx = w * (0.45 + rand() * 0.52), ry = rand() * (water - 12)
        strokePath([[rx, ry], [rx - 5, ry + 14]], ink, 0.75, dark ? 0.24 : 0.18)
      }
    } else if (motif === 'snow') {
      for (let i = 0; i < 36; i++) {
        dot(w * (0.42 + rand() * 0.56), rand() * h * 0.88, 1.1 + rand() * 2.0, light, dark ? 0.50 : 0.78)
      }
    } else if (motif === 'frost' || motif === 'ice') {
      // Crystalline shoreline frost reeds & subtle cold glint facets
      for (let i = 0; i < 16; i++) {
        const fx = w * (0.52 + rand() * 0.44), fy = water - 4 + rand() * 14
        strokePath([[fx, fy + 10], [fx + (rand() - 0.5) * 4, fy - 8 - rand() * 10]], light, 1.1, dark ? 0.42 : 0.68)
        dot(fx, fy - 9, 1.3, light, dark ? 0.55 : 0.82)
      }
      if (motif === 'ice') {
        for (let i = 0; i < 4; i++) {
          const ix = w * (0.58 + i * 0.10), iy = water + 8 + (i % 2) * 8
          strokePath([[ix - 12, iy], [ix + 14, iy - 2], [ix + 6, iy + 5], [ix - 12, iy]], light, 0.9, dark ? 0.34 : 0.52)
        }
      }
    } else if (motif === 'clouds') {
      // High-autumn drifting Song-dynasty cloud ribbons (立秋)
      for (const [cx, cy, cw] of [[w * 0.62, h * 0.24, 58], [w * 0.82, h * 0.18, 72], [w * 0.72, h * 0.38, 46]]) {
        ctx.save()
        ctx.strokeStyle = dark ? '#cfd9e3' : ink
        ctx.lineWidth = 1.4
        ctx.globalAlpha = dark ? 0.30 : 0.22
        ctx.beginPath()
        ctx.moveTo(cx - cw * 0.5, cy)
        ctx.bezierCurveTo(cx - cw * 0.2, cy - 10, cx + cw * 0.18, cy - 8, cx + cw * 0.5, cy)
        ctx.stroke()
        ctx.lineWidth = 0.9
        ctx.beginPath()
        ctx.moveTo(cx - cw * 0.36, cy + 5)
        ctx.quadraticCurveTo(cx, cy + 1, cx + cw * 0.36, cy + 4)
        ctx.stroke()
        ctx.restore()
      }
    } else if (motif === 'birds') {
      for (let i = 0; i < 5; i++) {
        const bx = w * (0.58 + i * 0.055), by = h * (0.24 + (i % 2) * 0.08 + i * 0.02)
        strokePath([[bx - 6, by + 2], [bx, by - 2], [bx + 6, by + 2]], ink, 1.25, 0.52)
      }
    } else if (motif === 'sails') {
      for (const [sx, sy, sc] of [[w * 0.64, water + 4, 1.0], [w * 0.76, water + 9, 0.75]]) {
        ctx.beginPath()
        ctx.moveTo(sx, sy - 16 * sc)
        ctx.lineTo(sx + 8 * sc, sy - 2 * sc)
        ctx.lineTo(sx, sy - 2 * sc)
        ctx.closePath()
        ctx.fillStyle = light
        ctx.globalAlpha = dark ? 0.45 : 0.78
        ctx.fill()
        strokePath([[sx - 6 * sc, sy], [sx + 10 * sc, sy]], ink, 1.4, 0.55)
      }
    } else if (motif === 'lotus') {
      // Floating Song ink-wash lotus pads & tender buds on water (小满 / 小暑)
      for (const [lx, ly, lr] of [[w * 0.68, water + 12, 13], [w * 0.79, water + 18, 16], [w * 0.89, water + 11, 11]]) {
        ctx.save()
        ctx.beginPath()
        ctx.ellipse(lx, ly, lr, lr * 0.36, 0, 0.25, Math.PI * 1.92)
        ctx.fillStyle = jade
        ctx.globalAlpha = dark ? 0.42 : 0.34
        ctx.fill()
        strokePath([[lx + lr * 0.3, ly - 1], [lx + lr * 0.45, ly - 14]], jade, 1.1, 0.45)
        dot(lx + lr * 0.45, ly - 16, 3.2, cinnabar, dark ? 0.72 : 0.64)
        ctx.restore()
      }
    } else if (motif === 'blossom') {
      // Drifting spring peach/peony petals (谷雨)
      for (let i = 0; i < 16; i++) {
        const px = w * (0.50 + rand() * 0.46), py = h * (0.14 + rand() * 0.68)
        ctx.save()
        ctx.translate(px, py)
        ctx.rotate(rand() * Math.PI)
        ctx.beginPath()
        ctx.ellipse(0, 0, 3.2, 1.8, 0, 0, Math.PI * 2)
        ctx.fillStyle = cinnabar
        ctx.globalAlpha = dark ? 0.52 : 0.42
        ctx.fill()
        ctx.restore()
      }
    } else if (motif === 'grain') {
      // Drooping golden wheat/rice ears (芒种)
      for (let i = 0; i < 11; i++) {
        const gx = w * (0.64 + i * 0.032), gh = 22 + (i % 3) * 8
        ctx.save()
        ctx.strokeStyle = gold
        ctx.lineWidth = 1.25
        ctx.globalAlpha = dark ? 0.54 : 0.48
        ctx.beginPath()
        ctx.moveTo(gx, h)
        ctx.quadraticCurveTo(gx + 3, h - gh * 0.75, gx + 10, h - gh + 4)
        ctx.stroke()
        for (let k = 0; k < 3; k++) dot(gx + 7 + k * 2, h - gh + 2 + k * 2, 1.7, gold, dark ? 0.62 : 0.56)
        ctx.restore()
      }
    } else if (motif === 'reeds' || motif === 'buds') {
      for (let i = 0; i < 12; i++) {
        const rx = w * (0.64 + rand() * 0.32)
        const rh = 18 + rand() * 26
        const tipX = rx + (rand() - 0.3) * 10
        strokePath([[rx, h], [tipX, h - rh]], jade, 1.2, dark ? 0.44 : 0.38)
        dot(tipX, h - rh, motif === 'buds' ? 2.6 : 1.9, motif === 'buds' ? jade : light, dark ? 0.62 : 0.56)
      }
    } else if (motif === 'pine') {
      const px = w * 0.88, py = h * 0.88
      strokePath([[px, h], [px - 4, py - 34]], ink, 2.4, 0.48)
      for (let i = 0; i < 4; i++) {
        strokePath([[px - 2, py - 14 - i * 8], [px - 24 + i * 4, py - 18 - i * 8]], jade, 2.2, 0.45)
        strokePath([[px - 2, py - 12 - i * 8], [px + 18 - i * 3, py - 15 - i * 8]], jade, 2.0, 0.42)
      }
    }

    // 4. Soft left-edge rice-paper fade so left text always has >= 7:1 contrast
    const veil = ctx.createLinearGradient(0, 0, w * 0.58, 0)
    const paper = dark ? '#161b24' : '#f8f7f3'
    veil.addColorStop(0, paper + 'ee')
    veil.addColorStop(0.68, paper + 'b8')
    veil.addColorStop(1, paper + '00')
    ctx.globalAlpha = 1
    ctx.fillStyle = veil
    ctx.fillRect(0, 0, w * 0.58, h)
  }

  return Object.freeze({ paintScene })
})()
globalThis.LongeCalendarScenes = LongeCalendarScenes
if (typeof module !== 'undefined' && module.exports) module.exports = LongeCalendarScenes
