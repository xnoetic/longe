import assert from 'node:assert/strict'
import { test } from 'node:test'
import {
  chmodSync,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  realpathSync,
  rmSync,
  symlinkSync,
  writeFileSync,
} from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { createHash, createHmac, randomBytes } from 'node:crypto'
import {
  DEFAULT_PORT,
  LongeError,
  parsePort,
  PROFILE_MARKER,
  PROFILE_MARKER_CONTENT,
  resolveToolPaths,
} from '../tools/longe/config.mjs'
import { checkSystemdLinger } from '../tools/longe/service.mjs'
import {
  confirmInFlightBeforeUpdate,
  initHeadlessVault,
  renderTextQr,
  runConnectCommand,
  runDaemonCommand,
  runHostManageCommand,
  runHostsCommand,
  runModelCommand,
  runProjectCommand,
} from '../tools/longe/daemon-cli.mjs'
import {
  backupProfile,
  cleanProfile,
  inspectLiveCompatibility,
  inspectProfilePreStart,
  listBackups,
} from '../tools/longe/compat.mjs'
import {
  renderCliWrapper,
  renderLaunchdPlist,
  renderServiceScript,
  renderSystemdUnit,
} from '../tools/longe/service.mjs'
import { spawnSync } from 'node:child_process'
import { pruneOldReleases, readSourceRevision, rollbackRelease, switchRelease, syncSource, syncSubmodules } from '../tools/longe/builder.mjs'
import { connectCliAdmin } from '../tools/longe/host-client.mjs'
import { qrMatrix } from '../tools/longe/qr.mjs'
import { parseCliArgs, resolveIncompatibility } from '../tools/longe/cli.mjs'

function makeValidProfile(dir) {
  const profile = join(dir, 'development')
  mkdirSync(join(profile, 'applications'), { recursive: true, mode: 0o700 })
  chmodSync(profile, 0o700)
  chmodSync(join(profile, 'applications'), 0o700)
  writeFileSync(join(profile, PROFILE_MARKER), PROFILE_MARKER_CONTENT, { mode: 0o600 })
  writeFileSync(join(profile, 'owner.key'), randomBytes(32).toString('hex'), { mode: 0o600 })
  mkdirSync(join(profile, 'workbench-sessions-v1'), { recursive: true, mode: 0o700 })
  writeFileSync(join(profile, 'workbench-sessions-v1', 'keep.txt'), 'asset-data', { mode: 0o600 })
  return profile
}

test('D-120. CLI argument parser handles default open, update flags, and rejects malformed usage', () => {
  assert.deepEqual(parseCliArgs([]), { command: 'open', opts: {}, rest: [] })
  assert.deepEqual(parseCliArgs(['--apps']), { command: 'open', opts: { apps: true }, rest: [] })
  assert.deepEqual(
    parseCliArgs(['update', '--force', '--no-open', '--on-incompatible=backup', '--branch', 'main']),
    {
      command: 'update',
      opts: { force: true, 'no-open': true, 'on-incompatible': 'backup', branch: 'main' },
      rest: [],
    },
  )
  assert.throws(() => parseCliArgs(['--unknown-flag']), { code: 'USAGE' })
  assert.throws(() => parseCliArgs(['update', '--port']), { code: 'USAGE' })
  assert.throws(() => parseCliArgs(['update', '--force=true']), { code: 'USAGE' })
  assert.equal(parsePort(DEFAULT_PORT), 17310)
  assert.equal(parsePort('0', { allowZero: true }), 0)
  assert.throws(() => parsePort('80'), { code: 'INVALID_PORT' })
  assert.throws(() => parsePort('abc'), { code: 'INVALID_PORT' })
})

test('D-120. launchd plist and systemd unit configure resident service on fixed port without leaking secrets', () => {
  const envVars = {
    HOME: '/Users/demo',
    PATH: '/opt/homebrew/bin:/usr/bin:/bin',
    LONGE_INSTALL_DIR: '/Users/demo/.local/share/longe-cli',
    LONGE_DEV_HOME: '/Users/demo/.local/share/longe-host/development',
    LONGE_DEV_PORT: '17310',
    LONGE_NODE: '/opt/homebrew/bin/node',
    DOTNET_ENVIRONMENT: 'Development',
    ASPNETCORE_ENVIRONMENT: 'Development',
    DOTNET_CLI_TELEMETRY_OPTOUT: '1',
  }
  const plist = renderLaunchdPlist({
    label: 'ai.longe.host',
    serviceScript: '/Users/demo/.local/share/longe-cli/bin/longe-service',
    workingDirectory: '/Users/demo/.local/share/longe-cli',
    outLog: '/Users/demo/.local/share/longe-cli/logs/service.out.log',
    errLog: '/Users/demo/.local/share/longe-cli/logs/service.err.log',
    envVars,
  })
  assert.match(plist, /<string>ai\.longe\.host<\/string>/)
  assert.match(plist, /<key>RunAtLoad<\/key>\s*<true\/>/)
  assert.match(plist, /<key>SuccessfulExit<\/key>\s*<false\/>/)
  assert.match(plist, /<key>LONGE_DEV_PORT<\/key>\s*<string>17310<\/string>/)
  assert.match(plist, /<key>ProcessType<\/key>\s*<string>Interactive<\/string>/)
  assert.equal(plist.includes('owner.key'), false)

  const unit = renderSystemdUnit({
    serviceScript: '/home/demo/.local/share/longe-cli/bin/longe-service',
    workingDirectory: '/home/demo/.local/share/longe-cli',
    envVars,
  })
  assert.match(unit, /Restart=on-failure/)
  assert.match(unit, /WantedBy=default\.target/)
  assert.match(unit, /LONGE_DEV_PORT=17310/)

  const script = renderServiceScript({
    installDir: "/tmp/longe's dir",
    profileHome: '/tmp/profile',
    port: 17310,
    dotnetPath: '/usr/local/bin/dotnet',
    nodePath: '/usr/local/bin/node',
    pathEnv: '/usr/local/bin:/usr/bin:/bin',
  })
  assert.match(script, /exec "\$LONGE_DOTNET" "\$CURRENT_DIR\/host\/Longe\.Host\.dll"/)
  assert.match(script, /'\/tmp\/longe'\\''s dir'/)

  const wrapper = renderCliWrapper({
    installDir: '/tmp/longe-cli',
    nodePath: '/usr/local/bin/node',
  })
  assert.match(wrapper, /exec "\$NODE_BIN" "\$CLI_ENTRY" "\$@"/)

  // Ephemeral session temp paths are filtered out of durable LaunchAgent/systemd PATH.
  const resolvedTools = resolveToolPaths({
    PATH: '/var/folders/mt/abc/T/cindy-pkill-guard/bin:/Users/demo/.gemini/antigravity-cli/plugin_cli_shims/foo:/tmp/shim:/usr/bin:/bin',
  })
  assert.equal(resolvedTools.path.includes('/var/folders/'), false)
  assert.equal(resolvedTools.path.includes('/tmp/shim'), false)
  assert.equal(resolvedTools.path.includes('plugin_cli_shims'), false)
  assert.equal(resolvedTools.path.includes('/usr/bin'), true)
})

test('D-120. Pre-start profile inspection catches marker, format, key, permission, and JSON incompatibilities', t => {
  const dir = mkdtempSync(join(tmpdir(), 'longe-compat-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))

  // Missing profile is fresh and compatible.
  assert.deepEqual(inspectProfilePreStart(join(dir, 'absent')), { exists: false, compatible: true, issues: [] })

  // Valid v1 profile passes.
  const valid = makeValidProfile(dir)
  assert.equal(inspectProfilePreStart(valid).compatible, true)

  // Format version bump is detected.
  const bumped = inspectProfilePreStart(valid, { targetFormatVersion: 2 })
  assert.equal(bumped.compatible, false)
  assert.ok(bumped.issues.some(i => i.code === 'PROFILE_FORMAT_VERSION_MISMATCH'))

  // Wrong marker content is detected.
  writeFileSync(join(valid, PROFILE_MARKER), 'longe-dev-v99\n', { mode: 0o600 })
  const badMarker = inspectProfilePreStart(valid)
  assert.equal(badMarker.compatible, false)
  assert.ok(badMarker.issues.some(i => i.code === 'PROFILE_MARKER_MISMATCH'))
  writeFileSync(join(valid, PROFILE_MARKER), PROFILE_MARKER_CONTENT, { mode: 0o600 })

  // Production marker in dev profile is detected.
  writeFileSync(join(valid, '.longe-profile.json'), '{"formatVersion":1,"kind":"production"}\n', { mode: 0o600 })
  const prodConflict = inspectProfilePreStart(valid)
  assert.equal(prodConflict.compatible, false)
  assert.ok(prodConflict.issues.some(i => i.code === 'PRODUCTION_MARKER_CONFLICT'))
  rmSync(join(valid, '.longe-profile.json'))

  // Corrupted shell preferences JSON is detected.
  writeFileSync(join(valid, 'shell-preferences-v1.json'), '{not-valid-json', { mode: 0o600 })
  const badJson = inspectProfilePreStart(valid)
  assert.equal(badJson.compatible, false)
  assert.ok(badJson.issues.some(i => i.code === 'CORE_CONFIG_CORRUPT'))
  rmSync(join(valid, 'shell-preferences-v1.json'))

  // Corrupted owner.key is detected.
  writeFileSync(join(valid, 'owner.key'), 'short-bad-key', { mode: 0o600 })
  const badKey = inspectProfilePreStart(valid)
  assert.equal(badKey.compatible, false)
  assert.ok(badKey.issues.some(i => i.code === 'OWNER_KEY_CORRUPT'))

  // Symlinked profile is rejected.
  const link = join(dir, 'linked-profile')
  symlinkSync(valid, link)
  const linked = inspectProfilePreStart(link)
  assert.equal(linked.compatible, false)
  assert.ok(linked.issues.some(i => i.code === 'PROFILE_NOT_DIRECTORY'))
})

test('D-120. Live compatibility inspector detects READ_ONLY, PARTIAL, repair apps, and broken settings', async () => {
  const healthySession = {
    api: async path => {
      if (path === '/api/state') {
        return {
          view: 'management',
          diagnostic: null,
          applications: [{ key: 'k1', id: 'ai.longe.workbench', name: 'Agent 工作台', problem: null, installation: { state: 'active', diagnostic: null } }],
        }
      }
      return {}
    },
  }
  const ok = await inspectLiveCompatibility(healthySession)
  assert.equal(ok.compatible, true)
  assert.deepEqual(ok.issues, [])

  const brokenSession = {
    api: async path => {
      if (path === '/api/state') {
        return {
          view: 'management',
          diagnostic: 'PARTIAL',
          applications: [
            {
              key: 'k2',
              id: 'dev.longe.notes',
              name: '随记',
              problem: 'NOT_READY',
              installation: { state: 'repair', diagnostic: 'OUTDATED_MANIFEST' },
            },
          ],
        }
      }
      if (path === '/api/preferences') throw new LongeError('READ_ONLY', 'read only')
      return {}
    },
  }
  const res = await inspectLiveCompatibility(brokenSession, {
    oldState: {
      view: 'management',
      diagnostic: null,
      applications: [{ key: 'k2', id: 'dev.longe.notes', name: '随记', problem: null, installation: { state: 'active', diagnostic: null } }],
    },
  })
  assert.equal(res.compatible, false)
  const codes = new Set(res.issues.map(i => i.code))
  assert.ok(codes.has('PROFILE_PARTIAL'))
  assert.ok(codes.has('APP_NEEDS_REPAIR'))
  assert.ok(codes.has('APP_MOUNT_PROBLEM'))
  assert.ok(codes.has('SETTINGS_INCOMPATIBLE'))
  assert.ok(res.issues.every(i => i.newlyIntroduced === true))
})

test('D-120. Backup and clean preserve data accurately, list backups, and refuse unsafe paths', async t => {
  const dir = mkdtempSync(join(tmpdir(), 'longe-backup-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const profile = makeValidProfile(dir)
  const backupsDir = join(dir, 'backups')

  // Copy mode preserves original and creates readable backup.
  const copied = await backupProfile(profile, { backupBase: backupsDir, oldRevision: '1234567890abcdef', mode: 'copy' })
  assert.equal(copied.backedUp, true)
  assert.equal(existsSync(profile), true)
  assert.equal(readFileSync(join(copied.backupPath, 'workbench-sessions-v1', 'keep.txt'), 'utf8'), 'asset-data')
  assert.equal(listBackups(profile, backupsDir).length, 1)

  // Move mode archives original out of the way cleanly.
  const moved = await backupProfile(profile, { backupBase: backupsDir, oldRevision: 'abcdef1234567890', mode: 'move' })
  assert.equal(moved.backedUp, true)
  assert.equal(existsSync(profile), false)
  assert.equal(readFileSync(join(moved.backupPath, 'workbench-sessions-v1', 'keep.txt'), 'utf8'), 'asset-data')
  assert.equal(listBackups(profile, backupsDir).length, 2)

  // Clean removes profile directory safely.
  const fresh = makeValidProfile(dir)
  const cleaned = await cleanProfile(fresh)
  assert.equal(cleaned.cleaned, true)
  assert.equal(existsSync(fresh), false)

  // Unsafe paths are always rejected.
  await assert.rejects(backupProfile('/'), { code: 'INVALID_TARGET' })
  await assert.rejects(cleanProfile('/'), { code: 'INVALID_TARGET' })
})

test('D-120. Atomic release switch, rollback, and pruning always keep current and previous releases', t => {
  const installDir = mkdtempSync(join(tmpdir(), 'longe-releases-'))
  t.after(() => rmSync(installDir, { recursive: true, force: true }))
  const relBase = join(installDir, 'releases')
  const r1 = join(relBase, '20260101-r1')
  const r2 = join(relBase, '20260102-r2')
  const r3 = join(relBase, '20260103-r3')
  const r3Rebuild = join(relBase, '20260104-r3-rebuild')
  for (const [dir, rev] of [[r1, 'rev-1'], [r2, 'rev-2'], [r3, 'rev-3'], [r3Rebuild, 'rev-3']]) {
    mkdirSync(dir, { recursive: true })
    writeFileSync(join(dir, 'release.json'), JSON.stringify({ revision: rev }))
  }

  switchRelease(installDir, r1)
  assert.equal(realpathSync(join(installDir, 'current')), realpathSync(r1))
  switchRelease(installDir, r2)
  assert.equal(realpathSync(join(installDir, 'current')), realpathSync(r2))
  assert.equal(realpathSync(join(installDir, 'previous')), realpathSync(r1))
  switchRelease(installDir, r3)
  assert.equal(realpathSync(join(installDir, 'current')), realpathSync(r3))
  assert.equal(realpathSync(join(installDir, 'previous')), realpathSync(r2))

  // Force-rebuilding the same revision must NOT overwrite `previous` (still r2).
  switchRelease(installDir, r3Rebuild)
  assert.equal(realpathSync(join(installDir, 'current')), realpathSync(r3Rebuild))
  assert.equal(realpathSync(join(installDir, 'previous')), realpathSync(r2))

  // Prune removes r1 and r3 while retaining current (r3Rebuild) and previous (r2).
  const removed = pruneOldReleases(installDir, 0)
  assert.equal(removed.length, 2)
  assert.equal(existsSync(r1), false)
  assert.equal(existsSync(r3), false)
  assert.equal(existsSync(r2), true)
  assert.equal(existsSync(r3Rebuild), true)

  // Rollback restores r2.
  rollbackRelease(installDir)
  assert.equal(realpathSync(join(installDir, 'current')), realpathSync(r2))
  assert.equal(realpathSync(join(installDir, 'previous')), realpathSync(r3Rebuild))
})

test('D-120. Interactive incompatibility resolver enforces explicit choice and double confirmation for clean', async () => {
  const issues = [{ code: 'PROFILE_PARTIAL', summary: '部分旧应用无法加载', newlyIntroduced: true }]
  const logs = []
  const write = s => logs.push(s)

  // Non-interactive without flag never mutates data.
  const nonInteractive = await resolveIncompatibility({
    issues,
    profileHome: '/tmp/demo-profile',
    hasPrevious: true,
    policy: 'prompt',
    isTTY: false,
    write,
  })
  assert.equal(nonInteractive.action, 'unresolved')

  // Interactive default [Enter] selects backup (1).
  const pickDefault = await resolveIncompatibility({
    issues,
    profileHome: '/tmp/demo-profile',
    hasPrevious: true,
    policy: 'prompt',
    isTTY: true,
    ask: async () => '',
    write,
  })
  assert.equal(pickDefault.action, 'backup')

  // Interactive clean (2) requires typing "yes"; declining returns to menu.
  const answers = ['2', 'no', '3']
  const declineThenRollback = await resolveIncompatibility({
    issues,
    profileHome: '/tmp/demo-profile',
    hasPrevious: true,
    policy: 'prompt',
    isTTY: true,
    ask: async () => answers.shift(),
    write,
  })
  assert.equal(declineThenRollback.action, 'rollback')

  const confirmCleanAnswers = ['2', 'yes']
  const confirmClean = await resolveIncompatibility({
    issues,
    profileHome: '/tmp/demo-profile',
    hasPrevious: true,
    policy: 'prompt',
    isTTY: true,
    ask: async () => confirmCleanAnswers.shift(),
    write,
  })
  assert.equal(confirmClean.action, 'clean')

  const explicitKeep = await resolveIncompatibility({
    issues,
    profileHome: '/tmp/demo-profile',
    hasPrevious: false,
    policy: 'keep',
    isTTY: false,
    write,
  })
  assert.equal(explicitKeep.action, 'keep')
})

test('M18 #428: headless init, high-risk CLI confirmations, no-echo model key, project guards, linger hint & in-flight update guard', async () => {
  const { homedir } = await import('node:os')
  const base = mkdtempSync(join(homedir(), '.cache', 'longe-cli-m18-'))
  try {
    const profileHome = join(base, 'profile')
    mkdirSync(profileHome, { recursive: true })
    const keyPath = join(base, 'keys', 'master.key')

    // 1. Refuse temp directory master key & missing systemd credential (no silent fallback)
    assert.throws(
      () => initHeadlessVault({ profileHome, masterKeyPath: '/tmp/evil-master.key' }),
      err => err instanceof LongeError && err.code === 'BAD_INPUT',
    )
    assert.throws(
      () => initHeadlessVault({ profileHome, useSystemdCredential: true, env: {} }),
      err => err instanceof LongeError && err.code === 'NO_KEYCHAIN',
    )

    // 2. Valid init writes 0600 master.key, headless-config.json & cli-admin.key
    const initialized = initHeadlessVault({ profileHome, masterKeyPath: keyPath, env: {} })
    assert.equal(initialized.config.enabled, true)
    assert.ok(existsSync(keyPath))
    assert.ok(existsSync(initialized.cliAdminPath))

    // 3. High-risk daemon commands require interactive confirmation (rejected in non-TTY)
    const calls = []
    const fakeConnect = async () => ({
      api: async (path, body) => {
        calls.push({ path, body })
        if (path === '/api/daemon/enable') return { enabled: true, boundPort: 17311, listenerState: 'Listening' }
        if (path === '/api/daemon/pair') {
          return {
            codeBase32: 'ABCD-1234',
            hfp: 'a'.repeat(64),
            uri: 'longe://pair#pair=ABCD',
            browserUri: 'https://192.168.1.10:17311/#pair=ABCD',
            riskWarning: '自签风险警告：仅限可信局域网使用',
          }
        }
        if (path === '/api/daemon') {
          return {
            enabled: true,
            listenerState: 'Listening',
            devices: [],
            activeSessions: [{ deviceId: 'dev-1', deviceName: 'Phone', role: 'operator' }],
          }
        }
        return { ok: true, workspaceId: 'ws-1', name: 'proj-ok' }
      },
    })

    await assert.rejects(
      () => runDaemonCommand('enable', [], {}, { profileHome, connect: fakeConnect, isTTY: false, write: () => {}, writeErr: () => {} }),
      err => err instanceof LongeError && err.code === 'CONFIRMATION_REQUIRED',
    )
    await assert.rejects(
      () => runDaemonCommand('pair', [], { role: 'operator' }, { profileHome, connect: fakeConnect, isTTY: false, write: () => {}, writeErr: () => {} }),
      err => err instanceof LongeError && err.code === 'CONFIRMATION_REQUIRED',
    )
    await assert.rejects(
      () => runDaemonCommand('revoke', ['dev-1'], { compromised: true }, { profileHome, connect: fakeConnect, isTTY: false, write: () => {}, writeErr: () => {} }),
      err => err instanceof LongeError && err.code === 'CONFIRMATION_REQUIRED',
    )
    await assert.rejects(
      () => runDaemonCommand('disconnect-all', [], {}, { profileHome, connect: fakeConnect, isTTY: false, write: () => {}, writeErr: () => {} }),
      err => err instanceof LongeError && err.code === 'CONFIRMATION_REQUIRED',
    )

    // Interactive confirmation succeeds and --browser outputs risk warning + text QR
    let pairOut = ''
    await runDaemonCommand('pair', [], { role: 'operator', browser: true }, {
      profileHome,
      connect: fakeConnect,
      isTTY: true,
      ask: async () => 'yes',
      write: s => { pairOut += s },
      writeErr: () => {},
    })
    assert.match(pairOut, /自签风险警告/)
    assert.match(pairOut, /https:\/\/192\.168\.1\.10:17311\/#pair=ABCD/)
    assert.ok(renderTextQr('https://example.com').includes('█'))

    // 4. Model set-key strictly forbids CLI plaintext args & echoes zero plaintext
    await assert.rejects(
      () => runModelCommand('set-key', ['openai', 'sk-leaked-arg'], {}, { profileHome, connect: fakeConnect, write: () => {} }),
      err => err instanceof LongeError && err.code === 'USAGE',
    )
    await assert.rejects(
      () => runModelCommand('set-key', ['openai'], { key: 'sk-leaked-flag' }, { profileHome, connect: fakeConnect, write: () => {} }),
      err => err instanceof LongeError && err.code === 'USAGE',
    )
    let modelOut = ''
    await runModelCommand('set-key', ['openai'], { stdin: true }, {
      profileHome,
      connect: fakeConnect,
      readKey: async () => 'sk-super-secret-value-999',
      write: s => { modelOut += s },
    })
    assert.ok(!modelOut.includes('sk-super-secret-value-999'))

    // 5. Project add rejects /etc and symlinks
    const realProj = join(base, 'real-proj')
    mkdirSync(realProj, { recursive: true })
    const symProj = join(base, 'sym-proj')
    symlinkSync(realProj, symProj)
    await assert.rejects(
      () => runProjectCommand('add', ['/etc'], {}, { profileHome, connect: fakeConnect, write: () => {} }),
      err => err instanceof LongeError && err.code === 'DENIED',
    )
    await assert.rejects(
      () => runProjectCommand('add', [symProj], {}, { profileHome, connect: fakeConnect, write: () => {} }),
      err => err instanceof LongeError && err.code === 'BAD_INPUT',
    )

    // 6. Linux systemd Linger detection hints manual sudo command without ever invoking sudo
    const invoked = []
    const lingerNo = checkSystemdLinger({
      user: 'alice',
      platform: 'linux',
      run: (cmd, args) => { invoked.push([cmd, args]); return { status: 0, stdout: 'no\n' } },
    })
    assert.equal(lingerNo.supported, true)
    assert.equal(lingerNo.enabled, false)
    assert.match(lingerNo.hint, /sudo loginctl enable-linger alice/)
    assert.ok(invoked.every(([cmd]) => cmd !== 'sudo'))

    // 7. In-flight remote sessions block non-interactive update restart and pass when confirmed
    await assert.rejects(
      () => confirmInFlightBeforeUpdate({ profileHome, connect: fakeConnect, isTTY: false, write: () => {} }),
      err => err instanceof LongeError && err.code === 'CONFIRMATION_REQUIRED',
    )
    const updOk = await confirmInFlightBeforeUpdate({
      profileHome,
      connect: fakeConnect,
      isTTY: true,
      ask: async () => 'yes',
      write: () => {},
    })
    assert.equal(updOk.proceed, true)
    assert.equal(updOk.activeSessions, 1)
  } finally {
    rmSync(base, { recursive: true, force: true })
  }
})

test('M18 (#429): client CLI connect / hosts / host remove / host set-address flows', async () => {
  const hosts = []
  const calls = []
  const fakeConnect = async () => ({
    api: async (path, body) => {
      calls.push([path, body])
      if (path === '/api/remote-bridge/pair') {
        const added = {
          hostId: 'host-devpc-1',
          hostName: 'DevPC',
          address: 'https://192.168.1.20:17311',
          tlsMode: 'pinned',
          hfp: 'a'.repeat(64),
          role: 'operator',
          maxMode: 'ask',
          connectionState: 'connected',
        }
        hosts.push(added)
        return added
      }
      if (path === '/api/remote-bridge/hosts') return { hosts }
      if (path === '/api/remote-bridge/hosts/host-devpc-1/address') {
        hosts[0].address = 'https://' + body.address.replace(/^https?:\/\//, '')
        return hosts[0]
      }
      if (path === '/api/remote-bridge/hosts/host-devpc-1/remove') {
        hosts.length = 0
        return { ok: true }
      }
      return { ok: true }
    },
  })

  let out = ''
  const added = await runConnectCommand(
    ['longe://pair?addr=192.168.1.20:17311&tls=pinned&hfp=' + 'a'.repeat(64) + '#pair=ABCDEF'],
    { 'no-open': true },
    { profileHome: '/tmp/unused', connect: fakeConnect, write: s => { out += s }, writeErr: () => {} },
  )
  assert.equal(added.hostName, 'DevPC')
  assert.match(out, /已配对并保存远程主机：DevPC/)

  let listOut = ''
  const listed = await runHostsCommand({}, { profileHome: '/tmp/unused', connect: fakeConnect, write: s => { listOut += s } })
  assert.equal(listed.length, 1)
  assert.match(listOut, /DevPC/)

  let addrOut = ''
  const updated = await runHostManageCommand('set-address', ['DevPC', '10.0.0.9:17311'], {}, {
    profileHome: '/tmp/unused',
    connect: fakeConnect,
    write: s => { addrOut += s },
  })
  assert.equal(updated.address, 'https://10.0.0.9:17311')
  assert.match(addrOut, /无需重新配对/)

  let openedUi = false
  const found = await runConnectCommand(['DevPC'], {}, {
    profileHome: '/tmp/unused',
    connect: fakeConnect,
    openUi: async () => { openedUi = true },
    write: () => {},
    writeErr: () => {},
  })
  assert.equal(found.hostId, 'host-devpc-1')
  assert.equal(openedUi, true)

  let rmOut = ''
  await runHostManageCommand('remove', ['DevPC'], {}, {
    profileHome: '/tmp/unused',
    connect: fakeConnect,
    write: s => { rmOut += s },
  })
  assert.equal(hosts.length, 0)
  assert.match(rmOut, /已移除远程主机/)
})

test('M18 (#428): the CLI sends cli-admin.key only to a process that proves it holds the same key', async () => {
  const key = 'ab'.repeat(32)
  const instance = 'cd'.repeat(16)
  const record = JSON.stringify({ url: 'http://127.0.0.1:17310', port: 17310, instance })
  const read = path => String(path).endsWith('cli-admin.key') ? key + '\n' : record
  const connectWith = async prove => {
    const sent = []
    const send = async (_origin, path, opts = {}) => {
      sent.push(JSON.stringify(opts.headers || {}))
      if (path === '/health/live') return { ok: true, instance, ...prove(opts.headers['X-Longe-Challenge']) }
      return { ok: true }
    }
    try {
      const client = await connectCliAdmin('/profile', { read, send })
      await client.api('/api/daemon')
      return { sent }
    } catch (error) {
      return { sent, error }
    }
  }
  const proofOf = secret => nonce => ({ proof: createHmac('sha256', secret).update(`cli-admin:${nonce}:${instance}`).digest('hex') })

  const real = await connectWith(proofOf(key))
  assert.equal(real.error, undefined)
  assert.ok(real.sent.at(-1).includes(key))
  for (const [prove, code] of [
    [() => ({}), 'UNAUTHORIZED'],
    [() => ({ proof: 'not-hex' }), 'INVALID_TARGET'],
    [proofOf('ef'.repeat(32)), 'INVALID_TARGET'],
  ]) {
    const fake = await connectWith(prove)
    assert.equal(fake.error?.code, code)
    assert.equal(fake.sent.length, 1)
    assert.ok(!fake.sent[0].includes(key), 'the key must not reach an unproven process')
  }
})

test('M18 (#428): widening a device and admitting a waiting device both stop for the owner', async () => {
  const calls = []
  const waiting = { pairingId: 'p1', pendingDeviceName: 'Phone', pendingDeviceFingerprint: 'ff00', role: 'operator', maxMode: 'ask' }
  const connect = async () => ({
    api: async (path, body) => {
      calls.push([path, body])
      if (path === '/api/daemon') return { pendingPairing: waiting }
      if (path.endsWith('/update') && !body.confirmed) throw new LongeError('DENIED', '需要确认')
      return { ok: true }
    },
  })
  const run = (command, args, opts, answer) => runDaemonCommand(command, args, opts, {
    profileHome: '/profile', connect, isTTY: true, ask: async () => answer, write: () => {}, writeErr: () => {},
  })

  // "ask" looks harmless, yet it widens a device now held at less. Only the Host knows, and its refusal asks the owner.
  await assert.rejects(() => run('set-device', ['dev-1'], { 'max-mode': 'ask' }, 'no'))
  assert.deepEqual(calls.map(c => c[1].confirmed), [false])
  calls.length = 0
  await run('set-device', ['dev-1'], { 'max-mode': 'ask' }, 'yes')
  assert.deepEqual(calls.map(c => c[1].confirmed), [false, true])

  calls.length = 0
  await assert.rejects(() => run('confirm', ['p1'], {}, 'no'))
  await assert.rejects(() => run('confirm', ['other'], {}, 'yes'), { code: 'NOT_FOUND' })
  assert.ok(calls.every(c => c[0] === '/api/daemon'))
  await run('confirm', ['p1'], {}, 'yes')
  assert.deepEqual(calls.at(-1), ['/api/daemon/pair/p1/confirm', { approve: true }])
  await run('confirm', ['p1'], { reject: true }, 'no')
  assert.deepEqual(calls.at(-1), ['/api/daemon/pair/p1/confirm', { approve: false }])
})

test('M18 (#428): the pairing QR code is a real one', () => {
  // Both matrices were read back by OpenCV's decoder when these digests were recorded.
  for (const [text, size, digest] of [
    ['https://192.168.1.20:17311/#pair=ABCD', 29, 'fd9480cd3c90e075f97462365681a1ead313ec40e5706ccd3754d572e090b4b4'],
    ['x'.repeat(200), 53, '71ddfbc79101aebe329e96f941cecd5e8440af18575c5b44b1700da69a5e03d3'],
  ]) {
    const matrix = qrMatrix(text)
    assert.equal(matrix.length, size)
    const rows = matrix.map(row => Array.from(row, on => on ? 1 : 0).join('')).join('\n')
    assert.equal(createHash('sha256').update(rows).digest('hex'), digest)
  }
})

test('D-120 / D-145: syncSource and syncSubmodules initialize, advance, and repair submodules cleanly on clone, update, and re-exec handoff', t => {
  const dir = mkdtempSync(join(tmpdir(), 'longe-submodule-sync-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))

  const gitEnv = {
    ...process.env,
    GIT_AUTHOR_NAME: 'Longe Test',
    GIT_AUTHOR_EMAIL: 'test@longe.invalid',
    GIT_COMMITTER_NAME: 'Longe Test',
    GIT_COMMITTER_EMAIL: 'test@longe.invalid',
    GIT_CONFIG_COUNT: '1',
    GIT_CONFIG_KEY_0: 'protocol.file.allow',
    GIT_CONFIG_VALUE_0: 'always',
  }
  const git = (cwd, ...args) => {
    const res = spawnSync('git', args, { cwd, env: gitEnv, encoding: 'utf8' })
    assert.equal(res.status, 0, `git ${args.join(' ')} failed: ${res.stderr || res.stdout}`)
    return res.stdout.trim()
  }

  // 1. Create a local bare submodule repo with two commits (v1 and v2; v1 is non-tip to also test fallback past --depth 1).
  const subBare = join(dir, 'suban.git')
  const subSeed = join(dir, 'suban-seed')
  mkdirSync(subBare, { recursive: true })
  mkdirSync(subSeed, { recursive: true })
  git(subBare, 'init', '--bare', '-b', 'main')
  git(subSeed, 'init', '-b', 'main')
  git(subSeed, 'remote', 'add', 'origin', subBare)
  mkdirSync(join(subSeed, 'src', 'Suban.Core'), { recursive: true })
  writeFileSync(join(subSeed, 'src', 'Suban.Core', 'Suban.Core.csproj'), '<Project>v1</Project>\n')
  git(subSeed, 'add', '.')
  git(subSeed, 'commit', '-m', 'suban v1')
  const subV1 = git(subSeed, 'rev-parse', 'HEAD')
  git(subSeed, 'push', '-u', 'origin', 'main')

  writeFileSync(join(subSeed, 'src', 'Suban.Core', 'Suban.Core.csproj'), '<Project>v2</Project>\n')
  git(subSeed, 'add', '.')
  git(subSeed, 'commit', '-m', 'suban v2')
  const subV2 = git(subSeed, 'rev-parse', 'HEAD')
  git(subSeed, 'push', 'origin', 'main')

  // 2. Create a local bare main repo pinning vendor/suban at non-tip commit v1.
  const mainBare = join(dir, 'longe.git')
  const mainSeed = join(dir, 'longe-seed')
  mkdirSync(mainBare, { recursive: true })
  mkdirSync(mainSeed, { recursive: true })
  git(mainBare, 'init', '--bare', '-b', 'main')
  git(mainSeed, 'init', '-b', 'main')
  git(mainSeed, 'remote', 'add', 'origin', mainBare)
  mkdirSync(join(mainSeed, 'host', 'Longe.Host'), { recursive: true })
  writeFileSync(join(mainSeed, 'host', 'Longe.Host', 'Longe.Host.csproj'), '<Project />\n')
  git(mainSeed, 'submodule', 'add', subBare, 'vendor/suban')
  git(join(mainSeed, 'vendor', 'suban'), 'checkout', subV1)
  git(mainSeed, 'add', '.gitmodules', 'vendor/suban', 'host')
  git(mainSeed, 'commit', '-m', 'main pins suban v1')
  git(mainSeed, 'push', '-u', 'origin', 'main')

  // 3. Fresh clone via syncSource must populate vendor/suban at v1 (even though v1 is not tip) and keep worktree clean!
  const sourceDir = join(dir, 'managed-source')
  const synced1 = syncSource({ sourceDir, repoUrl: mainBare, branch: 'main', quiet: true, env: gitEnv })
  assert.equal(synced1.dirty, false)
  assert.equal(readFileSync(join(sourceDir, 'vendor', 'suban', 'src', 'Suban.Core', 'Suban.Core.csproj'), 'utf8'), '<Project>v1</Project>\n')
  assert.equal(git(join(sourceDir, 'vendor', 'suban'), 'rev-parse', 'HEAD'), subV1)

  // 4. Advance main repo submodule pointer to v2; incremental syncSource must update vendor/suban to v2 and stay clean!
  git(join(mainSeed, 'vendor', 'suban'), 'checkout', subV2)
  git(mainSeed, 'add', 'vendor/suban')
  git(mainSeed, 'commit', '-m', 'main advances suban to v2')
  git(mainSeed, 'push', 'origin', 'main')

  const synced2 = syncSource({ sourceDir, repoUrl: mainBare, branch: 'main', quiet: true, env: gitEnv })
  assert.equal(synced2.dirty, false)
  assert.equal(readFileSync(join(sourceDir, 'vendor', 'suban', 'src', 'Suban.Core', 'Suban.Core.csproj'), 'utf8'), '<Project>v2</Project>\n')
  assert.equal(git(join(sourceDir, 'vendor', 'suban'), 'rev-parse', 'HEAD'), subV2)

  // 5. Simulate an older `longe update` handoff (`--_source-ready`) where sourceDir was cloned without submodules:
  //    syncSubmodules must hydrate vendor/suban cleanly so the very first self-updating run succeeds!
  const legacySource = join(dir, 'legacy-handoff-source')
  git(dir, 'clone', '--depth', '1', '--branch', 'main', '--single-branch', mainBare, legacySource)
  assert.equal(existsSync(join(legacySource, 'vendor', 'suban', 'src', 'Suban.Core', 'Suban.Core.csproj')), false)
  assert.equal(syncSubmodules(legacySource, { quiet: true, env: gitEnv }), true)
  assert.equal(readFileSync(join(legacySource, 'vendor', 'suban', 'src', 'Suban.Core', 'Suban.Core.csproj'), 'utf8'), '<Project>v2</Project>\n')
  assert.equal(readSourceRevision(legacySource).dirty, false)
})
