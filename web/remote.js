// R-73..R-76 (D-104, #247). Trusted Host UI controller for Personal Desktop Remote Access.
// Default OFF; explicit confirmation before enabling; >= 128-bit one-time #pair= fragment;
// paired device ledger with one-click revoke and global emergency disconnect;
// prominent 「远端连接 · 受限能力」 indicator across light and dark themes.
import { node } from './controls.js'
import { createRemoteDaemonController } from './remote-daemon-panel.js'

const BANNER = '远端连接 · 受限能力'

export function createRemoteController({ api, modal, close, notice, report, onState, onChange, lendSession }) {
  let state = { enabled: false, relayUrl: null, banner: BANNER, accessMode: 'ask', devices: [], activeSessions: [] }
  let pairing = null
  const daemonPanel = createRemoteDaemonController({
    api, modal, close, notice, report,
    onState: () => onState?.(state),
    onChange, lendSession,
  })

  let request = 0
  let timer
  let busy = ''
  const stopPath = 'remote/emergency-disconnect'

  function emit() {
    const show = Boolean(state.enabled || state.activeSessions?.length)
    for (const id of ['remoteBadge', 'settingsRemoteBadge']) {
      const badge = document.getElementById(id)
      if (badge) { badge.hidden = !show; badge.textContent = state.banner || BANNER }
    }
    onState?.(state)
  }

  // Focus also moves between the sandbox editor and local help. Such a move
  // must not initiate a remote-state request. A returning tab reads the Host,
  // and other open windows receive a content-free invalidation on mutations.
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && !busy) refresh().catch(report)
  })
  function schedule() {
    clearTimeout(timer)
    if (!state.enabled) return
    timer = setTimeout(() => refresh().catch(report), 1500)
  }

  async function refresh() {
    if (busy) return state
    const current = ++request
    const before = pairing
    try {
      const [next] = await Promise.all([api('remote'), daemonPanel.refresh()])
      if (current !== request || !next || typeof next.enabled !== 'boolean') return state
      if (!next.enabled || next.pendingPairingId !== pairing?.pairingId ||
          (pairing && Date.now() >= Date.parse(pairing.expiresUtc))) pairing = null
      if (JSON.stringify(next) !== JSON.stringify(state) || before !== pairing) {
        state = next
        emit()
      }
    } catch (error) {
      if (current !== request) return state
      pairing = null
      if (before) emit()
      if (error.code === 'UNAUTHORIZED') { state = {enabled:false}; emit(); throw error }
    } finally { if (current === request) schedule() }
    return state
  }

  async function change(path, body, done, origin = null) {
    // A panic stop takes precedence even when a pairing reply is outstanding.
    if (busy && (path !== stopPath || busy === stopPath)) return
    busy = path
    const current = ++request
    clearTimeout(timer)
    try {
      if ((origin || path === stopPath) && pairing) { pairing = null; emit() }
      const reply = await api(path, body)
      if (current !== request || (origin && !origin.live())) {
        if (reply.ticket) await api('remote/pair/' + reply.ticket.pairingId + '/cancel', {})
        return
      }
      if (reply.ticket) pairing = reply.ticket
      else if (typeof reply.enabled === 'boolean') state = reply
      if (!state.enabled || (pairing && !reply.ticket && state.pendingPairingId !== pairing.pairingId)) pairing = null
      emit()
      done()
    } catch (error) {
      if (current !== request) return
      pairing = null
      emit()
      if (origin && error.code !== 'UNAUTHORIZED') {
        if (origin.live()) origin.failed()
      } else report(error)
    } finally {
      if (current === request) {
        busy = ''
        // A lost HTTP receipt does not imply that the Host rejected the change.
        onChange?.()
        await refresh().catch(report)
      }
    }
  }

  function setEnabled(enabled) {
    return change('remote/enabled', { enabled, confirmed: true }, () => {
      close()
      notice(enabled ? '已开启受限接入。生成配对码后才会连接中继。' : '已关闭远端接入并断开全部设备。')
    })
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
      '本机只监听 127.0.0.1，由本机主动连接中继',
      '远端不能查看或操控本机终端（TerminalHub）',
      '禁止开发者打包、安装或卸载应用、修改模型密钥、新增本机目录授权',
      '不允许「完全访问」，每项变更都需要本机单独核对确认卡'
    ]) list.append(node('li', item))
    modal('开启个人远端接入？', [
      node('p', '开启后远端会话始终处于「远端连接 · 受限能力」上界内：'),
      list
    ], [
      btn('取消', close, 'secondary'),
      btn('开启受限远端接入', () => setEnabled(true), 'primary')
    ])
  }

  function generatePairing() {
    const label = node('label', '中继地址')
    const address = node('input')
    address.id = 'remoteRelayUrl'
    label.htmlFor = address.id
    address.type = 'url'
    address.autocomplete = 'off'
    address.spellcheck = false
    address.maxLength = 1024
    address.required = true
    address.value = state.relayUrl || ''
    address.placeholder = 'wss://…'
    const alert = node('p', '', 'remoteInputError')
    alert.id = 'remotePairError'
    alert.setAttribute('role', 'alert')
    address.setAttribute('aria-describedby', alert.id)
    const pair = btn('连接并生成', async () => {
      const relayUrl = address.value.trim()
      try {
        const parsed = new URL(relayUrl)
        if (/[?#@\\]/.test(relayUrl) || parsed.port === '0' || (parsed.protocol !== 'wss:' &&
            !(parsed.protocol === 'ws:' && relayUrl.startsWith('ws://127.0.0.1:')))) throw Error()
      } catch {
        alert.textContent = '请填写 wss 地址，去掉账号、查询参数和片段。'
        address.setAttribute('aria-invalid', 'true')
        address.focus()
        return
      }
      address.readOnly = true
      address.removeAttribute('aria-invalid')
      alert.textContent = ''
      pair.disabled = true
      pair.textContent = '正在连接…'
      await change('remote/pair', { relayUrl }, () => {
        close()
        notice('请仅向要配对的设备传递这段一次性配对码。')
      }, {
        live: () => address.isConnected && !!address.closest('dialog')?.open,
        failed: () => {
          alert.textContent = '无法连接此中继。请核对地址后重试，未显示配对码。'
          address.setAttribute('aria-invalid', 'true')
          address.focus()
        }
      })
      address.readOnly = false
      pair.disabled = false
      pair.textContent = '连接并生成'
    }, 'primary')
    modal('连接到中继', [label, address, alert,
      node('p', '请确认地址可信。新配对码在十分钟内有效，生成后会立即作废上一份。')],
    [btn('取消', close), pair])
    address.addEventListener('keydown', e => {
      if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); pair.click() }
    })
    address.focus()
  }

  function revokeDevice(deviceId) {
    return change('remote/devices/' + encodeURIComponent(deviceId) + '/revoke', {}, () => notice('已吊销该设备并断开连接。'))
  }

  function emergencyDisconnect() {
    return change(stopPath, {}, () => notice('已紧急断开全部连接，所有配对码和确认卡均已失效。'))
  }

  function reviewCard(item, name) {
    const path = 'remote/cards/' + encodeURIComponent(item.cardId)
    const confirm = () => change(path + '/confirm',
      { targetVersion: item.targetVersion, payloadHash: item.payloadHash }, () => {
        close()
        notice('本次授权条件已核对，没有执行文件写入。')
      })
    const reject = () => change(path + '/reject', {}, () => { close(); notice('已拒绝。') })
    modal('核对一次远端请求', [
      node('p', name + ' · 第 ' + item.sessionGen + ' 代设备'),
      node('p', item.action + ' · 目标版本 ' + item.targetVersion),
      node('code', item.payloadHash, 'remoteHash'),
      node('p', '仅确认这份载荷是否符合授权条件。不会写入文件或执行命令。请先在发送设备核对完整摘要。'),
      node('p', new Date(item.expiresUtc).toLocaleTimeString() + ' 前有效')
    ], [btn('拒绝', reject), btn('仅确认一次', confirm, 'primary')])
  }

  function btn(label, onClick, cls = 'secondary') {
    const b = node('button', label, cls)
    b.type = 'button'
    b.onclick = async () => {
      if (busy && onClick !== close && onClick !== emergencyDisconnect) return
      b.disabled = true
      b.setAttribute('aria-busy', 'true')
      try { await onClick() }
      finally { b.removeAttribute('aria-busy'); b.disabled = false }
    }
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
    toggle.onclick = () => { if (!busy) confirmToggle() }

    const rows = [
      row({
        id: 'remote-access',
        title: '允许已配对设备连接',
        hint: state.enabled
          ? '仅共享受限状态与应用数量。会话、密钥和目录不会共享。'
          : '默认关闭。开启后可通过端到端加密的中继连接自己的设备。',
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
          ? '请仅发给要配对的设备。十分钟内有效，用过即作废。'
          : '紧急断开会立即吊销全部设备并关闭远端接入。',
        control: actions,
        wrap: true
      }))
      if (pairing) {
        const frag = node('code', pairing.fragment, 'spInfoValue mono')
        frag.id = 'remotePairingFragment'
        rows.push(row({
          title: '本次配对片段',
          kv: true,
          control: [frag, btn('作废配对码', () => change('remote/pair/' + pairing.pairingId + '/cancel', {}, () => notice('已作废配对码。')))],
          wrap: true
        }))
      }
    }

    const devices = state.devices || []
    for (const item of state.pendingCards || []) {
      const device = devices.find(d => d.deviceId === item.deviceId && d.generation === item.sessionGen && !d.revoked)
      if (!device) continue
      rows.push(row({
        id: 'remote-confirm',
        title: device.deviceName + ' 请求确认',
        hint: '目标版本 ' + item.targetVersion + ' · 摘要 ' + item.payloadHash.slice(0, 12) + '…',
        control: btn('核对请求', () => reviewCard(item, device.deviceName))
      }))
    }
    const liveIds = new Set((state.activeSessions || []).map(s => s.deviceId))
    if (devices.length) {
      for (const dev of devices) {
        const isLive = liveIds.has(dev.deviceId) && !dev.revoked
        const pill = node('span', dev.revoked ? '已吊销' : isLive ? '在线 · 受限' : '已配对',
          'spPill ' + (dev.revoked ? 'bad' : isLive ? 'warn' : 'ok'))
        const revokeBtn = btn('吊销', () => revokeDevice(dev.deviceId), 'secondary remove')
        revokeBtn.disabled = !!dev.revoked
        const entry = row({
          title: `${dev.deviceName}（代次 ${dev.generation}）`,
          hint: '握手公钥指纹 ' + dev.publicKeyFingerprint + ' · 最近活动 ' + new Date(dev.lastActiveUtc).toLocaleString(),
          wrap: true,
          control: [pill, revokeBtn]
        })
        entry.classList.add('remoteDevice')
        rows.push(entry)
      }
    }

    const badge = node('span', state.banner || BANNER, 'modeBadge')
    badge.id = 'settingsRemoteBadge'
    badge.hidden = !(state.enabled || (state.activeSessions && state.activeSessions.length))

    const legacySection = section('个人远端接入', card(...rows), {
      action: badge,
      desc: state.enabled ? '远端无法操控终端，也不能更改应用与授权。' : undefined
    })
    return [legacySection, ...daemonPanel.renderSections({ section, card, row })]
  }

  return {
    getState: () => state,
    refresh,
    renderSection,
    emit
  }
}
