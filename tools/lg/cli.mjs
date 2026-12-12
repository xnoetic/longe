import { spawnSync } from 'node:child_process'
import { connect, errors, Failure, root, status } from './client.mjs'
import { checkHome, openApp, reset, revision, start, stop } from './local.mjs'

const [cmd = 'help', ...args] = process.argv.slice(2)
const flags = new Set(args.filter(x => x.startsWith('--')))
const values = args.filter(x => !x.startsWith('--'))
const write = flags.has('--write')
const next = { OFFLINE: './lg doctor', INVALID_TARGET: './lg doctor', UNAVAILABLE: './lg doctor',
  UNAUTHORIZED: './lg login --open --write', PENDING: './lg status', STALE: './lg api state' }
const usage = () => { throw new Failure('USAGE', 2) }
const allowed = new Set(['doctor','status','login','whoami','api','code','why','up','down','reset','help','verify','data'])

function reply(code, result, exit = 0, suggestion = null) {
  const output = { version: 1, command: allowed.has(cmd) ? cmd : 'unknown', environment: 'local',
    status: exit ? 'error' : code === 'PREVIEW' ? 'preview' : 'ok', code, message: errors[code],
    result, next: suggestion || next[code] || null }
  process.stdout.write(JSON.stringify(output) + '\n')
  process.exitCode = exit
}
function tool(name, args) {
  const p = spawnSync(name, args, { cwd: root, encoding: 'utf8', timeout: 4000 })
  return p.status === 0 ? p.stdout.trim().split('\n').at(-1) : null
}
async function run() {
  if (!allowed.has(cmd) || [...flags].some(x => !['--write','--open','--apps'].includes(x))) usage()
  if ((flags.has('--open') || flags.has('--apps')) && !['up','login'].includes(cmd)) usage()
  const needsArg = ['api','code','why','data'].includes(cmd)
  if (values.length !== Number(needsArg)) usage()
  const [arg] = values
  if (cmd === 'help') return reply('OK', { read: ['doctor','status','whoami','api state','code NAME','why ACTION','login'],
    change: ['up','login --open [--apps]','down','reset','data seed','verify'], flag: '--write' })
  if (cmd === 'code') {
    if (!Object.hasOwn(errors, arg)) usage()
    return reply('OK', { code: arg, description: errors[arg] })
  }
  if (cmd === 'api' && !['state','whoami'].includes(arg)) usage()
  if (cmd === 'data' && arg !== 'seed') usage()
  const mutating = ['up','down','reset','data','verify'].includes(cmd) || flags.has('--open')
  if (mutating && !write) return reply('PREVIEW', { action: cmd, changed: false })
  if (cmd === 'verify') {
    // Submission and scheduling belong to ct. Only a worker executes this command.
    if (!process.env.CALLTABLE_JOB_ID) throw new Failure('UNAVAILABLE', 3, { step: 'calltable' })
    const run = spawnSync('bash',['build/verify.sh'],{ cwd: root, stdio: ['ignore', 2, 2] })
    if (run.status !== 0) throw new Failure('UNAVAILABLE', 1, { exit: run.status })
    return reply('OK', { gate: 'verified' })
  }
  checkHome()
  if (cmd === 'doctor') {
    const tools = { node: process.versions.node, dotnet: tool('dotnet',['--version']),
      python: tool('python3',['--version']) }
    let service
    try { service = await status() } catch (e) { service = { code: e.code || 'OFFLINE' } }
    const ready = /^10\./.test(tools.dotnet || '') && Number(tools.node.split('.')[0]) >= 24 &&
      /Python 3\.(1[1-9]|[2-9][0-9])\./.test(tools.python || '')
    return reply(ready ? 'OK' : 'UNAVAILABLE', { tools, ready, service }, ready ? 0 : 3,
      ready && service.code === 'OFFLINE' ? 'bash build/local.sh up' : null)
  }
  if (cmd === 'status') {
    const service = await status()
    const local = revision()
    return reply('OK', { ...service, local, sameRevision: !local.includes('dirty') &&
      local !== 'unversioned' && service.revision === local })
  }
  if (cmd === 'down') return reply('OK', await stop())
  if (cmd === 'reset') return reply('OK', await reset())
  if (cmd === 'up') {
    const result = await start()
    if (flags.has('--open')) await openApp(flags.has('--apps') ? '/apps' : '/', await connect())
    return reply('OK', result, 0, './lg login --open --write')
  }
  const session = await connect()
  if (cmd === 'login' && flags.has('--open'))
    return reply('OK', await openApp(flags.has('--apps') ? '/apps' : '/', session))
  if (cmd === 'data') return reply('OK', await session.api('/api/seed', {}))
  if (cmd === 'why') {
    const state = await session.api('/api/state')
    const a = state?.actions?.find(e => e.action === arg)
    if (!a || typeof a.allowed !== 'boolean' || !Object.hasOwn(errors, a.code))
      throw new Failure('INVALID_COMMAND')
    const reason = a.allowed ? '当前允许此操作，仍需在应用管理中确认。' : errors[a.code]
    return reply('OK', { action: arg, allowed: a.allowed, reason, code: a.code })
  }
  return reply('OK', await session.api(cmd === 'api' && arg === 'state' ? '/api/state' : '/api/whoami'))
}

try { await run() } catch (e) {
  if (e instanceof Failure) reply(e.code, e.details, e.exit)
  else reply('UNAVAILABLE', { type: e?.name || 'error' }, 3)
}
