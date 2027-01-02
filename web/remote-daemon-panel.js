// M18 (#429, D-141). Local Host UI controller for:
// 1) Personal Remote Daemon management (/api/daemon/*): enable/disable, pairing tickets,
//    paired devices (role / maxMode / workspace / revoke / compromised reset), and incoming notices;
// 2) Path A Multi-Host Client Switcher (/api/remote-bridge/*): add remote host via pairing link,
//    update host address without re-pairing, remove host, and open its workbench in a window that this Host serves.
import { node } from './controls.js'

const MODES = { ask: '逐次确认', acceptEdits: '允许编辑', full: '完全访问' }
const ROLES = { viewer: '仅查看', operator: '操作者' }
const label = (names, value) => names[value] || value || '逐次确认'
const PAIR_POLL = 3000

export function createRemoteDaemonController({ api, modal, close, notice, report, onState, onChange, lendSession }) {
  let daemon = null
  let hosts = []
  let latestTicket = null
  let projects = []
  let commands = []
  let busy = false
  let pollTimer = null
  const workbenches = new Set()

  // A workbench window holds no credential of its own. It asks the window that opened it, after a reload too.
  window.addEventListener('message', event => {
    if (event.origin !== window.location.origin || event.data?.longeRemote !== 'session' ||
        !workbenches.has(event.source)) return
    lendSession?.(session => event.source.postMessage({ longeRemoteSession: session }, window.location.origin))
  })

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
      const waiting = daemon?.pendingPairing
      if (latestTicket && waiting?.pairingId !== latestTicket.pairingId) latestTicket = null
      if (daemon?.devices?.length || daemon?.enabled) {
        const [p, c] = await Promise.all([
          api('projects').catch(() => null),
          api('daemon/preserved-commands').catch(() => null),
        ])
        projects = p?.projects || []
        commands = c?.commands || []
      } else commands = []
      clearTimeout(pollTimer)
      // The other device acts on its own time. Watch for it only while a code is out.
      if (waiting) pollTimer = setTimeout(() => refresh().catch(report), PAIR_POLL)
      emit()
    } catch (err) {
      if (err.code === 'UNAUTHORIZED') throw err
    }
    return { daemon, hosts }
  }

  /** Returns null when the action failed. The dialog then stays open with what was typed. */
  async function runAction(fn, successMsg) {
    if (busy) return null
    busy = true
    try {
      const res = await fn()
      if (successMsg) notice(successMsg)
      onChange?.()
      await refresh()
      return res ?? true
    } catch (err) {
      report(err)
      return null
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

  function confirmAction(title, lines, action, run) {
    modal(title, lines.map(text => node('p', text)), [
      btn('取消', close),
      btn(action, async () => { if (await run()) close() }, 'primary'),
    ])
  }

  function select(names, value) {
    const sel = node('select')
    for (const [key, text] of Object.entries(names)) {
      const opt = node('option', text)
      opt.value = key
      sel.append(opt)
    }
    sel.value = value
    return sel
  }

  function named(text, control) {
    const wrap = node('label', text)
    wrap.append(control)
    return wrap
  }

  /** Projects a device may see. `read` gives null for all of them, ones added later included. */
  function projectPicker(allowed) {
    const box = node('fieldset')
    box.append(node('legend', '可访问的项目'))
    const tick = (text, checked) => {
      const input = node('input')
      input.type = 'checkbox'
      input.checked = checked
      const line = node('label')
      line.append(input, ' ' + text)
      box.append(line)
      return input
    }
    const all = tick('全部已授权项目（包括以后添加的）', !allowed)
    const known = new Set(projects.map(p => p.workspaceId))
    const rows = [...projects.map(p => [p.workspaceId, p.name]),
      ...(allowed || []).filter(id => !known.has(id)).map(id => [id, `已移除的项目 ${id.slice(0, 8)}`])]
    const boxes = rows.map(([id, name]) => [id, tick(name, Boolean(allowed?.includes(id)))])
    const sync = () => boxes.forEach(([, input]) => { input.disabled = all.checked })
    all.onchange = sync
    sync()
    return { box, read: () => all.checked ? null : boxes.filter(([, i]) => i.checked).map(([id]) => id) }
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
      named('主机名称', nameIn),
      named('监听地址', listenIn),
      named('广播地址（配对链接用）', advIn),
      named('公信 HTTPS 地址（可选）', pubIn),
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
        if (await runAction(() => api('daemon/enable', body), '已开启个人远程守护进程。')) close()
      }, 'primary'),
    ])
  }

  function openGeneratePairModal() {
    const roleSel = select(ROLES, 'viewer')
    const modeSel = select(MODES, 'ask')
    const scope = projectPicker(null)
    const check = text => {
      const input = node('input')
      input.type = 'checkbox'
      const line = node('label', ' ' + text)
      line.prepend(input)
      return [input, line]
    }
    const [browserChk, browserLine] = check('同时生成浏览器直连地址')
    const [confirmChk, confirmLine] = check('配对时在本机再确认一次设备')
    const warn = node('p', '', 'warning')
    const create = btn('生成配对码', async () => {
      const allowedWorkspaces = scope.read()
      const ticket = await runAction(async () => {
        const made = await api('daemon/pair', {
          role: roleSel.value,
          maxMode: modeSel.value,
          browser: browserChk.checked,
          requireConfirm: confirmChk.checked,
          ...(allowedWorkspaces ? { allowedWorkspaces } : {}),
        })
        latestTicket = made
        return made
      }, '已生成一次性配对码。')
      if (ticket) showTicket(ticket)
    }, 'primary')
    const sync = () => {
      const risky = roleSel.value === 'operator'
      warn.hidden = !risky
      warn.textContent = risky
        ? `得到配对码的人可以在本机项目中下达指令${modeSel.value === 'ask' ? '，并批准文件修改和命令' : `，并以「${MODES[modeSel.value]}」执行，不再逐次询问`}。`
        : ''
      create.textContent = risky ? '我已了解，生成配对码' : '生成配对码'
    }
    roleSel.onchange = modeSel.onchange = sync
    sync()

    modal('生成一次性远程配对码', [
      node('p', '配对码 10 分钟有效、仅可使用一次，请勿截图外泄。'),
      named('设备角色', roleSel),
      named('权限上限', modeSel),
      scope.box, browserLine, confirmLine, warn,
    ], [btn('取消', close), create])
  }

  function showTicket(ticket) {
    const line = (name, value) => value
      ? [node('p', name), node('code', value, 'spInfoValue mono')] : []
    modal('一次性配对码', [
      ...(ticket.riskWarning ? [node('p', ticket.riskWarning, 'warning')] : []),
      ...line('在另一台 Longe 中粘贴：', ticket.uri),
      ...line('在浏览器中打开：', ticket.browserUri),
      ...line('配对码：', ticket.codeBase32),
      ...line('主机指纹（请核对）：', ticket.hfp),
    ], [btn('完成', close, 'primary')])
  }

  function openDeviceModal(dev) {
    const roleSel = select(ROLES, dev.role)
    const modeSel = select(MODES, dev.maxMode || 'ask')
    const scope = projectPicker(dev.allowedWorkspaces)
    modal(`设备权限：${dev.deviceName}`, [
      node('p', '保存后该设备需要重新登录，下一次操作起按新权限执行。'),
      named('设备角色', roleSel),
      named('权限上限', modeSel),
      scope.box,
    ], [
      btn('取消', close),
      btn('保存', async () => {
        const allowedWorkspaces = scope.read()
        const same = JSON.stringify(allowedWorkspaces && [...allowedWorkspaces].sort()) ===
          JSON.stringify(dev.allowedWorkspaces ? [...dev.allowedWorkspaces].sort() : null)
        const send = confirmed => runAction(() => api(`daemon/devices/${encodeURIComponent(dev.deviceId)}/update`, {
          role: roleSel.value,
          maxMode: modeSel.value,
          ...(same ? {} : { allowedWorkspaces, replaceWorkspaces: true }),
          confirmed,
        }), `已更新设备 ${dev.deviceName} 的权限。`)
        const rank = Object.keys(MODES)
        const had = new Set(dev.allowedWorkspaces || [])
        const wider = (roleSel.value === 'operator' && dev.role !== 'operator') ||
          rank.indexOf(modeSel.value) > rank.indexOf(dev.maxMode || 'ask') ||
          (!same && dev.allowedWorkspaces && (!allowedWorkspaces || allowedWorkspaces.some(id => !had.has(id))))
        if (wider) {
          return confirmAction('放宽这台设备的权限？',
            [`「${dev.deviceName}」将得到：${ROLES[roleSel.value]}，上限「${MODES[modeSel.value]}」，${allowedWorkspaces ? `${allowedWorkspaces.length} 个项目` : '全部项目'}。`],
            '确认放宽', () => send(true))
        }
        if (await send(false)) close()
      }, 'primary'),
    ])
  }

  async function openRevokeModal(dev) {
    let preview
    try {
      preview = await api(`daemon/devices/${encodeURIComponent(dev.deviceId)}/revoke-preview`)
    } catch (err) { return report(err) }
    const path = `daemon/devices/${encodeURIComponent(dev.deviceId)}/revoke`
    const also = (preview.followUpDevices || []).map(d => {
      const input = node('input')
      input.type = 'checkbox'
      const line = node('label', ` ${d.deviceName}`)
      line.prepend(input)
      return { id: d.deviceId, input, line }
    })
    modal(`吊销设备：${dev.deviceName}`, [
      node('p', '吊销后该设备立即断开，并且不能再连接。已启动的后台命令会保留，可在本页停止。'),
      ...(also.length ? [node('p', '在它之后配对的设备，可以一并吊销：'), ...also.map(a => a.line)] : []),
      node('p', '如果设备已丢失或被他人控制，请选「按失窃处理」。'),
    ], [
      btn('取消', close),
      btn('按失窃处理…', () => confirmAction('按失窃处理？',
        ['将吊销全部设备，并更换主机身份、证书和命令行管理密钥。所有设备都需要重新配对。', preview.compromisedWarning],
        '吊销全部并更换身份', async () => {
          const status = await runAction(() => api(path, { compromised: true, confirmed: true }), '已按失窃处理。')
          if (!status) return false
          const key = status.compromised?.cliAdminKey
          modal('已按失窃处理', [
            node('p', '已吊销全部设备并更换主机身份。'),
            node('p', key === 'rotated' ? '命令行管理密钥已更换。'
              : key === 'disabled' ? '旧的命令行管理密钥已作废，命令行管理已停用。'
                : '旧的命令行管理密钥未能确认删除，请手动删除 cli-admin.key 后重启。'),
            node('p', status.compromised?.warning || ''),
          ], [btn('知道了', close, 'primary')])
          return false
        }), 'secondary remove'),
      btn('吊销', async () => {
        if (await runAction(() => api(path, {
          confirmed: true, alsoRevokeIds: also.filter(a => a.input.checked).map(a => a.id),
        }), `已吊销设备 ${dev.deviceName}。`)) close()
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
      named('一次性配对链接', uriIn),
      named('本设备名称（可选）', nameIn),
    ], [
      btn('取消', close),
      btn('配对并保存', async () => {
        const uri = uriIn.value.trim()
        if (!uri) return
        notice('正在配对。如果主机要求确认，请在主机上允许本设备。')
        if (await runAction(() => api('remote-bridge/pair', {
          uri,
          ...(nameIn.value.trim() ? { deviceName: nameIn.value.trim() } : {}),
        }), '已配对远程主机并安全存入本机密钥库。')) close()
      }, 'primary'),
    ])
  }

  function openUpdateAddressModal(host) {
    const addrIn = node('input')
    addrIn.value = host.address || ''
    addrIn.placeholder = 'https://新IP或域名:17311'

    modal(`更新远程主机地址：${host.hostName}`, [
      node('p', '更新地址后仍沿用已钉扎主机指纹与设备私钥，无需重新配对。'),
      named('新地址', addrIn),
    ], [
      btn('取消', close),
      btn('保存地址', async () => {
        const address = addrIn.value.trim()
        if (!address) return
        if (await runAction(
          () => api(`remote-bridge/hosts/${encodeURIComponent(host.hostId)}/address`, { address }),
          '已更新远程主机地址（免重配）。',
        )) close()
      }, 'primary'),
    ])
  }

  function openWorkbench(host) {
    const opened = window.open(`/remote-workbench?host=${encodeURIComponent(host.hostId)}`, `longe-remote-${host.hostId}`)
    if (!opened) return notice('浏览器拦截了新窗口。请允许本页打开窗口后重试。', true)
    workbenches.add(opened)
  }

  function renderSections({ section, card, row }) {
    const blocks = []

    // 1) Client-side Path A Multi-Host Switcher
    const hostRows = [
      row({
        id: 'remote-hosts-switcher',
        title: '已配对的远程主机',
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
        hint: `${label(ROLES, h.role)} · 上限「${label(MODES, h.maxMode)}」 · 指纹 ${String(h.hfp || '').slice(0, 12)}…`,
        wrap: true,
        control: [
          node('span', stateLabel, `spPill ${pillCls}`),
          btn('打开工作台', () => openWorkbench(h), 'primary'),
          btn('改地址', () => openUpdateAddressModal(h)),
          btn('移除', () => confirmAction(`移除「${h.hostName}」？`, ['本机保存的设备私钥会一并删除，再次连接需要重新配对。'], '移除',
            () => runAction(() => api(`remote-bridge/hosts/${encodeURIComponent(h.hostId)}/remove`, {}), '已移除远程主机与对应私钥。')), 'secondary remove'),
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
            btn('断开并吊销全部设备', () => confirmAction('断开并吊销全部设备？', ['所有远程设备立即断开，再次连接都需要重新配对。'], '全部吊销',
              () => runAction(() => api('daemon/disconnect-all', { confirmed: true }), '已断开并吊销全部远程设备。')), 'secondary remove'),
          ],
        }))
        const waiting = daemon.pendingPairing
        if (waiting?.pendingDeviceName) {
          const answer = approve => runAction(
            () => api(`daemon/pair/${encodeURIComponent(waiting.pairingId)}/confirm`, { approve }),
            approve ? '已允许该设备接入。' : '已拒绝该设备。')
          dRows.push(row({
            id: 'remote-daemon-confirm',
            title: `「${waiting.pendingDeviceName}」请求接入`,
            hint: `${label(ROLES, waiting.role)} · 上限「${label(MODES, waiting.maxMode)}」 · 设备指纹 ${waiting.pendingDeviceFingerprint || '未知'}`,
            wrap: true,
            control: [btn('拒绝', () => answer(false)), btn('允许', () => answer(true), 'primary')],
          }))
        } else if (waiting) {
          dRows.push(row({
            title: '配对码等待使用',
            hint: `${label(ROLES, waiting.role)} · 上限「${label(MODES, waiting.maxMode)}」 · ${new Date(waiting.expiresAtUtc).toLocaleTimeString()} 失效`,
            wrap: true,
            control: [
              ...(latestTicket ? [btn('查看', () => showTicket(latestTicket))] : []),
              btn('作废', () => runAction(() => api(`daemon/pair/${encodeURIComponent(waiting.pairingId)}/cancel`, {}), '已作废配对码。')),
            ],
          }))
        }
      }

      for (const c of commands.filter(c => c.running)) {
        dRows.push(row({
          title: '已吊销设备留下的后台命令',
          hint: c.command,
          wrap: true,
          control: [btn('停止', () => runAction(() => api(`daemon/preserved-commands/${encodeURIComponent(c.id)}/stop`, {}), '已停止该命令。'), 'secondary remove')],
        }))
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
          title: dev.deviceName,
          hint: `${label(ROLES, dev.role)} · 上限「${label(MODES, dev.maxMode)}」 · ${dev.allowedWorkspaces ? `${dev.allowedWorkspaces.length} 个项目` : '全部项目'}`,
          wrap: true,
          control: [
            node('span', revoked ? '已吊销' : '已配对', `spPill ${revoked ? 'bad' : 'ok'}`),
            ...(revoked ? [] : [
              btn('改权限', () => openDeviceModal(dev)),
              btn('吊销', () => openRevokeModal(dev), 'secondary remove'),
            ]),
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
