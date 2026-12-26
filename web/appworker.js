// F-12, R-38 to R-43. An application's own background program as its owner sees it (T-51), and the two things
// only the owner does with it: try it again, and take its files. Every state is the Host's.
const states = { idle:'没在运行，用到时自动启动', running:'正在运行', held:'起不来' }
// T-53, T-54. Why the last start failed.
const problems = {
  exited:'启动后就退出了。',
  late:'10 秒内没有准备好。',
  program:'程序文件和签名对不上。',
  runtime:'没有找到 Longe 的运行时。',
  files:'没能准备好它要用的文件，可能是存储空间不足，或它的目录被改动过。'
}

export function createAppWorkers({ api,node,button,icon,notice,report,message,save,refresh,announce,opened,redraw,
  isEnded,isUnavailable }) {
  // By application: what this window is doing for it, then what came of it while its detail is open.
  const busy = new Set(), said = new Map()
  let watching = null, timer = 0, watchEpoch = 0

  function say(key,kind,text,bad = false) {
    said.set(key,{ kind,text,bad })
    if (opened(key)) return redraw()
    // Its detail is not on screen: the page behind says it.
    notice(text,bad)
    if (!busy.has(key)) said.delete(key)
  }
  async function run(app,kind,text,work) {
    if (busy.has(app.key)) return
    busy.add(app.key)
    say(app.key,kind,text)
    let came
    try { came = await work() }
    catch (error) {
      if (error.code === 'UNAUTHORIZED') throw error
      came = [message(error.code),true]
    } finally { busy.delete(app.key) }
    if (!isEnded()) say(app.key,kind,...came)
  }
  // R-40. One more try. The Host answers when it is up or has failed.
  const retry = app => run(app,'retry','正在重试…',async () => {
    const { state } = await api('worker/retry',{ key:app.key })
    announce()
    await refresh()
    return state === 'held' ? ['又试了一次，还是起不来。',true] : ['后台程序起来了，可以照常用。']
  })
  // R-43. The answer begins when the files are at rest. Until then the program finishes what it has in hand.
  const packing = '正在打包…'
  const exportFiles = app => run(app,'export',app.worker?.state === 'running' ? '正在等后台程序停下，停下以后打包…' : packing,async () => {
    const name = app.id + '.zip'
    let began = false
    try {
      save(await api('files/' + app.key,undefined,false,() => { began = true; say(app.key,'export',packing) }),name)
    } catch (error) {
      if (began && error.code === 'OFFLINE') return ['打包中途断了，没有导出。请再试一次。',true]
      throw error
    }
    return ['已导出 ' + name + '。']
  })
  function line({ text,bad }) {
    const p = node('p',text,bad ? 'warning' : '')
    p.setAttribute('role','status')
    return p
  }
  const outcome = (app,kind) => said.get(app.key)?.kind === kind ? line(said.get(app.key)) : null
  // Pressed while its work is going on. Disabling it for real would drop the keyboard focus.
  function pressed(b,app) {
    if (busy.has(app.key)) b.setAttribute('aria-disabled','true')
    return b
  }

  return {
    exportFiles,pressed,
    revision:app => [busy.has(app.key),said.get(app.key)],
    state:app => app.worker ? states[app.worker.state] : null,
    outcome:app => outcome(app,'export'),
    // T-54. Beside the name on a row.
    flag(app) {
      if (app.worker?.state !== 'held') return null
      const flag = node('span',null,'flag')
      flag.append(icon('alert'),node('span','后台程序起不来'))
      return flag
    },
    // At the top of the detail: why, and the owner's one more try with what came of it.
    note(app) {
      const came = outcome(app,'retry')
      if (app.worker?.state !== 'held') return came
      const box = node('div',null,'flagNote'), copy = node('div'), links = node('div',null,'links')
      links.append(pressed(button('重试',() => retry(app),'secondary'),app))
      copy.append(node('strong','后台程序起不来'),
        node('p',(problems[app.worker.problem] ?? '') + '连续三次都这样，Longe 不再自动试。页面照常能打开。'),links)
      if (came) { came.className = ''; copy.append(came) }
      box.append(icon('alert'),copy)
      return box
    },
    // R-38. It comes and goes by itself, so an open detail looks at once and then every few seconds.
    watch(app) {
      clearTimeout(timer)
      const epoch = ++watchEpoch
      if (!app.worker) { watching = null; return }
      const first = watching !== app.key
      watching = app.key
      timer = setTimeout(async () => {
        // While the connection is lost the window has its own pace for trying again.
        if (!document.hidden && !isUnavailable()) await refresh().catch(report)
        if (epoch === watchEpoch && watching === app.key && opened(app.key)) this.watch(app)
      },first ? 0 : 3000)
    },
    // The detail was closed. What is still going on is shown again when it is opened.
    closed() {
      clearTimeout(timer)
      watchEpoch++
      watching = null
      for (const key of [...said.keys()]) if (!busy.has(key)) said.delete(key)
    }
  }
}
