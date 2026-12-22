import { useEffect, type RefObject } from 'react'

const ICON_COPY =
  '<svg class="dg-copy-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" ' +
  'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' +
  '<rect width="14" height="14" x="8" y="8" rx="2" ry="2"/>' +
  '<path d="M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2"/></svg>'

const ICON_CHECK =
  '<svg class="dg-copy-check" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" ' +
  'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M20 6 9 17l-5-5"/></svg>'

const COPIED_MS = 2000

async function copyText(text: string): Promise<boolean> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text)
      return true
    }
  } catch {
    /* 退回 execCommand */
  }
  try {
    const area = document.createElement('textarea')
    area.value = text
    area.setAttribute('readonly', '')
    area.style.position = 'fixed'
    area.style.top = '-1000px'
    area.style.opacity = '0'
    document.body.appendChild(area)
    area.select()
    const ok = document.execCommand('copy')
    area.remove()
    return ok
  } catch {
    return false
  }
}

/**
 * 代码块右上角悬浮「复制」按钮：成功后按钮切成对勾 2 秒再复原。
 * 按钮是注入到 markdown 产出的 `<pre>` 里的，不改变正文内容本身。
 */
export function useCodeCopy(containerRef: RefObject<HTMLElement | null>, key: string): void {
  useEffect(() => {
    const root = containerRef.current
    if (!root) return
    const blocks = Array.from(root.querySelectorAll<HTMLElement>('pre.hljs'))
    if (!blocks.length) return

    let cancelled = false
    const timers = new Map<Element, number>()
    for (const block of blocks) {
      if (block.querySelector(':scope > .dg-copy')) continue
      const button = document.createElement('button')
      button.type = 'button'
      button.className = 'dg-copy'
      button.dataset.dgAction = 'copy-code'
      button.setAttribute('aria-label', '复制代码')
      button.setAttribute('title', '复制')
      button.innerHTML = `${ICON_COPY}${ICON_CHECK}`
      block.appendChild(button)
    }

    const onClick = (event: MouseEvent) => {
      const button =
        event.target instanceof Element ? event.target.closest<HTMLElement>('[data-dg-action="copy-code"]') : null
      if (!button) return
      const block = button.closest('pre')
      if (!block) return
      const code = block.querySelector('code')?.textContent ?? block.textContent ?? ''
      void copyText(code).then((ok) => {
        if (!ok || cancelled || !button.isConnected) return
        const prev = timers.get(button)
        if (prev !== undefined) window.clearTimeout(prev)
        button.classList.add('is-copied')
        const timer = window.setTimeout(() => {
          button.classList.remove('is-copied')
          if (timers.get(button) === timer) timers.delete(button)
        }, COPIED_MS)
        timers.set(button, timer)
      })
    }

    root.addEventListener('click', onClick)
    return () => {
      cancelled = true
      root.removeEventListener('click', onClick)
      for (const timer of timers.values()) window.clearTimeout(timer)
      timers.clear()
    }
  }, [containerRef, key])
}
