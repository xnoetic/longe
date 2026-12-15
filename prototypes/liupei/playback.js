// 仅控制预写会话的播放。状态是页面位置，不是任务已执行的证明。
export function start(scene) {
  return { scene, phase: 'playing', events: scene.events, index: 0 }
}

// 一次只交付一个事件。拒绝的操作返回原对象，旧计时器不能推进新场景。
export function move(current, action, answer) {
  const { phase, events, index } = current
  if (action === 'pause' && phase === 'playing') return { ...current, phase: 'paused' }
  if (action === 'resume' && phase === 'paused') return { ...current, phase: 'playing' }
  if (action === 'answer' && phase === 'waiting') {
    const paths = events[index - 1].paths
    if (!Object.hasOwn(paths, answer)) return current
    return { ...current, phase: 'playing', events: paths[answer], index: 0 }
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

// 只推荐预写示例。输入不作为示例的事实、回复或授权。
export function suggest(text, scenarios) {
  const query = text.trim().toLowerCase()
  return scenarios
    .map(scene => ({ scene, score: scene.keys.filter(k => query.includes(k.toLowerCase())).length }))
    .filter(item => item.score > 0)
    .sort((a, b) => b.score - a.score)
    .slice(0, 3)
    .map(item => item.scene)
}
