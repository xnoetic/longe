import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { existsSync, lstatSync, realpathSync } from 'node:fs'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import { root } from '../../tools/lg/client.mjs'

// Only the parity lane selects a binary. Keep production and ./lg startup free of test overrides.
const output = join(root, 'artifacts', 'verification')
const candidate = process.env.LONGE_TEST_PARITY_TREE
const mode = process.env.LONGE_TEST_PARITY_MODE
if (candidate !== undefined || mode !== undefined) {
  assert.match(candidate, /^host-parity-[a-z0-9_]+$/)
  assert.ok(mode === 'jit' || mode === 'aot')
}
export const report = mode ? join(output, 'shiye-' + mode) : output
export const variant = mode ? ' [' + mode + ']' : ''

// Prestart the exact release Host in a new development profile. The real launcher must connect
// to that process. A silent fallback to the Debug Host invalidates these checks.
export async function launchShiyeHost(env, run) {
  const entry = './desktop/应用管理.command'
  if (!mode) return { origin: run(entry).origin, stop: () => run('bash', 'build/local.sh', 'down') }
  const dir = join(realpathSync(output), candidate)
  const stat = lstatSync(dir)
  assert.ok(stat.isDirectory() && stat.uid === process.getuid() && !(stat.mode & 0o077))
  const file = join(dir, mode, mode === 'jit' ? 'Longe.Host.dll' : 'Longe.Host')
  assert.equal(realpathSync(file), file)
  assert.ok(lstatSync(file).isFile())
  assert.ok(!existsSync(env.LONGE_DEV_HOME))
  const revision = crypto.randomUUID()
  const isolated = { ...env, LONGE_REVISION: revision, LONGE_NODE: process.execPath, LONGE_DEV_PORT: '0',
    DOTNET_ENVIRONMENT: 'Development', ASPNETCORE_ENVIRONMENT: 'Development', ASPNETCORE_URLS: '', DOTNET_URLS: '' }
  const options = { cwd: root, env: isolated, stdio: 'ignore' }
  execFileSync('dotnet', ['host/Longe.Migrate/bin/Debug/net10.0/Longe.Migrate.dll', 'init'], options)
  const proc = mode === 'jit' ? spawn('dotnet', [file], options) : spawn(file, [], options)
  let failure
  proc.on('error', e => { failure = e })
  const done = new Promise(resolve => proc.once('close', resolve))
  async function reap() {
    if (proc.exitCode === null && proc.signalCode === null && proc.pid) proc.kill('SIGKILL')
    await done
  }
  try {
    const until = Date.now() + 45000
    while (true) {
      if (failure) throw failure
      assert.ok(proc.exitCode === null && proc.signalCode === null && Date.now() < until, 'Parity Host did not become ready')
      if (existsSync(join(env.LONGE_DEV_HOME, 'endpoint.json'))) {
        let state
        try { state = run('./lg', 'status') } catch { /* endpoint may precede readiness */ }
        if (state?.ready) {
          assert.equal(state.revision, revision)
          break
        }
      }
      await delay(75)
    }
    const opened = run(entry)
    assert.ok(opened.reused && opened.revision === revision)
    return { origin: opened.origin, async stop() {
      try {
        assert.equal(run('./lg', 'status').revision, revision)
        run('bash', 'build/local.sh', 'down')
        assert.equal(await Promise.race([done, delay(10000, 'timeout', { ref: false })]), 0)
      } finally { await reap() }
    } }
  } catch (error) {
    await reap()
    throw error
  }
}
