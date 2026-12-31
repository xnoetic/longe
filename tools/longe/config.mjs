import { existsSync, lstatSync, mkdirSync, readFileSync, realpathSync, renameSync, writeFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from 'node:path'
import { spawnSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'

export const PROFILE_FORMAT_VERSION = 1
export const DEFAULT_PORT = 17310
export const DEFAULT_REPO_URL = 'https://github.com/xnoetic/longe.git'
export const DEFAULT_BRANCH = 'main'
export const DEFAULT_SERVICE_LABEL = 'ai.longe.host'
export const DEFAULT_SYSTEMD_UNIT = 'longe-host.service'
export const PROFILE_MARKER = '.longe-dev-v1'
export const PROFILE_MARKER_CONTENT = 'longe-dev-v1\n'

export class LongeError extends Error {
  constructor(code, message, { exit = 1, details = {} } = {}) {
    super(message || code)
    this.code = code
    this.exit = exit
    this.details = details
  }
}

export function resolveInstallDir(env = process.env) {
  return resolve(env.LONGE_INSTALL_DIR || join(homedir(), '.local', 'share', 'longe-cli'))
}

export function resolveBinDir(env = process.env) {
  return resolve(env.LONGE_BIN_DIR || join(homedir(), '.local', 'bin'))
}

export function resolveProfileHome(env = process.env) {
  return resolve(env.LONGE_DEV_HOME || join(homedir(), '.local', 'share', 'longe-host', 'development'))
}

export function resolveBackupBase(profileHome, env = process.env) {
  if (env.LONGE_BACKUP_DIR) return resolve(env.LONGE_BACKUP_DIR)
  return join(dirname(profileHome), 'backups')
}

export function resolveServiceLabel(env = process.env) {
  return env.LONGE_SERVICE_LABEL || DEFAULT_SERVICE_LABEL
}

export function resolveSystemdUnit(env = process.env) {
  return env.LONGE_SYSTEMD_UNIT || DEFAULT_SYSTEMD_UNIT
}

export function parsePort(raw, { allowZero = false } = {}) {
  const text = String(raw ?? '').trim()
  if (!/^\d+$/.test(text)) {
    throw new LongeError('INVALID_PORT', `无效端口号：${raw}（应为 1024–65535）`, { exit: 2 })
  }
  const value = Number(text)
  if (allowZero && value === 0) return 0
  if (!Number.isInteger(value) || value < 1024 || value > 65535) {
    throw new LongeError('INVALID_PORT', `端口号超出范围：${value}（应为 1024–65535）`, { exit: 2 })
  }
  return value
}

export function pathsFor(installDir, binDir = resolveBinDir()) {
  const root = resolve(installDir)
  return {
    root,
    configFile: join(root, 'config.json'),
    sourceDir: join(root, 'source'),
    releasesDir: join(root, 'releases'),
    currentLink: join(root, 'current'),
    previousLink: join(root, 'previous'),
    binDir: join(root, 'bin'),
    cliWrapper: join(root, 'bin', 'longe'),
    serviceScript: join(root, 'bin', 'longe-service'),
    logsDir: join(root, 'logs'),
    outLog: join(root, 'logs', 'service.out.log'),
    errLog: join(root, 'logs', 'service.err.log'),
    pidFile: join(root, 'service.pid'),
    userBinDir: resolve(binDir),
    userBinLink: join(resolve(binDir), 'longe'),
  }
}

export function readJsonIfExists(path) {
  if (!existsSync(path)) return null
  return JSON.parse(readFileSync(path, 'utf8'))
}

export function writePrivateFileAtomic(path, content, mode = 0o600) {
  mkdirSync(dirname(path), { recursive: true, mode: 0o700 })
  const tmp = `${path}.tmp-${process.pid}-${randomBytes(6).toString('hex')}`
  writeFileSync(tmp, content, { mode })
  renameSync(tmp, path)
}

export function loadConfig(installDir = resolveInstallDir(), env = process.env) {
  const paths = pathsFor(installDir, resolveBinDir(env))
  const saved = readJsonIfExists(paths.configFile) || {}
  const profileHome = env.LONGE_DEV_HOME ? resolve(env.LONGE_DEV_HOME) : resolve(saved.profileHome || resolveProfileHome(env))
  const port = env.LONGE_DEV_PORT !== undefined
    ? parsePort(env.LONGE_DEV_PORT, { allowZero: true })
    : (saved.port !== undefined ? parsePort(saved.port, { allowZero: true }) : DEFAULT_PORT)
  return {
    version: 1,
    repoUrl: saved.repoUrl || DEFAULT_REPO_URL,
    branch: saved.branch || DEFAULT_BRANCH,
    profileHome,
    port,
    binDir: env.LONGE_BIN_DIR ? resolve(env.LONGE_BIN_DIR) : resolve(saved.binDir || resolveBinDir(env)),
    serviceMode: env.LONGE_SERVICE_MODE || saved.serviceMode || detectDefaultServiceMode(env),
    serviceLabel: env.LONGE_SERVICE_LABEL || saved.serviceLabel || DEFAULT_SERVICE_LABEL,
    systemdUnit: env.LONGE_SYSTEMD_UNIT || saved.systemdUnit || DEFAULT_SYSTEMD_UNIT,
    installedAt: saved.installedAt || null,
    updatedAt: saved.updatedAt || null,
  }
}

export function saveConfig(installDir, config) {
  const paths = pathsFor(installDir, config.binDir)
  mkdirSync(paths.root, { recursive: true, mode: 0o700 })
  writePrivateFileAtomic(paths.configFile, JSON.stringify(config, null, 2) + '\n', 0o600)
}

export function detectDefaultServiceMode(env = process.env, platform = process.platform) {
  if (env.LONGE_SERVICE_MODE) return env.LONGE_SERVICE_MODE
  if (platform === 'darwin') return 'launchd'
  if (platform === 'linux') {
    const probe = spawnSync('systemctl', ['--user', 'show-environment'], {
      stdio: 'ignore',
      timeout: 3000,
    })
    return probe.status === 0 ? 'systemd' : 'direct'
  }
  return 'direct'
}

export function findExecutable(name, extraDirs = [], env = process.env) {
  const dirs = [
    ...(env.PATH ? env.PATH.split(':') : []),
    ...extraDirs,
  ].filter(Boolean)
  const seen = new Set()
  for (const dir of dirs) {
    if (seen.has(dir)) continue
    seen.add(dir)
    const candidate = join(dir, name)
    if (existsSync(candidate)) {
      try {
        const stat = lstatSync(candidate)
        if (stat.isFile() || stat.isSymbolicLink()) return candidate
      } catch { /* ignore */ }
    }
  }
  return null
}

function isEphemeralPathEntry(dir) {
  if (!dir) return true
  return (
    dir.startsWith('/tmp/') ||
    dir === '/tmp' ||
    dir.startsWith('/private/tmp/') ||
    dir.startsWith('/var/folders/') ||
    dir.startsWith('/private/var/folders/') ||
    dir.includes('/plugin_cli_shims/') ||
    dir.includes('cindy-pkill-guard')
  )
}

export function resolveToolPaths(env = process.env) {
  const home = homedir()
  const dotnet = findExecutable('dotnet', [
    join(home, '.dotnet'),
    '/usr/local/share/dotnet',
    '/opt/homebrew/bin',
    '/usr/local/bin',
  ], env)
  const node = process.execPath || findExecutable('node', [
    '/opt/homebrew/bin',
    '/usr/local/bin',
  ], env)
  const git = findExecutable('git', ['/opt/homebrew/bin', '/usr/local/bin', '/usr/bin'], env)
  const cc = findExecutable('cc', ['/usr/bin', '/opt/homebrew/bin', '/usr/local/bin'], env)
  const pathParts = []
  const addDir = d => { if (d && !isEphemeralPathEntry(d) && !pathParts.includes(d)) pathParts.push(d) }
  if (node) addDir(dirname(node))
  if (dotnet) addDir(dirname(dotnet))
  if (git) addDir(dirname(git))
  addDir(join(home, '.local', 'bin'))
  addDir(join(home, '.dotnet'))
  for (const d of (env.PATH || '').split(':')) addDir(d)
  for (const d of ['/opt/homebrew/bin', '/opt/homebrew/sbin', '/usr/local/bin', '/usr/bin', '/bin', '/usr/sbin', '/sbin']) {
    addDir(d)
  }
  return { dotnet, node, git, cc, path: pathParts.join(':') }
}

export function readCurrentRelease(installDir) {
  const paths = pathsFor(installDir)
  if (!existsSync(paths.currentLink)) return null
  try {
    const dir = realpathSync(paths.currentLink)
    const meta = readJsonIfExists(join(dir, 'release.json'))
    return { dir, meta }
  } catch {
    return null
  }
}

export function readPreviousRelease(installDir) {
  const paths = pathsFor(installDir)
  if (!existsSync(paths.previousLink)) return null
  try {
    const dir = realpathSync(paths.previousLink)
    const meta = readJsonIfExists(join(dir, 'release.json'))
    return { dir, meta }
  } catch {
    return null
  }
}

export function separatePaths(a, b) {
  const rel = relative(a, b)
  return rel === '..' || rel.startsWith('..' + sep) || isAbsolute(rel)
}

export function physicalPath(target) {
  if (existsSync(target)) return realpathSync(target)
  const parent = dirname(target)
  if (parent === target) throw new LongeError('INVALID_TARGET', `无效路径：${target}`)
  return join(physicalPath(parent), basename(target))
}

export function assertSafeProfilePath(profileHome, { forbidPaths = [] } = {}) {
  const dir = physicalPath(profileHome)
  const userHome = physicalPath(homedir())
  if (dir === userHome || dir === dirname(dir)) {
    throw new LongeError('INVALID_TARGET', `不允许将根目录或用户主目录作为档案路径：${profileHome}`)
  }
  if (existsSync(profileHome) && lstatSync(profileHome).isSymbolicLink()) {
    throw new LongeError('INVALID_TARGET', `档案目录不能是符号链接：${profileHome}`)
  }
  for (const forbidden of forbidPaths) {
    if (!forbidden) continue
    const fdir = physicalPath(forbidden)
    if (!separatePaths(fdir, dir) || !separatePaths(dir, fdir)) {
      throw new LongeError('INVALID_TARGET', `档案目录不能与受保护目录重叠：${profileHome}`)
    }
  }
  return dir
}

export function buildHostEnv({ profileHome, port, revision, nodePath, pathEnv, launchReason }, baseEnv = process.env) {
  const env = {
    ...baseEnv,
    LONGE_DEV_HOME: resolve(profileHome),
    LONGE_DEV_PORT: String(port),
    LONGE_REVISION: revision || 'unversioned',
    LONGE_NODE: nodePath || process.execPath,
    DOTNET_CLI_TELEMETRY_OPTOUT: '1',
    DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE: 'false',
    DOTNET_ENVIRONMENT: 'Development',
    ASPNETCORE_ENVIRONMENT: 'Development',
    ASPNETCORE_URLS: '',
    DOTNET_URLS: '',
  }
  if (pathEnv) env.PATH = pathEnv
  if (launchReason) env.LONGE_LAUNCH_REASON = launchReason
  return env
}

export function shortRev(rev) {
  if (!rev || typeof rev !== 'string') return 'unknown'
  const clean = rev.replace(/\+dirty$/, '')
  const suffix = rev.endsWith('+dirty') ? '+dirty' : ''
  return clean.slice(0, 8) + suffix
}
