// 代码符号标记：正文和图示规格里，行内代码以约定前缀（默认 `sym:`）开头的，
// 表示「这是代码里真实存在的名字」。这里只放纯函数：取标记、去标记、在源码里找。
// 标记写法见 README.md「代码符号」。

const escapeRegExp = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')

/** 标识符字符：字母、数字、下划线（含中文等非 ASCII 字母，源码里可能有中文枚举名）。 */
const TOKEN = /[\p{L}\p{N}_]+/gu

/** 匹配「`<前缀><符号>`」的正则；每次调用返回新实例（带 g 标志，有状态）。 */
export function markerPattern(marker) {
  return new RegExp('`' + escapeRegExp(marker) + '([^`\\n]+)`', 'g')
}

/** 把围栏代码块的内容换成空行（行数不变），围栏里的示例写法不参与核对。 */
export function maskFences(text) {
  let fence = null
  return text.split('\n').map((line) => {
    const m = /^\s*(`{3,}|~{3,})/.exec(line)
    if (fence) {
      if (m && m[1][0] === fence[0] && m[1].length >= fence.length) fence = null
      return ''
    }
    if (m) {
      fence = m[1]
      return ''
    }
    return line
  }).join('\n')
}

/** 取出一段 markdown 里标记过的符号：[{ symbol, line }]，line 从 1 起。 */
export function extractSymbols(text, marker) {
  const out = []
  const lines = maskFences(text).split('\n')
  lines.forEach((line, i) => {
    for (const m of line.matchAll(markerPattern(marker))) out.push({ symbol: m[1].trim(), line: i + 1 })
  })
  return out
}

/** 取出「文件名:行号」「文件名#L行号」这类行号引用；正文不写行号（会过时）。 */
export function extractLineRefs(text, extensions) {
  const exts = extensions.map((e) => escapeRegExp(e.replace(/^\./, ''))).join('|')
  const re = new RegExp(`[\\w./\\\\-]+\\.(?:${exts})(?::\\d+|#L\\d+)`, 'g')
  const out = []
  maskFences(text).split('\n').forEach((line, i) => {
    for (const m of line.matchAll(re)) out.push({ ref: m[0], line: i + 1 })
  })
  return out
}

/**
 * 去掉标记前缀（深度遍历对象里的每个字符串）：`sym:Foo` → `Foo`。
 * 图示生成器在渲染前调用，画出来的图里不带前缀。
 */
export function stripSymbolMarkers(value, marker) {
  if (typeof value === 'string') return value.replace(markerPattern(marker), '`$1`')
  if (Array.isArray(value)) return value.map((item) => stripSymbolMarkers(item, marker))
  if (value && typeof value === 'object') {
    return Object.fromEntries(Object.entries(value).map(([key, item]) => [key, stripSymbolMarkers(item, marker)]))
  }
  return value
}

/** 深度取出对象里所有字符串（图示规格是 JSON，逐个字符串找标记）。 */
export function collectStrings(value, out = []) {
  if (typeof value === 'string') out.push(value)
  else if (Array.isArray(value)) for (const item of value) collectStrings(item, out)
  else if (value && typeof value === 'object') for (const item of Object.values(value)) collectStrings(item, out)
  return out
}

/**
 * 源码索引：sources 是 [{ file, text }]。find(符号) 返回 { file, how } 或 null。
 *
 * 判定规则（两步，先严后松）：
 * 1. 整体出现：符号原样出现在某个源码文件里，且两侧不是标识符字符
 *    （`Loan` 不会被 `LoanService` 冒充）。错误码 `LOAN:LimitExceeded` 走这一步。
 * 2. 点分符号（`类型.成员`，分隔符 `.`、`::`、`#`）整体找不到时：各段都出现在同一个文件里即算存在。
 *    `LoanStatus.Overdue` 对应 `enum LoanStatus { …, Overdue, … }`。
 * 末尾的 `()` 不参与比较。
 */
export function createSourceIndex(sources) {
  const byToken = new Map()
  sources.forEach((source, i) => {
    for (const token of new Set(source.text.match(TOKEN) ?? [])) {
      const list = byToken.get(token)
      if (list) list.push(i)
      else byToken.set(token, [i])
    }
  })

  // 同时含有全部 token 的文件下标：先用倒排表求交集，再做精确匹配，不必逐个文件跑正则。
  const filesWithAll = (tokens) => {
    let result = null
    for (const token of new Set(tokens)) {
      const list = byToken.get(token)
      if (!list) return []
      if (result === null) result = list
      else {
        const keep = new Set(list)
        result = result.filter((i) => keep.has(i))
      }
      if (!result.length) return []
    }
    return result ?? []
  }

  const occurs = (text, needle) =>
    new RegExp(`(?<![\\p{L}\\p{N}_])${escapeRegExp(needle)}(?![\\p{L}\\p{N}_])`, 'u').test(text)

  const locate = (needles) => {
    const tokens = needles.flatMap((needle) => needle.match(TOKEN) ?? [])
    if (!tokens.length) return null
    for (const i of filesWithAll(tokens)) {
      if (needles.every((needle) => occurs(sources[i].text, needle))) return sources[i].file
    }
    return null
  }

  return {
    size: sources.length,
    find(symbol) {
      const name = symbol.trim().replace(/\(\)$/, '')
      if (!name) return null
      const whole = locate([name])
      if (whole) return { file: whole, how: 'whole' }
      const segments = name.split(/::|[.#]/).filter(Boolean)
      if (segments.length < 2) return null
      const together = locate(segments)
      return together ? { file: together, how: 'segments' } : null
    },
  }
}
