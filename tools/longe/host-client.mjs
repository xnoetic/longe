import { existsSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { createHmac, randomBytes, timingSafeEqual } from 'node:crypto'
import { createConnection } from 'node:net'
import { spawnSync } from 'node:child_process'
import { setTimeout as delay } from 'node:timers/promises'
import { LongeError } from './config.mjs'

export function endpointFile(profileHome) {
  return join(profileHome, 'endpoint.json')
}

export function ownerKeyFile(profileHome) {
  return join(profileHome, 'owner.key')
}

export function cliAdminKeyFile(profileHome) {
  return join(profileHome, 'cli-admin.key')
}

export function validateEndpoint(value) {
  if (
    !value ||
    !Number.isInteger(value.port) ||
    value.port < 1024 ||
    value.port > 65535 ||
    typeof value.instance !== 'string' ||
    !/^[a-f0-9]{32}$/.test(value.instance)
  ) {
    throw new LongeError('INVALID_TARGET', 'endpoint.json 格式无效或端口非法', { exit: 3 })
  }
  return `http://127.0.0.1:${value.port}`
}

export async function requestLoopback(origin, path, opts = {}) {
  if (!/^http:\/\/127\.0\.0\.1:\d+$/.test(origin) || !/^\/[a-z0-9/_-]+(?:\?[a-z0-9=&_-]+)?$/i.test(path)) {
    throw new LongeError('INVALID_TARGET', `非法回环目标：${origin}${path}`, { exit: 3 })
  }
  let response
  let payload
  try {
    response = await fetch(origin + path, {
      ...opts,
      redirect: 'error',
      signal: AbortSignal.timeout(opts.timeoutMs ?? 4000),
    })
    const text = await response.text()
    try {
      payload = text ? JSON.parse(text) : null
    } catch {
      payload = { raw: text.slice(0, 200) }
    }
  } catch {
    throw new LongeError('OFFLINE', 'Longe Host 未响应', { exit: 3 })
  }
  if (!response.ok) {
    const code = typeof payload?.code === 'string' ? payload.code : 'UNAVAILABLE'
    throw new LongeError(code, `Host 请求失败（HTTP ${response.status}，${code}）`, {
      exit: 1,
      details: { status: response.status, payload },
    })
  }
  return payload
}

// Mirrors tools/lg/client.mjs challenge-response authentication: never sends owner.key until
// the loopback process proves it holds the matching owner key for the current instance.
export async function connectHost(profileHome, { read = readFileSync, send = requestLoopback, healthOnly = false } = {}) {
  let record
  try {
    record = JSON.parse(read(endpointFile(profileHome), 'utf8'))
  } catch {
    throw new LongeError('OFFLINE', '未检测到运行中的 Longe 实例', { exit: 3 })
  }
  const origin = validateEndpoint(record)
  const nonce = randomBytes(24).toString('hex')
  const health = await send(origin, '/health/live', { headers: { 'X-Longe-Challenge': nonce } })
  if (health?.instance !== record.instance || health?.ok !== true) {
    throw new LongeError('INVALID_TARGET', '端口上的进程与当前档案的实例标识不匹配', { exit: 3 })
  }
  if (healthOnly) return { origin, port: record.port, health, send }
  if (health.environment !== 'development') {
    throw new LongeError('NOT_DEVELOPMENT', '目标实例不是本地开发档案模式', { exit: 1 })
  }
  let token
  try {
    token = read(ownerKeyFile(profileHome), 'utf8').trim()
  } catch {
    throw new LongeError('UNAUTHORIZED', '无法读取档案的 owner.key', { exit: 1 })
  }
  if (!/^[a-f0-9]{64}$/.test(token)) {
    throw new LongeError('UNAUTHORIZED', 'owner.key 格式损坏', { exit: 1 })
  }
  const expected = createHmac('sha256', token).update(`${nonce}:${record.instance}`).digest()
  const proof = Buffer.from(health.proof || '', 'hex')
  if (proof.length !== expected.length || !timingSafeEqual(proof, expected)) {
    throw new LongeError('INVALID_TARGET', '端口上的进程未通过本地凭据挑战校验', { exit: 3 })
  }
  return {
    origin,
    port: record.port,
    health,
    api: (path, body, extraOpts = {}) => send(origin, path, {
      method: body === undefined ? 'GET' : 'POST',
      headers: {
        Authorization: 'Bearer ' + token,
        'Content-Type': 'application/json',
        'X-Longe-Client': 'lg',
      },
      ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      ...extraOpts,
    }),
  }
}

export async function connectCliAdmin(profileHome, { read = readFileSync, send = requestLoopback } = {}) {
  let record
  try {
    record = JSON.parse(read(endpointFile(profileHome), 'utf8'))
  } catch {
    throw new LongeError('OFFLINE', '未检测到运行中的 Longe 实例', { exit: 3 })
  }
  const origin = validateEndpoint(record)
  const nonce = randomBytes(24).toString('hex')
  const health = await send(origin, '/health/live', {
    headers: { 'X-Longe-Challenge': nonce, 'X-Longe-Client': 'cli-admin' },
  })
  if (health?.instance !== record.instance || health?.ok !== true) {
    throw new LongeError('INVALID_TARGET', '端口上的进程与当前档案的实例标识不匹配', { exit: 3 })
  }
  let token
  try {
    token = read(cliAdminKeyFile(profileHome), 'utf8').trim()
  } catch {
    throw new LongeError('UNAUTHORIZED', '无法读取 cli-admin.key（请确认沙箱拒读探针已通过并运行 longe daemon init）', { exit: 1 })
  }
  if (!/^[a-f0-9]{64}$/.test(token)) {
    throw new LongeError('UNAUTHORIZED', 'cli-admin.key 格式损坏', { exit: 1 })
  }
  // Another process can take the port after the Host stops. It must show it holds the same key first.
  if (!health.proof) {
    throw new LongeError('UNAUTHORIZED', '宿主未启用命令行管理：本机沙箱未能证明会拒绝智能体读取 cli-admin.key。请在 Longe 界面中操作。', { exit: 1 })
  }
  const expected = createHmac('sha256', token).update(`cli-admin:${nonce}:${record.instance}`).digest()
  const proof = /^[a-f0-9]{64}$/.test(health.proof) ? Buffer.from(health.proof, 'hex') : Buffer.alloc(0)
  if (proof.length !== expected.length || !timingSafeEqual(proof, expected)) {
    throw new LongeError('INVALID_TARGET', '端口上的进程无法证明持有本档案的管理密钥，未发送密钥。', { exit: 3 })
  }
  return {
    origin,
    port: record.port,
    health,
    api: (path, body, extraOpts = {}) => send(origin, path, {
      method: body === undefined ? 'GET' : 'POST',
      headers: {
        Authorization: 'Bearer ' + token,
        'Content-Type': 'application/json',
        'X-Longe-Client': 'cli-admin',
      },
      ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      ...extraOpts,
    }),
  }
}

export async function getHostStatus(profileHome, opts = {}) {
  try {
    const { origin, port, health, send } = await connectHost(profileHome, { ...opts, healthOnly: true })
    const startup = await send(origin, '/health/startup')
    const ready = await send(origin, '/health/ready')
    if (!startup?.ok || !ready?.ok || startup.instance !== health.instance || ready.instance !== health.instance) {
      return null
    }
    return {
      origin,
      port,
      environment: health.environment,
      version: health.version,
      revision: health.revision,
      instance: health.instance,
      live: true,
      startup: true,
      ready: true,
    }
  } catch (err) {
    if (err?.code === 'OFFLINE' || err?.code === 'UNAVAILABLE' || err?.code === 'INVALID_TARGET') {
      return null
    }
    throw err
  }
}

export async function probePortOccupied(port, timeoutMs = 400) {
  if (!port || port <= 0) return false
  return new Promise(resolve => {
    let settled = false
    const done = val => {
      if (settled) return
      settled = true
      try { socket.destroy() } catch { /* ignore */ }
      resolve(val)
    }
    const socket = createConnection({ host: '127.0.0.1', port })
    socket.setTimeout(timeoutMs)
    socket.once('connect', () => done(true))
    socket.once('timeout', () => done(false))
    socket.once('error', () => done(false))
  })
}

export async function waitForHostReady(profileHome, {
  timeoutMs = 30000,
  expectedRevision = null,
  previousInstance = null,
  isExited = null,
} = {}) {
  const deadline = Date.now() + timeoutMs
  let lastError = null
  while (Date.now() < deadline) {
    if (isExited && isExited()) {
      throw new LongeError('HOST_EXITED', 'Longe Host 进程在就绪前已退出', { exit: 3 })
    }
    try {
      const live = await getHostStatus(profileHome)
      if (live && (!previousInstance || live.instance !== previousInstance)) {
        // Verify full owner challenge succeeds too.
        await connectHost(profileHome)
        if (expectedRevision && live.revision !== expectedRevision) {
          lastError = new LongeError('REVISION_MISMATCH',
            `已启动版本（${live.revision}）与期望版本（${expectedRevision}）不一致`, { exit: 1 })
        } else {
          return live
        }
      }
    } catch (err) {
      lastError = err
    }
    await delay(150)
  }
  throw lastError || new LongeError('STARTUP_TIMEOUT', '等待 Longe Host 就绪超时', { exit: 3 })
}

export function isHostLockHeld(profileHome) {
  const lockPath = join(profileHome, 'host.lock')
  if (!existsSync(lockPath)) return false
  const probe = spawnSync(
    'python3',
    [
      '-c',
      'import fcntl, os, sys\n' +
      'fd = os.open(sys.argv[1], os.O_RDONLY)\n' +
      'try:\n' +
      '    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)\n' +
      '    fcntl.flock(fd, fcntl.LOCK_UN)\n' +
      '    sys.exit(0)\n' +
      'except OSError:\n' +
      '    sys.exit(42)\n' +
      'finally:\n' +
      '    os.close(fd)\n',
      lockPath,
    ],
    { stdio: 'ignore', timeout: 2000 },
  )
  return probe.status === 42
}

export async function waitForHostOffline(profileHome, { timeoutMs = 20000, port = 0 } = {}) {
  const ep = endpointFile(profileHome)
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    const live = await getHostStatus(profileHome)
    if (!live && !existsSync(ep) && !isHostLockHeld(profileHome)) {
      if (port <= 0 || !(await probePortOccupied(port, 200))) return true
    }
    await delay(150)
  }
  return !(await getHostStatus(profileHome)) && !isHostLockHeld(profileHome)
}

export async function requestGracefulShutdown(profileHome, { reason = 'api', timeoutMs = 20000 } = {}) {
  const live = await getHostStatus(profileHome)
  if (!live) return { stopped: true, alreadyDown: true }
  const session = await connectHost(profileHome)
  await session.api('/api/shutdown', { reason })
  const down = await waitForHostOffline(profileHome, { timeoutMs })
  if (!down) {
    throw new LongeError('SHUTDOWN_TIMEOUT', '等待 Longe Host 优雅退出超时', { exit: 3 })
  }
  return { stopped: true, alreadyDown: false, previousInstance: live.instance }
}

export async function openWebUi(profileHome, { apps = false, env = process.env, opener = null } = {}) {
  const session = await connectHost(profileHome)
  const ticketPayload = await session.api('/api/ticket', {})
  if (!/^[a-f0-9]{64}$/.test(ticketPayload?.ticket || '')) {
    throw new LongeError('UNAUTHORIZED', '签发 Web UI 一次性票据失败', { exit: 1 })
  }
  const path = apps ? '/apps' : '/apps?home'
  const uri = `${session.origin}${path}#ticket=${ticketPayload.ticket}`
  const cmd = opener || env.LONGE_BROWSER_CMD || (process.platform === 'darwin' ? 'open' : 'xdg-open')
  // Single-use 60s ticket is passed only to the OS browser opener, never printed to stdout/stderr.
  const res = spawnSync(cmd, [uri], { stdio: 'ignore' })
  if (res.error || res.status !== 0) {
    throw new LongeError('OPEN_FAILED', `无法调用浏览器打开页面（命令：${cmd}）`, { exit: 3 })
  }
  return {
    origin: session.origin,
    path,
    instance: session.health.instance,
    revision: session.health.revision,
    version: session.health.version,
  }
}
