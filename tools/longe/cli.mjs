#!/usr/bin/env node
import { existsSync, readFileSync, realpathSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { spawnSync } from 'node:child_process'
import { createInterface } from 'node:readline/promises'
import {
  buildHostEnv,
  DEFAULT_BRANCH,
  DEFAULT_PORT,
  DEFAULT_REPO_URL,
  detectDefaultServiceMode,
  loadConfig,
  LongeError,
  parsePort,
  pathsFor,
  PROFILE_FORMAT_VERSION,
  readCurrentRelease,
  readPreviousRelease,
  resolveInstallDir,
  resolveToolPaths,
  saveConfig,
  shortRev,
} from './config.mjs'
import {
  connectHost,
  getHostStatus,
  openWebUi,
  probePortOccupied,
} from './host-client.mjs'
import {
  backupProfile,
  cleanProfile,
  initializeFreshProfile,
  inspectLiveCompatibility,
  inspectProfilePreStart,
  listBackups,
} from './compat.mjs'
import {
  installLaunchersAndUnit,
  queryServiceManagerStatus,
  startService,
  stopService,
  uninstallService,
} from './service.mjs'
import {
  buildRelease,
  pruneOldReleases,
  rollbackRelease,
  switchRelease,
  syncSource,
  syncSubmodules,
} from './builder.mjs'
import {
  confirmInFlightBeforeUpdate,
  runConnectCommand,
  runDaemonCommand,
  runHostManageCommand,
  runHostsCommand,
  runModelCommand,
  runProjectCommand,
} from './daemon-cli.mjs'

export const EXIT_INCOMPATIBLE_UNRESOLVED = 10

function printHelp(out = process.stdout) {
  out.write(`Longe 本地常驻服务与 CLI

用法：
  longe                          打开 Web UI（服务已运行时直接打开，绝不重启）
  longe open [--apps]            打开 Web UI（--apps 直达「应用管理」页）
  longe update [选项]            拉取主干最新代码、重新构建、重启常驻服务并打开 Web UI
  longe install [选项]           安装或重装 CLI 与常驻服务（完整保留已有资产与数据）
  longe status [--json]          查看常驻服务状态、固定端口、版本与档案健康度
  longe start | stop | restart   手动启动、停止或重启常驻服务
  longe backup [--to <目录>]     将当前档案完整备份到独立目录
  longe backups                  列出已有档案备份
  longe logs [-n <行数>]         查看常驻服务最近日志
  longe daemon <子命令>          管理个人远程守护（init|enable|disable|status|pair|confirm|devices|set-device|revoke|disconnect-all|commands|stop-command）
  longe project <子命令>         管理已授权项目目录（add|list|remove）
  longe model <子命令>           管理模型提供方密钥（providers|set-key|clear-key，禁命令行明文密钥）
  longe connect [名称或配对链接] 配对或直连已保存的远程 Longe 主机
  longe hosts [--json]           查看已配对的远程主机与状态
  longe host <子命令>            管理远程主机（remove|set-address）
  longe uninstall [--remove-runtime]  卸载常驻服务与 CLI（绝不删除你的档案数据）

常用选项：
  --apps                         打开「应用管理」页
  --no-open                      安装或更新后不自动打开浏览器
  --force                        即使已是最新提交也强制重新构建并重启
  --port <端口>                  指定固定回环端口（默认 ${DEFAULT_PORT}）
  --repo <地址>                  指定更新仓库地址（默认 ${DEFAULT_REPO_URL}）
  --branch <分支>                指定跟踪分支（默认 ${DEFAULT_BRANCH}）
  --from <本地仓库目录>          从指定本地仓库安装或更新
  --on-incompatible <策略>       不兼容处理：prompt | backup | clean | rollback | keep
`)
}

export function parseCliArgs(argv) {
  const valueFlags = new Set([
    'from', 'repo', 'branch', 'port', 'bin-dir', 'to', 'on-incompatible', 'lines', 'n', '_source-ready',
    'master-key', 'listen', 'advertise', 'public-url', 'tls-cert', 'tls-key', 'host-name',
    'role', 'max-mode', 'workspace', 'key', 'address', 'hfp', 'code', 'tls-mode', 'device-name',
  ])
  const boolFlags = new Set([
    'apps', 'no-open', 'no-start', 'no-service', 'force', 'json', 'remove-runtime', 'help', 'version',
    'systemd-credential', 'behind-tls-proxy', 'browser-untrusted', 'browser', 'require-confirm',
    'compromised', 'reject', 'stdin',
  ])
  let command = null
  const opts = {}
  const rest = []
  for (let i = 0; i < argv.length; i++) {
    const tok = argv[i]
    if (tok === '-h') { opts.help = true; continue }
    if (tok === '-v') { opts.version = true; continue }
    if (tok === '-n') {
      const val = argv[++i]
      if (val === undefined) throw new LongeError('USAGE', '缺少 -n 参数值', { exit: 2 })
      opts.lines = val
      continue
    }
    if (tok.startsWith('--')) {
      const eq = tok.indexOf('=')
      const key = eq === -1 ? tok.slice(2) : tok.slice(2, eq)
      if (boolFlags.has(key)) {
        if (eq !== -1) throw new LongeError('USAGE', `开关 --${key} 不接受参数值`, { exit: 2 })
        opts[key] = true
        continue
      }
      if (valueFlags.has(key)) {
        const val = eq === -1 ? argv[++i] : tok.slice(eq + 1)
        if (val === undefined || val === '') throw new LongeError('USAGE', `选项 --${key} 缺少参数值`, { exit: 2 })
        opts[key] = val
        continue
      }
      throw new LongeError('USAGE', `未知选项：${tok}`, { exit: 2 })
    }
    if (!command) {
      command = tok
    } else {
      rest.push(tok)
    }
  }
  return { command: command || 'open', opts, rest }
}

/**
 * Interactive (or policy-driven) incompatibility resolver.
 * Never mutates or deletes data unless the user explicitly selects backup or clean.
 */
export async function resolveIncompatibility({
  issues,
  profileHome,
  hasPrevious = false,
  policy = 'prompt',
  isTTY = Boolean(process.stdin.isTTY && process.stdout.isTTY),
  ask = null,
  write = text => process.stderr.write(text),
}) {
  const allowed = new Set(['prompt', 'backup', 'clean', 'rollback', 'keep'])
  if (!allowed.has(policy)) {
    throw new LongeError('USAGE', `不支持的 --on-incompatible 策略：${policy}`, { exit: 2 })
  }

  write('\n[注意] 检测到当前档案与新版本存在不兼容或异常：\n')
  for (const [idx, item] of issues.entries()) {
    const tag = item.newlyIntroduced === false ? '（更新前已存在）' : ''
    write(`  ${idx + 1}. [${item.code}] ${item.summary}${tag}\n`)
  }
  write(`  档案位置：${profileHome}\n`)
  write('  你的原有数据与资产目前完好无损，尚未做任何修改。\n')

  if (policy !== 'prompt') {
    if (policy === 'rollback' && !hasPrevious) {
      throw new LongeError('NO_PREVIOUS_RELEASE', '指定了 rollback，但没有可回滚的上一版本。', { exit: 1 })
    }
    return { action: policy }
  }

  if (!isTTY && !ask) {
    write('\n当前为非交互终端，未修改老数据。你可以重新运行并显式指定处理方式：\n')
    write('  • 备份老数据并全新启动：longe update --on-incompatible=backup\n')
    write('  • 清理老数据并全新启动：longe update --on-incompatible=clean\n')
    if (hasPrevious) {
      write('  • 保留老数据并回滚旧版：longe update --on-incompatible=rollback\n')
    }
    write('  • 保留现状以便手动导出：longe update --on-incompatible=keep\n')
    return { action: 'unresolved' }
  }

  let rl = null
  const promptFn = ask || (async question => {
    if (!rl) rl = createInterface({ input: process.stdin, output: process.stderr })
    return rl.question(question)
  })

  try {
    write('\n请选择处理方式：\n')
    write('  [1] 备份老数据并初始化全新档案（推荐，老数据完整保留在 backups 目录）\n')
    write('  [2] 清理老数据并初始化全新档案（删除当前档案目录，不可恢复）\n')
    if (hasPrevious) {
      write('  [3] 保留老数据并回滚到更新前的版本\n')
      write('  [4] 暂不处理，保留新版本与老数据（可在 Web UI 中手动导出或修复）\n')
    } else {
      write('  [3] 暂不处理，保留新版本与老数据（可在 Web UI 中手动导出或修复）\n')
    }

    while (true) {
      const choice = (await promptFn('请输入选项编号 [默认 1]：')).trim() || '1'
      if (choice === '1') return { action: 'backup' }
      if (choice === '2') {
        const confirm = (await promptFn(`确认永久清理老数据目录（${profileHome}）？请输入 yes 确认：`)).trim().toLowerCase()
        if (confirm === 'yes') return { action: 'clean' }
        write('已取消清理，请重新选择。\n')
        continue
      }
      if (hasPrevious && choice === '3') return { action: 'rollback' }
      if ((hasPrevious && choice === '4') || (!hasPrevious && choice === '3')) return { action: 'keep' }
      write('无效选项，请输入列表中的数字。\n')
    }
  } finally {
    rl?.close()
  }
}

async function applyIncompatibilityChoice({
  action,
  cfg,
  installDir,
  oldRevision,
  targetRevision,
  tools,
  apps = false,
  noOpen = false,
}) {
  const paths = pathsFor(installDir, cfg.binDir)
  const current = readCurrentRelease(installDir)
  const migrateDll = current ? join(current.dir, 'migrate', 'Longe.Migrate.dll') : null

  if (action === 'unresolved') {
    process.exitCode = EXIT_INCOMPATIBLE_UNRESOLVED
    return { resolved: false, action }
  }

  if (action === 'keep') {
    const live = await getHostStatus(cfg.profileHome)
    if (live && !noOpen) {
      await openWebUi(cfg.profileHome, { apps })
      process.stdout.write(`已保留原有数据与当前版本（${live.origin}），已打开 Web UI 供你查看或导出。\n`)
    } else {
      process.stdout.write('已保留原有数据，未做修改。\n')
    }
    return { resolved: true, action }
  }

  if (action === 'rollback') {
    await stopService(cfg, installDir, { reason: 'update' })
    rollbackRelease(installDir)
    installLaunchersAndUnit(cfg, installDir, tools)
    const live = await startService(cfg, installDir, { launchReason: 'update-restart' })
    process.stdout.write(`已回滚至上一版本（${shortRev(live.revision)}），原有数据完好保留（${live.origin}）。\n`)
    if (!noOpen) {
      await openWebUi(cfg.profileHome, { apps })
    }
    return { resolved: true, action, live }
  }

  if (action === 'backup' || action === 'clean') {
    await stopService(cfg, installDir, { reason: 'update' })
    let backupPath = null
    if (action === 'backup') {
      const hostEnv = buildHostEnv({
        profileHome: cfg.profileHome,
        port: cfg.port,
        revision: oldRevision || targetRevision,
        nodePath: tools.node,
        pathEnv: tools.path,
      })
      const result = await backupProfile(cfg.profileHome, {
        oldRevision,
        mode: 'move',
        forbidPaths: [paths.root],
        migrateDll,
        dotnetPath: tools.dotnet,
        hostEnv,
      })
      backupPath = result.backupPath
      if (backupPath) {
        process.stdout.write(`已将老数据完整备份至：${backupPath}\n`)
      }
    } else {
      await cleanProfile(cfg.profileHome, { forbidPaths: [paths.root] })
      process.stdout.write(`已清理不兼容的老数据目录：${cfg.profileHome}\n`)
    }

    const hostEnv = buildHostEnv({
      profileHome: cfg.profileHome,
      port: cfg.port,
      revision: targetRevision,
      nodePath: tools.node,
      pathEnv: tools.path,
    })
    initializeFreshProfile(cfg.profileHome, {
      migrateDll,
      dotnetPath: tools.dotnet,
      hostEnv,
      forbidPaths: [paths.root],
    })
    const live = await startService(cfg, installDir, {
      expectedRevision: targetRevision,
      launchReason: 'update-restart',
    })
    process.stdout.write(`已初始化全新档案并启动最新版 Longe（${shortRev(live.revision)}，${live.origin}）。\n`)
    if (!noOpen) {
      await openWebUi(cfg.profileHome, { apps })
      process.stdout.write('已打开 Web UI。\n')
    }
    return { resolved: true, action, backupPath, live }
  }

  throw new LongeError('USAGE', `未知处理动作：${action}`, { exit: 2 })
}

async function cmdOpen(opts) {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  const apps = Boolean(opts.apps)

  let live = await getHostStatus(cfg.profileHome)
  if (live) {
    // Already running: open Web UI directly without restarting the resident service!
    await openWebUi(cfg.profileHome, { apps })
    process.stdout.write(`Longe 常驻服务运行中（${live.origin}，版本 ${shortRev(live.revision)}），已打开 Web UI（未重启服务）。\n`)
    return
  }

  if (opts['no-start']) {
    throw new LongeError('OFFLINE', 'Longe 常驻服务当前未运行（已指定 --no-start）。', { exit: 3 })
  }

  const release = readCurrentRelease(installDir)
  if (!release) {
    throw new LongeError('NOT_INSTALLED', '尚未安装 Longe CLI 与常驻服务，请在仓库内运行：bash tools/longe/install.sh', { exit: 1 })
  }

  const pre = inspectProfilePreStart(cfg.profileHome, {
    targetFormatVersion: release.meta?.profileFormatVersion ?? PROFILE_FORMAT_VERSION,
  })
  if (!pre.compatible) {
    throw new LongeError(
      'PROFILE_INCOMPATIBLE',
      `检测到当前档案存在兼容性问题（${pre.issues.map(i => i.code).join(', ')}），请运行 longe update 处理备份或清理。`,
      { exit: EXIT_INCOMPATIBLE_UNRESOLVED },
    )
  }

  process.stderr.write('==> Longe 常驻服务未运行，正在启动...\n')
  live = await startService(cfg, installDir, { launchReason: 'user-open' })
  await openWebUi(cfg.profileHome, { apps })
  process.stdout.write(`已启动 Longe 常驻服务（${live.origin}，版本 ${shortRev(live.revision)}），已打开 Web UI。\n`)
}

async function cmdInstall(opts) {
  const installDir = resolveInstallDir()
  const existing = loadConfig(installDir)
  const tools = resolveToolPaths()
  if (!tools.dotnet) throw new LongeError('DOTNET_MISSING', '未找到 dotnet（需要 .NET 10 SDK）', { exit: 3 })
  if (!tools.git && !opts.from) throw new LongeError('GIT_MISSING', '未找到 git', { exit: 3 })

  const port = opts.port !== undefined ? parsePort(opts.port, { allowZero: true }) : existing.port
  const branch = opts.branch || existing.branch || DEFAULT_BRANCH
  const binDir = opts['bin-dir'] ? resolve(opts['bin-dir']) : existing.binDir
  const serviceMode = opts['no-service'] ? 'direct' : (process.env.LONGE_SERVICE_MODE || detectDefaultServiceMode())

  const paths = pathsFor(installDir, binDir)
  const synced = syncSource({
    sourceDir: paths.sourceDir,
    repoUrl: opts.repo || (opts.from ? null : existing.repoUrl),
    branch,
    fromLocal: opts.from || null,
    gitPath: tools.git || 'git',
  })

  const cfg = {
    ...existing,
    version: 1,
    repoUrl: synced.repoUrl || existing.repoUrl || DEFAULT_REPO_URL,
    branch,
    port,
    binDir,
    serviceMode,
    installedAt: existing.installedAt || new Date().toISOString(),
    updatedAt: new Date().toISOString(),
  }

  const oldLive = await getHostStatus(cfg.profileHome)
  let oldState = null
  if (oldLive) {
    await confirmInFlightBeforeUpdate({ profileHome: cfg.profileHome, force: Boolean(opts.force) })
    try {
      const session = await connectHost(cfg.profileHome)
      oldState = await session.api('/api/state')
    } catch { /* ignore */ }
  }

  // Build into isolated staging dir first so any failure never disrupts an existing service or data.
  const built = buildRelease({
    sourceDir: synced.sourceDir,
    installDir,
    revision: synced.revision,
    branch,
    repoUrl: cfg.repoUrl,
    tools,
  })

  // Pre-start compatibility check before restarting.
  const pre = inspectProfilePreStart(cfg.profileHome, {
    targetFormatVersion: built.meta.profileFormatVersion,
  })

  await stopService(cfg, installDir, { reason: 'update' })
  switchRelease(installDir, built.dir)
  saveConfig(installDir, cfg)
  const { unitFile } = installLaunchersAndUnit(cfg, installDir, tools)

  const policy = opts['on-incompatible'] || 'prompt'
  const hasPrevious = Boolean(readPreviousRelease(installDir))

  if (!pre.compatible) {
    const decision = await resolveIncompatibility({
      issues: pre.issues,
      profileHome: cfg.profileHome,
      hasPrevious,
      policy,
    })
    await applyIncompatibilityChoice({
      action: decision.action,
      cfg,
      installDir,
      oldRevision: oldLive?.revision || null,
      targetRevision: synced.revision,
      tools,
      apps: Boolean(opts.apps),
      noOpen: Boolean(opts['no-open']),
    })
    return
  }

  let live
  try {
    live = await startService(cfg, installDir, {
      expectedRevision: synced.revision,
      previousInstance: oldLive?.instance || null,
      launchReason: oldLive ? 'update-restart' : 'user-open',
    })
  } catch (err) {
    if (err.code === 'PORT_IN_USE') throw err
    const decision = await resolveIncompatibility({
      issues: [{
        code: 'HOST_STARTUP_FAILED',
        severity: 'blocking',
        summary: `新版本无法加载现有档案启动（${err.message}${err.details?.stderr ? `：${err.details.stderr.split('\n')[0]}` : ''}）。`,
        newlyIntroduced: true,
      }],
      profileHome: cfg.profileHome,
      hasPrevious,
      policy,
    })
    await applyIncompatibilityChoice({
      action: decision.action,
      cfg,
      installDir,
      oldRevision: oldLive?.revision || null,
      targetRevision: synced.revision,
      tools,
      apps: Boolean(opts.apps),
      noOpen: Boolean(opts['no-open']),
    })
    return
  }

  const session = await connectHost(cfg.profileHome)
  const compat = await inspectLiveCompatibility(session, { oldState })
  if (!compat.compatible) {
    const decision = await resolveIncompatibility({
      issues: compat.issues,
      profileHome: cfg.profileHome,
      hasPrevious,
      policy,
    })
    await applyIncompatibilityChoice({
      action: decision.action,
      cfg,
      installDir,
      oldRevision: oldLive?.revision || null,
      targetRevision: synced.revision,
      tools,
      apps: Boolean(opts.apps),
      noOpen: Boolean(opts['no-open']),
    })
    return
  }

  pruneOldReleases(installDir)
  process.stdout.write(`Longe 安装完成并已作为常驻服务启动：\n`)
  process.stdout.write(`  命令入口：${paths.userBinLink}\n`)
  process.stdout.write(`  常驻模式：${cfg.serviceMode}${unitFile ? `（${unitFile}）` : ''}\n`)
  process.stdout.write(`  固定地址：${live.origin}\n`)
  process.stdout.write(`  当前版本：${shortRev(live.revision)}\n`)
  process.stdout.write(`  数据档案：${cfg.profileHome}（已完整保留原有资产与数据）\n`)

  if (!opts['no-open']) {
    await openWebUi(cfg.profileHome, { apps: Boolean(opts.apps) })
    process.stdout.write('已打开 Web UI。\n')
  }
}

async function cmdUpdate(opts) {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  const tools = resolveToolPaths()
  if (!tools.dotnet) throw new LongeError('DOTNET_MISSING', '未找到 dotnet（需要 .NET 10 SDK）', { exit: 3 })
  if (!tools.git && !opts.from && !opts['_source-ready']) throw new LongeError('GIT_MISSING', '未找到 git', { exit: 3 })

  const branch = opts.branch || cfg.branch || DEFAULT_BRANCH
  const repoUrl = opts.repo || cfg.repoUrl || DEFAULT_REPO_URL
  const paths = pathsFor(installDir, cfg.binDir)

  // Step 1: Sync latest source from origin/main (or --from local repo) unless phase-2 re-exec already synced it.
  let synced
  if (opts['_source-ready']) {
    // When handed off from an older `longe update` that did not initialize git submodules
    // in the managed `~/.local/share/longe-cli/source` checkout, ensure submodules are synced
    // before reading the revision or building (never mutating a user's `--from` local repo).
    if (!opts.from) {
      syncSubmodules(opts['_source-ready'], { gitPath: tools.git || 'git' })
    }
    synced = syncSource({
      sourceDir: paths.sourceDir,
      repoUrl,
      branch,
      fromLocal: opts['_source-ready'],
      gitPath: tools.git || 'git',
      quiet: true,
    })
    synced.repoUrl = repoUrl
    synced.fromLocal = Boolean(opts.from)
  } else {
    synced = syncSource({
      sourceDir: paths.sourceDir,
      repoUrl,
      branch,
      fromLocal: opts.from || null,
      gitPath: tools.git || 'git',
    })
    // Self-update handoff: if the newly fetched main branch has its own tools/longe/cli.mjs,
    // re-exec into it so updated build / compatibility rules apply immediately on this run.
    const nextCli = join(synced.sourceDir, 'tools', 'longe', 'cli.mjs')
    if (process.env.LONGE_UPDATE_REEXEC !== '1' && existsSync(nextCli)) {
      const forwarded = ['update', '--_source-ready', synced.sourceDir]
      if (opts.from) forwarded.push('--from', opts.from)
      if (opts.repo) forwarded.push('--repo', opts.repo)
      if (opts.branch) forwarded.push('--branch', opts.branch)
      if (opts.force) forwarded.push('--force')
      if (opts['no-open']) forwarded.push('--no-open')
      if (opts.apps) forwarded.push('--apps')
      if (opts['on-incompatible']) forwarded.push('--on-incompatible', opts['on-incompatible'])
      const handoff = spawnSync(process.execPath, [nextCli, ...forwarded], {
        stdio: 'inherit',
        env: { ...process.env, LONGE_UPDATE_REEXEC: '1' },
      })
      process.exitCode = handoff.status ?? 1
      return
    }
  }

  const oldLive = await getHostStatus(cfg.profileHome)
  const currentRelease = readCurrentRelease(installDir)
  const policy = opts['on-incompatible'] || 'prompt'

  // Fast path: already running exact latest commit and not --force.
  if (
    !opts.force &&
    oldLive &&
    currentRelease?.meta?.revision === synced.revision &&
    oldLive.revision === synced.revision
  ) {
    const session = await connectHost(cfg.profileHome)
    const compat = await inspectLiveCompatibility(session)
    if (compat.compatible) {
      process.stdout.write(`Longe 已是最新版本（${shortRev(synced.revision)}），常驻服务运行正常（${oldLive.origin}），无需重启。\n`)
      if (!opts['no-open']) {
        await openWebUi(cfg.profileHome, { apps: Boolean(opts.apps) })
        process.stdout.write('已打开 Web UI。\n')
      }
      return
    }
    const decision = await resolveIncompatibility({
      issues: compat.issues,
      profileHome: cfg.profileHome,
      hasPrevious: Boolean(readPreviousRelease(installDir)),
      policy,
    })
    await applyIncompatibilityChoice({
      action: decision.action,
      cfg,
      installDir,
      oldRevision: oldLive.revision,
      targetRevision: synced.revision,
      tools,
      apps: Boolean(opts.apps),
      noOpen: Boolean(opts['no-open']),
    })
    return
  }

  let oldState = null
  if (oldLive) {
    await confirmInFlightBeforeUpdate({ profileHome: cfg.profileHome, force: Boolean(opts.force) })
    try {
      const session = await connectHost(cfg.profileHome)
      oldState = await session.api('/api/state')
    } catch { /* ignore */ }
  }

  // Step 2: Build staging release while the old resident service continues serving!
  const built = buildRelease({
    sourceDir: synced.sourceDir,
    installDir,
    revision: synced.revision,
    branch,
    repoUrl,
    tools,
  })

  // Step 3: Pre-start profile compatibility check.
  const pre = inspectProfilePreStart(cfg.profileHome, {
    targetFormatVersion: built.meta.profileFormatVersion,
  })

  const updatedCfg = {
    ...cfg,
    repoUrl,
    branch,
    installedAt: cfg.installedAt || new Date().toISOString(),
    updatedAt: new Date().toISOString(),
  }

  if (!pre.compatible) {
    // Switch to new release first (keeping previous for rollback), then ask user how to handle incompatible profile.
    await stopService(updatedCfg, installDir, { reason: 'update' })
    switchRelease(installDir, built.dir)
    saveConfig(installDir, updatedCfg)
    installLaunchersAndUnit(updatedCfg, installDir, tools)

    const decision = await resolveIncompatibility({
      issues: pre.issues,
      profileHome: updatedCfg.profileHome,
      hasPrevious: Boolean(readPreviousRelease(installDir)),
      policy,
    })
    await applyIncompatibilityChoice({
      action: decision.action,
      cfg: updatedCfg,
      installDir,
      oldRevision: oldLive?.revision || currentRelease?.meta?.revision || null,
      targetRevision: synced.revision,
      tools,
      apps: Boolean(opts.apps),
      noOpen: Boolean(opts['no-open']),
    })
    return
  }

  // Step 4: Graceful stop -> atomic release switch -> refresh service/CLI -> restart resident service.
  process.stderr.write('==> 正在切换至新版本并重启常驻服务...\n')
  await stopService(updatedCfg, installDir, { reason: 'update' })
  switchRelease(installDir, built.dir)
  saveConfig(installDir, updatedCfg)
  installLaunchersAndUnit(updatedCfg, installDir, tools)

  const hasPrevious = Boolean(readPreviousRelease(installDir))
  let live
  try {
    live = await startService(updatedCfg, installDir, {
      expectedRevision: synced.revision,
      previousInstance: oldLive?.instance || null,
      launchReason: 'update-restart',
    })
  } catch (err) {
    if (err.code === 'PORT_IN_USE') {
      if (hasPrevious) {
        try { rollbackRelease(installDir) } catch { /* ignore */ }
      }
      throw err
    }
    const decision = await resolveIncompatibility({
      issues: [{
        code: 'HOST_STARTUP_FAILED',
        severity: 'blocking',
        summary: `更新后新版本无法加载现有档案启动（${err.message}${err.details?.stderr ? `：${err.details.stderr.split('\n')[0]}` : ''}）。`,
        newlyIntroduced: true,
      }],
      profileHome: updatedCfg.profileHome,
      hasPrevious,
      policy,
    })
    await applyIncompatibilityChoice({
      action: decision.action,
      cfg: updatedCfg,
      installDir,
      oldRevision: oldLive?.revision || currentRelease?.meta?.revision || null,
      targetRevision: synced.revision,
      tools,
      apps: Boolean(opts.apps),
      noOpen: Boolean(opts['no-open']),
    })
    return
  }

  // Step 5: Post-start live compatibility inspection.
  const session = await connectHost(updatedCfg.profileHome)
  const compat = await inspectLiveCompatibility(session, { oldState })
  if (!compat.compatible) {
    const decision = await resolveIncompatibility({
      issues: compat.issues,
      profileHome: updatedCfg.profileHome,
      hasPrevious,
      policy,
    })
    await applyIncompatibilityChoice({
      action: decision.action,
      cfg: updatedCfg,
      installDir,
      oldRevision: oldLive?.revision || currentRelease?.meta?.revision || null,
      targetRevision: synced.revision,
      tools,
      apps: Boolean(opts.apps),
      noOpen: Boolean(opts['no-open']),
    })
    return
  }

  pruneOldReleases(installDir)
  const fromText = oldLive?.revision ? `${shortRev(oldLive.revision)} -> ` : ''
  process.stdout.write(`Longe 已更新至最新版本：${fromText}${shortRev(live.revision)}\n`)
  if (synced.subject) process.stdout.write(`  最新提交：${synced.subject}\n`)
  process.stdout.write(`  常驻地址：${live.origin}\n`)
  process.stdout.write(`  数据档案：${updatedCfg.profileHome}（所有资产与数据已完整保留）\n`)

  if (!opts['no-open']) {
    await openWebUi(updatedCfg.profileHome, { apps: Boolean(opts.apps) })
    process.stdout.write('已打开 Web UI。\n')
  }
}

async function cmdStatus(opts) {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  const current = readCurrentRelease(installDir)
  const service = queryServiceManagerStatus(cfg)
  const live = await getHostStatus(cfg.profileHome)
  const pre = inspectProfilePreStart(cfg.profileHome, {
    targetFormatVersion: current?.meta?.profileFormatVersion ?? PROFILE_FORMAT_VERSION,
  })
  let liveCompat = null
  if (live) {
    try {
      const session = await connectHost(cfg.profileHome)
      liveCompat = await inspectLiveCompatibility(session)
    } catch (err) {
      liveCompat = { compatible: false, issues: [{ code: err.code || 'ERROR', summary: err.message }] }
    }
  }
  const portBusy = !live && cfg.port > 0 ? await probePortOccupied(cfg.port) : false
  const report = {
    installed: Boolean(current),
    installDir,
    profileHome: cfg.profileHome,
    configuredPort: cfg.port,
    repoUrl: cfg.repoUrl,
    branch: cfg.branch,
    currentRelease: current?.meta || null,
    service,
    running: Boolean(live),
    host: live,
    portOccupiedByOther: portBusy,
    compatibility: {
      preStart: pre,
      live: liveCompat ? { compatible: liveCompat.compatible, issues: liveCompat.issues } : null,
    },
  }
  if (opts.json) {
    process.stdout.write(JSON.stringify(report, null, 2) + '\n')
    return
  }
  process.stdout.write(`Longe 状态：\n`)
  process.stdout.write(`  运行状态：${live ? `运行中（${live.origin}，实例 ${live.instance.slice(0, 8)}）` : (portBusy ? `未运行（端口 ${cfg.port} 被其他程序占用）` : '未运行')}\n`)
  process.stdout.write(`  运行版本：${live ? shortRev(live.revision) : (current?.meta?.shortRevision || '未安装')}\n`)
  process.stdout.write(`  常驻服务：${service.mode}${service.loaded ? `（已托管${service.pid ? `，PID ${service.pid}` : ''}）` : (service.installed ? '（已配置，未加载）' : '（未安装）')}\n`)
  process.stdout.write(`  跟踪主干：${cfg.repoUrl} [${cfg.branch}]\n`)
  process.stdout.write(`  数据档案：${cfg.profileHome}\n`)
  const allIssues = [...pre.issues, ...(liveCompat?.issues || [])]
  if (allIssues.length === 0) {
    process.stdout.write(`  兼容状态：正常\n`)
  } else {
    process.stdout.write(`  兼容状态：发现 ${allIssues.length} 项异常\n`)
    for (const issue of allIssues) {
      process.stdout.write(`    - [${issue.code}] ${issue.summary}\n`)
    }
  }
}

async function cmdStart() {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  const live = await getHostStatus(cfg.profileHome)
  if (live) {
    process.stdout.write(`Longe 常驻服务已在运行（${live.origin}，版本 ${shortRev(live.revision)}）。\n`)
    return
  }
  const started = await startService(cfg, installDir, { launchReason: 'user-open' })
  process.stdout.write(`已启动 Longe 常驻服务（${started.origin}，版本 ${shortRev(started.revision)}）。\n`)
}

async function cmdStop() {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  await stopService(cfg, installDir, { reason: 'api' })
  process.stdout.write('已停止 Longe 常驻服务。\n')
}

async function cmdRestart() {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  const old = await getHostStatus(cfg.profileHome)
  await stopService(cfg, installDir, { reason: 'api' })
  const started = await startService(cfg, installDir, {
    previousInstance: old?.instance || null,
    launchReason: 'user-open',
  })
  process.stdout.write(`已重启 Longe 常驻服务（${started.origin}，版本 ${shortRev(started.revision)}）。\n`)
}

async function cmdBackup(opts) {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  const paths = pathsFor(installDir, cfg.binDir)
  const current = readCurrentRelease(installDir)
  const res = await backupProfile(cfg.profileHome, {
    backupBase: opts.to ? resolve(opts.to) : undefined,
    oldRevision: current?.meta?.revision || null,
    mode: 'copy',
    forbidPaths: [paths.root],
  })
  if (!res.backedUp) {
    process.stdout.write(`${res.reason}\n`)
    return
  }
  process.stdout.write(`已完整备份当前档案至：${res.backupPath}\n`)
}

async function cmdBackups() {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  const items = listBackups(cfg.profileHome)
  if (items.length === 0) {
    process.stdout.write('当前没有档案备份。\n')
    return
  }
  for (const item of items) {
    const rev = item.meta?.previousRevision ? `（版本 ${shortRev(item.meta.previousRevision)}）` : ''
    process.stdout.write(`${item.path}${rev}\n`)
  }
}

function cmdLogs(opts) {
  const installDir = resolveInstallDir()
  const paths = pathsFor(installDir)
  const lines = Number(opts.lines || 80)
  const limit = Number.isInteger(lines) && lines > 0 ? Math.min(lines, 2000) : 80
  let printed = false
  for (const [label, file] of [['service.err.log', paths.errLog], ['service.out.log', paths.outLog]]) {
    if (!existsSync(file)) continue
    const content = readFileSync(file, 'utf8').trimEnd()
    if (!content) continue
    printed = true
    process.stdout.write(`=== ${label} ===\n`)
    process.stdout.write(content.split('\n').slice(-limit).join('\n') + '\n')
  }
  if (!printed) process.stdout.write('暂无常驻服务日志输出。\n')
}

async function cmdUninstall(opts) {
  const installDir = resolveInstallDir()
  const cfg = loadConfig(installDir)
  const res = await uninstallService(cfg, installDir, { removeRuntime: Boolean(opts['remove-runtime']) })
  process.stdout.write(`已卸载 Longe 常驻服务与 CLI。\n`)
  process.stdout.write(`你的数据档案已完整保留：${res.profilePreserved}\n`)
}

async function main(argv = process.argv.slice(2)) {
  const { command, opts, rest } = parseCliArgs(argv)
  if (opts.help || command === 'help') {
    printHelp()
    return
  }
  if (opts.version || command === 'version') {
    const installDir = resolveInstallDir()
    const current = readCurrentRelease(installDir)
    process.stdout.write(`longe ${current?.meta?.version || '0.1.0'} (${current?.meta?.shortRevision || 'dev'})\n`)
    return
  }
  if (command === 'daemon') {
    const installDir = resolveInstallDir()
    const cfg = loadConfig(installDir)
    return await runDaemonCommand(rest[0], rest.slice(1), opts, { profileHome: cfg.profileHome })
  }
  if (command === 'project') {
    const installDir = resolveInstallDir()
    const cfg = loadConfig(installDir)
    return await runProjectCommand(rest[0], rest.slice(1), opts, { profileHome: cfg.profileHome })
  }
  if (command === 'model') {
    const installDir = resolveInstallDir()
    const cfg = loadConfig(installDir)
    return await runModelCommand(rest[0], rest.slice(1), opts, { profileHome: cfg.profileHome })
  }
  if (command === 'connect') {
    const installDir = resolveInstallDir()
    const cfg = loadConfig(installDir)
    return await runConnectCommand(rest, opts, { profileHome: cfg.profileHome, openUi: openWebUi })
  }
  if (command === 'hosts') {
    const installDir = resolveInstallDir()
    const cfg = loadConfig(installDir)
    return await runHostsCommand(opts, { profileHome: cfg.profileHome })
  }
  if (command === 'host') {
    const installDir = resolveInstallDir()
    const cfg = loadConfig(installDir)
    return await runHostManageCommand(rest[0], rest.slice(1), opts, { profileHome: cfg.profileHome })
  }
  if (rest.length > 0) {
    throw new LongeError('USAGE', `多余的参数：${rest.join(' ')}（运行 longe --help 查看用法）`, { exit: 2 })
  }
  switch (command) {
    case 'open': return await cmdOpen(opts)
    case 'install': return await cmdInstall(opts)
    case 'update': return await cmdUpdate(opts)
    case 'status': return await cmdStatus(opts)
    case 'start': return await cmdStart()
    case 'stop': return await cmdStop()
    case 'restart': return await cmdRestart()
    case 'backup': return await cmdBackup(opts)
    case 'backups': return await cmdBackups()
    case 'logs': return cmdLogs(opts)
    case 'uninstall': return await cmdUninstall(opts)
    default:
      throw new LongeError('USAGE', `未知命令：${command}（运行 longe --help 查看用法）`, { exit: 2 })
  }
}

const isEntrypoint = (() => {
  if (!process.argv[1]) return false
  try {
    return realpathSync(process.argv[1]) === realpathSync(fileURLToPath(import.meta.url))
  } catch {
    return resolve(process.argv[1]) === resolve(fileURLToPath(import.meta.url))
  }
})()
if (isEntrypoint) {
  main().catch(err => {
    const code = err instanceof LongeError ? err.exit : 1
    process.stderr.write(`longe: ${err.message || String(err)}\n`)
    process.exitCode = code
  })
}
