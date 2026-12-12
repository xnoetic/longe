import { useEffect, useState } from 'react'

/**
 * 本页目录滚动联动：返回当前所处的小节 id。
 *
 * 用「最后一个已越过阅读线（页头下方）的小节」判定，rAF 节流，小屏低开销。
 */
export function useActiveHeading(ids: string[], offset = 96): string {
  const [active, setActive] = useState(ids[0] ?? '')
  const key = ids.join('|')

  useEffect(() => {
    const list = key ? key.split('|') : []
    if (!list.length) return
    let frame = 0

    const compute = () => {
      frame = 0
      let current = list[0]
      for (const id of list) {
        const element = document.getElementById(id)
        if (!element) continue
        if (element.getBoundingClientRect().top - offset <= 0) current = id
        else break
      }
      setActive((prev) => (prev === current ? prev : current))
    }

    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(compute)
    }

    // 首帧不在 effect 里同步 setState，避免额外的级联渲染
    schedule()
    window.addEventListener('scroll', schedule, { passive: true })
    window.addEventListener('resize', schedule)
    return () => {
      if (frame) cancelAnimationFrame(frame)
      window.removeEventListener('scroll', schedule)
      window.removeEventListener('resize', schedule)
    }
  }, [key, offset])

  return active
}
