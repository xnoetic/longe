import { useEffect, type RefObject } from 'react'

/**
 * 滚动渐显：给 `root` 内匹配 `selector` 的元素加 `js-reveal`，进视口后加 `is-shown`。
 *
 * 只有挂载后才给容器加 `reveal-armed`，因此无 JS / 打印时内容不会消失；首屏内的元素
 * 在武装前就已经是 `is-shown`，不会闪一下再淡入。`key` 变化（例如切换文章）时重新武装。
 */
export function useScrollReveal(
  rootRef: RefObject<HTMLElement | null>,
  selector: string,
  key: string,
): void {
  useEffect(() => {
    const root = rootRef.current
    if (!root) return
    if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) return
    if (typeof IntersectionObserver === 'undefined') return

    const elements = Array.from(root.querySelectorAll<HTMLElement>(selector))
    if (!elements.length) return

    const observer = new IntersectionObserver(
      (entries) => {
        let batch = 0
        for (const entry of entries) {
          if (!entry.isIntersecting) continue
          const element = entry.target as HTMLElement
          // 同批进入视口的元素按顺序错开一点，避免整屏同时跳动
          element.style.transitionDelay = `${Math.min(batch * 45, 180)}ms`
          element.classList.add('is-shown')
          batch += 1
          observer.unobserve(element)
        }
      },
      { rootMargin: '0px 0px -8% 0px', threshold: 0.01 },
    )

    const viewport = window.innerHeight
    for (const element of elements) {
      element.classList.add('js-reveal')
      if (element.getBoundingClientRect().top < viewport * 0.92) {
        element.classList.add('is-shown')
      } else {
        observer.observe(element)
      }
    }
    root.classList.add('reveal-armed')

    return () => observer.disconnect()
  }, [rootRef, selector, key])
}
