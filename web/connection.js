// S-4 / A-29. Only a read of the current window's state can restore the connection.
// A mutation or a cross-window change supersedes an older probe. All retry sources
// share one request. No writes, ticket exchanges or page reloads on this path.
const CONNECTION_TRANSITIONS = Object.freeze({
  connected: new Set(['waiting', 'ended']),
  waiting: new Set(['retrying', 'ended']),
  retrying: new Set(['connected', 'waiting', 'paused', 'ended']),
  paused: new Set(['retrying', 'ended']),
  ended: new Set()
})

export function observeConnection({read, accept, change, report, clock=globalThis}) {
  const delays = [1500, 3500]
  let phase = 'connected', failures = 0, timer = null, flight = null

  function clearTimer() {
    if (timer == null) return
    clock.clearTimeout(timer)
    timer = null
  }

  function transition(next, notify = true) {
    if (phase === next) return false
    if (!CONNECTION_TRANSITIONS[phase]?.has(next)) return false
    const previous = phase
    phase = next
    if (notify) change(phase, previous)
    return true
  }

  function end() {
    if (phase === 'ended') return
    clearTimer()
    flight = null
    transition('ended')
  }

  function refresh(replace = false) {
    if (phase === 'ended') return Promise.resolve()
    if (flight && !replace) return flight
    clearTimer()
    const current = Promise.resolve().then(read).then(data => {
      if (flight !== current || phase === 'ended') return
      failures = 0
      transition('connected', false)
      accept(data)
    }, error => {
      if (flight !== current || phase === 'ended') return
      if (error.code !== 'OFFLINE') {
        if (phase === 'retrying') transition('paused')
        throw error
      }
      const delay = delays[failures++]
      if (delay == null) return transition('paused')
      timer = clock.setTimeout(() => {
        timer = null
        return refresh().catch(report)
      }, delay)
      transition('waiting')
    }).finally(() => {
      if (flight === current) flight = null
    })
    flight = current
    if (phase === 'waiting' || phase === 'paused') transition('retrying')
    return current
  }

  return {
    refresh, end,
    get phase() { return phase },
    get unavailable() { return phase !== 'connected' },
    get ended() { return phase === 'ended' }
  }
}
