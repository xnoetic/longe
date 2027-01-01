// Host R-98 · D-122 · #379. Trusted read-only Waiting Inbox (「等你拍板」).
// Never persists to disk, never exposes approve/reject controls, and navigates to the exact owning surface.

export function createWaitingInbox(ctx) {
  const { api, node, button, icon, report, onNavigate, onCountChanged } = ctx
  let dialog = document.getElementById('inboxDialog')
  if (!dialog) {
    dialog = document.createElement('dialog')
    dialog.id = 'inboxDialog'
    dialog.setAttribute('aria-labelledby', 'inboxHeading')
    document.body.append(dialog)
  }

  let latest = { generatedAtMs: 0, totalCount: 0, items: [], degradedSources: [], hasApproveAction: false }
  let flashMessage = ''
  let inFlight = null
  let timer = null

  const syncChannel = typeof BroadcastChannel !== 'undefined'
    ? new BroadcastChannel('longe:inbox-sync')
    : null

  function formatDuration(ms) {
    const delta = Math.max(0, Date.now() - ms)
    const min = Math.floor(delta / 60000)
    if (min < 1) return '刚刚开始等'
    if (min < 60) return `已等 ${min} 分钟`
    const hrs = Math.floor(min / 60)
    if (hrs < 24) return `已等 ${hrs} 小时`
    const days = Math.floor(hrs / 24)
    return `已等 ${days} 天`
  }

  function formatExpiry(expiresAtMs) {
    if (expiresAtMs == null) return ''
    const left = expiresAtMs - Date.now()
    if (left <= 0) return '即将过期'
    const min = Math.ceil(left / 60000)
    if (min < 60) return `还剩 ${min} 分钟失效`
    const hrs = Math.ceil(min / 60)
    if (hrs < 24) return `还剩 ${hrs} 小时失效`
    const days = Math.ceil(hrs / 24)
    return `还剩 ${days} 天失效`
  }

  function render() {
    if (!dialog.open) return
    const head = node('div', null, 'inboxHead')
    const h2 = node('h2', null)
    h2.id = 'inboxHeading'
    h2.tabIndex = -1
    h2.append(node('span', '等你拍板'))
    if (latest.totalCount > 0) h2.append(node('span', String(latest.totalCount), 'inboxCount'))

    const actions = node('div', null, 'inboxHeadActions')
    const refreshBtn = button(null, () => refresh(true).catch(report), 'icon')
    refreshBtn.append(icon('refresh'))
    refreshBtn.title = '刷新清单'
    refreshBtn.setAttribute('aria-label', '刷新清单')
    const closeBtn = button(null, () => dialog.close(), 'icon')
    closeBtn.append(icon('close'))
    closeBtn.title = '关闭'
    closeBtn.setAttribute('aria-label', '关闭等你拍板清单')
    actions.append(refreshBtn, closeBtn)
    head.append(h2, actions)

    const body = node('div', null, 'inboxBody')

    if (latest.degradedSources?.length) {
      const warn = node('div', null, 'inboxDegraded')
      warn.setAttribute('role', 'status')
      for (const d of latest.degradedSources) {
        warn.append(node('p', `${d.sourceLabel}：${d.reason}`))
      }
      body.append(warn)
    }

    if (flashMessage) {
      const info = node('div', flashMessage, 'inboxNotice')
      info.setAttribute('role', 'status')
      body.append(info)
    }

    if (!latest.items?.length) {
      body.append(node('p', '眼下没有等你拍板的事。', 'inboxEmpty'))
    } else {
      const list = node('ul', null, 'inboxList')
      list.setAttribute('aria-label', '等你拍板事项列表')
      for (const item of latest.items) {
        const li = node('li', null, 'inboxRow')
        li.dataset.kind = item.kind
        li.dataset.itemId = item.id

        // Read-only navigation button: strictly ZERO approve/reject actions here (Host R-98).
        const openBtn = button(null, () => handleOpenItem(item).catch(report), 'inboxOpen')
        const top = node('div', null, 'inboxRowTop')
        top.append(
          node('span', item.sourceLabel, 'inboxSource'),
          node('span', item.categoryLabel, 'inboxCategory')
        )
        const meta = node('div', null, 'inboxRowMeta')
        meta.append(node('span', formatDuration(item.waitingSinceMs)))
        const expText = formatExpiry(item.expiresAtMs)
        if (expText) meta.append(node('span', expText, 'inboxExpiry'))
        if (item.statusNote) meta.append(node('span', item.statusNote))
        openBtn.append(top, meta)
        openBtn.setAttribute('aria-label', `${item.sourceLabel}，${item.categoryLabel}，点击前往原处处理`)
        li.append(openBtn)
        list.append(li)
      }
      body.append(list)
    }

    const foot = node('div', '清单只读现算，不留批准按钮；点击任一项前往原处确认。', 'inboxFoot')
    dialog.replaceChildren(head, body, foot)
  }

  async function handleOpenItem(item) {
    flashMessage = ''
    const check = await api('inbox/check', { itemId: item.id })
    if (check?.alreadyHandled) {
      flashMessage = check.message || '已经办过了'
      await refresh(true)
      announce()
      return
    }
    if (item.kind === 'session_expired' && item.targetId) {
      await api('inbox/ack-expired', { sessionId: item.targetId }).catch(() => {})
      announce()
    }
    dialog.close()
    await onNavigate?.(item)
    await refresh(true).catch(() => {})
  }

  async function refresh(silent = false) {
    if (ctx.isUnavailable?.()) return latest
    if (typeof navigator !== 'undefined' && navigator.onLine === false) return latest
    if (inFlight) return inFlight
    inFlight = (async () => {
      try {
        const snap = await api('inbox')
        if (snap && typeof snap.totalCount === 'number') {
          latest = snap
          onCountChanged?.(latest)
          render()
        }
        return latest
      } catch (err) {
        if (!silent) throw err
        return latest
      } finally {
        inFlight = null
      }
    })()
    return inFlight
  }

  function announce() {
    syncChannel?.postMessage({ type: 'refresh', at: Date.now() })
  }

  async function open() {
    flashMessage = ''
    await refresh(true)
    if (!dialog.open) dialog.showModal()
    render()
    dialog.querySelector('#inboxHeading')?.focus({ preventScroll: true })
  }

  if (syncChannel) {
    syncChannel.onmessage = () => { refresh(true).catch(() => {}) }
  }
  let lastBackgroundPollAt = Date.now()
  window.addEventListener('focus', () => {
    if (dialog.open) refresh(true).catch(() => {})
  })
  timer = setInterval(() => {
    if (dialog.open) {
      refresh(true).catch(() => {})
      return
    }
    if (ctx.isPaused?.() || !ctx.shouldPollBackground?.()) return
    const now = Date.now()
    if (now - lastBackgroundPollAt < 60000) return
    lastBackgroundPollAt = now
    refresh(true).catch(() => {})
  }, 15000)

  return {
    open,
    refresh,
    announce,
    snapshot: () => latest,
    count: () => latest.totalCount || 0,
    close: () => { if (dialog.open) dialog.close() },
    dispose: () => {
      if (timer) clearInterval(timer)
      syncChannel?.close()
    }
  }
}
