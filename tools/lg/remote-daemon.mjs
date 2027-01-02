// M18 (#430, D-141). Debug CLI helpers for `./lg data seed remote-daemon`, `./lg why remote-daemon`,
// and `./lg doctor` remote-daemon / Linux systemd Linger diagnostics.
// Strictly read-only on `why` and `doctor`; `seed` writes only synthetic sanitized files in a fresh temp dir
// and never stores plaintext secrets, opens ports, or mutates any running profile.
import { spawnSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { home, root } from './client.mjs'

function checkSystemdLinger() {
  const user = process.env.USER || process.env.LOGNAME || ''
  if (process.platform !== 'linux') {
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
    const res = spawnSync('loginctl', ['show-user', targetUser, '-p', 'Linger', '--value'], { encoding: 'utf8', timeout: 5000 })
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

export function remoteDaemonSeed() {
  const dir = mkdtempSync(join(tmpdir(), 'longe-seed-remote-daemon-'))
  const sampleHfp = 'a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90'
  const sampleHostId = 'host-0123456789abcdef0123456789abcdef'
  const sampleCode = 'SYNTHETIC_EXAMPLE_PAIRING_CODE_DO_NOT_USE_12345'

  const hostIdentity = {
    hostId: sampleHostId,
    hostName: '演示工作站（合成样例）',
    publicKeySpkiBase64: 'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE_SYNTHETIC_PUBLIC_KEY_PLACEHOLDER',
    fingerprint: sampleHfp,
    createdAtUtc: '2027-01-01T00:00:00Z',
  }

  const devicesLedger = {
    version: 2,
    config: {
      enabled: false,
      hostName: hostIdentity.hostName,
      listenAddress: '127.0.0.1:17311',
      advertiseAddress: '192.168.1.20:17311',
      publicUrl: null,
      behindTlsProxy: false,
      browserUntrustedEnabled: false,
      tlsCertPath: null,
      tlsKeyPath: null,
    },
    emergencyGeneration: 1,
    cliAdminEpoch: 1,
    devices: [
      {
        deviceId: 'dev-sample-viewer-01',
        name: '只读平板（合成）',
        role: 'viewer',
        maxMode: 'ask',
        tlsMode: 'pinned',
        generation: 1,
        state: 'active',
        allowedWorkspaces: ['ws-demo-alpha'],
      },
      {
        deviceId: 'dev-sample-operator-02',
        name: '随身笔记本（合成）',
        role: 'operator',
        maxMode: 'ask',
        tlsMode: 'pinned',
        generation: 2,
        state: 'active',
        allowedWorkspaces: null,
      },
      {
        deviceId: 'dev-sample-revoked-03',
        name: '旧手机（已吊销合成）',
        role: 'operator',
        maxMode: 'full',
        tlsMode: 'untrusted',
        generation: 1,
        state: 'revoked',
        allowedWorkspaces: null,
      },
    ],
  }

  const pairingPaths = {
    pathA_clientPinned: `longe://pair?addr=192.168.1.20:17311&tls=pinned&hfp=${sampleHfp}#pair=${sampleCode}`,
    pathB_browserPublic: `https://longe.example.test/#pair=${sampleCode}&hfp=${sampleHfp}`,
    pathC_browserUntrusted: `https://192.168.1.20:17311/#pair=${sampleCode}&hfp=${sampleHfp}&tls=untrusted`,
    note: '所有配对链接与指纹均为纯合成演示数据，不含任何真实私钥、API Key 或活跃会话令牌。',
  }

  mkdirSync(dir, { recursive: true })
  writeFileSync(join(dir, 'host-identity-sample.json'), JSON.stringify(hostIdentity, null, 2) + '\n')
  writeFileSync(join(dir, 'remote-devices-sample.json'), JSON.stringify(devicesLedger, null, 2) + '\n')
  writeFileSync(join(dir, 'pairing-paths-sample.json'), JSON.stringify(pairingPaths, null, 2) + '\n')

  return {
    directory: dir,
    files: [
      join(dir, 'host-identity-sample.json'),
      join(dir, 'remote-devices-sample.json'),
      join(dir, 'pairing-paths-sample.json'),
    ],
    started: false,
    secretsWritten: false,
  }
}

export function inspectRemoteDaemonDoctor(profileHome = home) {
  const vaultCfgPath = join(profileHome, 'vault-v1', 'headless-config.json')
  const hostIdPath = join(profileHome, 'host-identity-v1.json')
  const devicesPath = join(profileHome, 'remote-devices-v2.json')
  const cliAdminKeyPath = join(profileHome, 'cli-admin.key')

  let headlessVault = { configured: false, mode: null }
  if (existsSync(vaultCfgPath)) {
    try {
      const parsed = JSON.parse(readFileSync(vaultCfgPath, 'utf8'))
      headlessVault = {
        configured: Boolean(parsed.enabled),
        mode: parsed.useSystemdCredential ? 'systemd-credential' : 'keyfile',
      }
    } catch {
      headlessVault = { configured: false, mode: 'corrupt' }
    }
  }

  let daemonEnabled = false
  let deviceCount = 0
  if (existsSync(devicesPath)) {
    try {
      const parsed = JSON.parse(readFileSync(devicesPath, 'utf8'))
      daemonEnabled = Boolean(parsed?.config?.enabled)
      deviceCount = Array.isArray(parsed?.devices) ? parsed.devices.length : 0
    } catch { /* ignore */ }
  }

  const linger = checkSystemdLinger()
  const sandboxBinary = existsSync(join(root, 'runtime/workbench/Longe.Agent/bin/Debug/net10.0/longe-command')) ||
    existsSync(join(root, 'host/Longe.Host/bin/Debug/net10.0/longe-command'))

  return {
    hostIdentityPresent: existsSync(hostIdPath),
    cliAdminKeyPresent: existsSync(cliAdminKeyPath),
    daemonEnabled,
    pairedDeviceCount: deviceCount,
    headlessVault,
    sandboxBinaryPresent: sandboxBinary,
    systemdLinger: linger,
  }
}

export function explainRemoteDaemon(liveStatus = null, profileHome = home) {
  const diag = inspectRemoteDaemonDoctor(profileHome)
  if (!liveStatus) {
    return {
      source: 'profile-offline',
      enabled: diag.daemonEnabled,
      listenerState: 'Offline',
      reason: diag.daemonEnabled
        ? '档案配置已开启个人远程守护，但宿主当前未运行。请先启动宿主或常驻服务。'
        : '个人远程守护默认关闭；开启前需要本机交互确认并完成安全密钥库准备。',
      doctor: diag,
      next: diag.daemonEnabled ? './lg up --write' : 'longe daemon enable',
    }
  }

  const devices = Array.isArray(liveStatus.devices) ? liveStatus.devices : []
  const activeSessions = Array.isArray(liveStatus.activeSessions) ? liveStatus.activeSessions : []
  const revokedCount = devices.filter(d => d.state === 'revoked').length
  let reason
  if (!liveStatus.enabled) {
    reason = '个人远程守护当前已关闭（默认关闭，已配对设备记录保持不动）。'
  } else if (liveStatus.listenerState !== 'Listening') {
    reason = `个人远程守护处于 ${liveStatus.listenerState} 状态${liveStatus.faultCode ? `（故障码：${liveStatus.faultCode}）` : ''}。`
  } else {
    reason = `个人远程守护监听中（端口 ${liveStatus.boundPort ?? '未知'}），已配对 ${devices.length} 台设备（已吊销 ${revokedCount} 台），在线 ${activeSessions.length} 个会话。`
  }

  return {
    source: 'live-host',
    enabled: Boolean(liveStatus.enabled),
    listenerState: liveStatus.listenerState,
    faultCode: liveStatus.faultCode || null,
    boundPort: liveStatus.boundPort ?? null,
    publishedOrigin: liveStatus.publishedOrigin || null,
    deviceCount: devices.length,
    revokedDeviceCount: revokedCount,
    activeSessionCount: activeSessions.length,
    reason,
    systemdLinger: diag.systemdLinger,
    next: !liveStatus.enabled ? 'longe daemon enable' : 'longe daemon devices',
  }
}
