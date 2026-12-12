import { useLayoutEffect, type RefObject } from 'react'

/**
 * 把文章 HTML 写进正文容器（替代 `dangerouslySetInnerHTML`）。
 *
 * 正文里会注入零散 DOM：内联 SVG、figure 工具条、代码复制按钮、渐显类名。
 * 若这段内容交给 React 的 `dangerouslySetInnerHTML` 管理，父组件每次重渲染都有机会
 * 整段覆盖掉这些注入结果。这里让 React 只渲染一个空容器，children 完全由我们拥有，
 * 布局副作用在绘制前完成，不闪空内容。
 */
export function useProseHtml(ref: RefObject<HTMLElement | null>, html: string): void {
  useLayoutEffect(() => {
    const element = ref.current
    if (!element) return
    element.innerHTML = html
  }, [ref, html])
}
