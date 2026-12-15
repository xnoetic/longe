// 仅控制预写会话的播放。状态是页面位置，不是任务已执行的证明。
export function start(scene) {
  return { scene, phase: 'playing', events: scene.events, index: 0, askIndex: null, chosen: null }
}

// 一次只交付一个事件。拒绝的操作返回原对象，旧计时器不能推进新场景。
export function move(current, action, answer) {
  const { scene, phase, events, index, askIndex, chosen } = current
  if (action === 'pause' && phase === 'playing') return { ...current, phase: 'paused' }
  if (action === 'resume' && phase === 'paused') return { ...current, phase: 'playing' }
  if (action === 'answer' && phase === 'waiting') {
    const paths = events[index - 1].paths
    if (!Object.hasOwn(paths, answer)) return current
    return { ...current, phase: 'playing', events: paths[answer], index: 0, askIndex: index - 1, chosen: answer }
  }
  // 允许在已选分支后，回到同一分叉点切换另一条预写路线。
  if (action === 'switch' && askIndex != null) {
    const ask = scene.events[askIndex]
    if (!ask || ask.kind !== 'ask' || !Object.hasOwn(ask.paths, answer) || answer === chosen) return current
    return { ...current, phase: 'playing', events: ask.paths[answer], index: 0, chosen: answer }
  }
  if (action !== 'tick' && action !== 'step') return current
  if (phase !== 'playing' && !(phase === 'paused' && action === 'step')) return current
  const event = events[index]
  if (!event) return current
  let next = action === 'step' ? 'paused' : 'playing'
  if (event.kind === 'ask') next = 'waiting'
  if (event.kind === 'finish') next = event.state
  return { ...current, phase: next, index: index + 1 }
}

// 返回当前已播步数与当前路径总步数，用于状态栏进度展示。
export function progress(current) {
  const base = current.askIndex != null ? current.askIndex + 1 : 0
  return {
    shown: base + current.index,
    total: base + current.events.length,
    branched: current.askIndex != null,
    hasBranch: current.askIndex == null && current.events.some(e => e.kind === 'ask')
  }
}

// 检查是否属于「不入术」领域（医疗、法务、投资、雇佣、人身安全、人物评定）。
export function matchRefusal(text, refusals) {
  const query = text.trim().toLowerCase()
  if (!query) return null
  return refusals.find(r => r.keys.some(k => query.includes(k.toLowerCase()))) || null
}

// 只推荐预写示例。输入不作为示例的事实、回复或授权。
export function suggest(text, scenarios) {
  const query = text.trim().toLowerCase()
  if (!query) return []
  return scenarios
    .map(scene => {
      const label = scene.label.toLowerCase()
      let score = 0
      if (label === query || (query.length >= 2 && label.includes(query)) || query.includes(label)) score += 3
      for (const raw of scene.keys) {
        const k = raw.toLowerCase()
        if (query.includes(k)) score += 2
        else if (query.length >= 2 && k.includes(query)) score += 1
      }
      return { scene, score }
    })
    .filter(item => item.score > 0)
    .sort((a, b) => b.score - a.score)
    .slice(0, 3)
    .map(item => item.scene)
}
