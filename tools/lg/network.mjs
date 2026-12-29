import { chmodSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { errors, home } from './client.mjs'
import { pack } from './local.mjs'

// R-6, R-77..R-81. Explains recent proxied application network requests and refusals from Host diagnostics.
export function explainRequests(diagnostics, state, appId, destId) {
  const apps = (state?.applications || []).filter(a => !appId || a.id === appId)
  const declared = apps.map(a => ({
    app: a.id,
    name: a.name,
    state: a.installation?.state,
    running: !!a.running,
    destinations: a.network || []
  }))
  const recent = (diagnostics?.recent || [])
    .filter(r => (!appId || r.appId === appId) && (!destId || r.destination === destId))
    .map(r => ({
      timestamp: r.timestamp,
      app: r.appId,
      name: r.appName,
      destination: r.destination,
      origin: r.origin,
      path: r.path,
      method: r.method,
      allowed: r.code === 'OK',
      code: r.code,
      route: r.route,
      detail: r.detail,
      reason: r.code === 'OK' ? '请求已通过宿主代发并成功返回。' : (errors[r.code] || '请求被宿主拒绝。')
    }))

  if (!recent.length) {
    return {
      action: 'request',
      app: appId || null,
      destination: destId || null,
      count: 0,
      reason: appId
        ? '本轮运行尚未记录该应用的联网请求。下方列出其清单已声明的目的地。'
        : '本轮运行尚未记录任何应用联网请求。',
      declared,
      recent: []
    }
  }
  const latest = recent.at(-1)
  return {
    action: 'request',
    app: appId || latest.app,
    destination: destId || latest.destination,
    allowed: latest.allowed,
    code: latest.code,
    reason: latest.reason,
    count: recent.length,
    latest,
    recent,
    declared
  }
}

const readerHtml = (version, destId, defaultPath) => `<!doctype html>
<meta charset="utf-8">
<title>联网示例 ${version}</title>
<style>
  body { font-family: system-ui, sans-serif; margin: 16px; line-height: 1.5; }
  button { margin: 4px 6px 4px 0; padding: 6px 12px; }
  pre { background: #f4f4f6; padding: 10px; border-radius: 6px; overflow: auto; }
</style>
<h1>联网示例 ${version}</h1>
<p>目的地编号：<code>${destId}</code></p>
<div>
  <button id="getOk">请求白名单路径</button>
  <button id="getBad">请求越界路径</button>
  <button id="getUndeclared">请求未声明目的地</button>
</div>
<pre id="out">就绪</pre>
<script>
const out = document.getElementById('out')
const run = async (dest, opts) => {
  try {
    const res = await window.Longe.request(dest, opts)
    out.textContent = JSON.stringify(res, null, 2)
  } catch (err) {
    out.textContent = (err.message || 'ERROR') + (err.detail ? '\\n' + err.detail : '')
  }
}
document.getElementById('getOk').onclick = () => run('${destId}', { path: '${defaultPath}', query: { q: 'longe' }, method: 'GET' })
document.getElementById('getBad').onclick = () => run('${destId}', { path: '/open/v1/../admin', method: 'GET' })
document.getElementById('getUndeclared').onclick = () => run('other', { path: '/open/v1/books', method: 'GET' })
window.Longe.ready()
</script>
`

const mockServerScript = `#!/usr/bin/env node
// M15 #330 local mock HTTP server + optional HTTP CONNECT proxy for developer-mode testing.
// Usage: node mock-server.mjs [port]
import http from 'node:http'

const port = Number(process.argv[2] || 17399)
const server = http.createServer((req, res) => {
  const url = new URL(req.url || '/', 'http://127.0.0.1:' + port)
  if (url.pathname === '/open/v1/books') {
    res.writeHead(200, {
      'Content-Type': 'application/json; charset=utf-8',
      'Set-Cookie': 'session=should-be-stripped; HttpOnly',
      'X-Request-Id': 'mock-req-1',
      'X-Private-Header': 'should-be-stripped'
    })
    res.end(JSON.stringify({
      ok: true,
      path: url.pathname,
      query: Object.fromEntries(url.searchParams.entries()),
      receivedCookie: req.headers.cookie || null,
      receivedHeaders: Object.keys(req.headers)
    }))
    return
  }
  if (url.pathname === '/open/v1/redirect') {
    res.writeHead(302, { Location: 'http://127.0.0.1:' + port + '/open/v1/books' })
    res.end('redirecting')
    return
  }
  if (url.pathname === '/open/v1/large') {
    res.writeHead(200, { 'Content-Type': 'text/plain; charset=utf-8' })
    res.end('x'.repeat(1024 * 1024 + 64))
    return
  }
  if (url.pathname === '/open/v1/slow') {
    setTimeout(() => {
      if (!res.writableEnded) {
        res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
        res.end(JSON.stringify({ slow: true }))
      }
    }, 5000)
    return
  }
  res.writeHead(404, { 'Content-Type': 'application/json; charset=utf-8' })
  res.end(JSON.stringify({ error: 'not_found', path: url.pathname }))
})

server.listen(port, '127.0.0.1', () => {
  process.stdout.write(JSON.stringify({ ready: true, origin: 'http://127.0.0.1:' + port }) + '\\n')
})
`

function writeFolder(dir, manifest, html) {
  mkdirSync(dir, { recursive: true, mode: 0o700 })
  writeFileSync(join(dir, 'longe-plugin.json'), JSON.stringify(manifest, null, 2) + '\n')
  writeFileSync(join(dir, manifest.entry), html)
}

// M15 #330. Synthetic network-enabled signed packages, widened upgrade package, loopback app folder,
// and runnable local mock server. Never installs, starts, or sends outbound requests.
export function networkSeed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-network-'))
  try {
    const stage1 = join(folder, 'stage-v1')
    const manifest1 = {
      packageId: 'dev.longe.network.reader',
      name: '联网示例',
      version: '1.0.0',
      kind: 'bundle',
      entry: 'index.html',
      contract: '>=1.0.0 <2.0.0',
      capabilities: ['data.read'],
      network: [
        {
          id: 'dengxia',
          origin: 'https://dengxia.ai',
          paths: ['/open/v1/'],
          methods: ['GET']
        }
      ]
    }
    writeFolder(stage1, manifest1, readerHtml('1.0.0', 'dengxia', '/open/v1/books'))
    const pkg1 = pack(stage1, join(folder, 'network-reader-1.0.0.longe'))
    rmSync(stage1, { recursive: true, force: true })

    const stage2 = join(folder, 'stage-v2')
    const manifest2 = {
      ...manifest1,
      version: '1.1.0',
      network: [
        {
          id: 'dengxia',
          origin: 'https://dengxia.ai',
          paths: ['/open/v1/', '/open/v2/'],
          methods: ['GET', 'POST']
        }
      ]
    }
    writeFolder(stage2, manifest2, readerHtml('1.1.0', 'dengxia', '/open/v1/books'))
    const pkg2 = pack(stage2, join(folder, 'network-reader-1.1.0.longe'))
    rmSync(stage2, { recursive: true, force: true })

    // Loopback test folder: requires developer mode + explicit allowlist entry http://127.0.0.1:17399 before packing.
    const loopbackFolder = join(folder, 'mock-loopback-app')
    const loopbackManifest = {
      packageId: 'dev.longe.network.mock',
      name: '本机假服务示例',
      version: '1.0.0',
      kind: 'bundle',
      entry: 'index.html',
      contract: '>=1.0.0 <2.0.0',
      capabilities: ['data.read'],
      network: [
        {
          id: 'mock',
          origin: 'http://127.0.0.1:17399',
          paths: ['/open/v1/'],
          methods: ['GET', 'POST']
        }
      ]
    }
    writeFolder(loopbackFolder, loopbackManifest, readerHtml('1.0.0', 'mock', '/open/v1/books'))

    const mockServer = join(folder, 'mock-server.mjs')
    writeFileSync(mockServer, mockServerScript)
    chmodSync(mockServer, 0o755)

    const publisher = createHash('sha256').update(readFileSync(join(home, 'author.spki'))).digest('hex')
    return {
      folder,
      publisher,
      packages: {
        base: { file: pkg1.file, version: '1.0.0', destination: 'https://dengxia.ai', expected: 'install' },
        widenedUpgrade: { file: pkg2.file, version: '1.1.0', expected: 'upgrade_with_network_reconfirm' }
      },
      loopbackSample: {
        folder: loopbackFolder,
        origin: 'http://127.0.0.1:17399',
        note: '先在「设置 → 应用管理 → 开发者模式」允许 http://127.0.0.1:17399，再打包或安装此文件夹。'
      },
      mockServer: {
        script: mockServer,
        command: `node ${mockServer} 17399`,
        endpoints: ['/open/v1/books', '/open/v1/redirect', '/open/v1/large', '/open/v1/slow']
      },
      installed: 0
    }
  } catch (error) {
    rmSync(folder, { recursive: true, force: true })
    throw error
  }
}
