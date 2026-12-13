import raw from '../../site.config.json'

export interface CollectionConfig {
  id: string
  title: string
  tagline: string
  /** `flow` 表示这个集合放流转页，正文测试按固定结构检查它的每一页。 */
  layout?: string
}

export interface SiteConfig {
  name: string
  /** 页头徽标里的一个字。 */
  mark: string
  description: string
  footer: string
  themeColor: { light: string; dark: string }
  collections: CollectionConfig[]
  symbols: { marker: string }
}

/**
 * 项目配置（站名、集合划分、代码符号的标记前缀）。
 * 只有一份：Node 脚本经 scripts/lib/site-config.mjs 读同一个 site.config.json。
 */
export const site: SiteConfig = raw
