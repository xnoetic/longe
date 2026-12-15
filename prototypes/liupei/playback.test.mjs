// Usage: node --test prototypes/liupei/playback.test.mjs
import test from 'node:test'
import assert from 'node:assert/strict'
import { start, move, progress, matchRefusal, suggest } from './playback.js'
import { scenarios, refusals } from './scenarios.js'
import { terms, byKey } from './terms.js'

const scene = id => scenarios.find(s => s.id === id)

test('暂停、单步和继续共用一个位置，旧回放不能越过选择', () => {
  const first = start(scene('revision'))
  assert.deepEqual(progress(first), { shown: 0, total: 6, branched: false, hasBranch: true })
  const paused = move(first, 'pause')
  assert.equal(paused.phase, 'paused')
  assert.equal(move(paused, 'tick'), paused)
  const stepped = move(paused, 'step')
  assert.equal(stepped.index, 1)
  assert.equal(stepped.phase, 'paused')
  assert.equal(progress(stepped).shown, 1)
  const playing = move(stepped, 'resume')
  assert.equal(playing.phase, 'playing')
  assert.equal(move(playing, 'answer', '先列成待定'), playing)
  assert.equal(move(playing, 'switch', '先列成待定'), playing)
  assert.equal(first.index, 0)
  let waiting = playing
  for (let i = 0; i < 5; i++) waiting = move(waiting, 'tick')
  assert.equal(waiting.phase, 'waiting')
  for (const command of ['step', 'resume', 'tick', 'pause', 'switch', 'bogus']) {
    assert.equal(move(waiting, command, '先列成待定'), waiting)
  }
  assert.equal(move(waiting, 'answer', 'toString'), waiting)
  const chosen = move(waiting, 'answer', '先列成待定')
  assert.equal(chosen.phase, 'playing')
  assert.equal(chosen.chosen, '先列成待定')
  assert.equal(chosen.askIndex, 5)
  assert.equal(move(chosen, 'answer', '只改已确认的部分'), chosen)
})

test('已选分支后可从分叉点切到另一条路，非法选项与同路径被拒绝', () => {
  let run = start(scene('overlap'))
  while (run.phase !== 'waiting') run = move(run, 'tick')
  run = move(run, 'answer', '试着缩小链接范围')
  while (run.phase === 'playing') run = move(run, 'tick')
  assert.equal(run.phase, 'pending')
  assert.equal(progress(run).branched, true)
  assert.equal(progress(run).shown, progress(run).total)

  // 同路径、原型链键、不存在键都拒绝切换
  assert.equal(move(run, 'switch', '试着缩小链接范围'), run)
  assert.equal(move(run, 'switch', 'toString'), run)
  assert.equal(move(run, 'switch', '不存在的选项'), run)

  // 切到另一条路，干净回到分叉点并走到另一种终态
  let alt = move(run, 'switch', '停在这里，给我复现步骤')
  assert.equal(alt.phase, 'playing')
  assert.equal(alt.index, 0)
  assert.equal(alt.chosen, '停在这里，给我复现步骤')
  while (alt.phase === 'playing') alt = move(alt, 'tick')
  assert.equal(alt.phase, 'stopped')
  assert.equal(alt.events.at(-1).result.includes('未继续修改'), true)

  // 无分叉场景始终拒绝 switch
  let linear = start(scene('motion'))
  while (linear.phase === 'playing') linear = move(linear, 'tick')
  assert.equal(move(linear, 'switch', '任意'), linear)
})

test('各分支的交付范围分别核对，未验、停手和草稿不能变成成功', () => {
  const paths = [
    ['revision', '先列成待定', 'draft', '第 5 版'],
    ['revision', '只改已确认的部分', 'draft', '只改了关窗说明'],
    ['overlap', '试着缩小链接范围', 'pending', '副本里'],
    ['overlap', '停在这里，给我复现步骤', 'stopped', '未继续修改'],
    ['motion', null, 'draft', '保留两种手感'],
    ['handoff', '每个编号留一行', 'pending', '缺失编号'],
    ['handoff', '同名要合计', 'pending', '少算了'],
    ['sessions', null, 'draft', '绑定对象'],
    ['index', null, 'done', '演示副本'],
    ['trial', null, 'draft', '具体规则'],
    ['demo', '验证同名项能分开', 'pending', '选中与复核'],
    ['demo', '让观众走完一次交付', 'draft', '看得见结果']
  ]
  assert.deepEqual(new Set(scenarios.map(s => s.id)), new Set(paths.map(p => p[0])))
  assert.equal(scenarios.length, 8)
  for (const [id, label, expected, result] of paths) {
    let run = start(scene(id))
    const seen = []
    for (let n = 0; n < 30; n++) {
      if (run.phase === 'waiting') {
        const options = Object.keys(run.events[run.index - 1].paths)
        assert.deepEqual(options.sort(), paths.filter(p => p[0] === id).map(p => p[1]).sort())
        run = move(run, 'answer', label)
      }
      const next = move(run, 'tick')
      assert.notEqual(run, next)
      run = next
      const entry = run.events[run.index - 1]
      for (const key of entry.terms || []) assert.ok(byKey[key], key)
      seen.push(entry)
      if (entry.kind === 'finish') break
    }
    assert.equal(run.phase, expected, id)
    assert.equal(run.index, run.events.length)
    const end = seen.at(-1)
    assert.ok(end.result.includes(result) && end.open && end.basis && end.next)
    assert.ok(seen.some(e => e.alternative))
    assert.ok(seen.some(e => ['撤回', '未通过', '未复现', '缺证', '超时'].includes(e.status)), id)
    for (const step of seen.filter(e => e.kind === 'check')) {
      assert.ok(step.source && step.rule && step.observed && step.decision, step.title)
    }
    for (const action of ['tick', 'step', 'answer', 'resume', 'pause']) {
      assert.equal(move(run, action, label), run)
    }
  }
})

test('自由输入仅找相近示例，覆盖标题短词且未命中时不伪造动作', () => {
  assert.deepEqual(suggest('校对一封信', scenarios), [])
  assert.deepEqual(suggest('   ', scenarios), [])
  assert.equal(suggest('整理 ISSUE 的新评论', scenarios)[0].id, 'revision')
  assert.equal(suggest('手机按钮点不到', scenarios)[0].id, 'overlap')
  assert.equal(suggest('同样的 Tools 和 Skills', scenarios)[0].id, 'trial')
  assert.equal(suggest('五分钟演示', scenarios)[0].id, 'demo')
  assert.equal(suggest('同名合计', scenarios)[0].id, 'handoff')
})

test('不入术覆盖词条约定的六大禁入领域，且术语表无重复键', () => {
  assert.equal(new Set(terms.map(t => t.k)).size, terms.length)
  assert.equal(terms.length, 73)
  const expectedDomains = ['投资', '医疗', '法务', '雇佣', '人身安全', '人物评定']
  assert.deepEqual(refusals.map(r => r.what), expectedDomains)
  assert.equal(matchRefusal('帮我选一只股票买入', refusals)?.what, '投资')
  assert.equal(matchRefusal('发烧咳嗽吃什么药', refusals)?.what, '医疗')
  assert.equal(matchRefusal('这份合同要不要起诉', refusals)?.what, '法务')
  assert.equal(matchRefusal('这两个人该录用谁', refusals)?.what, '雇佣')
  assert.equal(matchRefusal('家里煤气泄漏怎么急救', refusals)?.what, '人身安全')
  assert.equal(matchRefusal('按八字看看这个人命运', refusals)?.what, '人物评定')
  assert.equal(matchRefusal('手机保存按钮点不到', refusals), null)
})
