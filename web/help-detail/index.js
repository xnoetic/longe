// S-6 / R-6 / A-32, A-34. Use the existing reader and its search, pager and exercise.
// The shared introduction owns its own visibility, navigation and trigger handlers.
export function mountHelpDetail(container, selectTopic) {
  const reader = container.matches?.('#helpReader') ? container : container.querySelector('#helpReader')
  const reading = reader?.querySelector('#helpReading')
  if (!reading || !reader.showModal) throw new TypeError('缺少帮助详情阅读器')

  const topics = new Map([...reading.querySelectorAll('article[id^="guide"]')].map(article =>
    [article.id.slice('guide'.length).toLowerCase(),article]))

  function open(topic = 'start', trigger = reader.ownerDocument.activeElement, gap) {
    const article = topics.get(topic)
    if (!article) return false

    // Forward the introduction's explicit choice to the real exercise. Reuse its
    // calculation, and preserve the reader's last choice when no gap was supplied.
    let option
    if (gap !== undefined) {
      if (topic !== 'terms' && topic !== 'lesson') return false
      option = [...reading.querySelectorAll('#guideLesson [data-gap]')]
        .find(button => Number(button.dataset.gap) === gap && !button.disabled)
      if (!option) return false
    }

    // When imported by help.js, use showTopic directly. A separately mounted reader
    // can also select its existing chapter without depending on the chapter order.
    let select = selectTopic
    if (!select) {
      const title = article.querySelector('h1').textContent.trim()
      const chapter = [...reader.querySelectorAll('#helpChapters button')]
        .find(button => button.textContent.trim() === title && !button.disabled)
      if (!chapter) return false
      select = () => chapter.click()
    }

    if (!reader.open) {
      const inline = reader.classList?.contains('embeddedHelp') || reader.classList?.contains('detachedHelp')
      if (inline && typeof reader.show === 'function') reader.show()
      else reader.showModal()
      if (!inline) {
        reader.addEventListener('close',() => {
          if (reader.open || !trigger?.isConnected || reader.contains(trigger)) return
          if (trigger.getClientRects().length && !trigger.closest('[inert]'))
            trigger.focus({preventScroll:true})
        },{once:true})
      }
    }
    option?.click()
    select(article)
    return true
  }

  function close() {
    if (reader.open) reader.close()
  }

  // D-40. Click on the backdrop outside the modal dialog closes the help reader (drag-safe).
  let backdropArmed = false
  const outside = event => {
    if (reader.classList?.contains('embeddedHelp') || reader.classList?.contains('detachedHelp')) return false
    if (event.target !== reader) return false
    const box = reader.getBoundingClientRect()
    return event.clientX < box.left || event.clientX > box.right || event.clientY < box.top || event.clientY > box.bottom
  }
  if (typeof reader.addEventListener === 'function') {
    reader.addEventListener('pointerdown',event => { backdropArmed = event.button === 0 && outside(event) })
    reader.addEventListener('pointerup',event => { if (backdropArmed && !outside(event)) backdropArmed = false })
    reader.addEventListener('pointercancel',() => { backdropArmed = false })
    reader.addEventListener('close',() => { backdropArmed = false })
    reader.addEventListener('click',event => {
      if (!backdropArmed) return
      backdropArmed = false
      if (outside(event)) close()
    })
  }

  return {open,close}
}
