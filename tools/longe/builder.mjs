import { cpSync, existsSync, mkdirSync, readdirSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { spawnSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import {
  LongeError,
  pathsFor,
  PROFILE_FORMAT_VERSION,
  resolveToolPaths,
  shortRev,
  writePrivateFileAtomic,
} from './config.mjs'
import { atomicSymlink, shQuote } from './service.mjs'

function runChecked(cmd, args, { cwd, env, label, stdio = 'pipe' } = {}) {
  const res = spawnSync(cmd, args, {
    cwd,
    env,
    encoding: 'utf8',
    stdio: stdio === 'inherit' ? 'inherit' : ['ignore', 'pipe', 'pipe'],
  })
  if (res.error || res.status !== 0) {
    const detail = stdio === 'inherit'
      ? `退出码 ${res.status}`
      : ((res.stderr || res.stdout || res.error?.message || '').trim().slice(-1200) || `退出码 ${res.status}`)
    throw new LongeError('BUILD_OR_SYNC_FAILED', `${label || cmd} 失败：${detail}`, { exit: 3 })
  }
  return res.stdout ? res.stdout.trim() : ''
}

export function detectGitOriginUrl(repoDir) {
  const res = spawnSync('git', ['-C', repoDir, 'remote', 'get-url', 'origin'], {
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'ignore'],
  })
  return res.status === 0 && res.stdout.trim() ? res.stdout.trim() : null
}

export function readSourceRevision(repoDir) {
  const rev = spawnSync('git', ['-C', repoDir, 'rev-parse', 'HEAD'], {
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'ignore'],
  })
  if (rev.status !== 0 || !rev.stdout.trim()) {
    return { revision: 'unversioned', shortRevision: 'unversioned', subject: '', dirty: false }
  }
  const head = rev.stdout.trim()
  const dirtyRes = spawnSync('git', ['-C', repoDir, 'status', '--porcelain', '--untracked-files=normal'], {
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'ignore'],
  })
  const dirty = dirtyRes.status === 0 && dirtyRes.stdout.trim().length > 0
  const subjRes = spawnSync('git', ['-C', repoDir, 'log', '-1', '--format=%s'], {
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'ignore'],
  })
  const revision = head + (dirty ? '+dirty' : '')
  return {
    revision,
    shortRevision: shortRev(revision),
    subject: subjRes.status === 0 ? subjRes.stdout.trim() : '',
    dirty,
  }
}

export function syncSubmodules(sourceDir, { gitPath = 'git', quiet = false, env = null } = {}) {
  if (!existsSync(join(sourceDir, '.git')) || !existsSync(join(sourceDir, '.gitmodules'))) {
    return false
  }
  const gitEnv = { ...(env || process.env), GIT_TERMINAL_PROMPT: '0' }
  if (!quiet) process.stderr.write('==> 正在同步子模块（git submodule）...\n')
  runChecked(gitPath, ['-C', sourceDir, 'submodule', 'sync', '--recursive'], {
    env: gitEnv,
    label: 'git submodule sync',
  })
  // Try shallow submodule checkout first to keep updates fast; fall back to full update when the
  // pinned submodule commit is not the remote branch tip (or shallow fetch is unsupported).
  const shallow = spawnSync(
    gitPath,
    ['-C', sourceDir, 'submodule', 'update', '--init', '--recursive', '--force', '--depth', '1'],
    { env: gitEnv, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] },
  )
  if (shallow.error || shallow.status !== 0) {
    runChecked(gitPath, ['-C', sourceDir, 'submodule', 'update', '--init', '--recursive', '--force'], {
      env: gitEnv,
      label: 'git submodule update',
    })
  }
  return true
}

export function syncSource({ sourceDir, repoUrl, branch = 'main', fromLocal = null, gitPath = 'git', quiet = false, env = null }) {
  if (fromLocal) {
    const localDir = resolve(fromLocal)
    if (!existsSync(join(localDir, 'host', 'Longe.Host', 'Longe.Host.csproj'))) {
      throw new LongeError('INVALID_SOURCE', `目录不是有效的 Longe 源码仓库：${localDir}`, { exit: 2 })
    }
    const info = readSourceRevision(localDir)
    const detectedOrigin = detectGitOriginUrl(localDir)
    return {
      sourceDir: localDir,
      repoUrl: repoUrl || detectedOrigin || localDir,
      branch,
      ...info,
      fromLocal: true,
    }
  }

  mkdirSync(join(sourceDir, '..'), { recursive: true, mode: 0o700 })
  const gitEnv = { ...(env || process.env), GIT_TERMINAL_PROMPT: '0' }
  if (!existsSync(join(sourceDir, '.git'))) {
    if (existsSync(sourceDir)) rmSync(sourceDir, { recursive: true, force: true })
    if (!quiet) process.stderr.write(`==> 正在从 ${repoUrl} 拉取最新 ${branch} 分支...\n`)
    runChecked(gitPath, ['clone', '--depth', '1', '--branch', branch, '--single-branch', repoUrl, sourceDir], {
      env: gitEnv,
      label: 'git clone',
    })
  } else {
    if (!quiet) process.stderr.write(`==> 正在同步最新 ${branch} 分支（${repoUrl}）...\n`)
    runChecked(gitPath, ['-C', sourceDir, 'remote', 'set-url', 'origin', repoUrl], {
      env: gitEnv,
      label: 'git remote set-url',
    })
    runChecked(gitPath, ['-C', sourceDir, 'fetch', '--depth', '1', 'origin', branch], {
      env: gitEnv,
      label: 'git fetch',
    })
    runChecked(gitPath, ['-C', sourceDir, 'checkout', '-B', branch, 'FETCH_HEAD'], {
      env: gitEnv,
      label: 'git checkout',
    })
    runChecked(gitPath, ['-C', sourceDir, 'reset', '--hard', 'FETCH_HEAD'], {
      env: gitEnv,
      label: 'git reset',
    })
    runChecked(gitPath, ['-C', sourceDir, 'clean', '-fd'], {
      env: gitEnv,
      label: 'git clean',
    })
  }

  syncSubmodules(sourceDir, { gitPath, quiet, env })

  const info = readSourceRevision(sourceDir)
  return {
    sourceDir,
    repoUrl,
    branch,
    ...info,
    fromLocal: false,
  }
}

function readHostAssemblyVersion(sourceDir) {
  try {
    const props = readFileSync(join(sourceDir, 'host', 'Directory.Build.props'), 'utf8')
    const match = props.match(/<Version>([^<]+)<\/Version>/)
    return match ? match[1].trim() : '0.1.0'
  } catch {
    return '0.1.0'
  }
}

function copyCliAssets(sourceDir, cliDest) {
  const longeSrc = join(sourceDir, 'tools', 'longe')
  if (!existsSync(join(longeSrc, 'cli.mjs'))) {
    throw new LongeError('INVALID_SOURCE', `源码目录缺少 tools/longe/cli.mjs：${sourceDir}`, { exit: 2 })
  }
  mkdirSync(join(cliDest, 'tools', 'longe'), { recursive: true, mode: 0o700 })
  cpSync(longeSrc, join(cliDest, 'tools', 'longe'), { recursive: true })
  const errorsSrc = join(sourceDir, 'contracts', 'errors.json')
  if (existsSync(errorsSrc)) {
    mkdirSync(join(cliDest, 'contracts'), { recursive: true, mode: 0o700 })
    cpSync(errorsSrc, join(cliDest, 'contracts', 'errors.json'))
  }
}

export function buildRelease({
  sourceDir,
  installDir,
  revision,
  branch,
  repoUrl,
  tools = resolveToolPaths(),
  prebuiltHostDir = process.env.LONGE_PREBUILT_HOST_DIR || null,
  prebuiltMigrateDir = process.env.LONGE_PREBUILT_MIGRATE_DIR || null,
  quiet = false,
}) {
  if (!tools.dotnet) {
    throw new LongeError('DOTNET_MISSING', '未找到 dotnet（需要 .NET 10 SDK）', { exit: 3 })
  }
  const paths = pathsFor(installDir)
  mkdirSync(paths.releasesDir, { recursive: true, mode: 0o700 })
  const stamp = new Date().toISOString().replace(/[-:.TZ]/g, '').slice(0, 14)
  const slug = `${shortRev(revision).replace(/[^a-zA-Z0-9._-]/g, '_')}-${stamp}-${randomBytes(3).toString('hex')}`
  const staging = join(paths.releasesDir, slug)
  const hostOut = join(staging, 'host')
  const migrateOut = join(staging, 'migrate')
  const cliOut = join(staging, 'cli')
  mkdirSync(staging, { recursive: true, mode: 0o700 })

  const buildEnv = {
    ...process.env,
    PATH: tools.path,
    DOTNET_CLI_TELEMETRY_OPTOUT: '1',
    DOTNET_NOLOGO: '1',
  }

  try {
    if (prebuiltHostDir && prebuiltMigrateDir) {
      cpSync(resolve(prebuiltHostDir), hostOut, { recursive: true })
      cpSync(resolve(prebuiltMigrateDir), migrateOut, { recursive: true })
    } else {
      if (!quiet) process.stderr.write(`==> 正在构建 Longe.Host（${shortRev(revision)}）...\n`)
      runChecked(
        tools.dotnet,
        [
          'publish',
          'host/Longe.Host/Longe.Host.csproj',
          '-c', 'Release',
          '-m:1',
          '--disable-build-servers',
          '--nologo',
          '-o', hostOut,
        ],
        { cwd: sourceDir, env: buildEnv, label: 'dotnet publish Longe.Host' },
      )
      if (!quiet) process.stderr.write('==> 正在构建 Longe.Migrate...\n')
      runChecked(
        tools.dotnet,
        [
          'publish',
          'host/Longe.Migrate/Longe.Migrate.csproj',
          '-c', 'Release',
          '-m:1',
          '--disable-build-servers',
          '--nologo',
          '-o', migrateOut,
        ],
        { cwd: sourceDir, env: buildEnv, label: 'dotnet publish Longe.Migrate' },
      )
    }

    copyCliAssets(sourceDir, cliOut)

    for (const required of [
      join(hostOut, 'Longe.Host.dll'),
      join(hostOut, 'web', 'index.html'),
      join(migrateOut, 'Longe.Migrate.dll'),
      join(cliOut, 'tools', 'longe', 'cli.mjs'),
    ]) {
      if (!existsSync(required)) {
        throw new LongeError('INCOMPLETE_BUILD', `构建产物不完整，缺少：${required}`, { exit: 3 })
      }
    }

    const version = readHostAssemblyVersion(sourceDir)
    const meta = {
      schemaVersion: 1,
      profileFormatVersion: PROFILE_FORMAT_VERSION,
      version,
      revision,
      shortRevision: shortRev(revision),
      branch,
      repoUrl,
      builtAt: new Date().toISOString(),
    }
    writePrivateFileAtomic(join(staging, 'release.json'), JSON.stringify(meta, null, 2) + '\n', 0o600)
    writeFileSync(
      join(staging, 'release.env'),
      [
        `LONGE_REVISION=${shQuote(revision)}`,
        `LONGE_VERSION=${shQuote(version)}`,
        `LONGE_PROFILE_FORMAT_VERSION=${PROFILE_FORMAT_VERSION}`,
      ].join('\n') + '\n',
      { mode: 0o600 },
    )
    return { dir: staging, meta }
  } catch (err) {
    try { rmSync(staging, { recursive: true, force: true }) } catch { /* ignore */ }
    throw err
  }
}

export function switchRelease(installDir, targetDir) {
  const paths = pathsFor(installDir)
  let previousDir = null
  if (existsSync(paths.currentLink)) {
    try {
      previousDir = realpathSync(paths.currentLink)
    } catch {
      previousDir = null
    }
  }
  const resolvedTarget = realpathSync(targetDir)
  const readRev = dir => {
    try {
      return JSON.parse(readFileSync(join(dir, 'release.json'), 'utf8')).revision || null
    } catch {
      return null
    }
  }
  const prevRev = previousDir ? readRev(previousDir) : null
  const nextRev = readRev(resolvedTarget)
  // Only rotate `previous` when moving to a distinct revision (or when no prior revision is recorded),
  // so force-rebuilding the same revision never erases the real rollback target.
  const sameRevisionRebuild = Boolean(prevRev && nextRev && prevRev === nextRev && existsSync(paths.previousLink))
  if (previousDir && previousDir !== resolvedTarget && !sameRevisionRebuild) {
    atomicSymlink(previousDir, paths.previousLink)
  }
  atomicSymlink(resolvedTarget, paths.currentLink)
  return { current: resolvedTarget, previous: previousDir }
}

export function rollbackRelease(installDir) {
  const paths = pathsFor(installDir)
  if (!existsSync(paths.previousLink)) {
    throw new LongeError('NO_PREVIOUS_RELEASE', '没有可回滚的上一版本。', { exit: 1 })
  }
  const prevTarget = realpathSync(paths.previousLink)
  const currTarget = existsSync(paths.currentLink) ? realpathSync(paths.currentLink) : null
  atomicSymlink(prevTarget, paths.currentLink)
  if (currTarget && currTarget !== prevTarget) {
    atomicSymlink(currTarget, paths.previousLink)
  }
  return { restored: prevTarget, displaced: currTarget }
}

export function pruneOldReleases(installDir, keepExtra = 0) {
  const paths = pathsFor(installDir)
  if (!existsSync(paths.releasesDir)) return []
  const keep = new Set()
  for (const link of [paths.currentLink, paths.previousLink]) {
    if (existsSync(link)) {
      try { keep.add(realpathSync(link)) } catch { /* ignore */ }
    }
  }
  const entries = readdirSync(paths.releasesDir)
    .map(name => join(paths.releasesDir, name))
    .sort()
    .reverse()

  const removed = []
  let extraKept = 0
  for (const entry of entries) {
    let real
    try { real = realpathSync(entry) } catch { continue }
    if (keep.has(real)) continue
    if (extraKept < keepExtra) {
      extraKept++
      continue
    }
    try {
      rmSync(entry, { recursive: true, force: true })
      removed.push(entry)
    } catch { /* ignore */ }
  }
  return removed
}
