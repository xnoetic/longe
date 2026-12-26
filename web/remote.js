// R-51..R-54 (D-104, #247). Trusted Host UI controller for Personal Desktop Remote Access.
// Default OFF; explicit confirmation before enabling; >= 128-bit one-time #pair= fragment;
// paired device ledger with one-click revoke and global emergency disconnect;
// prominent 「远端连接 · 受限能力」 indicator across light and dark themes.
import { node } from './controls.js'

const BANNER = '远端连接 · 受限能力'

export function createRemoteController({ api, modal, close, notice, report, onState }) {
  let state = { enabled: false, relayUrl: null, banner: BANNER, accessMode: 'ask', devices: [], activeSessions: [] }
  let pairing = null

  function emit() {
    const badge = document.getElementById('remoteBadge')
    const settingsBadge = document.getElementById('settingsRemoteBadge')
    const show = Boolean(state.enabled || (state.activeSessions && state.activeSessions.length))
    if (badge) { badge.hidden = !show; badge.textContent = state.banner || BANNER }
    if (settingsBadge) { settingsBadge.hidden = !show; settingsBadge.textContent = state.banner || BANNER }
    onState?.(state)
  }

  async function refresh() {
    try {
      const next = await api('remote')
      if (next && typeof next.enabled === 'boolean') {
        state = next
        emit()
      }
    } catch (error) {
      if (error.code === 'UNAUTHORIZED') throw error
    }
    return state
  }

  async function setEnabled(enabled) {
    try {
      state = await api('remote/enabled', { enabled, confirmed: true })
      if (!enabled) pairing = null
      close()
      emit()
      notice(enabled ? '已开启个人远端接入（受限能力）。' : '已关闭个人远端接入并断开全部隧道。')
    } catch (error) {
      report(error)
    }
  }

  function confirmToggle() {
    if (state.enabled) {
      modal('关闭个人远端接入？', [
        node('p', '关闭后将立即发送绑定活跃会话的吊销通知并切断全部远端隧道，已配对设备代次将失效。')
      ], [
        btn('取消', close, 'secondary'),
        btn('关闭并断开', () => setEnabled(false), 'primary')
      ])
      return
    }
    const list = node('ul', null, 'points')
    for (const item of [
      'LocalServer 仍仅监听 127.0.0.1，不放开非回环访问',
      '禁止打开或操控本机 TerminalHub 终端',
      '禁止开发者打包、安装或卸载应用、修改模型密钥、新增本机目录授权',
      '禁止自动进入「完全访问」，副作用一律走逐次结构化确认卡'
    ]) list.append(node('li', item))
    modal('开启个人远端接入？', [
      node('p', '开启后远端会话始终处于「远端连接 · 受限能力」上界内：'),
      list
    ], [
      btn('取消', close, 'secondary'),
      btn('开启受限远端接入', () => setEnabled(true), 'primary')
    ])
  }

  async function generatePairing() {
    try {
      const res = await api('remote/pair', {})
      pairing = res.ticket
      emit()
      notice('已生成高熵配对码片段（#pair= 仅留在本机片段，不发往服务端）。')
    } catch (error) {
      report(error)
    }
  }

  async function revokeDevice(deviceId) {
    try {
      state = await api(`remote/devices/${encodeURIComponent(deviceId)}/revoke`, {})
      emit()
      notice('已吊销该设备并立即断开活跃隧道。')
    } catch (error) {
      report(error)
    }
  }

  async function emergencyDisconnect() {
    try {
      state = await api('remote/emergency-disconnect', {})
      pairing = null
      emit()
      notice('已执行全局紧急断开，所有远端设备已失效。')
    } catch (error) {
      report(error)
    }
  }

  function btn(label, onClick, cls = 'secondary') {
    const b = node('button', label, cls)
    b.type = 'button'
    b.onclick = onClick
    return b
  }

  function renderSection({ section, card, row }) {
    const toggle = node('button', null, 'uiSwitch')
    toggle.type = 'button'
    toggle.id = 'remoteAccessSwitch'
    toggle.setAttribute('role', 'switch')
    toggle.setAttribute('aria-checked', String(Boolean(state.enabled)))
    toggle.setAttribute('aria-label', '个人远端接入')
    toggle.append(node('span'))
    toggle.onclick = confirmToggle

    const rows = [
      row({
        id: 'remote-access',
        title: '个人远端接入',
        hint: state.enabled
          ? `${state.banner || BANNER} · 默认禁终端/打包/安装卸载/改密钥/目录授权，仅限 127.0.0.1 回环宿主。`
          : '默认关闭。经 relayE2E/v1 零知识加密隧道连接，不开放非回环端口。',
        control: toggle
      })
    ]

    if (state.enabled) {
      const actions = [
        btn('生成配对码', generatePairing, 'secondary'),
        btn('全局紧急断开', emergencyDisconnect, 'secondary remove')
      ]
      rows.push(row({
        id: 'remote-pairing',
        title: '配对与紧急断开',
        hint: pairing
          ? '配对片段已生成（≥ 128-bit 随机熵），请通过扫码或本机复制传递，勿放入 URL 查询参数。'
          : '点击生成一次性高熵 #pair= 配对片段；紧急断开会立即吊销全部设备并切断隧道。',
        control: actions,
        wrap: true
      }))
      if (pairing) {
        const frag = node('code', pairing.fragment, 'spInfoValue mono')
        frag.id = 'remotePairingFragment'
        rows.push(row({
          title: '本次配对片段',
          kv: true,
          control: frag,
          wrap: true
        }))
      }
    }

    const devices = state.devices || []
    const liveIds = new Set((state.activeSessions || []).map(s => s.deviceId))
    if (devices.length) {
      for (const dev of devices) {
        const isLive = liveIds.has(dev.deviceId) && !dev.revoked
        const pill = node('span', dev.revoked ? '已吊销' : isLive ? '在线 · 受限' : '已配对',
          'spPill ' + (dev.revoked ? 'bad' : isLive ? 'warn' : 'ok'))
        const revokeBtn = btn('吊销', () => revokeDevice(dev.deviceId), 'secondary remove')
        revokeBtn.disabled = !!dev.revoked
        rows.push(row({
          title: `${dev.deviceName}（代次 ${dev.generation}）`,
          hint: `指纹 ${dev.publicKeyFingerprint}`,
          control: [pill, revokeBtn]
        }))
      }
    }

    const badge = node('span', state.banner || BANNER, 'modeBadge')
    badge.id = 'settingsRemoteBadge'
    badge.hidden = !(state.enabled || (state.activeSessions && state.activeSessions.length))

    return section('个人远端接入', card(...rows), {
      action: badge,
      desc: state.enabled ? `${BANNER}：桌面 LocalServer 仍仅监听 127.0.0.1，高危能力确定性拒绝（403）。` : undefined
    })
  }

  return {
    getState: () => state,
    refresh,
    renderSection,
    emit
  }
}
