// Skills R-9. All writes use opaque keys from the worker. A displayed path is never a write target.
let locations = null, locationRequest = 0
async function loadLocations() {
  const request = ++locationRequest
  const first = await ask('locations',{ from:0 })
  const deleted = [...(first.deleted ?? [])]
  for (let from = first.next; from != null;) {
    const page = await ask('locations',{ from })
    deleted.push(...page.deleted)
    from = page.next
  }
  if (request === locationRequest) locations = { targets:first.targets,deleted }
  return locations
}

function dialog(title,description,submit,confirm) {
  const box = el('dialog',{ 'aria-labelledby':'decisionTitle' })
  const fields = el('div',{ class:'fields' })
  const message = el('p',{ class:'error',role:'alert' })
  const cancel = button('取消',() => box.close(),'quiet')
  const apply = button(submit,async () => {
    if (changing || !box.open) return
    changing = true
    message.replaceChildren()
    box.setAttribute('aria-busy','true')
    const disabled = [...box.querySelectorAll('button:enabled,input:enabled')]
    for (const item of disabled) item.disabled = true
    try {
      const after = await confirm()
      box.close()
      await after?.()
    } catch (error) {
      if (box.open) message.textContent = why(error)
      else say(why(error),{ stay:true })
    } finally {
      changing = false
      box.removeAttribute('aria-busy')
      if (!Longe.signal.aborted) for (const item of disabled) item.disabled = false
      receiveSelection()
    }
  },submit === '确认删除' ? 'danger' : 'main')
  box.append(el('h2',{ id:'decisionTitle' },title),el('p',null,description),fields,message,el('footer',null,cancel,apply))
  box.oncancel = event => { if (changing) event.preventDefault() }
  box.onclose = () => { box.remove(); receiveSelection() }
  document.body.append(box)
  box.showModal()
  cancel.focus()
  return { box,fields,apply,message }
}

async function installAt(skill) {
  if (changing) return
  const revision = library.revision
  let target = null
  const { box,fields,apply,message } = dialog('添加到 Agent',
    '为' + quoted(skill.name) + '创建独立副本，包含文件夹里的所有文件。已有内容不会被覆盖。','确认添加',async () => {
      const result = await ask('install',{ id:skill.id,digest:skill.digest,revision,target:target.id,alias:alias.value.trim() })
      return () => {
        found = null
        if ($('rescan').getAttribute('aria-busy') === 'true') rescan(true)
        say('已添加到 ' + result.place)
      }
    })
  apply.disabled = true
  const alias = el('input',{ type:'text',maxlength:'64',spellcheck:'false',autocomplete:'off','aria-label':'文件夹名称' })
  const original = skill.source?.split('/').at(-1)
  alias.value = (!skill.draft && original || skill.name).replace(/[^\p{L}\p{N}_-]+/gu,'-').replace(/^[-_]+/,'').slice(0,64)
  const list = el('div',{ class:'targets',role:'group','aria-label':'选择 Agent' })
  const path = el('code',{ class:'destination' },'选择一个安装位置')
  const update = () => {
    if (target) path.textContent = target.place + '/' + alias.value.trim()
    apply.disabled = !target || !alias.value.trim()
    message.replaceChildren()
  }
  fields.append(list,el('label',null,'文件夹名称',alias),path)
  alias.oninput = update
  try {
    const data = await loadLocations()
    if (!box.open) return
    for (const location of data.targets) {
      const item = button(tools[location.provider] ?? location.provider,() => {
        target = location
        for (const other of list.children) other.setAttribute('aria-pressed',String(other === item))
        update()
      },'side')
      item.setAttribute('aria-pressed','false')
      item.title = location.place
      list.append(item)
    }
    list.firstChild?.focus()
  } catch (error) { message.textContent = why(error) }
}

function installedAt(hint,seen) {
  if (!hint?.installations?.length) return null
  return el('section',{ class:'installed','aria-label':'安装位置' },...hint.installations.map(location => {
    const place = el('div',null,el('b',null,tools[location.provider] ?? location.provider),el('code',null,...marked(location.place)))
    if (!location.removable) {
      const incomplete = found?.issues.some(issue => issue.kind !== 'malformed')
      const reason = incomplete ? '只读。部分目录未读全，无法确认是否共用。' : '只读'
      return el('div',null,place,el('small',null,reason))
    }
    const remove = button('删除',() => {
      const { fields } = dialog('从' + (tools[location.provider] ?? location.provider) + '删除' + quoted(seen.name) + '？',
        '只删除这个位置的文件夹。之后可以在「发现」的「已删除」中恢复。','确认删除',async () => {
          const result = await ask('uninstall',{ id:location.id,digest:seen.digest })
          return async () => {
            chosen.discover = null
            view = null
            drawDetail()
            await rescan(true)
            say('已删除 ' + result.place,{ act:button('恢复',() => recoverLocation({ id:result.id,digest:seen.digest,name:seen.name }),'link') })
          }
        })
      fields.append(el('code',null,...marked(location.place)))
    },'quiet')
    remove.setAttribute('aria-label','从' + (tools[location.provider] ?? location.provider) + '删除')
    return el('div',null,place,remove)
  }))
}

function deletedRows() {
  const deleted = locations?.deleted.filter(d => d.name.toLocaleLowerCase().includes(typed().toLocaleLowerCase())) ?? []
  if (!deleted.length) return []
  const open = unfolded.deleted || !!typed()
  return [fold('deleted','已删除 ' + deleted.length,open),open && el('ul',{ class:'deleted' },...deleted.map(item =>
    el('li',null,el('div',null,el('b',null,item.name),el('code',null,...marked(item.place)),el('small',null,day(item.at) + '删除')),
      button('恢复',() => recoverLocation(item),'side','recover:' + item.id))))]
}

async function recoverLocation(item) {
  if (changing) return
  changing = true
  try {
    const { place } = await ask('reinstall',{ id:item.id,digest:item.digest })
    await rescan(true)
    say('已恢复到 ' + place)
  } catch (error) { say(why(error),{ stay:true }) }
  finally { changing = false; receiveSelection() }
}
