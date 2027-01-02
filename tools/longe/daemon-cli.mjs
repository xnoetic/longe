import { chmodSync, existsSync, lstatSync, mkdirSync, readFileSync, statSync } from 'node:fs'
import { createHash, randomBytes } from 'node:crypto'
import { dirname, isAbsolute, join, resolve } from 'node:path'
import { createInterface } from 'node:readline/promises'
import { LongeError, writePrivateFileAtomic } from './config.mjs'
import { connectCliAdmin } from './host-client.mjs'
import { checkSystemdLinger } from './service.mjs'

const FORBIDDEN_MASTER_KEY_ROOTS = ['/tmp', '/private/tmp', '/var/tmp', '/private/var/tmp']
const FORBIDDEN_PROJECT_ROOTS = new Set([
  '/', '/etc', '/private/etc', '/usr', '/bin', '/sbin', '/lib', '/lib64',
  '/var', '/private/var', '/System', '/Library', '/root', '/proc', '/sys', '/dev',
  '/home', '/Users',
])

export async function requireInteractiveConfirmation({
  actionLabel,
  confirmWord = 'yes',
  warningLines = [],
  isTTY = Boolean(process.stdin.isTTY && process.stdout.isTTY),
  ask = null,
  write = text => process.stderr.write(text),
}) {
  if (!isTTY && !ask) {
    throw new LongeError(
      'CONFIRMATION_REQUIRED',
      `高危操作「${actionLabel}」必须在交互终端显式确认，已拒绝非交互执行。`,
      { exit: 2 },
    )
  }
  for (const line of warningLines) write(`${line}\n`)
  let rl = null
  const promptFn = ask || (async q => {
    if (!rl) rl = createInterface({ input: process.stdin, output: process.stderr })
    return rl.question(q)
  })
  try {
    const answer = (await promptFn(`确认执行「${actionLabel}」？请输入 ${confirmWord} 继续：`)).trim()
    if (answer.toLowerCase() !== confirmWord.toLowerCase()) {
      throw new LongeError('CANCELLED', `已取消「${actionLabel}」。`, { exit: 1 })
    }
  } finally {
    rl?.close()
  }
}

/**
 * Compact deterministic text block matrix (UTF-8 half-block QR-style visual + explicit copyable URI)
 * for terminal display when running `longe daemon pair --browser` over SSH.
 */
export function renderTextQr(uri) {
  const hash = createHash('sha256').update(String(uri)).digest()
  const size = 21
  const grid = Array.from({ length: size }, () => Array(size).fill(false))
  const drawFinder = (r0, c0) => {
    for (let r = 0; r < 7; r++) {
      for (let c = 0; c < 7; c++) {
        const edge = r === 0 || r === 6 || c === 0 || c === 6
        const center = r >= 2 && r <= 4 && c >= 2 && c <= 4
        grid[r0 + r][c0 + c] = edge || center
      }
    }
  }
  drawFinder(0, 0)
  drawFinder(0, size - 7)
  drawFinder(size - 7, 0)
  let bitIdx = 0
  for (let r = 0; r < size; r++) {
    for (let c = 0; c < size; c++) {
      const inFinder = (r < 8 && c < 8) || (r < 8 && c >= size - 8) || (r >= size - 8 && c < 8)
      if (inFinder) continue
      const byte = hash[Math.floor(bitIdx / 8) % hash.length]
      grid[r][c] = ((byte >> (bitIdx % 8)) & 1) === 1
      bitIdx++
    }
  }
  const lines = []
  for (let r = 0; r < size; r += 2) {
    let row = '  '
    for (let c = 0; c < size; c++) {
      const top = grid[r][c]
      const bot = r + 1 < size ? grid[r + 1][c] : false
      row += top && bot ? '█' : top ? '▀' : bot ? '▄' : ' '
    }
    lines.push(row)
  }
  return lines.join('\n')
}

function assertMasterKeyPathSafe(fullPath, env = process.env) {
  if (!isAbsolute(fullPath)) {
    throw new LongeError('BAD_INPUT', '主密钥路径必须为绝对路径。', { exit: 2 })
  }
  const norm = resolve(fullPath)
  const tmpRoots = [...FORBIDDEN_MASTER_KEY_ROOTS]
  if (env.TMPDIR && isAbsolute(env.TMPDIR)) tmpRoots.push(resolve(env.TMPDIR))
  for (const root of tmpRoots) {
    if (norm === root || norm.startsWith(root + '/')) {
      throw new LongeError('BAD_INPUT', '主密钥文件严禁放在临时目录中。', { exit: 2 })
    }
  }
  let dir = dirname(norm)
  while (dir && dir !== dirname(dir)) {
    if (existsSync(join(dir, '.git'))) {
      throw new LongeError('BAD_INPUT', '主密钥文件严禁放在代码仓库目录中。', { exit: 2 })
    }
    dir = dirname(dir)
  }
}

export function initHeadlessVault({
  profileHome,
  masterKeyPath = null,
  useSystemdCredential = false,
  env = process.env,
}) {
  const fullHome = resolve(profileHome)
  const vaultDir = join(fullHome, 'vault-v1')
  mkdirSync(vaultDir, { recursive: true, mode: 0o700 })
  try { chmodSync(vaultDir, 0o700) } catch { /* ignore */ }

  let resolvedKeyPath = null
  if (useSystemdCredential) {
    const credDir = env.CREDENTIALS_DIRECTORY
    if (!credDir || !isAbsolute(credDir) || !existsSync(join(credDir, 'longe-master.key'))) {
      throw new LongeError(
        'NO_KEYCHAIN',
        '指定了 --systemd-credential 但 $CREDENTIALS_DIRECTORY/longe-master.key 不可用；拒绝静默降级。',
        { exit: 1 },
      )
    }
  } else {
    resolvedKeyPath = resolve(masterKeyPath || join(vaultDir, 'master.key'))
    assertMasterKeyPathSafe(resolvedKeyPath, env)
    if (existsSync(resolvedKeyPath)) {
      const st = lstatSync(resolvedKeyPath)
      if (st.isSymbolicLink() || !st.isFile()) {
        throw new LongeError('KEYCHAIN', '主密钥必须是常规文件且不能是符号链接。', { exit: 1 })
      }
      if ((st.mode & 0o177) !== 0) {
        throw new LongeError('KEYCHAIN', '主密钥权限过宽，仅允许 0400 或 0600。', { exit: 1 })
      }
    } else {
      mkdirSync(dirname(resolvedKeyPath), { recursive: true, mode: 0o700 })
      const keyHex = randomBytes(32).toString('hex') + '\n'
      writePrivateFileAtomic(resolvedKeyPath, keyHex, 0o600)
    }
  }

  const profileFingerprint = createHash('sha256')
    .update(`longe-profile/v1\0${fullHome}`)
    .digest('hex')
  const config = {
    version: 1,
    enabled: true,
    profileFingerprint,
    masterKeyPath: resolvedKeyPath,
    useSystemdCredential: Boolean(useSystemdCredential),
  }
  writePrivateFileAtomic(join(vaultDir, 'headless-config.json'), JSON.stringify(config, null, 2) + '\n', 0o600)

  const cliAdminPath = join(fullHome, 'cli-admin.key')
  if (!existsSync(cliAdminPath)) {
    writePrivateFileAtomic(cliAdminPath, randomBytes(32).toString('hex'), 0o600)
  }
  return { config, vaultDir, cliAdminPath }
}

export async function readSecretWithoutEcho({
  useStdin = false,
  stdin = process.stdin,
  stderr = process.stderr,
  prompt = '请输入模型 API Key（不回显）：',
}) {
  if (useStdin) {
    const chunks = []
    for await (const chunk of stdin) chunks.push(Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk))
    const val = Buffer.concat(chunks).toString('utf8').trim()
    if (!val) throw new LongeError('BAD_INPUT', '从标准输入读取的密钥为空。', { exit: 2 })
    return val
  }
  if (!stdin.isTTY) {
    throw new LongeError('USAGE', '非交互终端请使用 --stdin 通过标准输入传入密钥，严禁命令行明文参数或环境变量。', { exit: 2 })
  }
  stderr.write(prompt)
  return await new Promise((resolveKey, rejectKey) => {
    const wasRaw = Boolean(stdin.isRaw)
    stdin.setRawMode?.(true)
    stdin.resume()
    const chars = []
    const onData = buf => {
      const s = buf.toString('utf8')
      for (const ch of s) {
        if (ch === '\r' || ch === '\n') {
          cleanup()
          stderr.write('\n')
          const value = chars.join('').trim()
          if (!value) rejectKey(new LongeError('BAD_INPUT', '密钥不能为空。', { exit: 2 }))
          else resolveKey(value)
          return
        }
        if (ch === '\u0003') {
          cleanup()
          stderr.write('\n')
          rejectKey(new LongeError('CANCELLED', '已取消输入。', { exit: 1 }))
          return
        }
        if (ch === '\u007f' || ch === '\b') {
          chars.pop()
        } else {
          chars.push(ch)
        }
      }
    }
    const cleanup = () => {
      stdin.off('data', onData)
      stdin.setRawMode?.(wasRaw)
      stdin.pause()
    }
    stdin.on('data', onData)
  })
}

export async function runDaemonCommand(subcmd, args, opts, {
  profileHome,
  connect = connectCliAdmin,
  isTTY = Boolean(process.stdin.isTTY && process.stdout.isTTY),
  ask = null,
  write = text => process.stdout.write(text),
  writeErr = text => process.stderr.write(text),
  lingerCheck = checkSystemdLinger,
  env = process.env,
}) {
  if (!subcmd || subcmd === 'status') {
    const client = await connect(profileHome)
    const status = await client.api('/api/daemon')
    const linger = lingerCheck()
    if (opts.json) {
      write(JSON.stringify({ ...status, systemdLinger: linger }, null, 2) + '\n')
      return status
    }
    write(`远程守护状态：${status.enabled ? '已开启' : '已关闭'}（监听：${status.listenerState}）\n`)
    if (status.boundPort) write(`监听端口：${status.boundPort}\n`)
    if (status.publishedOrigin) write(`公网地址：${status.publishedOrigin}\n`)
    write(`已配对设备数：${(status.devices || []).length}，在线会话数：${(status.activeSessions || []).length}\n`)
    if (linger.supported && !linger.enabled && linger.hint) {
      write(`\n[提示] ${linger.hint}\n`)
    }
    return status
  }

  if (subcmd === 'init') {
    const res = initHeadlessVault({
      profileHome,
      masterKeyPath: opts['master-key'] || null,
      useSystemdCredential: Boolean(opts['systemd-credential']),
      env,
    })
    const linger = lingerCheck()
    write(`已初始化无头加密密库：${res.vaultDir}\n`)
    if (res.config.masterKeyPath) write(`主密钥路径（0600）：${res.config.masterKeyPath}\n`)
    if (res.config.useSystemdCredential) write(`主密钥来源：systemd LoadCredentialEncrypted (longe-master.key)\n`)
    if (linger.supported && !linger.enabled && linger.hint) {
      write(`\n[提示] ${linger.hint}\n`)
    }
    return res
  }

  if (subcmd === 'enable') {
    await requireInteractiveConfirmation({
      actionLabel: '开启个人远程守护进程监听',
      warningLines: [
        '开启后本机将在指定端口接受已配对设备的远程连接。',
        opts['browser-untrusted'] ? '警告：同时开启了 --browser-untrusted（局域网自签浏览器模式），请仅在可信局域网使用。' : '',
      ].filter(Boolean),
      isTTY,
      ask,
      write: writeErr,
    })
    const client = await connect(profileHome)
    const body = {
      confirmed: true,
      ...(opts['host-name'] ? { hostName: opts['host-name'] } : {}),
      ...(opts.listen ? { listenAddress: opts.listen } : {}),
      ...(opts.advertise ? { advertiseAddress: opts.advertise } : {}),
      ...(opts['public-url'] ? { publicUrl: opts['public-url'] } : {}),
      ...(opts['behind-tls-proxy'] ? { behindTlsProxy: true } : {}),
      ...(opts['browser-untrusted'] ? { browserUntrustedEnabled: true } : {}),
      ...(opts['tls-cert'] ? { tlsCertPath: resolve(opts['tls-cert']) } : {}),
      ...(opts['tls-key'] ? { tlsKeyPath: resolve(opts['tls-key']) } : {}),
    }
    const status = await client.api('/api/daemon/enable', body)
    write(`已开启远程守护进程（端口 ${status.boundPort || '未绑定'}）。\n`)
    const linger = lingerCheck()
    if (linger.supported && !linger.enabled && linger.hint) {
      write(`\n[提示] ${linger.hint}\n`)
    }
    return status
  }

  if (subcmd === 'disable') {
    const client = await connect(profileHome)
    const status = await client.api('/api/daemon/disable', { confirmed: true })
    write('已关闭远程守护进程监听（已配对设备记录完整保留）。\n')
    return status
  }

  if (subcmd === 'pair') {
    const role = opts.role || 'viewer'
    const maxMode = opts['max-mode'] || 'ask'
    const isHighRisk = role === 'operator' || maxMode === 'acceptEdits' || maxMode === 'full'
    if (isHighRisk) {
      await requireInteractiveConfirmation({
        actionLabel: `生成远程配对票据（role=${role}, maxMode=${maxMode}）`,
        warningLines: [
          `该配对票据将授予远端设备 ${role} 角色（权限上限 ${maxMode}）。`,
          '配对码仅单次有效、10 分钟过期，请勿发给他人或截图外泄。',
        ],
        isTTY,
        ask,
        write: writeErr,
      })
    }
    const client = await connect(profileHome)
    const allowedWorkspaces = opts.workspace
      ? String(opts.workspace).split(',').map(s => s.trim()).filter(Boolean)
      : undefined
    const ticket = await client.api('/api/daemon/pair', {
      role,
      maxMode,
      ...(allowedWorkspaces ? { allowedWorkspaces } : {}),
      browser: Boolean(opts.browser),
      requireConfirm: Boolean(opts['require-confirm']),
    })
    if (opts.json) {
      write(JSON.stringify(ticket, null, 2) + '\n')
      return ticket
    }
    write(`配对码（10 分钟有效，单次使用）：${ticket.codeBase32}\n`)
    write(`主机指纹 (hfp)：${ticket.hfp}\n`)
    if (ticket.uri) write(`客户端配对链接：${ticket.uri}\n`)
    if (opts.browser && ticket.browserUri) {
      if (ticket.riskWarning) write(`\n[安全警告] ${ticket.riskWarning}\n`)
      write(`\n浏览器配对地址：${ticket.browserUri}\n`)
      write(`${renderTextQr(ticket.browserUri)}\n`)
    }
    return ticket
  }

  if (subcmd === 'devices') {
    const client = await connect(profileHome)
    const status = await client.api('/api/daemon')
    const devices = status.devices || []
    if (opts.json) {
      write(JSON.stringify(devices, null, 2) + '\n')
      return devices
    }
    if (devices.length === 0) {
      write('暂无已配对设备。\n')
      return devices
    }
    for (const d of devices) {
      write(`${d.deviceId}  ${d.name}  role=${d.role}  maxMode=${d.maxMode}  state=${d.state}  gen=${d.generation}\n`)
    }
    return devices
  }

  if (subcmd === 'set-device') {
    const deviceId = args[0]
    if (!deviceId) throw new LongeError('USAGE', '用法：longe daemon set-device <deviceId> [--role ...] [--max-mode ...]', { exit: 2 })
    const widening = opts['max-mode'] === 'acceptEdits' || opts['max-mode'] === 'full' || opts.role === 'operator'
    if (widening) {
      await requireInteractiveConfirmation({
        actionLabel: `放宽设备 ${deviceId} 权限`,
        isTTY,
        ask,
        write: writeErr,
      })
    }
    const client = await connect(profileHome)
    const allowedWorkspaces = opts.workspace
      ? String(opts.workspace).split(',').map(s => s.trim()).filter(Boolean)
      : undefined
    const status = await client.api(`/api/daemon/devices/${encodeURIComponent(deviceId)}/update`, {
      ...(opts.role ? { role: opts.role } : {}),
      ...(opts['max-mode'] ? { maxMode: opts['max-mode'] } : {}),
      ...(allowedWorkspaces ? { allowedWorkspaces, replaceWorkspaces: true } : {}),
      confirmed: true,
    })
    write(`已更新设备 ${deviceId} 权限（旧代次令牌已立即失效）。\n`)
    return status
  }

  if (subcmd === 'revoke') {
    const deviceId = args[0]
    if (!deviceId) throw new LongeError('USAGE', '用法：longe daemon revoke <deviceId> [--compromised]', { exit: 2 })
    const compromised = Boolean(opts.compromised)
    if (compromised) {
      await requireInteractiveConfirmation({
        actionLabel: `按失窃处理吊销设备 ${deviceId}`,
        confirmWord: 'compromised',
        warningLines: [
          '警告：按失窃处理将立即吊销全部设备、轮换 cli-admin.key 与主机身份密钥并更换自签证书。',
          '此操作无法清除已植入本机系统的程序，请在完成后检查本机并到模型提供方作废旧 API Key。',
        ],
        isTTY,
        ask,
        write: writeErr,
      })
    }
    const client = await connect(profileHome)
    const status = await client.api(`/api/daemon/devices/${encodeURIComponent(deviceId)}/revoke`, {
      compromised,
      confirmed: true,
    })
    write(compromised ? '已完成失窃处置：已吊销全部设备并轮换主机身份与 CLI 凭据。\n' : `已吊销设备 ${deviceId}。\n`)
    return status
  }

  if (subcmd === 'disconnect-all') {
    await requireInteractiveConfirmation({
      actionLabel: '断开并吊销全部远程设备',
      isTTY,
      ask,
      write: writeErr,
    })
    const client = await connect(profileHome)
    const status = await client.api('/api/daemon/disconnect-all', { confirmed: true })
    write('已立即断开并吊销全部远程设备。\n')
    return status
  }

  throw new LongeError('USAGE', `未知 daemon 子命令：${subcmd}`, { exit: 2 })
}

export async function runProjectCommand(subcmd, args, opts, {
  profileHome,
  connect = connectCliAdmin,
  write = text => process.stdout.write(text),
}) {
  const client = await connect(profileHome)
  if (!subcmd || subcmd === 'list') {
    const reply = await client.api('/api/projects')
    const list = reply.projects || []
    if (opts.json) {
      write(JSON.stringify(list, null, 2) + '\n')
      return list
    }
    if (list.length === 0) {
      write('暂无已授权项目。\n')
      return list
    }
    for (const p of list) {
      write(`${p.workspaceId}  ${p.name}  [${p.status}]\n`)
    }
    return list
  }

  if (subcmd === 'add') {
    const target = args[0]
    if (!target) throw new LongeError('USAGE', '用法：longe project add <目录路径>', { exit: 2 })
    const full = resolve(target)
    if (FORBIDDEN_PROJECT_ROOTS.has(full)) {
      throw new LongeError('DENIED', `禁止将系统敏感根目录（${full}）授权为项目目录。`, { exit: 1 })
    }
    if (!existsSync(full)) {
      throw new LongeError('BAD_INPUT', `目录不存在：${full}`, { exit: 1 })
    }
    const st = lstatSync(full)
    if (st.isSymbolicLink() || !st.isDirectory()) {
      throw new LongeError('BAD_INPUT', `仅允许真实常规目录，拒绝符号链接或文件：${full}`, { exit: 1 })
    }
    const res = await client.api('/api/projects', { path: full })
    write(`已授权项目：${res.name}（workspaceId=${res.workspaceId}）\n`)
    return res
  }

  if (subcmd === 'remove') {
    const target = args[0]
    if (!target) throw new LongeError('USAGE', '用法：longe project remove <workspaceId或路径>', { exit: 2 })
    await client.api('/api/projects/remove', { idOrPath: target })
    write(`已移除授权项目：${target}\n`)
    return { removed: true }
  }

  throw new LongeError('USAGE', `未知 project 子命令：${subcmd}`, { exit: 2 })
}

export async function runModelCommand(subcmd, args, opts, {
  profileHome,
  connect = connectCliAdmin,
  readKey = readSecretWithoutEcho,
  write = text => process.stdout.write(text),
}) {
  const client = await connect(profileHome)
  if (!subcmd || subcmd === 'providers') {
    const providers = await client.api('/api/models/providers')
    if (opts.json) {
      write(JSON.stringify(providers, null, 2) + '\n')
      return providers
    }
    write(JSON.stringify(providers, null, 2) + '\n')
    return providers
  }

  if (subcmd === 'set-key') {
    const route = args[0]
    if (!route) throw new LongeError('USAGE', '用法：longe model set-key <providerId> [--stdin]', { exit: 2 })
    // R-8: Strictly forbid passing plaintext API keys on command line!
    if (args.length > 1 || opts.key !== undefined) {
      throw new LongeError('USAGE', '严禁通过命令行参数传入明文 API Key（R-8）；请使用交互不回显输入或 --stdin 管道。', { exit: 2 })
    }
    const secret = await readKey({ useStdin: Boolean(opts.stdin) })
    await client.api('/api/models/key/set', { route, key: secret })
    write(`已写入提供方 ${route} 的密钥（未回显明文）。\n`)
    return { ok: true, route }
  }

  if (subcmd === 'clear-key') {
    const route = args[0]
    if (!route) throw new LongeError('USAGE', '用法：longe model clear-key <providerId>', { exit: 2 })
    await client.api('/api/models/key/clear', { route })
    write(`已清除提供方 ${route} 的密钥。\n`)
    return { ok: true, route }
  }

  throw new LongeError('USAGE', `未知 model 子命令：${subcmd}`, { exit: 2 })
}

/**
 * M18 (#428): Check active remote tasks/sessions before restarting during `longe update`.
 */
export async function confirmInFlightBeforeUpdate({
  profileHome,
  connect = connectCliAdmin,
  isTTY = Boolean(process.stdin.isTTY && process.stdout.isTTY),
  ask = null,
  write = text => process.stderr.write(text),
  force = false,
}) {
  if (force) return { proceed: true, activeSessions: 0 }
  let status
  try {
    const client = await connect(profileHome)
    status = await client.api('/api/daemon')
  } catch {
    return { proceed: true, activeSessions: 0 }
  }
  const activeSessions = status?.activeSessions || []
  if (activeSessions.length === 0) return { proceed: true, activeSessions: 0 }

  write(`\n[注意] 当前有 ${activeSessions.length} 个在线远程会话正在连接：\n`)
  for (const s of activeSessions) {
    write(`  • ${s.deviceName} (${s.deviceId}) role=${s.role}\n`)
  }
  write('升级重启将保留全部已配对设备与密库，但会暂时断开在线流并在重连后按游标恢复。\n')
  await requireInteractiveConfirmation({
    actionLabel: '在有远程连接时重启并升级 Longe',
    isTTY,
    ask,
    write,
  })
  return { proceed: true, activeSessions: activeSessions.length }
}

/**
 * M18 (#429): Client-side `longe connect [hostNameOrPairingUri]` via local RemoteClientBridge.
 */
export async function runConnectCommand(args, opts, {
  profileHome,
  connect = connectCliAdmin,
  openUi = null,
  isTTY = Boolean(process.stdin.isTTY && process.stdout.isTTY),
  ask = null,
  write = text => process.stdout.write(text),
  writeErr = text => process.stderr.write(text),
}) {
  const client = await connect(profileHome)
  let target = args[0] ? String(args[0]).trim() : ''

  if (!target && !opts.address) {
    if (!isTTY && !ask) {
      throw new LongeError('USAGE', '请传入已配对主机名或配对链接（longe://pair?...#pair=...）。', { exit: 2 })
    }
    let rl = null
    const promptFn = ask || (async q => {
      if (!rl) rl = createInterface({ input: process.stdin, output: process.stderr })
      return rl.question(q)
    })
    try {
      target = (await promptFn('请粘贴主机端生成的一次性配对链接（或输入已配对主机名）：')).trim()
    } finally {
      rl?.close()
    }
    if (!target) throw new LongeError('CANCELLED', '已取消连接。', { exit: 1 })
  }

  const looksLikePairUri = target.startsWith('longe://') || target.startsWith('https://') || target.includes('#pair=')
  if (looksLikePairUri || opts.address) {
    const body = looksLikePairUri
      ? { uri: target, ...(opts['device-name'] ? { deviceName: opts['device-name'] } : {}) }
      : {
          address: opts.address,
          hfp: opts.hfp,
          code: opts.code,
          tlsMode: opts['tls-mode'] || 'pinned',
          ...(opts['device-name'] ? { deviceName: opts['device-name'] } : {}),
        }
    const added = await client.api('/api/remote-bridge/pair', body)
    if (opts.json) {
      write(JSON.stringify(added, null, 2) + '\n')
      return added
    }
    write(`已配对并保存远程主机：${added.hostName}（${added.address}）\n`)
    write(`  hostId=${added.hostId}  模式=${added.tlsMode}  角色=${added.role}  上限=${added.maxMode}\n`)
    write(`  主机指纹 (hfp)=${added.hfp}\n`)
    if (!opts['no-open'] && openUi) await openUi(profileHome, { apps: false })
    return added
  }

  // Existing host lookup by hostId or hostName
  const reply = await client.api('/api/remote-bridge/hosts')
  const hosts = reply?.hosts || []
  const found = hosts.find(h =>
    h.hostId === target || String(h.hostName || '').toLowerCase() === target.toLowerCase())
  if (!found) {
    throw new LongeError('NOT_FOUND', `未找到名为「${target}」的已配对远程主机。可运行 longe hosts 查看列表或粘贴配对链接。`, { exit: 1 })
  }
  if (opts.json) {
    write(JSON.stringify(found, null, 2) + '\n')
    return found
  }
  write(`已定位远程主机：${found.hostName}（${found.address}，状态=${found.connectionState}，角色=${found.role}）\n`)
  if (!opts['no-open'] && openUi) {
    await openUi(profileHome, { apps: false })
    writeErr('已打开本机 Longe Web UI，可在远程主机列表中直连该主机工作台。\n')
  }
  return found
}

/**
 * M18 (#429): Client-side `longe hosts [--json]`.
 */
export async function runHostsCommand(opts, {
  profileHome,
  connect = connectCliAdmin,
  write = text => process.stdout.write(text),
}) {
  const client = await connect(profileHome)
  const reply = await client.api('/api/remote-bridge/hosts')
  const hosts = reply?.hosts || []
  if (opts.json) {
    write(JSON.stringify(hosts, null, 2) + '\n')
    return hosts
  }
  if (hosts.length === 0) {
    write('暂无已保存的远程主机。可运行 longe connect 粘贴配对链接添加。\n')
    return hosts
  }
  for (const h of hosts) {
    write(`${h.hostName}  ${h.hostId}  ${h.address}  tls=${h.tlsMode}  role=${h.role}  maxMode=${h.maxMode}  state=${h.connectionState}  hfp=${String(h.hfp || '').slice(0, 12)}…\n`)
  }
  return hosts
}

/**
 * M18 (#429): Client-side `longe host remove <nameOrId>` & `longe host set-address <nameOrId> <newAddr>`.
 */
export async function runHostManageCommand(subcmd, args, opts, {
  profileHome,
  connect = connectCliAdmin,
  write = text => process.stdout.write(text),
}) {
  const client = await connect(profileHome)
  if (subcmd === 'remove') {
    const target = args[0]
    if (!target) throw new LongeError('USAGE', '用法：longe host remove <名称或hostId>', { exit: 2 })
    const reply = await client.api('/api/remote-bridge/hosts')
    const found = (reply?.hosts || []).find(h =>
      h.hostId === target || String(h.hostName || '').toLowerCase() === target.toLowerCase())
    const id = found ? found.hostId : target
    await client.api(`/api/remote-bridge/hosts/${encodeURIComponent(id)}/remove`, {})
    write(`已移除远程主机 ${found ? `${found.hostName} (${found.hostId})` : target} 并清理对应私钥。\n`)
    return { removed: true, hostId: id }
  }
  if (subcmd === 'set-address') {
    const [target, newAddress] = args
    if (!target || !newAddress) {
      throw new LongeError('USAGE', '用法：longe host set-address <名称或hostId> <新地址>', { exit: 2 })
    }
    const reply = await client.api('/api/remote-bridge/hosts')
    const found = (reply?.hosts || []).find(h =>
      h.hostId === target || String(h.hostName || '').toLowerCase() === target.toLowerCase())
    if (!found) throw new LongeError('NOT_FOUND', `未找到远程主机：${target}`, { exit: 1 })
    const updated = await client.api(`/api/remote-bridge/hosts/${encodeURIComponent(found.hostId)}/address`, {
      address: newAddress,
    })
    write(`已更新远程主机 ${updated.hostName} 地址为 ${updated.address}（沿用已钉扎公钥与私钥，无需重新配对）。\n`)
    return updated
  }
  throw new LongeError('USAGE', `未知 host 子命令：${subcmd}（支持 remove | set-address）`, { exit: 2 })
}
