import { chmodSync, existsSync, mkdirSync, readFileSync, rmSync, statSync, symlinkSync, unlinkSync, renameSync, writeFileSync } from 'node:fs'
import { homedir } from 'node:os'
import { dirname, join } from 'node:path'
import { spawn, spawnSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import {
  buildHostEnv,
  LongeError,
  pathsFor,
  readCurrentRelease,
  resolveToolPaths,
  writePrivateFileAtomic,
} from './config.mjs'
import { initializeFreshProfile } from './compat.mjs'
import {
  getHostStatus,
  probePortOccupied,
  requestGracefulShutdown,
  waitForHostOffline,
  waitForHostReady,
} from './host-client.mjs'

export function shQuote(value) {
  return `'${String(value).replaceAll("'", `'\\''`)}'`
}

function xmlEscape(value) {
  return String(value)
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&apos;')
}

export function launchdPlistPath(label, home = homedir()) {
  return join(home, 'Library', 'LaunchAgents', `${label}.plist`)
}

export function systemdUnitPath(unitName, env = process.env, home = homedir()) {
  const xdg = env.XDG_CONFIG_HOME || join(home, '.config')
  return join(xdg, 'systemd', 'user', unitName)
}

export function renderLaunchdPlist({ label, serviceScript, workingDirectory, outLog, errLog, envVars }) {
  const envEntries = Object.entries(envVars)
    .filter(([, v]) => v !== undefined && v !== null && v !== '')
    .map(([k, v]) => `    <key>${xmlEscape(k)}</key>\n    <string>${xmlEscape(v)}</string>`)
    .join('\n')
  return `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>${xmlEscape(label)}</string>
  <key>ProgramArguments</key>
  <array>
    <string>/bin/bash</string>
    <string>${xmlEscape(serviceScript)}</string>
  </array>
  <key>RunAtLoad</key>
  <true/>
  <key>KeepAlive</key>
  <dict>
    <key>SuccessfulExit</key>
    <false/>
  </dict>
  <key>ThrottleInterval</key>
  <integer>3</integer>
  <key>ProcessType</key>
  <string>Interactive</string>
  <key>WorkingDirectory</key>
  <string>${xmlEscape(workingDirectory)}</string>
  <key>EnvironmentVariables</key>
  <dict>
${envEntries}
  </dict>
  <key>StandardOutPath</key>
  <string>${xmlEscape(outLog)}</string>
  <key>StandardErrorPath</key>
  <string>${xmlEscape(errLog)}</string>
</dict>
</plist>
`
}

export function renderSystemdUnit({ serviceScript, workingDirectory, envVars }) {
  const envLines = Object.entries(envVars)
    .filter(([, v]) => v !== undefined && v !== null && v !== '')
    .map(([k, v]) => `Environment="${String(k)}=${String(v).replaceAll('\\', '\\\\').replaceAll('"', '\\"')}"`)
    .join('\n')
  return `[Unit]
Description=Longe Host Resident Service
After=network.target

[Service]
Type=simple
WorkingDirectory=${workingDirectory}
ExecStart=/bin/bash ${shQuote(serviceScript)}
Restart=on-failure
RestartSec=3
${envLines}

[Install]
WantedBy=default.target
`
}

export function renderServiceScript({ installDir, profileHome, port, dotnetPath, nodePath, pathEnv }) {
  return `#!/usr/bin/env bash
set -euo pipefail

INSTALL_DIR=${shQuote(installDir)}
CURRENT_DIR="$INSTALL_DIR/current"
if [ ! -e "$CURRENT_DIR/host/Longe.Host.dll" ]; then
  echo "Longe runtime missing under $CURRENT_DIR" >&2
  exit 1
fi

export PATH=${shQuote(pathEnv)}
export LONGE_INSTALL_DIR="$INSTALL_DIR"
export LONGE_DEV_HOME="\${LONGE_DEV_HOME:-${profileHome.replaceAll('"', '\\"')}}"
export LONGE_DEV_PORT="\${LONGE_DEV_PORT:-${String(port)}}"
export LONGE_NODE="\${LONGE_NODE:-${nodePath.replaceAll('"', '\\"')}}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false
export DOTNET_ENVIRONMENT=Development
export ASPNETCORE_ENVIRONMENT=Development
export ASPNETCORE_URLS=""
export DOTNET_URLS=""

LONGE_DOTNET=${shQuote(dotnetPath)}
LONGE_REVISION="unversioned"
if [ -f "$CURRENT_DIR/release.env" ]; then
  # shellcheck disable=SC1091
  source "$CURRENT_DIR/release.env"
fi
export LONGE_REVISION

if [ ! -e "$LONGE_DEV_HOME" ]; then
  mkdir -p "$(dirname "$LONGE_DEV_HOME")"
  chmod 700 "$(dirname "$LONGE_DEV_HOME")" 2>/dev/null || true
  "$LONGE_DOTNET" "$CURRENT_DIR/migrate/Longe.Migrate.dll" init
fi

exec "$LONGE_DOTNET" "$CURRENT_DIR/host/Longe.Host.dll" "--launch-reason=\${LONGE_LAUNCH_REASON:-user-open}"
`
}

export function renderCliWrapper({ installDir, nodePath }) {
  return `#!/usr/bin/env bash
set -euo pipefail
INSTALL_DIR="\${LONGE_INSTALL_DIR:-${installDir.replaceAll('"', '\\"')}}"
CLI_ENTRY="$INSTALL_DIR/current/cli/tools/longe/cli.mjs"
if [ ! -f "$CLI_ENTRY" ]; then
  echo "longe: 未找到已安装的 CLI（$CLI_ENTRY）。请重新运行安装脚本。" >&2
  exit 1
fi
NODE_BIN=${shQuote(nodePath)}
if [ ! -x "$NODE_BIN" ]; then
  NODE_BIN="$(command -v node)"
fi
exec "$NODE_BIN" "$CLI_ENTRY" "$@"
`
}

export function atomicSymlink(target, linkPath) {
  mkdirSync(dirname(linkPath), { recursive: true })
  const tmp = `${linkPath}.tmp-${process.pid}-${randomBytes(6).toString('hex')}`
  symlinkSync(target, tmp)
  renameSync(tmp, linkPath)
}

export function installLaunchersAndUnit(cfg, installDir, tools = resolveToolPaths()) {
  if (!tools.dotnet) {
    throw new LongeError('DOTNET_MISSING', '未找到 dotnet（需要 .NET 10 SDK/Runtime）', { exit: 3 })
  }
  if (!tools.node) {
    throw new LongeError('NODE_MISSING', '未找到 node（需要 Node.js 24+）', { exit: 3 })
  }
  const paths = pathsFor(installDir, cfg.binDir)
  mkdirSync(paths.binDir, { recursive: true, mode: 0o700 })
  mkdirSync(paths.logsDir, { recursive: true, mode: 0o700 })

  const serviceScriptContent = renderServiceScript({
    installDir: paths.root,
    profileHome: cfg.profileHome,
    port: cfg.port,
    dotnetPath: tools.dotnet,
    nodePath: tools.node,
    pathEnv: tools.path,
  })
  writePrivateFileAtomic(paths.serviceScript, serviceScriptContent, 0o700)
  chmodSync(paths.serviceScript, 0o700)

  const cliWrapperContent = renderCliWrapper({
    installDir: paths.root,
    nodePath: tools.node,
  })
  writePrivateFileAtomic(paths.cliWrapper, cliWrapperContent, 0o755)
  chmodSync(paths.cliWrapper, 0o755)

  atomicSymlink(paths.cliWrapper, paths.userBinLink)

  const envVars = {
    HOME: homedir(),
    PATH: tools.path,
    LONGE_INSTALL_DIR: paths.root,
    LONGE_DEV_HOME: cfg.profileHome,
    LONGE_DEV_PORT: String(cfg.port),
    LONGE_NODE: tools.node,
    DOTNET_ENVIRONMENT: 'Development',
    ASPNETCORE_ENVIRONMENT: 'Development',
    DOTNET_CLI_TELEMETRY_OPTOUT: '1',
    DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE: 'false',
  }

  let unitFile = null
  if (cfg.serviceMode === 'launchd') {
    unitFile = launchdPlistPath(cfg.serviceLabel)
    mkdirSync(dirname(unitFile), { recursive: true })
    const plist = renderLaunchdPlist({
      label: cfg.serviceLabel,
      serviceScript: paths.serviceScript,
      workingDirectory: paths.root,
      outLog: paths.outLog,
      errLog: paths.errLog,
      envVars,
    })
    writePrivateFileAtomic(unitFile, plist, 0o644)
  } else if (cfg.serviceMode === 'systemd') {
    unitFile = systemdUnitPath(cfg.systemdUnit)
    mkdirSync(dirname(unitFile), { recursive: true })
    const unit = renderSystemdUnit({
      serviceScript: paths.serviceScript,
      workingDirectory: paths.root,
      envVars,
    })
    writePrivateFileAtomic(unitFile, unit, 0o644)
  }

  return { paths, unitFile }
}

function launchdDomain() {
  return `gui/${process.getuid()}`
}

function launchdTarget(label) {
  return `${launchdDomain()}/${label}`
}

export function queryServiceManagerStatus(cfg) {
  if (cfg.serviceMode === 'launchd') {
    const plist = launchdPlistPath(cfg.serviceLabel)
    const installed = existsSync(plist)
    const res = spawnSync('launchctl', ['print', launchdTarget(cfg.serviceLabel)], {
      encoding: 'utf8',
      timeout: 5000,
    })
    if (res.status !== 0) {
      return { mode: 'launchd', label: cfg.serviceLabel, installed, loaded: false, pid: null, unitFile: plist }
    }
    const pidMatch = res.stdout.match(/\bpid\s*=\s*(\d+)/)
    const stateMatch = res.stdout.match(/\bstate\s*=\s*([^\n]+)/)
    return {
      mode: 'launchd',
      label: cfg.serviceLabel,
      installed,
      loaded: true,
      pid: pidMatch ? Number(pidMatch[1]) : null,
      state: stateMatch ? stateMatch[1].trim() : null,
      unitFile: plist,
    }
  }
  if (cfg.serviceMode === 'systemd') {
    const unitFile = systemdUnitPath(cfg.systemdUnit)
    const installed = existsSync(unitFile)
    const res = spawnSync('systemctl', ['--user', 'show', cfg.systemdUnit, '--property=ActiveState,MainPID'], {
      encoding: 'utf8',
      timeout: 5000,
    })
    let loaded = false
    let pid = null
    let state = null
    if (res.status === 0) {
      for (const line of res.stdout.split('\n')) {
        if (line.startsWith('ActiveState=')) {
          state = line.slice('ActiveState='.length).trim()
          loaded = state === 'active' || state === 'activating'
        } else if (line.startsWith('MainPID=')) {
          const n = Number(line.slice('MainPID='.length).trim())
          if (n > 0) pid = n
        }
      }
    }
    return { mode: 'systemd', unit: cfg.systemdUnit, installed, loaded, pid, state, unitFile }
  }
  return { mode: 'direct', installed: true, loaded: false, pid: null, unitFile: null }
}

function readLogTailSince(file, offsetBytes) {
  if (!existsSync(file)) return ''
  try {
    const st = statSync(file)
    if (st.size <= offsetBytes) return ''
    const buf = readFileSync(file)
    return buf.subarray(offsetBytes).toString('utf8')
  } catch {
    return ''
  }
}

export async function stopService(cfg, installDir, { reason = 'api' } = {}) {
  const paths = pathsFor(installDir, cfg.binDir)
  let previousInstance = null
  const live = await getHostStatus(cfg.profileHome)
  if (live) {
    previousInstance = live.instance
    try {
      await requestGracefulShutdown(cfg.profileHome, { reason, timeoutMs: 20000 })
    } catch {
      // Fallback to OS service manager termination below if HTTP shutdown did not complete.
    }
  }

  const hadDirectPid = cfg.serviceMode === 'direct' && existsSync(paths.pidFile)
  if (cfg.serviceMode === 'launchd') {
    spawnSync('launchctl', ['bootout', launchdTarget(cfg.serviceLabel)], {
      stdio: 'ignore',
      timeout: 15000,
    })
  } else if (cfg.serviceMode === 'systemd') {
    spawnSync('systemctl', ['--user', 'stop', cfg.systemdUnit], {
      stdio: 'ignore',
      timeout: 15000,
    })
  } else if (hadDirectPid) {
    try {
      const pid = Number(readFileSync(paths.pidFile, 'utf8').trim())
      if (Number.isInteger(pid) && pid > 1) {
        try { process.kill(pid, 'SIGTERM') } catch { /* already exited */ }
      }
    } catch { /* ignore */ }
    try { rmSync(paths.pidFile, { force: true }) } catch { /* ignore */ }
  }

  if (live || hadDirectPid) {
    const down = await waitForHostOffline(cfg.profileHome, { timeoutMs: 20000, port: cfg.port })
    if (!down) {
      throw new LongeError('STOP_FAILED', '无法在超时前停止现有 Longe Host 实例', { exit: 3 })
    }
  }
  return { stopped: true, previousInstance }
}

export async function startService(cfg, installDir, {
  expectedRevision = null,
  previousInstance = null,
  launchReason = 'user-open',
  timeoutMs = 30000,
} = {}) {
  const paths = pathsFor(installDir, cfg.binDir)
  const release = readCurrentRelease(installDir)
  if (!release) {
    throw new LongeError('NOT_INSTALLED', '尚未安装 Longe 运行时，请先运行 longe install。', { exit: 1 })
  }
  const tools = resolveToolPaths()

  // Initialize profile only if completely absent; never overwrite an existing profile!
  if (!existsSync(cfg.profileHome)) {
    const migrateDll = join(release.dir, 'migrate', 'Longe.Migrate.dll')
    const hostEnv = buildHostEnv({
      profileHome: cfg.profileHome,
      port: cfg.port,
      revision: release.meta?.revision,
      nodePath: tools.node,
      pathEnv: tools.path,
      launchReason,
    })
    initializeFreshProfile(cfg.profileHome, {
      migrateDll,
      dotnetPath: tools.dotnet,
      hostEnv,
      forbidPaths: [paths.root],
    })
  }

  // Distinguish port conflict by an unrelated process BEFORE launching.
  const existingLive = await getHostStatus(cfg.profileHome)
  if (!existingLive && cfg.port > 0 && await probePortOccupied(cfg.port)) {
    throw new LongeError(
      'PORT_IN_USE',
      `端口 127.0.0.1:${cfg.port} 已被其他程序占用，无法启动 Longe 常驻服务。请先释放该端口，或使用 longe install --port <端口> 更换端口。`,
      { exit: 3, details: { port: cfg.port } },
    )
  }

  mkdirSync(paths.logsDir, { recursive: true, mode: 0o700 })
  const errOffsetBefore = existsSync(paths.errLog) ? statSync(paths.errLog).size : 0
  let directChild = null

  if (cfg.serviceMode === 'launchd') {
    const plist = launchdPlistPath(cfg.serviceLabel)
    if (!existsSync(plist)) {
      installLaunchersAndUnit(cfg, installDir, tools)
    }
    const status = queryServiceManagerStatus(cfg)
    if (!status.loaded) {
      const boot = spawnSync('launchctl', ['bootstrap', launchdDomain(), plist], {
        encoding: 'utf8',
        timeout: 10000,
      })
      if (boot.status !== 0) {
        throw new LongeError('SERVICE_START_FAILED', `launchctl bootstrap 失败：${(boot.stderr || boot.stdout || '').trim()}`, { exit: 3 })
      }
    } else {
      spawnSync('launchctl', ['kickstart', launchdTarget(cfg.serviceLabel)], {
        encoding: 'utf8',
        timeout: 10000,
      })
    }
  } else if (cfg.serviceMode === 'systemd') {
    const unitFile = systemdUnitPath(cfg.systemdUnit)
    if (!existsSync(unitFile)) {
      installLaunchersAndUnit(cfg, installDir, tools)
    }
    spawnSync('systemctl', ['--user', 'daemon-reload'], { stdio: 'ignore', timeout: 10000 })
    const en = spawnSync('systemctl', ['--user', 'enable', '--now', cfg.systemdUnit], {
      encoding: 'utf8',
      timeout: 10000,
    })
    if (en.status !== 0) {
      throw new LongeError('SERVICE_START_FAILED', `systemctl --user 启动失败：${(en.stderr || en.stdout || '').trim()}`, { exit: 3 })
    }
  } else {
    const hostEnv = buildHostEnv({
      profileHome: cfg.profileHome,
      port: cfg.port,
      revision: release.meta?.revision,
      nodePath: tools.node,
      pathEnv: tools.path,
      launchReason,
    })
    const hostDll = join(release.dir, 'host', 'Longe.Host.dll')
    const outFd = spawnSync('bash', ['-c', `mkdir -p ${shQuote(paths.logsDir)}`], { stdio: 'ignore' })
    void outFd
    const logOut = join(paths.logsDir, 'service.out.log')
    const logErr = join(paths.logsDir, 'service.err.log')
    // Append logs safely in direct mode without exposing secrets.
    const child = spawn('/bin/bash', ['-c', `exec ${shQuote(tools.dotnet)} ${shQuote(hostDll)} --launch-reason=${shQuote(launchReason)} >>${shQuote(logOut)} 2>>${shQuote(logErr)}`], {
      cwd: paths.root,
      env: hostEnv,
      detached: true,
      stdio: 'ignore',
    })
    directChild = child
    child.unref()
    if (child.pid) {
      writePrivateFileAtomic(paths.pidFile, `${child.pid}\n`, 0o600)
    }
  }

  try {
    const live = await waitForHostReady(cfg.profileHome, {
      timeoutMs,
      expectedRevision,
      previousInstance,
      isExited: () => {
        if (directChild && (directChild.exitCode !== null || directChild.signalCode !== null)) {
          return true
        }
        const recentErr = readLogTailSince(paths.errLog, errOffsetBefore)
        if (/Local Host unavailable:|Unhandled exception/i.test(recentErr)) {
          return true
        }
        return false
      },
    })
    return live
  } catch (err) {
    const recentErr = readLogTailSince(paths.errLog, errOffsetBefore).trim()
    // Stop launchd retry loop immediately if startup failed.
    try { await stopService(cfg, installDir, { reason: 'api' }) } catch { /* ignore */ }
    throw new LongeError(err.code || 'STARTUP_FAILED', err.message, {
      exit: 3,
      details: { ...(err.details || {}), stderr: recentErr.slice(-600) },
    })
  }
}

export async function uninstallService(cfg, installDir, { removeRuntime = false } = {}) {
  const paths = pathsFor(installDir, cfg.binDir)
  await stopService(cfg, installDir, { reason: 'api' })

  if (cfg.serviceMode === 'launchd') {
    const plist = launchdPlistPath(cfg.serviceLabel)
    if (existsSync(plist)) unlinkSync(plist)
  } else if (cfg.serviceMode === 'systemd') {
    spawnSync('systemctl', ['--user', 'disable', cfg.systemdUnit], { stdio: 'ignore', timeout: 10000 })
    const unitFile = systemdUnitPath(cfg.systemdUnit)
    if (existsSync(unitFile)) unlinkSync(unitFile)
    spawnSync('systemctl', ['--user', 'daemon-reload'], { stdio: 'ignore', timeout: 10000 })
  }

  if (existsSync(paths.userBinLink)) {
    try { unlinkSync(paths.userBinLink) } catch { /* ignore */ }
  }
  if (removeRuntime && existsSync(paths.root)) {
    rmSync(paths.root, { recursive: true, force: true })
  }
  // NEVER touches cfg.profileHome!
  return { uninstalled: true, removedRuntime: removeRuntime, profilePreserved: cfg.profileHome }
}

/**
 * M18 (#428): Check Linux systemd --user Linger status without ever invoking sudo silently.
 */
export function checkSystemdLinger({
  user = process.env.USER || process.env.LOGNAME || '',
  platform = process.platform,
  run = (cmd, args) => spawnSync(cmd, args, { encoding: 'utf8', timeout: 5000 }),
} = {}) {
  if (platform !== 'linux') {
    return { supported: false, enabled: true, user, hint: null }
  }
  const targetUser = String(user || '').trim()
  if (!targetUser || !/^[a-zA-Z0-9._-]+$/.test(targetUser)) {
    return {
      supported: true,
      enabled: false,
      user: targetUser,
      hint: '无法识别当前用户名；如需退出 SSH 后保持守护进程常驻，请手动执行：sudo loginctl enable-linger $USER',
    }
  }
  try {
    const res = run('loginctl', ['show-user', targetUser, '-p', 'Linger', '--value'])
    const val = String(res?.stdout || '').trim().toLowerCase()
    if (res?.status === 0 && val === 'yes') {
      return { supported: true, enabled: true, user: targetUser, hint: null }
    }
  } catch { /* fall through to hint */ }
  return {
    supported: true,
    enabled: false,
    user: targetUser,
    hint: `当前未开启 systemd Linger（退出 SSH 后常驻服务可能被系统终止）；如需后台常驻，请手动运行：\n  sudo loginctl enable-linger ${targetUser}`,
  }
}
