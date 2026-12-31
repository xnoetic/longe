import { cpSync, existsSync, lstatSync, mkdirSync, readdirSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs'
import { basename, join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import {
  assertSafeProfilePath,
  LongeError,
  PROFILE_FORMAT_VERSION,
  PROFILE_MARKER,
  PROFILE_MARKER_CONTENT,
  resolveBackupBase,
  shortRev,
} from './config.mjs'
import { endpointFile, getHostStatus } from './host-client.mjs'

const CORE_JSON_FILES = [
  'shell-preferences-v1.json',
  'rail-v1.json',
  'rail-groups-v1.json',
  'developer-mode.json',
]

function formatTimestamp(date = new Date()) {
  const pad = n => String(n).padStart(2, '0')
  return `${date.getFullYear()}${pad(date.getMonth() + 1)}${pad(date.getDate())}-${pad(date.getHours())}${pad(date.getMinutes())}${pad(date.getSeconds())}`
}

function isPrivateOwned(stat) {
  if (typeof process.getuid === 'function' && stat.uid !== process.getuid()) return false
  return (stat.mode & 0o077) === 0
}

/**
 * Pre-start static inspection of an existing Longe profile directory.
 * Never modifies any file.
 */
export function inspectProfilePreStart(profileHome, { targetFormatVersion = PROFILE_FORMAT_VERSION } = {}) {
  if (!existsSync(profileHome)) {
    return { exists: false, compatible: true, issues: [] }
  }

  const issues = []
  const dirStat = lstatSync(profileHome)
  if (dirStat.isSymbolicLink() || !dirStat.isDirectory()) {
    issues.push({
      code: 'PROFILE_NOT_DIRECTORY',
      severity: 'blocking',
      summary: '档案路径不是普通目录（或为符号链接），Host 会拒绝加载。',
    })
    return { exists: true, compatible: false, issues }
  }
  if (!isPrivateOwned(dirStat)) {
    issues.push({
      code: 'PROFILE_PERMISSIONS',
      severity: 'blocking',
      summary: '档案目录权限不满足 0700 私有要求，Host 将进入只读或拒绝启动。',
    })
  }

  if (existsSync(join(profileHome, '.longe-profile.json'))) {
    issues.push({
      code: 'PRODUCTION_MARKER_CONFLICT',
      severity: 'blocking',
      summary: '目录内存在正式桌面版标记 .longe-profile.json，与本地开发档案格式互斥。',
    })
  }

  let detectedProfileVersion = null
  const markerPath = join(profileHome, PROFILE_MARKER)
  if (!existsSync(markerPath)) {
    // Check if there's another newer/older marker file
    let altMarkers = []
    try {
      altMarkers = readdirSync(profileHome).filter(f => /^\.longe-dev-v\d+$/.test(f))
    } catch { /* ignore */ }
    issues.push({
      code: 'PROFILE_MARKER_MISSING',
      severity: 'blocking',
      summary: altMarkers.length > 0
        ? `档案版本标记不兼容（发现 ${altMarkers.join(', ')}，当前版本要求 ${PROFILE_MARKER}）。`
        : `缺少档案标记文件 ${PROFILE_MARKER}，目录格式与当前版本不兼容。`,
    })
  } else {
    const mStat = lstatSync(markerPath)
    if (mStat.isSymbolicLink() || !mStat.isFile() || !isPrivateOwned(mStat) || mStat.size > 2048) {
      issues.push({
        code: 'PROFILE_MARKER_INVALID',
        severity: 'blocking',
        summary: `档案标记 ${PROFILE_MARKER} 权限或类型无效。`,
      })
    } else {
      const content = readFileSync(markerPath, 'utf8')
      if (content !== PROFILE_MARKER_CONTENT) {
        issues.push({
          code: 'PROFILE_MARKER_MISMATCH',
          severity: 'blocking',
          summary: `档案标记内容不兼容（期望 longe-dev-v1，实际为 ${JSON.stringify(content.trim().slice(0, 40))}）。`,
        })
      } else {
        detectedProfileVersion = 1
      }
    }
  }

  if (detectedProfileVersion !== null && targetFormatVersion !== detectedProfileVersion) {
    issues.push({
      code: 'PROFILE_FORMAT_VERSION_MISMATCH',
      severity: 'blocking',
      summary: `当前版本要求档案格式 v${targetFormatVersion}，现有档案为 v${detectedProfileVersion}。`,
    })
  }

  const keyPath = join(profileHome, 'owner.key')
  if (!existsSync(keyPath)) {
    issues.push({
      code: 'OWNER_KEY_MISSING',
      severity: 'blocking',
      summary: '缺少本地凭据文件 owner.key，无法连接本地 Host。',
    })
  } else {
    const kStat = lstatSync(keyPath)
    if (kStat.isSymbolicLink() || !kStat.isFile() || !isPrivateOwned(kStat) || kStat.size > 256) {
      issues.push({
        code: 'OWNER_KEY_INVALID',
        severity: 'blocking',
        summary: 'owner.key 权限或类型无效。',
      })
    } else {
      const token = readFileSync(keyPath, 'utf8').trim()
      if (!/^[a-f0-9]{64}$/.test(token)) {
        issues.push({
          code: 'OWNER_KEY_CORRUPT',
          severity: 'blocking',
          summary: 'owner.key 内容损坏，不符合 64 位十六进制格式。',
        })
      }
    }
  }

  for (const name of CORE_JSON_FILES) {
    const file = join(profileHome, name)
    if (!existsSync(file)) continue
    try {
      const stat = lstatSync(file)
      if (stat.isSymbolicLink() || !stat.isFile()) {
        issues.push({
          code: 'CORE_CONFIG_INVALID',
          severity: 'warning',
          summary: `配置文件 ${name} 不是普通文件。`,
        })
        continue
      }
      JSON.parse(readFileSync(file, 'utf8'))
    } catch {
      issues.push({
        code: 'CORE_CONFIG_CORRUPT',
        severity: 'warning',
        summary: `配置文件 ${name} JSON 损坏，新版可能无法读取。`,
      })
    }
  }

  const appsDir = join(profileHome, 'applications')
  if (existsSync(appsDir)) {
    const aStat = lstatSync(appsDir)
    if (aStat.isSymbolicLink() || !aStat.isDirectory() || !isPrivateOwned(aStat)) {
      issues.push({
        code: 'APPS_DIR_INVALID',
        severity: 'blocking',
        summary: 'applications 目录权限或类型无效，Host 将进入只读模式。',
      })
    }
  }

  return {
    exists: true,
    compatible: issues.length === 0,
    issues,
  }
}

/**
 * Post-start live compatibility inspection against a running Longe Host.
 * Compares against optional pre-update state snapshot to identify regressions clearly.
 */
export async function inspectLiveCompatibility(session, { oldState = null } = {}) {
  const issues = []
  let state = null
  try {
    state = await session.api('/api/state')
  } catch (err) {
    issues.push({
      code: 'STATE_UNAVAILABLE',
      severity: 'blocking',
      summary: `无法读取 Host 状态（/api/state 返回 ${err.code || err.message}）。`,
      newlyIntroduced: true,
    })
    return { compatible: false, state: null, issues }
  }

  if (state.view === 'diagnostics' || state.diagnostic === 'READ_ONLY') {
    issues.push({
      code: 'PROFILE_READ_ONLY',
      severity: 'blocking',
      summary: '新版 Host 进入了只读诊断模式（READ_ONLY），现有档案与当前版本不兼容或已损坏。',
      newlyIntroduced: oldState ? (oldState.view !== 'diagnostics' && oldState.diagnostic !== 'READ_ONLY') : true,
    })
  } else if (state.diagnostic === 'PARTIAL') {
    issues.push({
      code: 'PROFILE_PARTIAL',
      severity: 'warning',
      summary: '检测到 PARTIAL 状态：部分旧应用记录、安装槽位或随附应用身份无法被当前版本加载。',
      newlyIntroduced: oldState ? oldState.diagnostic !== 'PARTIAL' : true,
    })
  }

  const oldAppsByKey = new Map((oldState?.applications || []).map(a => [a.key, a]))
  for (const app of state.applications || []) {
    const prev = oldAppsByKey.get(app.key)
    const inst = app.installation || {}
    if (inst.state === 'repair') {
      const reason = inst.diagnostic || '需要重新确认或恢复'
      issues.push({
        code: 'APP_NEEDS_REPAIR',
        severity: 'warning',
        appKey: app.key,
        appId: app.id,
        appName: app.name,
        summary: `应用「${app.name}」（${app.id}）进入需修复状态（原因：${reason}）。`,
        newlyIntroduced: prev ? prev.installation?.state !== 'repair' : true,
      })
    } else if (inst.diagnostic === 'READ_ONLY') {
      issues.push({
        code: 'APP_READ_ONLY',
        severity: 'warning',
        appKey: app.key,
        appId: app.id,
        appName: app.name,
        summary: `应用「${app.name}」（${app.id}）的安装记录处于只读损坏状态（READ_ONLY）。`,
        newlyIntroduced: prev ? prev.installation?.diagnostic !== 'READ_ONLY' : true,
      })
    }
    if (app.problem) {
      issues.push({
        code: 'APP_MOUNT_PROBLEM',
        severity: 'warning',
        appKey: app.key,
        appId: app.id,
        appName: app.name,
        summary: `应用「${app.name}」（${app.id}）启动挂载失败（${app.problem}）。`,
        newlyIntroduced: prev ? prev.problem !== app.problem : true,
      })
    }
  }

  for (const [endpoint, label] of [
    ['/api/preferences', '界面偏好设置'],
    ['/api/rail', '侧栏设置'],
    ['/api/rail/groups', '会话组配置'],
  ]) {
    try {
      await session.api(endpoint)
    } catch (err) {
      issues.push({
        code: 'SETTINGS_INCOMPATIBLE',
        severity: 'warning',
        summary: `${label}（${endpoint}）与当前版本不兼容或无法解析（${err.code || err.message}）。`,
        newlyIntroduced: true,
      })
    }
  }

  return {
    compatible: issues.length === 0,
    state,
    issues,
  }
}

export async function backupProfile(profileHome, {
  backupBase = resolveBackupBase(profileHome),
  oldRevision = null,
  mode = 'move',
  forbidPaths = [],
  migrateDll = null,
  dotnetPath = null,
  hostEnv = null,
  now = new Date(),
} = {}) {
  assertSafeProfilePath(profileHome, { forbidPaths })
  if (!existsSync(profileHome)) {
    return { backedUp: false, backupPath: null, reason: '档案目录不存在，无需备份。' }
  }
  if (mode === 'move') {
    const live = await getHostStatus(profileHome)
    if (live) {
      throw new LongeError('HOST_RUNNING', '备份迁移档案前必须先停止正在运行的 Longe Host。', { exit: 1 })
    }
  }

  mkdirSync(backupBase, { recursive: true, mode: 0o700 })
  const tag = shortRev(oldRevision || 'unknown').replace(/[^a-zA-Z0-9._+-]/g, '_')
  const baseName = `${basename(profileHome)}-backup-${formatTimestamp(now)}-${tag}`
  let backupPath = join(backupBase, baseName)
  if (existsSync(backupPath)) {
    backupPath = `${backupPath}-${randomUUID().slice(0, 8)}`
  }

  if (mode === 'move') {
    // When Longe.Migrate is available and marker is valid, archive through Longe.Migrate first
    // so host.lock lease is acquired cleanly, then move into the structured backups/ folder.
    let movedViaMigrate = false
    const pre = inspectProfilePreStart(profileHome)
    if (pre.compatible && migrateDll && dotnetPath && existsSync(migrateDll)) {
      const uuid = randomUUID()
      const res = spawnSync(dotnetPath, [migrateDll, 'archive', uuid], {
        env: hostEnv || process.env,
        encoding: 'utf8',
        stdio: ['ignore', 'pipe', 'pipe'],
      })
      const archivedAdjacent = `${profileHome}.archive-${uuid}`
      if (res.status === 0 && existsSync(archivedAdjacent)) {
        renameSync(archivedAdjacent, backupPath)
        movedViaMigrate = true
      }
    }
    if (!movedViaMigrate) {
      renameSync(profileHome, backupPath)
    }
  } else {
    cpSync(profileHome, backupPath, {
      recursive: true,
      verbatimSymlinks: true,
      filter: src => {
        const name = basename(src)
        return name !== 'host.lock' && name !== 'endpoint.json'
      },
    })
  }

  // Write sidecar metadata next to backup (never mutating files inside the backed-up profile itself).
  try {
    writeFileSync(
      `${backupPath}.meta.json`,
      JSON.stringify({
        createdAt: now.toISOString(),
        sourceProfile: profileHome,
        previousRevision: oldRevision || null,
        mode,
      }, null, 2) + '\n',
      { mode: 0o600 },
    )
  } catch { /* metadata is advisory */ }

  return { backedUp: true, backupPath }
}

export async function cleanProfile(profileHome, { forbidPaths = [] } = {}) {
  assertSafeProfilePath(profileHome, { forbidPaths })
  if (!existsSync(profileHome)) {
    return { cleaned: false, reason: '档案目录不存在。' }
  }
  const live = await getHostStatus(profileHome)
  if (live) {
    throw new LongeError('HOST_RUNNING', '清理档案前必须先停止正在运行的 Longe Host。', { exit: 1 })
  }
  rmSync(profileHome, { recursive: true, force: true })
  return { cleaned: true }
}

export function initializeFreshProfile(profileHome, { migrateDll, dotnetPath, hostEnv, forbidPaths = [] }) {
  assertSafeProfilePath(profileHome, { forbidPaths })
  if (existsSync(profileHome)) {
    return { initialized: false, alreadyExists: true }
  }
  if (!dotnetPath || !migrateDll || !existsSync(migrateDll)) {
    throw new LongeError('MIGRATE_MISSING', '未找到 Longe.Migrate，无法初始化新档案。', { exit: 3 })
  }
  mkdirSync(join(profileHome, '..'), { recursive: true, mode: 0o700 })
  const res = spawnSync(dotnetPath, [migrateDll, 'init'], {
    env: hostEnv,
    encoding: 'utf8',
    stdio: ['ignore', 'pipe', 'pipe'],
  })
  if (res.error || res.status !== 0) {
    throw new LongeError('INIT_FAILED', `初始化新档案失败：${(res.stderr || res.error?.message || '').trim()}`, { exit: 3 })
  }
  return { initialized: true, alreadyExists: false }
}

export function listBackups(profileHome, backupBase = resolveBackupBase(profileHome)) {
  if (!existsSync(backupBase)) return []
  const prefix = `${basename(profileHome)}-backup-`
  return readdirSync(backupBase)
    .filter(name => name.startsWith(prefix) && !name.endsWith('.meta.json'))
    .sort()
    .reverse()
    .map(name => {
      const fullPath = join(backupBase, name)
      let meta = null
      try {
        const metaPath = `${fullPath}.meta.json`
        if (existsSync(metaPath)) meta = JSON.parse(readFileSync(metaPath, 'utf8'))
      } catch { /* ignore */ }
      return { name, path: fullPath, meta }
    })
}
