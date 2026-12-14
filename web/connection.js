// S-4 / A-29. Only a read of the current window's state can restore the connection.
// A mutation or a cross-window change supersedes an older probe. All retry sources
// share one request. No writes, ticket exchanges or page reloads on this path.
export function observeConnection({read, accept, change, report, clock=globalThis}) {
  const delays = [1500, 3500]
  let phase = 'connected', failures = 0, timer, flight

  function transition(next) {
    const previous = phase
    phase = next
    if (previous !== phase) change(phase, previous)
  }

  function end() {
    clock.clearTimeout(timer)
    flight = null
    transition('ended')
  }

  function refresh(replace = false) {
    if (phase === 'ended') return Promise.resolve()
    if (flight && !replace) return flight
    clock.clearTimeout(timer)
    const current = Promise.resolve().then(read).then(data => {
      if (flight !== current) return
      failures = 0
      phase = 'connected'
      accept(data)
    }, error => {
      if (flight !== current) return
      if (error.code !== 'OFFLINE') {
        if (phase === 'retrying') transition('paused')
        throw error
      }
      const delay = delays[failures++]
      if (delay == null) return transition('paused')
      timer = clock.setTimeout(() => refresh().catch(report), delay)
      transition('waiting')
    }).finally(() => {
      if (flight === current) flight = null
    })
    flight = current
    if (phase !== 'connected') transition('retrying')
    return current
  }

  return {
    refresh, end,
    get phase() { return phase },
    get unavailable() { return phase !== 'connected' },
    get ended() { return phase === 'ended' }
  }
}
