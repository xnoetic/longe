/**
 * 平铺键值对 front matter（`key: value`，逐行）解析。
 *
 * 单独成文件是为了让 `vite.config.ts` 里的 `?docmeta` 插件也能复用同一份解析逻辑，
 * 而不必把 markdown-it / highlight.js 拖进构建配置。
 */
export function parseFrontMatter(raw: string): { body: string; meta: Record<string, string> } {
  const m = /^---\r?\n([\s\S]*?)\r?\n---\r?\n?/.exec(raw)
  if (!m) return { body: raw, meta: {} }
  const meta: Record<string, string> = {}
  for (const line of m[1].split(/\r?\n/)) {
    const kv = /^(\w[\w-]*):\s*(.*)$/.exec(line)
    if (kv) meta[kv[1]] = kv[2].trim()
  }
  return { body: raw.slice(m[0].length), meta }
}
