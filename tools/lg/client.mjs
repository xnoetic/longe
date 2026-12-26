import { readFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { createHmac, randomBytes, timingSafeEqual } from 'node:crypto'

export const root = fileURLToPath(new URL('../../', import.meta.url))
export const errors = JSON.parse(readFileSync(join(root, 'contracts/errors.json'), 'utf8'))
export const home = resolve(process.env.LONGE_DEV_HOME ||
  join(homedir(), '.local', 'share', 'longe-host', 'development'))
export const info = join(home, 'endpoint.json')
export const tokenFile = join(home, 'owner.key')
export class Failure extends Error {
  constructor(code, exit = 1, details = {}) {
    super(errors[code] || code)
    this.code = code
    this.exit = exit
    this.details = details
  }
}

export function validateEndpoint(value) {
  if (!value || !Number.isInteger(value.port) || value.port < 1024 || value.port > 65535 ||
      typeof value.instance !== 'string' || !/^[a-f0-9]{32}$/.test(value.instance))
    throw new Failure('INVALID_TARGET', 3)
  return 'http://127.0.0.1:' + value.port
}

export async function request(origin, path, opts = {}) {
  if (!/^http:\/\/127\.0\.0\.1:\d+$/.test(origin) || !/^\/[a-z0-9/-]+(?:\?limit=[1-9]\d{0,3})?$/i.test(path))
    throw new Failure('INVALID_TARGET', 3)
  let response, payload
  try {
    response = await fetch(origin + path, { ...opts, redirect: 'error', signal: AbortSignal.timeout(3500) })
    payload = await response.json()
  } catch {
    throw new Failure('OFFLINE', 3)
  }
  if (!response.ok) throw new Failure(Object.hasOwn(errors, payload?.code) ? payload.code : 'UNAVAILABLE',
    1, { status: response.status, requestId: payload?.requestId })
  return payload
}

// Confirm the process on the recorded loopback port before sending an owner credential.
export async function connect({ read = readFileSync, send = request, healthOnly = false } = {}) {
  let record
  try { record = JSON.parse(read(info, 'utf8')) } catch { throw new Failure('OFFLINE', 3) }
  const origin = validateEndpoint(record)
  const nonce = randomBytes(24).toString('hex')
  const health = await send(origin, '/health/live', { headers: { 'X-Longe-Challenge': nonce } })
  if (health?.instance !== record.instance || health?.ok !== true) throw new Failure('INVALID_TARGET', 3)
  if (healthOnly) return { origin, health, send }
  if (health.environment !== 'development') throw new Failure('NOT_DEVELOPMENT')
  let token
  try { token = read(tokenFile, 'utf8').trim() } catch { throw new Failure('UNAUTHORIZED') }
  if (!/^[a-f0-9]{64}$/.test(token)) throw new Failure('UNAUTHORIZED')
  const expected = createHmac('sha256', token).update(nonce + ':' + record.instance).digest()
  const proof = Buffer.from(health.proof || '', 'hex')
  if (proof.length !== expected.length || !timingSafeEqual(proof, expected))
    throw new Failure('INVALID_TARGET', 3)
  return {
    origin, health,
    api: (path, body) => send(origin, path, {
      method: body === undefined ? 'GET' : 'POST',
      headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json', 'X-Longe-Client': 'lg' },
      ...(body === undefined ? {} : { body: JSON.stringify(body) }),
    }),
  }
}

export async function status(options = {}) {
  const { origin, health, send } = await connect({ ...options, healthOnly: true })
  const startup = await send(origin, '/health/startup')
  const ready = await send(origin, '/health/ready')
  if (!startup?.ok || !ready?.ok || startup.instance !== health.instance || ready.instance !== health.instance)
    throw new Failure('UNAVAILABLE', 3)
  return { origin, environment: health.environment, version: health.version,
    revision: health.revision, instance: health.instance, live: true, startup: true, ready: true }
}
