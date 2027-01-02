// M17, S-104, Worker R-18. Load after the pinned renderer in an isolated document.
// Trust and completion come from the authenticated host, never from the activity itself.
(() => {
  'use strict'
  const commit = '992aaaf6b4542a2bcf3d6b24891e268548a151b3'
  const mounted = new WeakMap()
  function mount(root, content, host) {
    mounted.get(root)?.destroy()
    const surface = content?.surface?.createSurface
    if (host?.trusted !== true || host.completed !== true || !host.sessionId ||
        content?.catalogCommit !== commit || content.catalogId !== baiciRenderer.catalogId ||
        content.surface?.version !== '1.0' || surface?.catalogId !== content.catalogId ||
        !surface.surfaceId || !surface.components?.length || !content.fallbackText?.trim() ||
        !host.isLive() || host.currentSession() !== host.sessionId) return null
    const session = host.sessionId
    const view = root.shadowRoot ?? root.attachShadow({ mode: 'open' })
    const sheet = new CSSStyleSheet()
    sheet.replaceSync(baiciRenderer.style)
    view.adoptedStyleSheets = [sheet]
    const surfaceRoot = document.createElement('div')
    surfaceRoot.className = 'slab'
    view.replaceChildren(surfaceRoot)
    let handle
    let ownedDraft = null
    const result = {
      get state() { return handle.state },
      destroy() {
        if (mounted.get(root) !== result) return
        mounted.delete(root)
        handle?.destroy()
        view.replaceChildren()
      }
    }
    mounted.set(root, result)
    try {
      handle = baiciRenderer.mount(surfaceRoot, structuredClone(surface), {
        onAction({ userMessage }) {
          if (mounted.get(root) !== result || !root.isConnected || !host.isLive() ||
              host.currentSession() !== session || typeof userMessage !== 'string' ||
              !userMessage.trim() || userMessage.length > 16000) return
          const draft = host.getDraft()
          if (draft.attachments?.length || (draft.text && draft.text !== ownedDraft)) return
          // Never forward context, hidden properties or local state. The user sends separately.
          host.setDraft(userMessage)
          ownedDraft = userMessage
        }
      })
      return result
    } catch {
      result.destroy()
      return null // The independent text answer remains readable.
    }
  }
  window.LongeAgUiBaici = Object.freeze({ mount })
})()
