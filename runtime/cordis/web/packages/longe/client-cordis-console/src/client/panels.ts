import type { ConsolePanelRegistration, ConsolePanelRegistry } from './shared.js'

/**
 * 壳侧面板注册表实现。注册只收纯数据（key/标题/组件），`order` 决定 tab 顺序
 * （小值在前，同序按注册先后）——面板包激活时机不决定位置。
 * unregister 由 `ctx.effect` 的 cleanup 路径自动调用，面板卸载即摘。
 */
export function createPanelRegistry(): ConsolePanelRegistry {
  interface Entry { panel: ConsolePanelRegistration; order: number; seq: number }
  let entries: readonly Entry[] = []
  // useSyncExternalStore 的快照必须引用稳定：list 只在 entries 变化时重建。
  let published: readonly ConsolePanelRegistration[] = []
  let sequence = 0
  const listeners = new Set<() => void>()
  const notify = () => { for (const listener of listeners) listener() }
  const republish = () => { published = entries.map(entry => entry.panel); notify() }
  return {
    list: () => published,
    register(panel) {
      if (entries.some(entry => entry.panel.key === panel.key))
        throw new Error(`duplicate cordis console panel key: ${panel.key}`)
      const entry: Entry = { panel, order: panel.order ?? 100, seq: sequence++ }
      const index = entries.findIndex(existing =>
        existing.order > entry.order || (existing.order === entry.order && existing.seq > entry.seq))
      entries = index < 0 ? [...entries, entry] : [...entries.slice(0, index), entry, ...entries.slice(index)]
      republish()
      return () => {
        entries = entries.filter(existing => existing.panel.key !== panel.key)
        republish()
      }
    },
    subscribe(listener) { listeners.add(listener); return () => { listeners.delete(listener) } },
  }
}
