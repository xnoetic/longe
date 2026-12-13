// The iframe has no origin, token, API URLs or persistent browser storage.
// After a one-time exchange it can only talk to its own host through this port.
const el = id => document.getElementById(id)
const editor = el('draft')
const narrow = matchMedia('(max-width:820px)')
let port, pending, saved, locked = false, version

function sidebar(open) {
  el('layout').classList.toggle('folded', !open && !narrow.matches)
  el('layout').classList.toggle('open', open && narrow.matches)
  document.querySelector('main').inert = narrow.matches && open
  el(open ? 'fold' : 'menu').focus()
}
el('menu').onclick = () => sidebar(true)
el('fold').onclick = el('shade').onclick = () => sidebar(false)
narrow.addEventListener('change', () => sidebar(!narrow.matches))
el('home').onclick = el('recent').onclick = () => {
  if (narrow.matches) sidebar(false)
  editor.focus()
}
document.addEventListener('keydown', ev => {
  if (ev.key === 'Escape' && el('layout').classList.contains('open')) sidebar(false)
  if (ev.key === 'Escape') port?.postMessage({ type:'escape' })
  if (ev.key === 'Enter' && (ev.metaKey || ev.ctrlKey) && !ev.isComposing && !el('save').disabled) {
    ev.preventDefault()
    el('editor').requestSubmit()
  }
})
el('export').onclick = () => port?.postMessage({ type:'export', text:editor.value })
el('reload').onclick = () => port?.postMessage({ type:'reload' })

function render() {
  const dirty = saved && editor.value !== saved.text
  el('save').disabled = !dirty || Boolean(pending) || locked
  el('export').disabled = !saved || editor.value.length === 0
  el('count').textContent = version === '2.0' ? Array.from(editor.value).length + ' 字' : ''
  el('status').textContent = locked ? '未写入' : pending ? '保存中…' : dirty ? '尚未保存'
    : saved?.revision ? '已保存到本机' : saved ? '仅保存在本机' : '正在打开草稿…'
  el('summary').textContent = saved?.title || '空白草稿'
  port?.postMessage({ type:'dirty', value:Boolean(dirty) })
}

function receive({ data }) {
  if (data.type === 'init' && !saved) {
    saved = openWorkbench(data.draft)
    version = data.version
    el('version').textContent = '工作台 ' + version
    editor.value = saved.text
    editor.disabled = false
  } else if (data.type === 'saved' && pending && pending.seq === data.seq) {
    saved = openWorkbench({ schema:1, text:pending.text, revision:data.revision })
    pending = null
    el('notice').hidden = true
  } else if (data.type === 'error') {
    pending = null
    locked = true
    el('notice').textContent = data.message + ' 可以先导出当前文字，再重新打开。'
    el('notice').hidden = false
    el('reload').hidden = false
  }
  render()
}
editor.oninput = render
el('editor').onsubmit = ev => {
  ev.preventDefault()
  if (!saved || pending || locked || el('save').disabled) return
  pending = { seq: saved.revision + 1, text:editor.value }
  port.postMessage({ type:'save', ...pending, revision:saved.revision })
  render()
}
window.addEventListener('message', ev => {
  if (port || ev.source !== parent || ev.data?.type !== 'bind' || !ev.ports[0]) return
  port = ev.ports[0]
  port.onmessage = receive
  port.postMessage({ type:'ready' })
})
render()
parent.postMessage({ type:'longe:workbench' }, '*')
