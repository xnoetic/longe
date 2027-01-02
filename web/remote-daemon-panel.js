// M18 (#429, D-138). Local Host UI controller for:
// 1) Personal Remote Daemon management (/api/daemon/*): enable/disable, pairing tickets,
//    paired devices (role / maxMode / workspace / revoke / compromised reset), and incoming notices;
// 2) Path A Multi-Host Client Switcher (/api/remote-bridge/*): add remote host via pairing link,
//    update host address without re-pairing, remove host, and open bridged remote workbench panel.
import { node } from './controls.js'

export function createRemoteDaemonController({ api, modal, close, notice, report, onState, onChange }) {
  let daemon = null
  let hosts = []
  let latestTicket = null
  let busy = false

  function emit() {
    onState?.({ daemon, hosts })
  }

  async function refresh() {
    try {
      const [d, h] = await Promise.all([
        api('daemon').catch(() => null),
        api('remote-bridge/hosts').catch(() => ({ hosts: [] })),
      ])
      daemon = d
      hosts = Array.isArray(h?.hosts) ? h.hosts : []
      emit()
    } catch (err) {
      if (err.code === 'UNAUTHORIZED') throw err
    }
    return { daemon, hosts }
  }

  async function runAction(fn, successMsg) {
    if (busy) return
    busy = true
    try {
      const res = await fn()
      if (successMsg) notice(successMsg)
      onChange?.()
      await refresh()
      return res
    } catch (err) {
      report(err)
    } finally {
      busy = false
    }
  }

  function btn(label, onClick, cls = 'secondary') {
    const b = node('button', label, cls)
    b.type = 'button'
    b.onclick = async () => {
      if (busy && onClick !== close) return
      b.disabled = true
      try { await onClick() } finally { b.disabled = false }
    }
    return b
  }

  function openEnableModal() {
    const cfg = daemon?.config || {}
    const nameIn = node('input')
    nameIn.value = cfg.hostName || ''
    nameIn.placeholder = '主机展示名（例如：工作站）'
    const listenIn = node('input')
    listenIn.value = cfg.listenAddress || '127.0.0.1:17311'
    listenIn.placeholder = '0.0.0.0:17311 或 127.0.0.1:17311'
    const advIn = node('input')
    advIn.value = cfg.advertiseAddress || ''
    advIn.placeholder = '对外访问地址（监听 0.0.0.0 时必填，如 192.168.1.20:17311）'
    const pubIn = node('input')
    pubIn.value = cfg.publicUrl || ''
    pubIn.placeholder = '公信 HTTPS 域名（可选，如 https://longe.example.com）'

    modal('开启个人远程守护进程？', [
      node('p', '开启后本机在独立远程端口接受已配对设备直连，不影响 127.0.0.1:17310 的回环隔离。'),
      node('label', '主机名称'), nameIn,
      node('label', '监听地址'), listenIn,
      node('label', '广播地址（配对链接用）'), advIn,
      node('label', '公信 HTTPS 地址（可选）'), pubIn,
    ], [
      btn('取消', close),
      btn('确认开启监听', async () => {
        const body = {
          confirmed: true,
          ...(nameIn.value.trim() ? { hostName: nameIn.value.trim() } : {}),
          ...(listenIn.value.trim() ? { listenAddress: listenIn.value.trim() } : {}),
          ...(advIn.value.trim() ? { advertiseAddress: advIn.value.trim() } : {}),
          ...(pubIn.value.trim() ? { publicUrl: pubIn.value.trim() } : {}),
        }
        await runAction(() => api('daemon/enable', body), '已开启个人远程守护进程。')
        close()
      }, 'primary'),
    ])
  }

  function openGeneratePairModal() {
    const roleSel = node('select')
    for (const [val, text] of [['viewer', '仅查看 (viewer)'], ['operator', '操作者 (operator)']]) {
      const opt = node('option', text)
      opt.value = val
      roleSel.append(opt)
    }
    const modeSel = node('select')
    for (const [val, text] of [['ask', '逐次确认 (ask)'], ['acceptEdits', '允许编辑 (acceptEdits)'], ['full', '完全访问 (full)']]) {
      const opt = node('option', text)
      opt.value = val
      modeSel.append(opt)
    }
    const browserChk = node('input')
    browserChk.type = 'checkbox'
    const browserLbl = node('label', ' 同时生成浏览器直连地址')
    browserLbl.prepend(browserChk)

    modal('生成一次性远程配对码', [
      node('p', '配对码 10 分钟有效、仅可使用一次，请勿截图外泄。'),
      node('label', '设备角色'), roleSel,
      node('label', '权限上限'), modeSel,
      browserLbl,
    ], [
      btn('取消', close),
      btn('生成配对码', async () => {
        const ticket = await runAction(() => api('daemon/pair', {
          role: roleSel.value,
          maxMode: modeSel.value,
          browser: browserChk.checked,
        }), '已生成一次性配对码。')
        if (ticket) latestTicket = ticket
        close()
      }, 'primary'),
    ])
  }

  function openAddRemoteHostModal() {
    const uriIn = node('input')
    uriIn.placeholder = '粘贴 longe://pair?addr=...&hfp=...#pair=... 链接'
    const nameIn = node('input')
    nameIn.placeholder = '本设备展示名（可选）'

    modal('添加远程 Longe 主机', [
      node('p', '客户端将校验主机长期公钥指纹 (hfp) 并钉扎证书，无需跳过任何自签证书警告。'),
      node('label', '一次性配对链接'), uriIn,
      node('label', '本设备名称（可选）'), nameIn,
    ], [
      btn('取消', close),
      btn('配对并保存', async () => {
        const uri = uriIn.value.trim()
        if (!uri) return
        await runAction(() => api('remote-bridge/pair', {
          uri,
          ...(nameIn.value.trim() ? { deviceName: nameIn.value.trim() } : {}),
        }), '已配对远程主机并安全存入本机密钥库。')
        close()
      }, 'primary'),
    ])
  }

  function openUpdateAddressModal(host) {
    const addrIn = node('input')
    addrIn.value = host.address || ''
    addrIn.placeholder = 'https://新IP或域名:17311'

    modal(`更新远程主机地址：${host.hostName}`, [
      node('p', '更新地址后仍沿用已钉扎主机指纹与设备私钥，无需重新配对。'),
      node('label', '新地址'), addrIn,
    ], [
      btn('取消', close),
      btn('保存地址', async () => {
        const address = addrIn.value.trim()
        if (!address) return
        await runAction(
          () => api(`remote-bridge/hosts/${encodeURIComponent(host.hostId)}/address`, { address }),
          '已更新远程主机地址（免重配）。',
        )
        close()
      }, 'primary'),
    ])
  }

  async function openRemoteHostPreview(host) {
    try {
      const [info, projReply] = await Promise.all([
        api(`remote-bridge/hosts/${encodeURIComponent(host.hostId)}/connect`, {}),
        api(`remote-bridge/hosts/${encodeURIComponent(host.hostId)}/projects`),
      ])
      const list = node('ul', null, 'points')
      for (const p of projReply?.projects || []) {
        list.append(node('li', `${p.name}（${p.status}）`))
      }
      if (!list.childNodes.length) list.append(node('li', '该主机暂无对本设备开放的已授权项目。'))
      modal(`已连接远程主机：${info.hostName}`, [
        node('p', `角色：${info.role} · 权限上限：${info.maxMode} · 代次 ${info.sessionGen} · 模式：${info.tlsMode}`),
        node('p', `主机指纹：${info.hfp}`),
        node('p', '可见项目：'),
        list,
      ], [btn('关闭', close, 'primary')])
      await refresh()
    } catch (err) {
      report(err)
      await refresh()
    }
  }

  function renderSections({ section, card, row }) {
    const blocks = []

    // 1) Client-side Path A Multi-Host Switcher
    const hostRows = [
      row({
        id: 'remote-hosts-switcher',
        title: '选择运行主机（本机 / 远程主机）',
        hint: '通过本机宿主直连已配对的远程守护进程；私钥由本机安全密钥库保管，不落盘明文。',
        control: [btn('添加远程主机', openAddRemoteHostModal, 'primary')],
      }),
    ]
    for (const h of hosts) {
      const stateLabel = {
        connected: '已连接',
        idle: '已配对',
        identity_mismatch: '身份不匹配（已阻断）',
        revoked: '已被吊销',
        offline: '离线',
      }[h.connectionState] || h.connectionState
      const pillCls = h.connectionState === 'connected' ? 'ok'
        : (h.connectionState === 'identity_mismatch' || h.connectionState === 'revoked') ? 'bad' : 'warn'
      hostRows.push(row({
        title: `${h.hostName}（${h.address}）`,
        hint: `模式 ${h.tlsMode} · 角色 ${h.role} · 上限 ${h.maxMode} · hfp ${String(h.hfp || '').slice(0, 12)}…`,
        wrap: true,
        control: [
          node('span', stateLabel, `spPill ${pillCls}`),
          btn('连接查看', () => openRemoteHostPreview(h)),
          btn('改地址', () => openUpdateAddressModal(h)),
          btn('移除', () => runAction(() => api(`remote-bridge/hosts/${encodeURIComponent(h.hostId)}/remove`, {}), '已移除远程主机与对应私钥。'), 'secondary remove'),
        ],
      }))
    }
    blocks.push(section('远程主机直连（客户端）', card(...hostRows), {
      desc: '主机公钥指纹在首次配对时钉扎；若远端密钥变更将立即触发 HOST_IDENTITY_MISMATCH 硬阻断。',
    }))

    // 2) Host-side Personal Remote Daemon controls
    if (daemon) {
      const dRows = []
      const on = Boolean(daemon.enabled)
      const sw = node('button', null, 'uiSwitch')
      sw.type = 'button'
      sw.id = 'remoteDaemonSwitch'
      sw.setAttribute('role', 'switch')
      sw.setAttribute('aria-checked', String(on))
      sw.setAttribute('aria-label', '个人远程守护进程')
      sw.append(node('span'))
      sw.onclick = () => {
        if (on) {
          runAction(() => api('daemon/disable', { confirmed: true }), '已关闭远程守护监听（已配对设备保留）。')
        } else {
          openEnableModal()
        }
      }
      dRows.push(row({
        id: 'remote-daemon-toggle',
        title: '个人远程守护端口',
        hint: on
          ? `监听中（端口 ${daemon.boundPort || daemon.config?.listenAddress || '17311'}），在线会话 ${(daemon.activeSessions || []).length} 个。`
          : '默认关闭。开启后可由自己的其他设备或浏览器直连本机工作台。',
        control: sw,
      }))

      if (on) {
        dRows.push(row({
          id: 'remote-daemon-actions',
          title: '配对与紧急处置',
          hint: '生成 10 分钟一次性配对码，或立即吊销全部远端设备。',
          wrap: true,
          control: [
            btn('生成配对码', openGeneratePairModal, 'primary'),
            btn('断开并吊销全部设备', () => runAction(() => api('daemon/disconnect-all', { confirmed: true }), '已断开并吊销全部远程设备。'), 'secondary remove'),
          ],
        }))
        if (latestTicket) {
          dRows.push(row({
            title: '最新配对链接（单次有效）',
            hint: `hfp=${latestTicket.hfp} · 角色 ${latestTicket.role} · 上限 ${latestTicket.maxMode}`,
            wrap: true,
            control: [node('code', latestTicket.uri || latestTicket.browserUri || latestTicket.codeBase32, 'spInfoValue mono')],
          }))
        }
      }

      for (const n of daemon.notices || []) {
        dRows.push(row({
          title: '远程守护提醒',
          hint: n.message,
          wrap: true,
          control: [
            btn('知道了', () => runAction(() => api(`daemon/notices/${encodeURIComponent(n.noticeId)}/dismiss`, {}))),
          ],
        }))
      }

      for (const dev of daemon.devices || []) {
        const revoked = dev.state === 'revoked'
        dRows.push(row({
          title: `${dev.name}（代次 ${dev.generation}）`,
          hint: `角色 ${dev.role} · 上限 ${dev.maxMode} · 模式 ${dev.tlsMode}`,
          wrap: true,
          control: [
            node('span', revoked ? '已吊销' : '已配对', `spPill ${revoked ? 'bad' : 'ok'}`),
            btn('吊销', () => runAction(() => api(`daemon/devices/${encodeURIComponent(dev.deviceId)}/revoke`, { confirmed: true }), `已吊销设备 ${dev.name}。`), 'secondary remove'),
          ],
        }))
      }

      blocks.push(section('个人远程守护进程（本机作为主机）', card(...dRows), {
        desc: '独立远程端口仅开放受控工作台契约，不开放本机终端、模型密钥读取、应用安装或设备管理。',
      }))
    }

    return blocks
  }

  return {
    refresh,
    renderSections,
    getState: () => ({ daemon, hosts }),
  }
}
