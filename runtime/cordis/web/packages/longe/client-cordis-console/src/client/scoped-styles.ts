import type { Context } from '@longe/cordis'

// CSS module evaluation records bytes only. DOM ownership begins at plugin apply.
const sheets = new Map<string, string>()

/** 由构建期 CSS module wrapper 登记，模块求值不创建 DOM。 */
export function registerModuleStyle(key: string, css: string): void { sheets.set(key, css) }

/** 每个 stylesheet 归 exact console scope，重挂与卸载都完整撤回。 */
export function installModuleStyles(ctx: Pick<Context, 'effect'>): void {
  for (const [key, css] of sheets) {
    ctx.effect(() => {
      const tag = document.createElement('style')
      tag.dataset.plugin = '@longe/client-cordis-console'
      tag.dataset.pluginCss = key
      tag.textContent = css
      document.head.append(tag)
      return () => { tag.remove() }
    }, `console: ${key} stylesheet`)
  }
}
