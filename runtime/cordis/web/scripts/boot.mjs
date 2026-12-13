// The console uses its own trusted developer entry. It is not part of the user-facing Host.
import { Context } from '@longe/cordis'

const { modules } = JSON.parse(document.getElementById('__LONGE_CLIENT_BOOT__').textContent)
const root = document.getElementById('root')
const ctx = new Context()
const plugins = []
let unmount
async function close() {
  unmount?.()
  unmount = undefined
  for (const plugin of plugins.splice(0).reverse()) await plugin.dispose()
}
try {
  for (const name of modules) {
    if (!/^(console|panels\/[a-z-]+)\.js$/.test(name)) throw new Error('Unexpected console module')
    const plugin = await import(new URL(name,import.meta.url).href)
    plugins.push(await ctx.plugin(plugin))
  }
  unmount = ctx.uiRenderer.mount(root)
  window.addEventListener('pagehide', e => { if (!e.persisted) void close() })
} catch {
  await close()
  root.textContent = '控制台未能启动，请检查当前服务及资源版本。'
  root.setAttribute('role','alert')
}
