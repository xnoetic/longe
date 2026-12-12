import { useEffect, type RefObject } from 'react'

const SCROLLABLE_LABEL = '表格（可横向滚动）'

/**
 * 只给**真的溢出**（需要横向滚动）的表格容器加 `tabindex="0"` / `role="region"` /
 * `aria-label`，让键盘也能滚动；不溢出的表格不加，免得几十张表各多一个 Tab 停留点。
 *
 * 字体加载、窗口缩放、侧栏收起都会改变可用宽度，所以每次都重新判定。
 */
export function useScrollableTables(
  containerRef: RefObject<HTMLElement | null>,
  html: string,
): void {
  useEffect(() => {
    const root = containerRef.current
    if (!root) return
    const tables = Array.from(root.querySelectorAll<HTMLElement>('.dg-table'))
    if (!tables.length) return

    const sync = () => {
      for (const table of tables) {
        // 留 1px 余量，避免小数宽度的误判
        const overflows = table.scrollWidth > table.clientWidth + 1
        if (overflows) {
          if (table.getAttribute('tabindex') !== '0') table.setAttribute('tabindex', '0')
          if (table.getAttribute('role') !== 'region') table.setAttribute('role', 'region')
          if (table.getAttribute('aria-label') !== SCROLLABLE_LABEL) {
            table.setAttribute('aria-label', SCROLLABLE_LABEL)
          }
        } else {
          table.removeAttribute('tabindex')
          table.removeAttribute('role')
          table.removeAttribute('aria-label')
        }
      }
    }

    sync()

    let frame = 0
    const schedule = () => {
      cancelAnimationFrame(frame)
      frame = requestAnimationFrame(sync)
    }

    window.addEventListener('resize', schedule)
    const observer = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(schedule) : null
    observer?.observe(root)
    void document.fonts?.ready.then(schedule).catch(() => undefined)

    return () => {
      cancelAnimationFrame(frame)
      window.removeEventListener('resize', schedule)
      observer?.disconnect()
    }
  }, [containerRef, html])
}
