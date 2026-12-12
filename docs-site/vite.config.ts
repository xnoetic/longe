import fs from "node:fs/promises"
import path from "path"
import react from "@vitejs/plugin-react"
import { defineConfig, type Plugin } from "vite"
import siteConfig from './site.config.json'
import { parseFrontMatter } from './src/lib/front-matter'

const DOC_META_QUERY = '?docmeta'

/**
 * `?docmeta`：把每篇 markdown 的 front matter 单独导成一个小模块，只含导航所需元数据。
 * 正文继续由 `?raw` 懒加载，所以全部文章的全文不进首包。
 */
function docMetaPlugin(): Plugin {
  return {
    name: 'docmeta',
    enforce: 'pre',
    async load(id) {
      if (!id.endsWith(DOC_META_QUERY)) return null
      const file = id.slice(0, -DOC_META_QUERY.length)
      if (!file.endsWith('.md')) return null
      this.addWatchFile(file)
      const source = await fs.readFile(file, 'utf8')
      const { meta } = parseFrontMatter(source)
      const order = Number(meta.order)
      const data = {
        title: meta.title?.trim() || undefined,
        description: meta.description ?? '',
        category: meta.category ?? '',
        order: meta.order && Number.isFinite(order) ? order : 999,
      }
      return `export default ${JSON.stringify(data)}`
    },
  }
}

/** index.html 里的 `%SITE_NAME%` 等占位，换成 site.config.json 的值（站名只在配置里写一次）。 */
function siteHtmlPlugin(): Plugin {
  const escapeHtml = (s: string) =>
    s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;')
  const values: Record<string, string> = {
    SITE_NAME: siteConfig.name,
    SITE_DESCRIPTION: siteConfig.description,
    THEME_COLOR_LIGHT: siteConfig.themeColor.light,
    THEME_COLOR_DARK: siteConfig.themeColor.dark,
  }
  return {
    name: 'site-html',
    transformIndexHtml: {
      order: 'pre',
      handler: (html) =>
        html.replace(/%([A-Z_]+)%/g, (match, key: string) =>
          key in values ? escapeHtml(values[key]) : match,
        ),
    },
  }
}

// https://vite.dev/config/
export default defineConfig({
  base: './',
  plugins: [docMetaPlugin(), siteHtmlPlugin(), react()],
  server: {
    port: 3000,
  },
  resolve: {
    alias: {
      "@": path.resolve(__dirname, "./src"),
    },
  },
})
