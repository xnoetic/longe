// D-143 · 影青釉池（财务水位与半年趋势仪）
function createGlazeVessel({ vesselEl, canvasEl, svgEl, onSelectMonth }) {
  const ctx = canvasEl.getContext('2d')
  const clamp = LedgerModel.clamp
  const mix = (a, b, t) => a + (b - a) * t
  const reducedMotion = () => matchMedia('(prefers-reduced-motion: reduce)').matches
  const lerpColor = (c1, c2, t) => c1.map((v, i) => Math.round(mix(v, c2[i], t)))

  const anim = {
    level: 0.20, targetLevel: 0.20,
    refY: 0.35, targetRefY: 0.35,
    pts: [0.08, 0.08, 0.08, 0.08, 0.08, 0.08],
    targetPts: [0.08, 0.08, 0.08, 0.08, 0.08, 0.08],
    tone: 0, targetTone: 0,
    ripple: 0.2, hoverIdx: -1, phase: 0,
  }

  let curModel = null
  let curMonthIdx = 5
  let curMode = 0
  let curLabels = ['7月', '8月', '9月', '10月', '11月', '12月']
  let isDark = false
  let uiStyle = 'qingliu'
  let isVisible = true
  let rafId = 0

  function size() {
    const r = vesselEl.getBoundingClientRect()
    return { w: Math.max(260, Math.round(r.width || 320)), h: Math.max(160, Math.round(r.height || 184)) }
  }
  function yPx(norm, h = 184) {
    const top = 46, bottom = h - 26
    return bottom - clamp(norm, 0, 1) * (bottom - top)
  }
  function xPx(i, w = 320) {
    const padL = 22, padR = 22
    return padL + (i * (w - padL - padR)) / 5
  }

  function esc(s) {
    return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;')
  }

  function drawOverlay() {
    if (!curModel) return
    const { w, h } = size()
    svgEl.setAttribute('viewBox', `0 0 ${w} ${h}`)
    const m = curModel, refPx = yPx(anim.refY, h)
    const pts = anim.pts.map((v, i) => [xPx(i, w), yPx(v, h)])
    let d = `M ${pts[0][0].toFixed(1)} ${pts[0][1].toFixed(1)}`
    for (let i = 0; i < pts.length - 1; i++) {
      const [x0, y0] = pts[i], [x1, y1] = pts[i + 1], cx = ((x0 + x1) * 0.5).toFixed(1)
      d += ` C ${cx} ${y0.toFixed(1)}, ${cx} ${y1.toFixed(1)}, ${x1.toFixed(1)} ${y1.toFixed(1)}`
    }
    const lineCls = m.tone === 2 ? 'is-over' : (curMode === 1 ? 'is-exp' : '')
    const activeIdx = anim.hoverIdx >= 0 ? anim.hoverIdx : curMonthIdx
    const [ax, ay] = pts[activeIdx]

    // Auto-place reference label using target curve/dots to avoid collisions and animation flicker.
    const tPts = anim.targetPts.map((v, i) => [xPx(i, w), yPx(v, h)])
    const tRefPx = yPx(anim.targetRefY, h)
    const obstacles = tPts.map(([ox, oy], i) => [ox, oy, i === curMonthIdx ? 7 : 5])
    for (let i = 0; i < tPts.length - 1; i++) {
      const [x0, y0] = tPts[i], [x1, y1] = tPts[i + 1], cx = (x0 + x1) * 0.5
      for (const t of [0.25, 0.5, 0.75]) {
        const u = 1 - t
        const bx = u * u * u * x0 + 3 * u * u * t * cx + 3 * u * t * t * cx + t * t * t * x1
        const by = u * u * u * y0 + 3 * u * u * t * y0 + 3 * u * t * t * y1 + t * t * t * y1
        obstacles.push([bx, by, 3])
      }
    }
    const lblW = [...m.refLabel].reduce((s, ch) => s + (ch.charCodeAt(0) > 127 ? 11.2 : 6.8), 0)
    const cands = [
      { x: w - 16,  anchor: 'end',    above: false, bx0: w - 16 - lblW,       bx1: w - 16,              bias: 1.5 },
      { x: w - 16,  anchor: 'end',    above: true,  bx0: w - 16 - lblW,       bx1: w - 16,              bias: 1.0 },
      { x: w * 0.5, anchor: 'middle', above: true,  bx0: w * 0.5 - lblW / 2,  bx1: w * 0.5 + lblW / 2,  bias: 0.9 },
      { x: 16,      anchor: 'start',  above: true,  bx0: 16,                  bx1: 16 + lblW,           bias: 0.6 },
      { x: w * 0.5, anchor: 'middle', above: false, bx0: w * 0.5 - lblW / 2,  bx1: w * 0.5 + lblW / 2,  bias: 0.4 },
      { x: 16,      anchor: 'start',  above: false, bx0: 16,                  bx1: 16 + lblW,           bias: 0.0 },
    ]
    let best = cands[0], bestScore = -1e9
    for (const c of cands) {
      const by0 = c.above ? tRefPx - 16 : tRefPx + 3
      const by1 = c.above ? tRefPx - 4  : tRefPx + 15
      let minClear = 1e9
      for (const [ox, oy, or] of obstacles) {
        const dx = Math.max(c.bx0 - ox, 0, ox - c.bx1)
        const dy = Math.max(by0 - oy, 0, oy - by1)
        const clear = Math.hypot(dx, dy) - or
        if (clear < minClear) minClear = clear
      }
      const boundPenalty = (by0 < 44 ? (44 - by0) * 3 : 0) + (by1 > h - 38 ? (by1 - (h - 38)) * 3 : 0)
      const score = Math.min(minClear, 18) + c.bias - boundPenalty
      if (score > bestScore) { bestScore = score; best = c }
    }
    const refLblY = best.above ? Math.max(54, refPx - 6) : Math.min(h - 38, refPx + 13)
    const hitW = Math.round((w - 24) / 6)

    svgEl.innerHTML = `
      <line class="trend-ref ${m.refWarn ? 'is-warn' : ''}" x1="14" x2="${w - 14}" y1="${refPx.toFixed(1)}" y2="${refPx.toFixed(1)}" />
      <line class="trend-hair" x1="${ax.toFixed(1)}" x2="${ax.toFixed(1)}" y1="${ay.toFixed(1)}" y2="${h - 24}" />
      <path class="trend-line ${lineCls}" d="${d}" />
      ${pts.map(([x, y], i) => {
        const isAct = i === curMonthIdx, isHov = i === anim.hoverIdx, r = isAct ? 5.2 : (isHov ? 4.4 : 3.2)
        return `
          <circle class="trend-dot ${lineCls} ${isAct ? 'is-active' : ''}" cx="${x.toFixed(1)}" cy="${y.toFixed(1)}" r="${r}" />
          <text class="trend-axis ${isAct ? 'is-active' : ''}" x="${x.toFixed(1)}" y="${h - 9}">${esc(curLabels[i] || '')}</text>
          <rect class="trend-hit" data-vmonth="${i}" x="${(x - hitW / 2).toFixed(1)}" y="40" width="${hitW}" height="${h - 42}" />
        `
      }).join('')}
      <text class="trend-ref-lbl ${m.refWarn ? 'is-warn' : ''}" x="${best.x}" y="${refLblY.toFixed(1)}" text-anchor="${best.anchor}">${esc(m.refLabel)}</text>
    `
  }

  function drawFrame(now, forceOnce = false) {
    rafId = 0
    const still = reducedMotion(), k = still || forceOnce ? 1 : 0.14
    anim.level = mix(anim.level, anim.targetLevel, k)
    anim.refY = mix(anim.refY, anim.targetRefY, k)
    anim.tone = mix(anim.tone, anim.targetTone, still || forceOnce ? 1 : 0.12)
    for (let i = 0; i < 6; i++) anim.pts[i] = mix(anim.pts[i], anim.targetPts[i], k)
    anim.ripple = still ? 0 : Math.max(0.14, anim.ripple * 0.965)
    anim.phase = still ? 0.8 : now * 0.0018

    const dpr = Math.min(2, window.devicePixelRatio || 1)
    const { w, h } = size()
    if (canvasEl.width !== w * dpr || canvasEl.height !== h * dpr) {
      canvasEl.width = w * dpr
      canvasEl.height = h * dpr
    }
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0)
    ctx.clearRect(0, 0, w, h)

    const baici = uiStyle === 'baici'
    const palGood = baici
      ? (isDark ? [92, 178, 175] : [76, 152, 150])
      : (isDark ? [94, 188, 152] : [62, 148, 122])
    const palExp  = isDark ? [168, 134, 114] : [178, 128, 102]
    const palOver = isDark ? [224, 154, 88] : [214, 126, 62]
    const rgb = anim.tone <= 1 ? lerpColor(palGood, palExp, clamp(anim.tone)) : lerpColor(palExp, palOver, clamp(anim.tone - 1))
    const waterY = yPx(anim.level, h)
    const amp = still ? 0 : 2.2 + anim.ripple * 3.8

    ctx.beginPath()
    ctx.moveTo(0, h)
    for (let x = 0; x <= w; x += 6) ctx.lineTo(x, waterY + 2 + Math.sin(x * 0.022 - anim.phase * 0.9) * (amp * 0.72))
    ctx.lineTo(w, h)
    ctx.closePath()
    ctx.fillStyle = `rgba(${rgb[0]}, ${rgb[1]}, ${rgb[2]}, ${baici ? (isDark ? 0.16 : 0.14) : (isDark ? 0.14 : 0.11)})`
    ctx.fill()

    const grad = ctx.createLinearGradient(0, waterY - 4, 0, h)
    grad.addColorStop(0, `rgba(${rgb[0]}, ${rgb[1]}, ${rgb[2]}, ${baici ? (isDark ? 0.34 : 0.26) : (isDark ? 0.28 : 0.21)})`)
    grad.addColorStop(0.55, `rgba(${rgb[0]}, ${rgb[1]}, ${rgb[2]}, ${baici ? (isDark ? 0.22 : 0.19) : (isDark ? 0.18 : 0.15)})`)
    grad.addColorStop(1, `rgba(${rgb[0]}, ${rgb[1]}, ${rgb[2]}, ${baici ? (isDark ? 0.30 : 0.28) : (isDark ? 0.24 : 0.22)})`)

    ctx.beginPath()
    ctx.moveTo(0, h)
    for (let x = 0; x <= w; x += 4) ctx.lineTo(x, waterY + Math.sin(x * 0.026 + anim.phase) * amp + Math.cos(x * 0.013 - anim.phase * 0.6) * (amp * 0.35))
    ctx.lineTo(w, h)
    ctx.closePath()
    ctx.fillStyle = grad
    ctx.fill()

    ctx.beginPath()
    for (let x = 0; x <= w; x += 4) {
      const y = waterY + Math.sin(x * 0.026 + anim.phase) * amp + Math.cos(x * 0.013 - anim.phase * 0.6) * (amp * 0.35)
      if (x === 0) ctx.moveTo(x, y)
      else ctx.lineTo(x, y)
    }
    ctx.strokeStyle = baici
      ? (isDark ? 'rgba(255, 255, 255, 0.22)' : 'rgba(255, 255, 255, 0.78)')
      : `rgba(${rgb[0]}, ${rgb[1]}, ${rgb[2]}, ${isDark ? 0.56 : 0.48})`
    ctx.lineWidth = baici ? 1.4 : 1.2
    ctx.stroke()

    const moving = Math.abs(anim.refY - anim.targetRefY) > 0.002 || anim.pts.some((v, i) => Math.abs(v - anim.targetPts[i]) > 0.002)
    if (moving || forceOnce || !svgEl.childElementCount) drawOverlay()
    if (!still && !forceOnce && isVisible) rafId = requestAnimationFrame(drawFrame)
  }

  function pickMonth(e) {
    const r = svgEl.getBoundingClientRect(), w = size().w
    const px = ((e.clientX - r.left) / Math.max(1, r.width)) * w
    return clamp(Math.round(((px - 22) / Math.max(1, w - 44)) * 5), 0, 5)
  }
  svgEl.addEventListener('pointermove', e => {
    if (!curModel) return
    const i = pickMonth(e)
    if (anim.hoverIdx !== i) {
      anim.hoverIdx = i
      document.getElementById('vesselTip').textContent = curModel.fmtPoint(i)
      drawOverlay()
    }
  })
  svgEl.addEventListener('pointerleave', () => {
    if (anim.hoverIdx !== -1) {
      anim.hoverIdx = -1
      document.getElementById('vesselTip').textContent = ''
      drawOverlay()
    }
  })
  svgEl.addEventListener('click', e => onSelectMonth(pickMonth(e)))

  return {
    update(model, { monthIdx, mode, labels, dark, withRipple = true }) {
      curModel = model
      curMonthIdx = monthIdx
      curMode = mode
      curLabels = labels
      isDark = dark
      anim.targetLevel = model.level
      anim.targetRefY = model.refVal
      anim.targetPts = model.pts.slice()
      anim.targetTone = model.tone
      if (withRipple && !reducedMotion()) anim.ripple = Math.min(1, anim.ripple + 0.55)

      document.getElementById('vesselMetricName').textContent = model.metricName
      const valEl = document.getElementById('vesselMetricVal')
      valEl.textContent = model.metricVal
      valEl.className = model.metricTone
      const tag = document.getElementById('vesselStatusTag')
      tag.textContent = model.statusText
      tag.className = 'tag' + (model.statusCls ? ' ' + model.statusCls : '')
      document.getElementById('vesselTip').textContent = anim.hoverIdx >= 0 ? model.fmtPoint(anim.hoverIdx) : ''

      if (reducedMotion()) {
        anim.level = model.level
        anim.refY = model.refVal
        anim.pts = model.pts.slice()
        anim.tone = model.tone
        drawFrame(performance.now(), true)
      } else {
        drawOverlay()
        if (!rafId && isVisible) rafId = requestAnimationFrame(drawFrame)
      }
    },
    setDark(dark) {
      isDark = dark
      if (isVisible) drawFrame(performance.now(), true)
    },
    setStyle(style) {
      uiStyle = style === 'baici' ? 'baici' : 'qingliu'
      if (isVisible) drawFrame(performance.now(), true)
    },
    setVisible(vis) {
      isVisible = vis
      if (vis) {
        drawOverlay()
        if (reducedMotion()) drawFrame(performance.now(), true)
        else if (!rafId) rafId = requestAnimationFrame(drawFrame)
      } else if (rafId) {
        cancelAnimationFrame(rafId)
        rafId = 0
      }
    },
    redrawOverlay: drawOverlay,
  }
}
