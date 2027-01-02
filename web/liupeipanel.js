// D-145 (#456). Trusted Host-rendered 六辔 dual-track skill sidebar (`longe.panel.liupei`).
// Strictly read-only consumption of recorded `liupeiSkill` events (zero model requests, zero innerHTML).
// Never pre-enumerates or spoils un-triggered skills (no 百家谱, no preview switches).

const SVG_NS = 'http://www.w3.org/2000/svg'
const CN_NUM = ['一', '二', '三', '四', '五', '六', '七', '八']

const TONES = {
  道: { color: 'var(--lp-celadon)', soft: 'var(--lp-celadon-soft)', sealBg: 'var(--lp-seal-dao)', school: '道家' },
  法: { color: 'var(--lp-cinnabar)', soft: 'var(--lp-cinnabar-soft)', sealBg: 'var(--lp-seal-fa)', school: '法家' },
  吕: { color: 'var(--lp-moss)', soft: 'var(--lp-moss-soft)', sealBg: 'var(--lp-seal-lv)', school: '吕览' },
  医: { color: 'var(--lp-celadon)', soft: 'var(--lp-celadon-soft)', sealBg: 'var(--lp-seal-dao)', school: '医家' },
  墨: { color: 'var(--lp-slate)', soft: 'var(--lp-slate-soft)', sealBg: 'var(--lp-seal-mo)', school: '墨家' },
  兵: { color: 'var(--lp-ochre)', soft: 'var(--lp-ochre-soft)', sealBg: 'var(--lp-seal-bing)', school: '兵家' },
  术: { color: 'var(--lp-bronze)', soft: 'var(--lp-bronze-soft)', sealBg: 'var(--lp-seal-shu)', school: '大六壬' }
}

function svgEl(tag, attrs = {}) {
  const el = document.createElementNS(SVG_NS, tag)
  for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v))
  return el
}

function buildIdleReinsSvg() {
  const svg = svgEl('svg', {
    class: 'lpIdleReins drawing',
    viewBox: '0 0 68 32',
    fill: 'none',
    stroke: 'currentColor',
    'stroke-width': '1.25',
    'stroke-linecap': 'round',
    'aria-hidden': 'true'
  })
  for (const d of [
    'M4 5C22 5 38 12 58 16',
    'M4 9.5C22 9.5 38 13.5 58 16',
    'M4 14C22 14 38 15 58 16',
    'M4 18.5C22 18.5 38 16.5 58 16',
    'M4 23C22 23 38 18 58 16',
    'M4 27.5C22 27.5 38 20 58 16'
  ]) svg.append(svgEl('path', { d }))
  svg.append(svgEl('circle', { cx: '60.5', cy: '16', r: '2.6' }))
  return svg
}

function buildSealSvg(char, fillExpr) {
  const svg = svgEl('svg', { class: 'lpSealSvg drawing', viewBox: '0 0 48 48', 'aria-hidden': 'true' })
  svg.append(svgEl('rect', { x: '2.5', y: '2.5', width: '43', height: '43', rx: '6', fill: fillExpr, opacity: '0.94' }))
  svg.append(svgEl('rect', {
    x: '6', y: '6', width: '36', height: '36', rx: '3.5',
    fill: 'none', stroke: 'rgba(255,250,242,0.48)', 'stroke-width': '1.15',
    'stroke-dasharray': '14 2 22 1.5 18 2'
  }))
  const txt = svgEl('text', {
    x: '24', y: '31.5', 'text-anchor': 'middle', fill: '#fffaf2',
    'font-family': '"Songti SC","STSong","Noto Serif CJK SC",serif',
    'font-size': '22', 'font-weight': '600'
  })
  txt.textContent = char || '道'
  svg.append(txt)
  return svg
}

function toneFor(ev) {
  const base = TONES[ev?.seal] || TONES['道']
  return {
    color: ev?.alert ? 'var(--lp-danger)' : base.color,
    soft: ev?.alert ? 'var(--lp-danger-soft)' : base.soft,
    sealBg: ev?.alert ? 'var(--lp-seal-danger)' : base.sealBg,
    school: ev?.school || base.school
  }
}

export function createLiupeiPanel({ pane, panelAction, node, isVisible, isOverlay, unmaximizeOrCollapse }) {
  let sessionId = ''
  let stepText = ''
  let skills = []
  let activeIdx = -1
  let comboTimers = []
  let listSig = ''

  // Build static scaffold once (zero innerHTML)
  const plaque = node('div', null, 'lpPlaque')
  plaque.id = 'lpPlaque'
  plaque.setAttribute('aria-live', 'polite')

  const paper = node('div', null, 'lpPaper')
  paper.setAttribute('aria-hidden', 'true')
  const wash = node('div', null, 'lpWash')
  wash.setAttribute('aria-hidden', 'true')
  const stroke = node('div', null, 'lpStroke')
  stroke.setAttribute('aria-hidden', 'true')
  const innerRule = node('div', null, 'lpInnerRule')
  innerRule.setAttribute('aria-hidden', 'true')

  const plaqueBody = node('div', null, 'lpBody')
  plaqueBody.id = 'lpPlaqueBody'

  const footer = node('div', null, 'lpFooter')
  footer.id = 'lpPlaqueFooter'
  footer.hidden = true

  const comboPips = node('div', null, 'lpComboPips')
  const ops = node('div', null, 'lpOps')

  const replayBtn = node('button', '重演', 'lpOpBtn')
  replayBtn.type = 'button'
  replayBtn.id = 'lpReplayBtn'

  const locateBtn = node('button', '定位对话', 'lpOpBtn')
  locateBtn.type = 'button'
  locateBtn.id = 'lpLocateBtn'

  ops.append(replayBtn, locateBtn)
  footer.append(comboPips, ops)
  plaque.append(paper, wash, stroke, innerRule, plaqueBody, footer)

  const logSection = node('div', null, 'lpLogSection')
  const logHead = node('div', null, 'lpLogHead')
  const logTitle = node('span', '此局留痕')
  const logCount = node('span', '', 'lpLogCount')
  logCount.id = 'lpLogCount'
  logHead.append(logTitle, logCount)

  const logList = node('div', null, 'lpLogList')
  logList.id = 'lpSkillLog'
  logList.setAttribute('role', 'list')
  logSection.append(logHead, logList)

  pane.replaceChildren(plaque, logSection)

  function clearCombos() {
    for (const t of comboTimers) clearTimeout(t)
    comboTimers = []
  }

  function locateInChat(seq) {
    if (!seq || !Number.isInteger(seq)) return
    if (isOverlay?.()) unmaximizeOrCollapse?.()
    panelAction?.({ kind: 'scrollMessage', seq })
  }

  function syncSelection() {
    const rows = logList.querySelectorAll('.lpLogItem')
    rows.forEach((row, i) => {
      const sel = i === activeIdx
      row.classList.toggle('selected', sel)
      row.setAttribute('aria-current', sel ? 'true' : 'false')
    })
  }

  function renderPlaque(idx, animate = false) {
    activeIdx = idx
    syncSelection()

    const ev = idx >= 0 && idx < skills.length ? skills[idx] : null
    if (!ev) {
      plaque.className = 'lpPlaque'
      plaque.style.setProperty('--tone', 'var(--lp-celadon)')
      plaque.style.setProperty('--tone-soft', 'var(--lp-celadon-soft)')

      const idle = node('div', null, 'lpIdle')
      const word = node('div', '静观', 'lpIdleWord')
      const sub = node('div', stepText || '候命', 'lpIdleSub')
      idle.append(buildIdleReinsSvg(), word, sub)
      plaqueBody.replaceChildren(idle)
      footer.hidden = true
      return
    }

    const tone = toneFor(ev)
    plaque.className = 'lpPlaque active' + (ev.alert ? ' alert' : '')
    plaque.style.setProperty('--tone', tone.color)
    plaque.style.setProperty('--tone-soft', tone.soft)
    if (animate) {
      void plaque.offsetWidth
      plaque.classList.add('casting')
    }

    const scene = node('div', null, 'lpCast')
    const hero = node('div', null, 'lpCastHero')
    const titleBlock = node('div', null, 'lpCastTitleBlock')

    const callig = node('button', null, 'lpCalligraphy')
    callig.type = 'button'
    callig.title = '点击重演'
    callig.setAttribute('aria-label', `${ev.name}，点击重演`)
    ;[...(ev.name || '')].forEach((ch, i) => {
      const glyph = document.createElement('i')
      glyph.style.setProperty('--i', String(i))
      glyph.textContent = ch
      callig.append(glyph)
    })
    callig.onclick = () => renderPlaque(idx, true)

    const classic = node('div', null, 'lpClassic')
    if (ev.quote) classic.append(node('span', `「${ev.quote}」`, 'lpQuote'))
    if (ev.source) classic.append(node('span', ev.source, 'lpSource'))
    titleBlock.append(callig, classic)

    const sealWrap = node('div', null, 'lpSealWrap')
    sealWrap.append(buildSealSvg(ev.seal, tone.sealBg))

    hero.append(titleBlock, sealWrap)
    const fact = node('div', ev.effect || '', 'lpFact')
    scene.append(hero, fact)
    plaqueBody.replaceChildren(scene)

    // Same-step combo Chinese numerals (一 二 三) or school + index meta
    const sibs = ev.stepSeq != null
      ? skills.map((item, i) => ({ item, i })).filter(x => x.item.stepSeq === ev.stepSeq)
      : []
    comboPips.replaceChildren()
    if (sibs.length > 1) {
      sibs.forEach((x, k) => {
        const b = node('button', CN_NUM[k] || String(k + 1), 'lpComboNum' + (x.i === idx ? ' active' : ''))
        b.type = 'button'
        b.title = x.item.name || ''
        b.setAttribute('aria-label', `切到同一步第 ${k + 1} 招：${x.item.name || ''}`)
        b.onclick = () => { clearCombos(); renderPlaque(x.i, true) }
        comboPips.append(b)
      })
    } else {
      comboPips.append(node('span', `${tone.school} · 第 ${idx + 1} 招`, 'lpPlaqueMeta'))
    }

    replayBtn.onclick = () => renderPlaque(idx, true)
    const hasAnchor = Number.isInteger(ev.stepSeq) && ev.stepSeq > 0
    locateBtn.hidden = !hasAnchor
    locateBtn.onclick = () => locateInChat(ev.stepSeq)
    footer.hidden = false
  }

  function renderLog() {
    const sig = skills.map(s => `${s.id || ''}|${s.name || ''}|${s.effect || ''}|${s.alert ? 1 : 0}`).join('\n')
    logCount.textContent = skills.length ? `${skills.length} 招` : ''
    if (sig === listSig && logList.childElementCount > 0) {
      syncSelection()
      return
    }
    listSig = sig
    if (!skills.length) {
      logList.replaceChildren(node('div', '尚未发招', 'lpLogEmpty'))
      return
    }
    const items = skills.map((ev, i) => {
      const tone = toneFor(ev)
      const row = node('button', null, 'lpLogItem')
      row.type = 'button'
      row.setAttribute('role', 'listitem')
      row.dataset.skillName = ev.name || ''
      row.style.setProperty('--tone', tone.color)
      row.style.setProperty('--tone-soft', tone.soft)

      const mark = node('span', null, 'lpLogMark')
      mark.setAttribute('aria-hidden', 'true')

      const body = node('div', null, 'lpLogBody')
      const titleRow = node('div', null, 'lpLogTitleRow')
      titleRow.append(node('span', ev.name || '', 'lpLogName'), node('span', tone.school, 'lpLogSchool'))
      const brief = node('div', ev.effect || '', 'lpLogBrief')
      body.append(titleRow, brief)

      const step = node('span', String(i + 1).padStart(2, '0'), 'lpLogStep')
      row.append(mark, body, step)
      row.onclick = () => {
        clearCombos()
        renderPlaque(i, true)
        locateInChat(ev.stepSeq)
      }
      return row
    })
    logList.replaceChildren(...items)
    syncSelection()
    logList.scrollTop = logList.scrollHeight
  }

  renderPlaque(-1, false)
  renderLog()

  return {
    setData(data) {
      if (!data || !data.active) {
        clearCombos()
        sessionId = ''
        stepText = ''
        skills = []
        activeIdx = -1
        listSig = ''
        renderLog()
        renderPlaque(-1, false)
        return { added: 0 }
      }
      const nextSession = String(data.session || '')
      const nextSkills = Array.isArray(data.skills) ? data.skills : []
      const nextStep = String(data.stepText || '')
      const sameSession = nextSession === sessionId
      const prevCount = sameSession ? skills.length : 0
      const added = sameSession && nextSkills.length > prevCount ? nextSkills.length - prevCount : 0

      sessionId = nextSession
      stepText = nextStep
      skills = nextSkills
      renderLog()

      if (!skills.length) {
        clearCombos()
        renderPlaque(-1, false)
      } else if (added > 0 && isVisible?.()) {
        clearCombos()
        const start = prevCount
        for (let k = 0; k < added; k++) {
          const targetIdx = start + k
          if (k === 0) renderPlaque(targetIdx, true)
          else comboTimers.push(setTimeout(() => renderPlaque(targetIdx, true), k * 1400))
        }
      } else if (!sameSession || activeIdx < 0 || activeIdx >= skills.length) {
        clearCombos()
        renderPlaque(skills.length - 1, false)
      } else if (added > 0) {
        // Panel hidden when new skills arrived; advance pointer silently so opening shows the latest.
        activeIdx = skills.length - 1
        renderPlaque(activeIdx, false)
      }
      return { added }
    },
    activate() {
      if (!skills.length) renderPlaque(-1, false)
      else {
        const idx = activeIdx >= 0 && activeIdx < skills.length ? activeIdx : skills.length - 1
        renderPlaque(idx, false)
      }
    },
    dispose() {
      clearCombos()
    }
  }
}
