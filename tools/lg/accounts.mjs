import { chmodSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { home } from './client.mjs'
import { pack } from './local.mjs'

const accountAppHtml = (title, destId, slotId, defaultPath, method = 'GET') => `<!doctype html>
<meta charset="utf-8">
<title>${title}</title>
<style>
  body { font-family: system-ui, sans-serif; margin: 16px; line-height: 1.5; }
  button { margin: 4px 6px 4px 0; padding: 6px 12px; }
  pre { background: #f4f4f6; padding: 10px; border-radius: 6px; overflow: auto; }
</style>
<h1>${title}</h1>
<p>目的地：<code>${destId}</code> · 账户槽位：<code>${slotId}</code></p>
<div>
  <button id="status">查槽位状态</button>
  <button id="call">带令牌请求</button>
  <button id="echo">测试令牌回显拦截</button>
</div>
<pre id="out">就绪</pre>
<script>
const out = document.getElementById('out')
document.getElementById('status').onclick = async () => {
  try { out.textContent = JSON.stringify(await window.Longe.accountStatus('${slotId}'), null, 2) }
  catch (err) { out.textContent = (err.message || 'ERROR') + (err.detail ? '\\n' + err.detail : '') }
}
document.getElementById('call').onclick = async () => {
  try {
    const opts = { path: '${defaultPath}', method: '${method}', account: '${slotId}' }
    if ('${method}' === 'POST') opts.body = JSON.stringify({ sample: true })
    out.textContent = JSON.stringify(await window.Longe.request('${destId}', opts), null, 2)
  } catch (err) { out.textContent = (err.message || 'ERROR') + (err.detail ? '\\n' + err.detail : '') }
}
document.getElementById('echo').onclick = async () => {
  try {
    out.textContent = JSON.stringify(await window.Longe.request('${destId}', { path: '/open/v1/echo-body', method: 'GET', account: '${slotId}' }), null, 2)
  } catch (err) { out.textContent = (err.message || 'ERROR') + (err.detail ? '\\n' + err.detail : '') }
}
window.addEventListener('longe:account', () => { out.textContent = '账户状态已变化，请重新查询。' })
window.Longe.ready()
</script>
`

const fakeIdpAndServicesScript = `#!/usr/bin/env node
// M15 #331 local fake OAuth2/OIDC Identity Provider + Business Services A & B (RFC 8252 / 8707 / 9700).
// Enforces PKCE S256, single-use refresh token rotation, wrong client_id chain revocation,
// and exact OAuth2/OIDC RFC 8707/9700 error codes: invalid_target, invalid_scope, invalid_grant.
// Usage: node mock-idp-suite.mjs [idpPort=17401] [svcAPort=17402] [svcBPort=17403]
import http from 'node:http'
import { createHash, randomBytes } from 'node:crypto'

const idpPort = Number(process.argv[2] || 17401)
const svcAPort = Number(process.argv[3] || 17402)
const svcBPort = Number(process.argv[4] || 17403)
const idpOrigin = 'http://127.0.0.1:' + idpPort
const svcAOrigin = 'http://127.0.0.1:' + svcAPort
const svcBOrigin = 'http://127.0.0.1:' + svcBPort

const codes = new Map()
const tokenToChain = new Map()
const accessTokens = new Map()

const sha256B64Url = v => createHash('sha256').update(v, 'ascii').digest('base64url')
const randToken = p => p + '_' + randomBytes(16).toString('hex')

function readBody(req) {
  return new Promise(resolve => {
    const chunks = []
    req.on('data', c => chunks.push(c))
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')))
  })
}

const idp = http.createServer(async (req, res) => {
  const url = new URL(req.url || '/', idpOrigin)
  if (req.method === 'GET' && url.pathname === '/.well-known/openid-configuration') {
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({
      issuer: idpOrigin,
      authorization_endpoint: idpOrigin + '/authorize',
      token_endpoint: idpOrigin + '/token',
      revocation_endpoint: idpOrigin + '/revoke',
      userinfo_endpoint: idpOrigin + '/userinfo'
    }))
    return
  }
  if (req.method === 'GET' && url.pathname === '/authorize') {
    const clientId = url.searchParams.get('client_id') || ''
    const redirectUri = url.searchParams.get('redirect_uri') || ''
    const state = url.searchParams.get('state') || ''
    const challenge = url.searchParams.get('code_challenge') || ''
    const method = url.searchParams.get('code_challenge_method') || ''
    const scopes = (url.searchParams.get('scope') || '').split(/\\s+/).filter(Boolean)
    const resources = url.searchParams.getAll('resource').filter(Boolean)
    if (method !== 'S256' || !challenge || !clientId || !redirectUri) {
      res.writeHead(400, { 'Content-Type': 'text/plain; charset=utf-8' })
      res.end('invalid_authorize_request')
      return
    }
    const code = randToken('code')
    codes.set(code, { clientId, redirectUri, challenge, scopes, resources, used: false })
    const sep = redirectUri.includes('?') ? '&' : '?'
    res.writeHead(302, { Location: redirectUri + sep + 'code=' + encodeURIComponent(code) + '&state=' + encodeURIComponent(state) })
    res.end()
    return
  }
  if (req.method === 'POST' && url.pathname === '/token') {
    const form = new URLSearchParams(await readBody(req))
    const grantType = form.get('grant_type') || ''
    const clientId = form.get('client_id') || ''
    if (grantType === 'authorization_code') {
      const code = form.get('code') || ''
      const redirectUri = form.get('redirect_uri') || ''
      const verifier = form.get('code_verifier') || ''
      const resource = form.get('resource') || ''
      const stored = codes.get(code)
      if (!stored || stored.used || stored.clientId !== clientId || stored.redirectUri !== redirectUri ||
          sha256B64Url(verifier) !== stored.challenge) {
        res.writeHead(400, { 'Content-Type': 'application/json; charset=utf-8' })
        res.end(JSON.stringify({ error: 'invalid_grant' }))
        return
      }
      stored.used = true
      const rt = randToken('rt')
      const aud = resource || stored.resources[0] || idpOrigin
      const at = randToken('at_' + clientId)
      const chain = {
        clientId,
        approvedResources: new Set(stored.resources),
        approvedScopes: new Set(stored.scopes),
        currentRt: rt,
        usedRts: new Set(),
        revoked: false
      }
      tokenToChain.set(rt, chain)
      accessTokens.set(at, { clientId, aud, scopes: stored.scopes, sub: 'demo-user', name: '示例用户' })
      res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({
        access_token: at, token_type: 'Bearer', expires_in: 300,
        refresh_token: rt, scope: stored.scopes.join(' ')
      }))
      return
    }
    if (grantType === 'refresh_token') {
      const rt = form.get('refresh_token') || ''
      const resource = form.get('resource') || ''
      const reqScopes = (form.get('scope') || '').split(/\\s+/).filter(Boolean)
      const chain = tokenToChain.get(rt)
      if (!chain || chain.revoked || chain.usedRts.has(rt) || chain.currentRt !== rt || chain.clientId !== clientId) {
        if (chain) chain.revoked = true
        res.writeHead(400, { 'Content-Type': 'application/json; charset=utf-8' })
        res.end(JSON.stringify({ error: 'invalid_grant' }))
        return
      }
      if (resource && !chain.approvedResources.has(resource)) {
        res.writeHead(400, { 'Content-Type': 'application/json; charset=utf-8' })
        res.end(JSON.stringify({ error: 'invalid_target' }))
        return
      }
      if (reqScopes.some(s => !chain.approvedScopes.has(s))) {
        res.writeHead(400, { 'Content-Type': 'application/json; charset=utf-8' })
        res.end(JSON.stringify({ error: 'invalid_scope' }))
        return
      }
      chain.usedRts.add(rt)
      const nextRt = randToken('rt')
      chain.currentRt = nextRt
      tokenToChain.set(nextRt, chain)
      const at = randToken('at_' + clientId)
      accessTokens.set(at, { clientId, aud: resource, scopes: reqScopes, sub: 'demo-user', name: '示例用户' })
      res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({
        access_token: at, token_type: 'Bearer', expires_in: 300,
        refresh_token: nextRt, scope: reqScopes.join(' ')
      }))
      return
    }
    res.writeHead(400, { 'Content-Type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ error: 'unsupported_grant_type' }))
    return
  }
  if (req.method === 'POST' && url.pathname === '/revoke') {
    const form = new URLSearchParams(await readBody(req))
    const tok = form.get('token') || ''
    const cid = form.get('client_id') || ''
    const chain = tokenToChain.get(tok)
    if (chain && chain.clientId === cid) chain.revoked = true
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ revoked: true }))
    return
  }
  if (req.method === 'GET' && url.pathname === '/userinfo') {
    const auth = req.headers.authorization || ''
    const info = auth.startsWith('Bearer ') ? accessTokens.get(auth.slice(7).trim()) : null
    if (!info) { res.writeHead(401); res.end(); return }
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ sub: info.sub, name: info.name }))
    return
  }
  res.writeHead(404); res.end()
})

function makeBusinessServer(name, origin) {
  return http.createServer(async (req, res) => {
    const url = new URL(req.url || '/', origin)
    const auth = req.headers.authorization || ''
    const raw = auth.startsWith('Bearer ') ? auth.slice(7).trim() : ''
    const info = accessTokens.get(raw)
    if (!info) { res.writeHead(401); res.end(); return }
    if (info.aud !== origin) {
      res.writeHead(403, { 'Content-Type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ error: 'audience_mismatch', expected: origin, got: info.aud }))
      return
    }
    if (url.pathname === '/open/v1/echo-body') {
      res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ leaked: raw }))
      return
    }
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ ok: true, service: name, aud: info.aud, clientId: info.clientId, path: url.pathname }))
  })
}

const svcA = makeBusinessServer('service-a', svcAOrigin)
const svcB = makeBusinessServer('service-b', svcBOrigin)

Promise.all([
  new Promise(r => idp.listen(idpPort, '127.0.0.1', r)),
  new Promise(r => svcA.listen(svcAPort, '127.0.0.1', r)),
  new Promise(r => svcB.listen(svcBPort, '127.0.0.1', r))
]).then(() => {
  process.stdout.write(JSON.stringify({ ready: true, issuer: idpOrigin, serviceA: svcAOrigin, serviceB: svcBOrigin }) + '\\n')
})
`

function writeFolder(dir, manifest, html) {
  mkdirSync(dir, { recursive: true, mode: 0o700 })
  writeFileSync(join(dir, 'longe-plugin.json'), JSON.stringify(manifest, null, 2) + '\n')
  writeFileSync(join(dir, manifest.entry), html)
}

// M15 #331 (D-118, D-119). Generates synthetic signed packages for remote account slots + local fake IdP & business A/B suite.
export function accountsSeed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-accounts-'))
  try {
    const idpOrigin = 'https://id.example.com'
    const svcAOrigin = 'https://svc-a.example'
    const svcBOrigin = 'https://svc-b.example'

    const buildPkg = (slug, manifest, html) => {
      const stage = join(folder, 'stage-' + slug)
      writeFolder(stage, manifest, html)
      const packed = pack(stage, join(folder, slug + '.longe'))
      rmSync(stage, { recursive: true, force: true })
      return packed.file
    }

    const app1File = buildPkg('account-app-a1-1.0.0', {
      packageId: 'dev.longe.accounts.reader',
      name: '账户阅读示例',
      version: '1.0.0',
      kind: 'bundle',
      entry: 'index.html',
      contract: '>=1.0.0 <2.0.0',
      capabilities: ['data.read'],
      network: [{ id: 'svc-a', origin: svcAOrigin, paths: ['/open/v1/'], methods: ['GET'] }],
      accounts: [{
        id: 'main', issuer: idpOrigin, clientId: 'client-a', destination: 'svc-a',
        scopes: ['profile', 'books:read'], paths: ['/open/v1/books/'], methods: ['GET']
      }]
    }, accountAppHtml('账户阅读示例', 'svc-a', 'main', '/open/v1/books/1'))

    const app1UpgradedFile = buildPkg('account-app-a1-2.0.0', {
      packageId: 'dev.longe.accounts.reader',
      name: '账户阅读示例',
      version: '2.0.0',
      kind: 'bundle',
      entry: 'index.html',
      contract: '>=1.0.0 <2.0.0',
      capabilities: ['data.read'],
      network: [{ id: 'svc-a', origin: svcAOrigin, paths: ['/open/v1/'], methods: ['GET'] }],
      accounts: [{
        id: 'main', issuer: idpOrigin, clientId: 'client-b', destination: 'svc-a',
        scopes: ['profile', 'books:read'], paths: ['/open/v1/books/'], methods: ['GET']
      }]
    }, accountAppHtml('账户阅读示例 2.0', 'svc-a', 'main', '/open/v1/books/1'))

    const app2File = buildPkg('account-app-a2-1.0.0', {
      packageId: 'dev.longe.accounts.writer',
      name: '账户跨服写作示例',
      version: '1.0.0',
      kind: 'bundle',
      entry: 'index.html',
      contract: '>=1.0.0 <2.0.0',
      capabilities: ['data.read'],
      network: [{ id: 'svc-b', origin: svcBOrigin, paths: ['/open/v1/'], methods: ['POST'] }],
      accounts: [{
        id: 'main', issuer: idpOrigin, clientId: 'client-a', destination: 'svc-b',
        scopes: ['works:write'], paths: ['/open/v1/works/'], methods: ['POST']
      }]
    }, accountAppHtml('账户跨服写作示例', 'svc-b', 'main', '/open/v1/works/pub', 'POST'))

    const singleSiteFile = buildPkg('account-single-site-1.0.0', {
      packageId: 'dev.longe.accounts.single',
      name: '单站账户示例',
      version: '1.0.0',
      kind: 'bundle',
      entry: 'index.html',
      contract: '>=1.0.0 <2.0.0',
      capabilities: ['data.read'],
      network: [{ id: 'site', origin: svcAOrigin, paths: ['/open/v1/'], methods: ['GET'] }],
      accounts: [{
        id: 'main', clientId: 'single-site-client', destination: 'site',
        scopes: ['books:read'], paths: ['/open/v1/books/'], methods: ['GET']
      }]
    }, accountAppHtml('单站账户示例', 'site', 'main', '/open/v1/books/1'))

    const mockSuite = join(folder, 'mock-idp-suite.mjs')
    writeFileSync(mockSuite, fakeIdpAndServicesScript)
    chmodSync(mockSuite, 0o755)

    const publisher = createHash('sha256').update(readFileSync(join(home, 'author.spki'))).digest('hex')
    return {
      folder,
      publisher,
      packages: {
        readerClientA: { file: app1File, version: '1.0.0', issuer: idpOrigin, clientId: 'client-a', expected: 'install' },
        readerChangedClientId: { file: app1UpgradedFile, version: '2.0.0', issuer: idpOrigin, clientId: 'client-b', expected: 'upgrade_with_account_reconfirm' },
        crossServiceWriterClientA: { file: app2File, version: '1.0.0', issuer: idpOrigin, clientId: 'client-a', audience: svcBOrigin, expected: 'install_shared_client_incremental' },
        singleSiteOmittedIssuer: { file: singleSiteFile, version: '1.0.0', omittedIssuerDefaultsTo: svcAOrigin, expected: 'install' }
      },
      mockIdpSuite: {
        script: mockSuite,
        command: `node ${mockSuite} 17401 17402 17403`,
        allowlistOrigins: ['http://127.0.0.1:17401', 'http://127.0.0.1:17402', 'http://127.0.0.1:17403']
      },
      installed: 0
    }
  } catch (error) {
    rmSync(folder, { recursive: true, force: true })
    throw error
  }
}
