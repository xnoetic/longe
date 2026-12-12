// 项目配置 site.config.json 的读取与校验。Node 脚本都从这里取配置；
// 浏览器端读同一份文件（src/lib/site.ts）。字段说明见 README.md「项目配置」。
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

export const SITE_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')

const COLLECTION_ID = /^[a-z][a-z0-9]*$/

/** 校验配置，返回问题列表（空数组即通过）。 */
export function validateSiteConfig(config) {
  const problems = []
  const need = (ok, message) => { if (!ok) problems.push(message) }
  const text = (value) => typeof value === 'string' && value.trim().length > 0

  need(text(config?.name), 'name 必须是非空字符串（站名）')
  need(text(config?.mark), 'mark 必须是非空字符串（页头徽标里的一个字）')
  need(typeof config?.description === 'string', 'description 必须是字符串')

  const collections = config?.collections
  need(Array.isArray(collections) && collections.length > 0, 'collections 至少要有一个集合')
  const seen = new Set()
  for (const [i, c] of (Array.isArray(collections) ? collections : []).entries()) {
    need(COLLECTION_ID.test(c?.id ?? ''), `collections[${i}].id 必须匹配 ${COLLECTION_ID}（它同时是 content/ 下的目录名和路由前缀）`)
    need(!seen.has(c?.id), `collections[${i}].id 重复：${c?.id}`)
    seen.add(c?.id)
    need(text(c?.title), `collections[${i}].title 必须是非空字符串`)
    need(c?.layout === undefined || c.layout === 'flow', `collections[${i}].layout 只能是 "flow" 或不写`)
  }

  need(text(config?.semantics?.dir), 'semantics.dir 必须是非空字符串（语义包目录，相对站点根）')
  need(config?.semantics?.glossaryPage === undefined || /^content\/[^/]+\/[\w-]+\.md$/.test(config.semantics.glossaryPage),
    'semantics.glossaryPage 必须形如 content/<集合>/index.md')

  const symbols = config?.symbols
  need(text(symbols?.marker), 'symbols.marker 必须是非空字符串（行内代码里标记代码符号的前缀）')
  need(!String(symbols?.marker ?? '').includes('`'), 'symbols.marker 不能含反引号')
  need(Array.isArray(symbols?.sourceDirs) && symbols.sourceDirs.length > 0 && symbols.sourceDirs.every(text),
    'symbols.sourceDirs 至少要有一个源码目录（相对站点根）')
  need(Array.isArray(symbols?.extensions) && symbols.extensions.length > 0 && symbols.extensions.every((e) => /^\.\w+$/.test(e)),
    'symbols.extensions 至少要有一个扩展名，写成 ".cs" 这样')
  need(symbols?.ignoreDirs === undefined || (Array.isArray(symbols.ignoreDirs) && symbols.ignoreDirs.every(text)),
    'symbols.ignoreDirs 必须是目录名数组')

  return problems
}

/** 读配置并校验；有问题直接抛错，调用方不必再判空。 */
export function loadSiteConfig(root = SITE_ROOT) {
  const file = path.join(root, 'site.config.json')
  let config
  try {
    config = JSON.parse(fs.readFileSync(file, 'utf8'))
  } catch (error) {
    throw new Error(`读不了 site.config.json：${error.message}`)
  }
  const problems = validateSiteConfig(config)
  if (problems.length) throw new Error(`site.config.json 有问题：\n  - ${problems.join('\n  - ')}`)
  return config
}

/** 递归列出目录下的文件（按名字排序，结果稳定）；目录不存在时返回空数组。 */
export function walkFiles(dir, { ignoreDirs = [] } = {}) {
  if (!fs.existsSync(dir)) return []
  const out = []
  const entries = fs.readdirSync(dir, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0))
  for (const entry of entries) {
    const full = path.join(dir, entry.name)
    if (entry.isDirectory()) {
      if (!ignoreDirs.includes(entry.name)) out.push(...walkFiles(full, { ignoreDirs }))
    } else if (entry.isFile()) {
      out.push(full)
    }
  }
  return out
}

/** 相对站点根的路径，统一用正斜杠（报错信息里用）。 */
export function relPath(file, root = SITE_ROOT) {
  return path.relative(root, file).split(path.sep).join('/')
}
