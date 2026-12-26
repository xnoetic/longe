// Live cross-language WebCrypto initiator peer for .NET <-> Browser ES module relayE2E loopback test (D-21, #244).
import assert from 'node:assert/strict'
import {
  createInitiatorHandshake,
  decodeTunnelMessage,
  deriveRoutingTokenHex,
  encryptAuthMessage,
  encryptBusinessMessage
} from '../../web/relay-e2e.js'

const relayUrl = process.env.LONGE_RELAY_URL
const pairingCode = process.env.LONGE_PAIRING_CODE
const secretPrompt = process.env.LONGE_SECRET_PROMPT
const secretPath = process.env.LONGE_SECRET_PATH
const secretToken = process.env.LONGE_SECRET_TOKEN
const secretSse = process.env.LONGE_SECRET_SSE

const routingTokenHex = await deriveRoutingTokenHex(pairingCode)
const ws = new WebSocket(`${relayUrl}?routingToken=${routingTokenHex}&role=initiator`)

const queue = []
const waiters = []
let closed = false

ws.addEventListener('message', ev => {
  const envelope = JSON.parse(String(ev.data))
  assert.equal(envelope.routingToken, routingTokenHex)
  const raw = Uint8Array.from(Buffer.from(envelope.frame, 'base64'))
  if (waiters.length) waiters.shift()(raw)
  else queue.push(raw)
})
ws.addEventListener('close', () => {
  closed = true
  while (waiters.length) waiters.shift()(null)
})

function sendFrame(bytes) {
  ws.send(JSON.stringify({ routingToken: routingTokenHex, frame: Buffer.from(bytes).toString('base64') }))
}

function recvFrame() {
  if (queue.length) return Promise.resolve(queue.shift())
  if (closed) return Promise.resolve(null)
  return new Promise(resolve => waiters.push(resolve))
}

await new Promise((resolve, reject) => {
  ws.addEventListener('open', resolve, { once: true })
  ws.addEventListener('error', reject, { once: true })
})

const hs = await createInitiatorHandshake(pairingCode)
sendFrame(hs.createHello())
const hiResp = await recvFrame()
assert.ok(hiResp, 'missing HI_RESP')
const { okMessage, session } = await hs.acceptResponderHello(hiResp)
sendFrame(okMessage)

// 1. One-shot auth control frame (uncompressed)
sendFrame(await encryptAuthMessage(session, { type: 'auth', deviceId: 'dev-loopback-1', token: secretToken }))
const authOkDec = await session.decrypt(await recvFrame())
assert.equal(authOkDec.controlAuth, true)
assert.equal(authOkDec.compressed, false)
const authOk = decodeTunnelMessage(authOkDec.payload)
assert.equal(authOk.type, 'auth_ok')
assert.equal(authOk.scope, 'remote-restricted')

// 2. HTTP requests including large compressible response
for (let i = 0; i < 4; i++) {
  sendFrame(await encryptBusinessMessage(session, {
    type: 'http_req',
    id: `req-${i}`,
    method: 'POST',
    path: secretPath,
    headers: { 'content-type': 'application/json' },
    bodyBase64: Buffer.from(JSON.stringify({ prompt: secretPrompt, i })).toString('base64')
  }))
  const resDec = await session.decrypt(await recvFrame())
  const res = decodeTunnelMessage(resDec.payload)
  assert.equal(res.type, 'http_res')
  assert.equal(res.status, 200)
  const bodyText = Buffer.from(res.bodyBase64, 'base64').toString('utf8')
  if (i === 3) {
    assert.equal(resDec.compressed, true, 'large compressible response should be stateless raw deflated')
    assert.equal(bodyText, (secretPrompt + '|').repeat(80))
  } else {
    assert.equal(bodyText, `${secretPrompt}-${i}`)
  }
}

// 3. SSE stream
sendFrame(await encryptBusinessMessage(session, {
  type: 'http_req',
  id: 'sse-1',
  method: 'GET',
  path: secretPath,
  headers: { accept: 'text/event-stream' }
}))
const sseStart = decodeTunnelMessage((await session.decrypt(await recvFrame())).payload)
assert.equal(sseStart.type, 'sse_start')
assert.equal(sseStart.status, 200)
for (let c = 0; c < 5; c++) {
  const chunkMsg = decodeTunnelMessage((await session.decrypt(await recvFrame())).payload)
  assert.equal(chunkMsg.type, 'sse_chunk')
  assert.equal(chunkMsg.chunk, `data: ${secretSse}-${c}\n\n`)
}
const sseEnd = decodeTunnelMessage((await session.decrypt(await recvFrame())).payload)
assert.equal(sseEnd.type, 'sse_end')

// 4. n_r-bound one-shot revocation notice
const notice = await recvFrame()
assert.ok(notice, 'missing revocation notice')
const closeReason = await session.handleControlNotice(notice)
assert.equal(closeReason, 'revoked')
assert.equal(session.isClosed, true)

ws.close()
console.log('NODE_INTEROP_OK')
