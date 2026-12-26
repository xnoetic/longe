import { closeSync, constants, existsSync, lstatSync, mkdirSync, openSync, readFileSync, realpathSync } from 'node:fs'
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from 'node:path'
import { spawn, spawnSync } from 'node:child_process'
import { setTimeout as delay } from 'node:timers/promises'
import { randomUUID } from 'node:crypto'
import { homedir } from 'node:os'
import { root, home, info, connect, status, Failure } from './client.mjs'

const output = name => join(root, 'host', name, 'bin', 'Debug', 'net10.0', name + '.dll')

function command(file, args, env = process.env) {
  const run = spawnSync(file, args, { cwd: root, env, stdio: ['ignore', 2, 2] })
  if (run.error || run.status !== 0) throw new Failure('UNAVAILABLE', 3, { step: basename(file), exit: run.status })
}

export function revision() {
  const git = spawnSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' })
  if (git.status !== 0) return 'unversioned'
  const dirty = spawnSync('git', ['status', '--porcelain', '--untracked-files=normal'], { cwd: root, encoding: 'utf8' })
  if (dirty.status !== 0) return 'unversioned'
  return git.stdout.trim() + (dirty.stdout.trim() ? '+dirty' : '')
}

function separate(a, b) {
  const rel = relative(a, b)
  return rel === '..' || rel.startsWith('..' + sep) || isAbsolute(rel)
}

function physical(path) {
  if (existsSync(path)) return realpathSync(path)
  if (dirname(path) === path) throw new Failure('INVALID_TARGET')
  return join(physical(dirname(path)), basename(path))
}

function developmentEnv() {
  return { ...process.env, LONGE_DEV_HOME: home, LONGE_REVISION: revision(), LONGE_NODE: process.execPath,
    DOTNET_CLI_TELEMETRY_OPTOUT:'1', DOTNET_ENVIRONMENT:'Development', ASPNETCORE_ENVIRONMENT:'Development',
    ASPNETCORE_URLS:'', DOTNET_URLS:'' }
}

export function checkHome() {
  const dir = physical(home)
  const project = realpathSync(root)
  if (dir === physical(homedir()) || dir === dirname(dir) || !separate(project, dir) || !separate(dir, project))
    throw new Failure('INVALID_TARGET')
  if (existsSync(home)) {
    const s = lstatSync(home)
    if (!s.isDirectory() || s.isSymbolicLink() ||
        (process.getuid && (s.uid !== process.getuid() || (s.mode & 0o077) !== 0)) ||
        !existsSync(join(home, '.longe-dev-v1'))) throw new Failure('READ_ONLY')
    try {
      for (const file of ['.longe-dev-v1','owner.key','endpoint.json']) {
        const path = join(home,file)
        if (file === 'endpoint.json' && !existsSync(path)) continue
        const item = lstatSync(path)
        if (!item.isFile() || item.size > 2048 || item.isSymbolicLink() ||
            (process.getuid && (item.uid !== process.getuid() || (item.mode & 0o077) !== 0)))
          throw new Failure('READ_ONLY')
      }
      if (readFileSync(join(home,'.longe-dev-v1'),'utf8') !== 'longe-dev-v1\n') throw new Failure('READ_ONLY')
    } catch { throw new Failure('READ_ONLY') }
  }
}

export async function running() {
  try { return await status() } catch (e) {
    if (e.code !== 'OFFLINE') throw e
    return null
  }
}

// S-9. Authoring never changes the running application's state. The local profile is explicit.
export function pack(directory, destination) {
  checkHome()
  if (!existsSync(home)) throw new Failure('OFFLINE',3)
  const file = resolve(destination)
  const source = resolve(directory)
  if (existsSync(file) || !separate(source,file)) throw new Failure('INVALID_TARGET')
  // R-24. Packing takes the same key and the same checks as the management page. A refusal
  // arrives as {code, detail} on standard output with exit code 4.
  const run = spawnSync('dotnet',[output('Longe.Migrate'),'pack',source,file],
    { cwd:root,env:developmentEnv(),stdio:['ignore','pipe',2],encoding:'utf8' })
  if (run.status === 4) {
    let refused
    try { refused = JSON.parse(run.stdout) } catch { refused = null }
    if (typeof refused?.code === 'string' && /^[A-Z_]+$/.test(refused.code))
      throw new Failure(refused.code,1,refused.detail == null ? {} : { detail:refused.detail })
  }
  if (run.error || run.status !== 0) throw new Failure('UNAVAILABLE',3,{ step:'dotnet',exit:run.status })
  return { file }
}

// Test-only developer assets live in tests/, never in the Host output. No automatic installation.
export function seed() {
  checkHome()
  if (!existsSync(home)) throw new Failure('OFFLINE',3)
  const folder = join(home,'samples')
  mkdirSync(folder,{ recursive:true,mode:0o700 })
  if (lstatSync(folder).isSymbolicLink() || realpathSync(folder) !== join(realpathSync(home),'samples'))
    throw new Failure('INVALID_TARGET')
  const samples = ['notebook','tasks']
  const files = samples.map(name => {
    const path = join(folder,name + '.longe')
    if (!existsSync(path)) return pack(join(root,'tests','applications',name),path).file
    const entry = lstatSync(path)
    if (!entry.isFile() || entry.isSymbolicLink()) throw new Failure('INVALID_TARGET')
    return path
  })
  return { files,installed:0 }
}

// Explicit startup poll probe: distinguishes 'offline' | 'starting' | 'ready' during Host boot
// without weakening checkHome() or steady-state running() validation.
async function pollHostStarting() {
  if (!existsSync(info)) return { phase: 'offline' }
  try {
    const active = await status()
    return active ? { phase: 'ready', active } : { phase: 'starting' }
  } catch (e) {
    if (e?.code === 'OFFLINE' || e?.code === 'UNAVAILABLE' || e?.code === 'INVALID_TARGET' || e instanceof SyntaxError)
      return { phase: 'starting' }
    throw e
  }
}

export async function start() {
  const started = performance.now()
  checkHome()
  const active = await running()
  if (active) {
    await connect()
    return { ...active, reused: true, ms: Math.round(performance.now() - started) }
  }
  const env = developmentEnv()
  if (process.env.LONGE_DEV_PREBUILT !== '1')
    command('dotnet', ['build', 'host/Longe.slnx', '-c', 'Debug', '--nologo', '--verbosity', 'quiet'], env)

  // Only a new, explicitly initialized profile is fresh. The Host never migrates on startup.
  if (!existsSync(home)) {
    mkdirSync(dirname(home), { recursive: true, mode: 0o700 })
    command('dotnet', [output('Longe.Migrate'), 'init'], env)
  }
  checkHome()
  const log = openSync(join(home, 'host.log'),
    constants.O_NOFOLLOW | constants.O_WRONLY | constants.O_APPEND | constants.O_CREAT, 0o600)
  const child = spawn('dotnet', [output('Longe.Host')], { cwd: root, env, detached: true,
    stdio: ['ignore', log, log] })
  closeSync(log)
  let spawnFailure
  child.on('error', e => { spawnFailure = e })
  child.unref()
  // A child ended by a signal has no exit code.
  const exited = () => child.exitCode !== null || child.signalCode !== null
  const deadline = Date.now() + 30000
  do {
    if (spawnFailure || exited()) throw new Failure('UNAVAILABLE', 3, { step: 'host', log: 'host.log' })
    const probe = await pollHostStarting()
    if (probe.phase === 'ready') {
      try {
        await connect()
        return { ...probe.active, reused: false, ms: Math.round(performance.now() - started) }
      } catch (e) {
        if (e?.code !== 'OFFLINE' && e?.code !== 'UNAVAILABLE') throw e
      }
    }
    await delay(120)
  } while (Date.now() < deadline)
  // Best-effort cleanup of the detached process group on startup timeout so it does not hold the profile lease.
  try { if (child.pid && !exited()) process.kill(-child.pid, 'SIGTERM') } catch { /* already exited */ }
  throw new Failure('UNAVAILABLE', 3, { step: 'startup', log: 'host.log' })
}

export async function stop() {
  checkHome()
  const active = await running()
  if (!active) return { stopped: true, alreadyDown: true }
  const session = await connect()
  await session.api('/api/shutdown', {})
  // An application's background program gets a few seconds to finish. One that is just being tried takes longest (R-38).
  const deadline = Date.now() + 20000
  while (Date.now() < deadline) {
    await delay(150)
    if (!existsSync(info)) {
      try { if (!await running()) return { stopped: true } } catch (e) { if (e?.code !== 'UNAVAILABLE') throw e }
    }
  }
  throw new Failure('PENDING', 3, { step: 'shutdown' })
}

// No deletion. Preserve the old profile next to the new one; never touch arbitrary directories.
export async function reset() {
  checkHome()
  if (!existsSync(home)) return { reset: true, archived: false }
  if (await running() || existsSync(info)) throw new Failure('PENDING', 1, { step: 'stopFirst' })
  const suffix = randomUUID()
  const target = home + '.archive-' + suffix
  // Acquire the runtime's own file lease as well, so an in-progress startup cannot be moved.
  command('dotnet', [output('Longe.Migrate'), 'archive', suffix], developmentEnv())
  return { reset: true, archived: true, archive: basename(target) }
}

export async function openApp(path, session) {
  const ticket = await session.api('/api/ticket', {})
  if (!/^[a-f0-9]{64}$/.test(ticket?.ticket)) throw new Failure('UNAUTHORIZED')
  const uri = session.origin + path + '#ticket=' + ticket.ticket
  const opener = process.platform === 'darwin' ? 'open' : 'xdg-open'
  // No owner key on the command line. This capability is single-use and expires in 60s.
  const result = spawnSync(opener, [uri], { stdio: 'ignore' })
  if (result.status !== 0) throw new Failure('UNAVAILABLE', 3, { step: 'open' })
  return { opened: path }
}
