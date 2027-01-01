// Host R-99 · D-122 · #380. Daemon web notification client with BroadcastChannel multi-tab deduplication
// and tab-title waiting count indicator. Respects opt-in default, OS denial, and zero approve buttons.

export function createNotifications(ctx) {
  const { api, onOpenInbox, getBaseTitle } = ctx
  const tabId = Math.random().toString(36).slice(2) + '-' + Date.now()
  let leaderId = tabId
  let leaderSeenAt = Date.now()
  let timer = null
  const seenNotifIds = new Set()

  const channel = typeof BroadcastChannel !== 'undefined'
    ? new BroadcastChannel('longe:notif-leader')
    : null

  if (channel) {
    channel.onmessage = ev => {
      const msg = ev.data
      if (!msg || typeof msg !== 'object') return
      if (msg.type === 'heartbeat') {
        if (msg.tabId < leaderId || Date.now() - leaderSeenAt > 20000) {
          leaderId = msg.tabId
        }
        if (msg.tabId === leaderId) leaderSeenAt = Date.now()
      } else if (msg.type === 'shown' && msg.id) {
        seenNotifIds.add(msg.id)
      }
    }
  }

  function electLeader() {
    const now = Date.now()
    if (now - leaderSeenAt > 18000) leaderId = tabId
    channel?.postMessage({ type: 'heartbeat', tabId, at: now })
    return leaderId === tabId
  }

  function updateTabTitle(count) {
    const base = getBaseTitle?.() || 'Longe'
    document.title = count > 0 ? `(${count}) ${base}` : base
  }

  async function poll() {
    if (ctx.isUnavailable?.()) return
    if (typeof navigator !== 'undefined' && navigator.onLine === false) return
    const isLeader = electLeader()
    try {
      const data = await api('notifications/poll' + (isLeader ? '?consume=1' : ''))
      if (!data) return
      updateTabTitle(Number(data.pendingInboxCount || 0))
      if (!isLeader || !data.settings?.enabled) return
      if (typeof Notification === 'undefined') return
      if (Notification.permission === 'denied') {
        if (data.settings.systemPermissionState !== 'denied') {
          api('notifications/settings', { systemPermissionState: 'denied' }).catch(() => {})
        }
        return
      }
      if (Notification.permission !== 'granted') return
      for (const item of data.pendingDelivery || []) {
        if (!item?.id || seenNotifIds.has(item.id)) continue
        seenNotifIds.add(item.id)
        channel?.postMessage({ type: 'shown', id: item.id })
        const n = new Notification(item.title || 'Longe', { body: item.body || '', tag: item.id })
        n.onclick = () => {
          window.focus()
          onOpenInbox?.()
          n.close()
        }
      }
    } catch {
      // Quietly ignore transient offline polls; inbox still holds all items.
    }
  }

  async function requestBrowserPermission() {
    if (typeof Notification === 'undefined') return 'unsupported'
    if (Notification.permission === 'granted') {
      await api('notifications/settings', { systemPermissionState: 'granted' }).catch(() => {})
      return 'granted'
    }
    if (Notification.permission === 'denied') {
      await api('notifications/settings', { systemPermissionState: 'denied' }).catch(() => {})
      return 'denied'
    }
    const perm = await Notification.requestPermission()
    const mapped = perm === 'granted' ? 'granted' : perm === 'denied' ? 'denied' : 'unknown'
    await api('notifications/settings', { systemPermissionState: mapped }).catch(() => {})
    return mapped
  }

  timer = setInterval(() => {
    if (ctx.isPaused?.() || !ctx.isEnabled?.()) return
    poll()
  }, 10000)

  return {
    poll,
    updateTabTitle,
    requestBrowserPermission,
    dispose: () => {
      if (timer) clearInterval(timer)
      channel?.close()
    }
  }
}
