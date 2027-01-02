import { chmodSync, mkdirSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { home } from './client.mjs'

// M19 #443 (D-144, Host R-111..R-115, GitHub S-1..S-8).
// Idempotent synthetic GitHub demo dataset & deterministic loopback fake GitHub server
// (RFC 8628 Device Flow, ETag 304, read-only GraphQL, tiered writes, public/private repos).
// Zero real credentials, zero real github.com requests.

const fakeGitHubServerScript = `#!/usr/bin/env node
// M19 #443 deterministic loopback fake GitHub server (no real tokens, no external calls).
// Usage: node mock-github-server.mjs [port=17490]
import http from 'node:http'

const port = Number(process.argv[2] || 17490)
const origin = 'http://127.0.0.1:' + port
const etagMap = new Map([
  ['/repos/xnoetic/longe/pulls/433', '"longe-pr-433-v1"'],
  ['/user/installations', '"longe-inst-v1"']
])
const state = {
  user: { id: 17485381, login: 'demo-octocat', name: 'Demo Octocat' },
  devicePolls: 0,
  writeCalls: 0,
  comments: [
    { id: 101, user: { login: 'reviewer-a' }, created_at: '2027-01-02T01:00:00Z', body: '初审完成：检查了 **ETag 304** 与白名单清洗。' }
  ]
}

function readBody(req) {
  return new Promise(resolve => {
    const chunks = []
    req.on('data', c => chunks.push(c))
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')))
  })
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url || '/', origin)
  const json = (status, body, extraHeaders = {}) => {
    res.writeHead(status, {
      'Content-Type': 'application/json; charset=utf-8',
      'X-RateLimit-Remaining': '4980',
      'X-RateLimit-Reset': String(Math.floor(Date.now() / 1000) + 3600),
      ...extraHeaders
    })
    res.end(JSON.stringify(body))
  }

  if (req.method === 'POST' && url.pathname === '/login/device/code') {
    return json(200, {
      device_code: 'demo_device_code_001',
      user_code: 'DEMO-4430',
      verification_uri: 'https://github.com/login/device',
      expires_in: 900,
      interval: 1
    })
  }
  if (req.method === 'POST' && url.pathname === '/login/oauth/access_token') {
    state.devicePolls++
    return json(200, {
      access_token: 'ghu_demo_loopback_001',
      refresh_token: 'ghr_demo_loopback_001',
      expires_in: 28800,
      refresh_token_expires_in: 15897600,
      token_type: 'bearer',
      scope: ''
    })
  }
  if (req.method === 'GET' && url.pathname === '/user') {
    return json(200, state.user)
  }
  if (req.method === 'GET' && url.pathname === '/user/installations') {
    const etag = etagMap.get('/user/installations')
    if (req.headers['if-none-match'] === etag) {
      res.writeHead(304, { ETag: etag })
      return res.end()
    }
    return json(200, {
      total_count: 1,
      installations: [{ id: 9001, account: { login: 'xnoetic', type: 'Organization' }, repository_selection: 'selected' }]
    }, { ETag: etag })
  }
  if (req.method === 'GET' && url.pathname === '/repos/xnoetic/longe') {
    return json(200, { full_name: 'xnoetic/longe', visibility: 'public', private: false })
  }
  if (req.method === 'GET' && url.pathname === '/repos/xnoetic/private-notes') {
    return json(200, { full_name: 'xnoetic/private-notes', visibility: 'private', private: true })
  }
  if (req.method === 'GET' && url.pathname === '/repos/xnoetic/longe/pulls/433') {
    const etag = etagMap.get('/repos/xnoetic/longe/pulls/433')
    if (req.headers['if-none-match'] === etag) {
      res.writeHead(304, { ETag: etag })
      return res.end()
    }
    return json(200, {
      number: 433,
      title: '[M19] 白瓷 GitHub 应用与生态接线',
      state: 'open',
      merged: false,
      user: { login: 'demo-octocat', id: 17485381 },
      head: { sha: 'deadbeef44300001', ref: 'feat/m19-demo' },
      base: { ref: 'main' },
      body: '## 变更摘要\\n- RFC 8628 设备流\\n- 零网络分区缓存\\n- 封闭 7 动作通道',
      labels: [{ name: 'M19' }, { name: 'security' }]
    }, { ETag: etag })
  }
  if (req.method === 'GET' && url.pathname === '/repos/xnoetic/longe/issues/433/comments') {
    return json(200, state.comments)
  }
  if (req.method === 'POST' && url.pathname === '/repos/xnoetic/longe/issues/433/comments') {
    const raw = await readBody(req)
    let body = ''
    try { body = JSON.parse(raw).body || '' } catch {}
    state.writeCalls++
    const item = {
      id: 100 + state.comments.length + 1,
      user: { login: state.user.login },
      created_at: new Date().toISOString(),
      body,
      html_url: 'https://github.com/xnoetic/longe/issues/433#issuecomment-' + (100 + state.comments.length + 1)
    }
    state.comments.push(item)
    return json(201, item)
  }
  if (req.method === 'POST' && url.pathname === '/graphql') {
    return json(200, {
      data: {
        viewer: { login: state.user.login },
        search: {
          nodes: [
            {
              __typename: 'PullRequest',
              number: 433,
              title: '[M19] 白瓷 GitHub 应用与生态接线',
              state: 'OPEN',
              updatedAt: '2027-01-02T06:00:00Z',
              author: { login: 'demo-octocat' },
              repository: { nameWithOwner: 'xnoetic/longe', visibility: 'PUBLIC' },
              headRefOid: 'deadbeef44300001'
            }
          ]
        }
      }
    })
  }
  return json(404, { message: 'Not Found' })
})

server.listen(port, '127.0.0.1', () => {
  process.stdout.write(JSON.stringify({ ready: true, origin, port }) + '\\n')
})
`

export function githubSeed() {
  const dir = join(home, 'samples', 'github')
  mkdirSync(dir, { recursive: true })

  const serverPath = join(dir, 'mock-github-server.mjs')
  writeFileSync(serverPath, fakeGitHubServerScript)
  chmodSync(serverPath, 0o755)

  const dataset = {
    schema: 1,
    milestone: 'M19',
    synthetic: true,
    note: '合成演示数据（零真实凭据、零真实 github.com 出网）。配合开发者模式 LONGE_DEV_ORIGIN_MAP 使用。',
    mockOriginDefault: 'http://127.0.0.1:17490',
    devOriginMapExample: 'https://github.com=http://127.0.0.1:17490;https://api.github.com=http://127.0.0.1:17490',
    samplePointers: [
      'longe://github/xnoetic/longe/pull/433',
      'longe://github/xnoetic/private-notes/pull/7'
    ],
    sampleActivityDay: {
      date: '2027-01-02',
      entries: [
        {
          kind: 'pr',
          host: 'github.com',
          repo: 'xnoetic/longe',
          number: 433,
          title: '[M19] 白瓷 GitHub 应用与生态接线',
          state: 'open',
          visibility: 'public',
          timestamp: '2027-01-02T06:00:00Z'
        },
        {
          kind: 'commit',
          host: 'github.com',
          repo: 'xnoetic/private-notes',
          sha: '1111222233334444555566667777888899990000',
          title: 'Private repo metadata-only activity sample',
          visibility: 'private',
          timestamp: '2027-01-02T07:30:00Z'
        }
      ]
    }
  }
  const datasetPath = join(dir, 'dataset.json')
  writeFileSync(datasetPath, JSON.stringify(dataset, null, 2) + '\n')

  return {
    directory: dir,
    mockServer: serverPath,
    dataset: datasetPath,
    idempotent: true,
    next: `node "${serverPath}" 17490`
  }
}
