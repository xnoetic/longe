// S-9, S-10, R-14. Each mounted copy has its own model. Nothing here calls an Agent or the source conversation.
// Visual overrides are scoped to a single card. Reuse the component geometry and the board's existing tokens.
const boardSurfaceStyle = [
  ':host { font:inherit; color:var(--text); --ink:var(--text); --soft:var(--muted); --face:var(--surface); --well:var(--sunken); --edge:var(--control); --block:var(--surface); --lift:var(--surface); --top:var(--surface); --red:var(--accent); --seal:var(--accent); --over:var(--warn); --g1:var(--ok); --g2:var(--ok); --sh-slab:none; --sh-up:none; --sh-well:inset 0 0 0 1px var(--line); --sh-deep:var(--sh-well); --sh-key:inset 0 0 0 1px var(--control); --sh-press:var(--sh-well); --glow:transparent; --rim:transparent }',
  '.slab { padding:0; background:none; border-radius:0; box-shadow:none }',
  '.stat.main .drums,.stat.main .read>em { display:none }',
  '.stat.main .read>.vh { position:static; width:auto; height:auto; clip-path:none; white-space:normal; font-size:var(--text-xl); font-weight:var(--weight-semibold); font-variant-numeric:tabular-nums; overflow-wrap:anywhere }',
  '.tray,.in,.pull,.cells>label,.btn,.sld input { border-radius:var(--r) }',
  '.slab .col:not(.g-sm):not(.g-lg) { gap:14px }',
  '.sld input { height:30px; --fill:calc(10px + (100% - 20px)*var(--p,0)) }',
  '.sld input::-webkit-slider-runnable-track { height:8px; border-radius:4px }',
  '.sld input::-webkit-slider-thumb { width:20px; height:20px; margin-top:-6px; border-radius:50%; background:var(--surface); border:2px solid var(--ok); box-shadow:none }',
  '.sld input::-moz-range-track { height:8px; border-radius:4px }',
  '.sld input::-moz-range-thumb { width:18px; height:18px; border-radius:50%; background:var(--surface); border:2px solid var(--ok); box-shadow:none }',
  '.rule { margin-inline:10px }',
  '.btn:disabled { cursor:default }',
  '.unsaved { margin:10px 0 0; color:var(--warn); font-size:var(--text-sm) }',
].join('\n')
const surfaceViews = new Map()
// R-14. Saving waits for these, so an edit cannot be left behind while the worker is still checking it.
const surfaceChecks = new Set()
const surfacesChecked = async () => { while (surfaceChecks.size) await Promise.all(surfaceChecks) }
function releaseSurfaceView(article) {
  if (!article.classList.contains('surface')) return
  const host = article.querySelector('.boardSurface')
  surfaceViews.get(host)?.()
  surfaceViews.delete(host)
}
function clearSurfaceViews() {
  for (const dispose of surfaceViews.values()) dispose()
  surfaceViews.clear()
}
function surfaceBody(card) {
  const title = h('h3', { class: 'surfaceTitle' }, card.title || '交互卡片')
  const host = h('div', { class: 'boardSurface', 'data-ui': true, inert: !!card.locked }, '正在读取…')
  const board = app.board, root = host.attachShadow({ mode: 'open' })
  const present = () => host.isConnected && app.board === board && cardOf(card.id) === card && surfaceViews.has(host)
  let view, buttons, draft = null, checking = null, retry = 0
  surfaceViews.set(host, () => { clearTimeout(retry); observer.disconnect(); buttons?.disconnect(); view?.destroy() })
  // R-8. Never mount a clipboard, imported or restored description based on its claimed origin.
  async function load() {
    const ui = card.ui
    try {
      if (typeof ui !== 'string' || ui.length > 32768) throw new Error()
      const bytes = encoder.encode(ui)
      if (bytes.length > 32768) throw new Error()
      const verdict = await ask('validateSurface', { payload: toBase64(bytes) })
      if (!present() || ui !== card.ui) return
      if (verdict.valid !== true) throw new Error()
      const message = JSON.parse(ui), spec = message.createSurface
      if (message.version !== '1.0' || spec?.catalogId !== baiciRenderer.catalogId) throw new Error()
      const style = h('style', null, baiciRenderer.style, '\n', boardSurfaceStyle)
      const panel = h('div', { class: 'slab' }), unsaved = h('p', { class: 'unsaved', role: 'status', hidden: true })
      root.replaceChildren(style, panel, unsaved)
      const hold = text => { unsaved.textContent = text; unsaved.hidden = !text }
      // R-14. The renderer lets people type values that its own validator refuses, such as an empty bound label.
      // Put only a checked description on the board, otherwise the card could not be shown again.
      async function settleDraft() {
        while (draft && present()) {
          const { next, merge } = draft
          let valid
          try { valid = (await ask('validateSurface', { payload: toBase64(encoder.encode(next)) })).valid === true } catch (error) {
            // The worker answers an unacceptable description with a refusal. Anything else is worth another try.
            if (error.code !== 'bad_surface') {
              if (present()) {
                hold('刚才的改动还没存上，正在重试。')
                clearTimeout(retry)
                retry = setTimeout(checkDraft, 4000)
              }
              return
            }
            valid = false
          }
          if (!present() || card.locked || shut()) return
          if (draft.next !== next) continue
          draft = null
          hold(valid ? '' : '现在填的内容不能保存，白板里仍是上次的内容。')
          if (valid) change(() => { card.ui = next }, { merge })
          silenceActions()
        }
      }
      function checkDraft() {
        if (checking || !draft || !present()) return
        clearTimeout(retry)
        const check = checking = settleDraft().finally(() => { surfaceChecks.delete(check); checking = null })
        surfaceChecks.add(check)
        touched()
      }
      function silenceActions() {
        for (const button of panel.querySelectorAll('button.btn')) {
          button.disabled = true
          button.title = '白板里的按钮不能发送消息。'
        }
      }
      view = baiciRenderer.mount(panel, spec, {
        onChange(values) {
          if (!present() || card.locked || shut()) return
          // Serialize before changing the board. The renderer mutates its own state in place on every input.
          const next = JSON.stringify({ ...message, createSurface: { ...spec, dataModel: values } })
          if (encoder.encode(next).length > 32768) {
            say('这张交互卡片写得太长，已恢复上次的内容。')
            forget(card.id)
            redraw()
            return
          }
          const field = root.activeElement
          const merge = field?.matches('input[type=range],input[type=text],input[type=number],textarea')
            ? card.id + ':surface:' + [...panel.querySelectorAll('input,textarea')].indexOf(field) : null
          draft = { next, merge }
          silenceActions()
          checkDraft()
        }
      })
      // A tab may mount its button after the first paint. No onAction callback is ever provided.
      silenceActions()
      buttons = new MutationObserver(silenceActions)
      buttons.observe(panel, { childList: true, subtree: true })
    } catch {
      if (!present()) return
      view?.destroy()
      root.replaceChildren(h('p', null, '这张交互卡片暂时无法显示，原内容已保留。'))
    }
  }
  // Only visible cards need controls or a validation request, even on a board of 2,000 items.
  const observer = new IntersectionObserver(entries => {
    if (!present() || !entries.some(entry => entry.isIntersecting)) return
    observer.disconnect()
    load()
  })
  observer.observe(host)
  return [title, host]
}

// S-9, S-10. A notification carries only a location. The worker is still authoritative.
// Keep the newest target per board. Do not switch boards or disturb an editor on delivery.
const arrivedSurfaces = new Map()
function showArrivedSurface() {
  const delivery = arrivedSurfaces.get(app.id)
  if (!delivery || app.revision < delivery.revision || !stage.clientWidth || !stage.clientHeight) return
  arrivedSurfaces.delete(app.id)
  const card = cardOf(delivery.cardId)
  if (card?.kind !== 'surface' || app.revision !== delivery.revision) return
  // Reserve room for the floating tools and minimap. Only change the viewport, not the layout on disk.
  const roomX = stage.clientWidth - (stage.clientWidth >= 660 ? 184 : 0)
  const roomY = stage.clientHeight - 78
  const scale = Math.max(MIN_SCALE, Math.min(1, (roomX - 32) / card.w, (roomY - 24) / card.h))
  look({ x: roomX / 2 - (card.x + card.w / 2) * scale, y: roomY / 2 - (card.y + card.h / 2) * scale, scale })
}
window.addEventListener('longe:surface', async ({ detail }) => {
  if (!detail || typeof detail.boardId !== 'string' || typeof detail.cardId !== 'string' || !Number.isInteger(detail.revision)) return
  if (arrivedSurfaces.get(detail.boardId)?.revision >= detail.revision) return
  arrivedSurfaces.set(detail.boardId, detail)
  if (replacing || showing || app.closed) return
  if (app.id !== detail.boardId) {
    // D-150. A newly created board should appear in the board list immediately without switching away from the active board.
    if (!app.boards.some(b => b.id === detail.boardId)) {
      ask('state').then(state => { if (!replacing && !showing && !app.closed) takeState(state) }).catch(() => {})
    }
    return
  }
  if (editing || op || saver.dirty || saver.running) return
  if (app.revision < detail.revision) await refresh()
  if (app.id === detail.boardId && !app.closed && !editing && !op && !saver.dirty && !saver.running) showArrivedSurface()
})
