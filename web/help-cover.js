// One offline example with two views. Nothing here can access a model, an app or a user's files.
export function mountHelpCover(reader, detail, search) {
  const get = id => reader.querySelector('#' + id)
  const cover = get('helpCover'), title = get('coverTitle')
  const agent = get('coverAgent'), design = get('coverDesign'), source = get('coverSource')
  const intervals = get('coverIntervals'), motion = get('coverMotion')
  const reduced = matchMedia('(prefers-reduced-motion: reduce)')
  // Explicit scene mode: 'agent' | 'rules'
  let scene = 'agent', withGap = false, evidence = false

  function setMotion(on) {
    cover.dataset.motion = String(on)
    motion.setAttribute('aria-pressed',String(on))
    motion.title = on ? '关闭动效' : '开启动效'
  }
  setMotion(!reduced.matches)
  reduced.addEventListener('change',() => setMotion(!reduced.matches))
  motion.onclick = () => setMotion(cover.dataset.motion !== 'true')

  function showResult() {
    const rules = scene === 'rules'
    const gap = !rules || withGap
    const time = gap ? '10:10' : '10:00'
    get('coverChart').classList.toggle('noGap',!gap)
    get('coverTime').textContent = time + ' 开始'
    get('coverResult').textContent = rules ?
      '10:09 ' + (gap ? '不能发布，还差 1 分钟。' : '可以发布。') :
      '文稿最早可在 ' + time + ' 发布。'
    get('coverNote').textContent = rules ?
      '10:00 审核通过，最早 ' + time + ' 可发布。' :
      'Longe Agent 的草稿，尚未写入文件。'
    get('coverNote').hidden = !rules && evidence
    get('coverEvidence').hidden = rules || !evidence
    source.setAttribute('aria-expanded',String(evidence))
    source.lastElementChild.textContent = evidence ? '收起依据' : '核对依据'
    intervals.firstElementChild.setAttribute('aria-pressed',String(!withGap))
    intervals.lastElementChild.setAttribute('aria-pressed',String(withGap))
  }
  function selectScene(showRules) {
    scene = showRules ? 'rules' : 'agent'
    const rules = scene === 'rules'
    agent.setAttribute('aria-pressed',String(!rules))
    design.setAttribute('aria-pressed',String(rules))
    title.firstElementChild.textContent = rules ? '把模糊的要求' : '让 Agent 写初稿，'
    title.lastElementChild.textContent = rules ? '变成可验收的规则。' : '你来核对结果。'
    get('coverSummary').textContent = rules ?
      '审核后「稍等片刻」是多久？调一下间隔，看看同一篇文稿能否发布。' :
      '在工作台选好材料，Longe Agent 会标出出处。你可以对照原文，确认后再保存。'
    get('coverQuestion').textContent = rules ? '文稿能在 10:09 发布吗？' : '请按最新规范整理发布流程。'
    source.hidden = rules
    intervals.hidden = !rules
    showResult()
  }
  source.onclick = () => { evidence = !evidence; showResult() }
  intervals.firstElementChild.onclick = () => { withGap = false; showResult() }
  intervals.lastElementChild.onclick = () => { withGap = true; showResult() }
  agent.onclick = () => selectScene(false)
  design.onclick = () => selectScene(true)
  get('coverDetails').onclick = event => {
    if (scene === 'rules') detail.open('terms',event.currentTarget,withGap ? 10 : 0)
    else detail.open('agent',event.currentTarget)
  }
  get('coverStart').onclick = event => detail.open('start',event.currentTarget)
  get('coverSearch').onclick = event => {
    detail.open('start',event.currentTarget)
    search.focus()
  }
  selectScene(false)

  function show({ focus = true } = {}) {
    reader.dataset.view = 'intro'
    if (!reader.open) {
      const inline = reader.classList.contains('embeddedHelp') || reader.classList.contains('detachedHelp')
      if (inline && typeof reader.show === 'function') reader.show()
      else reader.showModal()
    }
    cover.scrollTop = 0
    if (focus) title.focus({preventScroll:true})
  }
  return {show}
}
