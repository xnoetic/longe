// R-31, R-36, R-39. One socket per window, opened only while a page here opens or wants interfaces or has a
// worker of its own to ask. It tells the Host which pages are there and carries their calls, answers and
// results. When it drops, the Host ends this window's pages; they are announced again on the next connection.
// No call is ever repeated.
const NAME = /^[\w.@-]{1,200}$/
const LIMIT = 64 * 1024
const MAX_CALLS = 256
const MAX_WAITING = 64
const encoder = new TextEncoder()

const refusal = (code, name) => Object.assign(new Error(code), { code }, name ? { interface: name } : {})

function text(value) {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) return null
  let result
  try { result = JSON.stringify(value) } catch { return null }
  return typeof result === 'string' && encoder.encode(result).length <= LIMIT ? result : null
}

export function createWiring({ session, ended, open = url => new WebSocket(url),
  address = 'ws://' + globalThis.location?.host + '/api/wiring/follow', clock = globalThis, changed = () => {} }) {
  const pages = new Map()
  let socket = null, live = false, attempts = 0, timer = null, sequence = 0

  function send(message) {
    if (!socket || (socket.readyState != null && socket.readyState !== 1)) return false
    try { socket.send(JSON.stringify(message)); return true } catch { return false }
  }

  function closeIdle() {
    if (timer != null) { clock.clearTimeout?.(timer); timer = null }
    attempts = 0
    const idle = socket
    socket = null
    live = false
    try { idle?.close() } catch { /* already closed */ }
  }

  function connect() {
    if (!pages.size || socket || timer != null || ended()) return
    const current = socket = open(address)
    current.onopen = () => { if (socket === current) send({ op: 'hello', session: session() }) }
    current.onmessage = ({ data }) => { if (socket === current) receive(JSON.parse(data)) }
    current.onclose = () => { if (socket === current) dropped() }
  }

  function dropped() {
    socket = null
    live = false
    // Whether a call reached the other application is unknown here. Say so instead of sending it again.
    for (const page of pages.values()) {
      page.waiting = []
      fail(page, 'OFFLINE')
    }
    if (!pages.size || ended()) return
    timer = clock.setTimeout(() => { timer = null; connect() }, Math.min(5000, 400 * 2 ** attempts++))
  }

  function fail(page, code) {
    const calls = [...page.calls.values()]
    page.calls.clear()
    for (const call of calls) call.reject(refusal(code, call.name))
  }

  function announce(page) {
    const { key, generation, token } = page.lease
    send({ op: 'attend', page: page.id, key, generation, token })
    if (page.ready) send({ op: 'ready', page: page.id })
    changed()
    for (const message of page.waiting.splice(0)) send(message)
  }

  function receive(frame) {
    if (frame.kind === 'hello') {
      live = true
      attempts = 0
      for (const page of pages.values()) announce(page)
      return
    }
    const page = pages.get(frame.page)
    if (!page) return
    if (frame.kind === 'refused') {
      page.waiting = []
      fail(page, frame.error)
      if (frame.error === 'DENIED') {
        pages.delete(frame.page)
        changed()
        if (!pages.size) closeIdle()
      }
      return
    }
    if (frame.kind === 'call') {
      page.deliver({ id: frame.id, interface: frame.interface, operation: frame.operation, input: JSON.parse(frame.input), callerIdentity: frame.callerIdentity ?? null })
      return
    }
    const call = page.calls.get(frame.id)
    if (frame.kind !== 'result' || !call) return
    page.calls.delete(frame.id)
    if (frame.error) call.reject(refusal(frame.error, call.name))
    else call.resolve(JSON.parse(frame.output))
  }

  function attend(lease, deliver) {
    const page = { id: 'page-' + String(++sequence), lease, deliver, ready: false, calls: new Map(), waiting: [], next: 0 }
    pages.set(page.id, page)
    if (live) announce(page)
    else connect()

    function request(message) {
      const name = message.interface
      if (!pages.has(page.id)) return Promise.reject(refusal('DENIED', name))
      if (ended()) return Promise.reject(refusal('OFFLINE', name))
      if (page.calls.size >= MAX_CALLS || (!live && page.waiting.length >= MAX_WAITING))
        return Promise.reject(refusal('UNAVAILABLE', name))
      return new Promise((resolve, reject) => {
        const id = ++page.next
        page.calls.set(id, { resolve, reject, name })
        const full = { ...message, page: page.id, id }
        if (live) send(full)
        else page.waiting.push(full)
      })
    }

    return {
      ready() {
        page.ready = true
        if (live && pages.has(page.id)) send({ op: 'ready', page: page.id })
        changed()
      },
      call(name, operation, input = {}, connection) {
        const body = text(input)
        if (![name, operation].every(value => typeof value === 'string' && NAME.test(value)) || body === null ||
            connection !== undefined && !(typeof connection === 'string' && NAME.test(connection)))
          return Promise.reject(refusal('BAD_INPUT'))
        return request({ op: 'call', interface: name, operation, input: body, ...(connection ? { connection } : {}) })
      },
      // R-39. This page's own worker. There is nobody to name and nothing to wire.
      worker(operation, input = {}) {
        const body = text(input)
        if (typeof operation !== 'string' || !NAME.test(operation) || body === null) return Promise.reject(refusal('BAD_INPUT'))
        return request({ op: 'worker', operation, input: body })
      },
      connections(name) {
        if (typeof name !== 'string' || !NAME.test(name)) return Promise.reject(refusal('BAD_INPUT'))
        return request({ op: 'connections', interface: name })
      },
      // No output means the application's own code failed. The caller learns that, not why.
      answer(id, output) {
        if (!live || !pages.has(page.id) || !Number.isSafeInteger(id)) return
        const body = output === null ? null : text(output)
        send({ op: 'answer', page: page.id, id, ...(body === null ? {} : { output: body }) })
      },
      leave() {
        if (!pages.delete(page.id)) return
        page.waiting = []
        fail(page, 'WIRING_ENDED')
        if (live) send({ op: 'leave', page: page.id })
        changed()
        if (pages.size) return
        // The last page here is gone. A page that opens next gets a connection of its own.
        closeIdle()
      }
    }
  }

  function renewSession() {
    if (!pages.size || ended()) return
    // R-68: rotate onto the fresh bearer token smoothly; active pages re-announce on hello without triggering 401.
    const prior = socket
    socket = null
    live = false
    if (prior) {
      prior.onopen = prior.onmessage = prior.onclose = null
      try { prior.close() } catch { /* already closed */ }
    }
    // A sent call loses its answer with the old connection. Unsent ones stay queued for the next hello.
    for (const page of pages.values()) {
      const unsent = new Set(page.waiting.map(message => message.id))
      for (const [id, call] of [...page.calls]) {
        if (unsent.has(id)) continue
        page.calls.delete(id)
        call.reject(refusal('OFFLINE', call.name))
      }
    }
    if (timer != null) { clock.clearTimeout?.(timer); timer = null }
    attempts = 0
    connect()
  }

  return { attend, renewSession }
}

// What an application page may send about wiring, in this window or a detached one. True when it was about wiring.
export function relayWiring(page, data, reply) {
  if (data?.leaving === true) { page?.leave(); return true }
  if (data?.provide === true) { page?.ready(); return true }
  if (Number.isSafeInteger(data?.answer)) { page?.answer(data.answer, data.failed === true ? null : data.output); return true }
  if (data?.operation !== 'wiring') return false
  if (!Number.isSafeInteger(data?.id)) return true
  if (!page) { reply({ error: 'INTERFACE_NOT_DECLARED' }); return true }
  const { interface: name, operation, input, connection } = data.text ?? {}
  const answered = data.revision === 'connections' ? page.connections(name) :
    data.revision === 'worker' ? page.worker(operation, input) : page.call(name, operation, input, connection)
  answered.then(value => reply({ value }), error => reply({ error: error.code || 'UNAVAILABLE', interface: error.interface }))
  return true
}
