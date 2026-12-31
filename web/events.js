// Host R-100 & R-101 · D-122 · #381. Trusted Host UI for Event Subscriptions (inside app detail)
// and Proposal Review/Approval modal (navigated from WaitingInbox — NEVER approving inside the inbox list itself).

const EVENT_LABELS = {
  'turn.completed': '回合完成',
  'turn.waiting': '回合等待确认',
  'project.files_changed': '项目文件有改动',
  'check.completed': '核对/审查/排版完成',
  'app.object_changed': '应用对象变化',
  'publish.completed': '外发状态变化',
  'taskboard.changed': '任务看板变化',
  'wake.scheduled': '计划叫醒'
}

const DEST_LABELS = {
  create_board_card: '在任务看板新建一张卡片',
  open_new_session: '打开新会话并预填草案（不自动发送）',
  start_cold_review: '进入独立审查（冷审）',
  start_host_verify: '进入宿主核对',
  open_pointer: '打开对应位置查看'
}

const OFFICE_LABELS = {
  tianguan: '天官冢宰',
  dongguan: '冬官司空',
  qiuguan: '秋官司寇'
}

export function createEventsUi(ctx) {
  const { api, node, button, modal, close, report, onChanged, onExecuteDestination } = ctx

  async function openProposal(proposalId) {
    const snap = await api('proposals')
    const proposal = snap?.proposals?.find(p => p.proposalId === proposalId)
    if (!proposal) {
      modal('呈报已处理', [node('p', '这份呈报已经办过、撤回或已过有效期。')], [
        button('知道了', close, 'primary')
      ])
      onChanged?.()
      return
    }

    const meta = node('div', null, 'rows')
    const addRow = (k, v) => {
      const r = node('div', null, 'row')
      r.append(node('span', k, 'label'), node('span', v, 'value'))
      meta.append(r)
    }
    const sourceText = proposal.officeId
      ? `${proposal.appName} · ${OFFICE_LABELS[proposal.officeId] || proposal.officeId}`
      : proposal.appName
    addRow('来源', sourceText)
    addRow('规则', proposal.ruleId)
    addRow('落点', DEST_LABELS[proposal.destination] || proposal.destination)
    addRow('精确后果', proposal.consequence)
    if (proposal.expiresAtMs) {
      addRow('有效期至', new Date(proposal.expiresAtMs).toLocaleString('zh-CN'))
    }

    const ptrList = node('ul', null, 'list')
    for (const ptr of proposal.evidencePointers || []) {
      ptrList.append(node('li', ptr))
    }
    const ptrBox = node('div', null)
    ptrBox.append(node('p', '依据指针：', 'note'), ptrList)

    const draftArea = node('textarea')
    draftArea.rows = 5
    draftArea.style.width = '100%'
    draftArea.value = proposal.draft || ''
    draftArea.setAttribute('aria-label', '可修改草案')
    const draftBox = node('label', null)
    draftBox.append(node('span', '建议草案（准前可改）'), draftArea)

    const status = node('p', '', 'warning')
    status.hidden = true

    const approveBtn = button('准', async () => {
      approveBtn.disabled = true
      rejectBtn.disabled = true
      try {
        const res = await api(`proposals/${encodeURIComponent(proposal.proposalId)}/approve`, {
          editedDraft: draftArea.value
        })
        close()
        onChanged?.()
        await onExecuteDestination?.(res)
      } catch (e) {
        status.hidden = false
        status.textContent = e?.code === 'ALREADY_HANDLED'
          ? '这份呈报已在另一窗口处理过，未重复执行。'
          : (e?.message || '批复失败')
        approveBtn.disabled = false
        rejectBtn.disabled = false
        onChanged?.()
      }
    }, 'primary')

    const rejectBtn = button('不准', async () => {
      approveBtn.disabled = true
      rejectBtn.disabled = true
      try {
        await api(`proposals/${encodeURIComponent(proposal.proposalId)}/reject`, {})
        close()
        onChanged?.()
      } catch (e) {
        status.hidden = false
        status.textContent = e?.code === 'ALREADY_HANDLED'
          ? '这份呈报已经处理过。'
          : (e?.message || '操作失败')
        approveBtn.disabled = false
        rejectBtn.disabled = false
        onChanged?.()
      }
    }, 'secondary')

    modal(`审阅呈报：${proposal.title}`, [meta, ptrBox, draftBox, status], [
      button('先放着', close, 'secondary'),
      rejectBtn,
      approveBtn
    ])
  }

  function buildAppEventsSection(app, container, onUpdated) {
    if (!app?.events?.length) return
    const holder = node('div', null)
    const sec = node('details', null)
    sec.open = true
    sec.append(node('summary', `事件订阅（${app.events.length} 种）`), holder)
    container.append(sec)

    async function load() {
      try {
        const all = await api('events/apps')
        const diag = all?.find(x => x.appKey === app.key)
        renderDiag(diag)
      } catch {
        holder.replaceChildren(node('p', '暂时无法读取事件订阅状态。', 'note'))
      }
    }

    function renderDiag(diag) {
      const bits = []
      const declared = diag?.declaredKinds || app.events || []
      const consented = new Set(diag?.consentedKinds || [])
      if (diag?.needsReconfirm) {
        bits.push(node('p', `升级新增了事件种类：${(diag.pendingNewKinds || []).map(k => EVENT_LABELS[k] || k).join('、')}。重新确认前暂不送达新事件。`, 'warning'))
      }
      if (diag?.revoked) {
        bits.push(node('p', '你已撤回该应用的事件订阅同意；如需恢复，请重新勾选并保存。', 'note'))
      }

      const checks = []
      const list = node('div', null)
      for (const kind of declared) {
        const cb = node('input')
        cb.type = 'checkbox'
        cb.value = kind
        cb.checked = consented.has(kind)
        checks.push(cb)
        const lbl = node('label', null)
        lbl.style.display = 'flex'
        lbl.style.gap = '0.5rem'
        lbl.style.alignItems = 'center'
        lbl.append(cb, node('span', `${EVENT_LABELS[kind] || kind} (${kind})`))
        list.append(lbl)
      }
      bits.push(list)

      const exclInput = node('input')
      exclInput.type = 'text'
      exclInput.placeholder = '排除项目键（逗号分隔，选填）'
      exclInput.value = (diag?.excludedProjects || []).join(', ')
      const exclLbl = node('label', null)
      exclLbl.append(node('span', '不订阅的项目（选填）'), exclInput)
      bits.push(exclLbl)

      if (diag) {
        bits.push(node('p', `近 7 天：叫醒 ${diag.wakesLast7Days} 次 · 呈报 ${diag.submittedProposalCount} 条 · 不准 ${diag.rejectedProposalCount} 条 · 待送 ${diag.outboxCount} 条`, 'note'))
        if (diag.whyNotWoken) bits.push(node('p', `当前说明：${diag.whyNotWoken}`, 'note'))
        if (diag.mutedRules?.length) {
          const mutedWrap = node('div', null)
          mutedWrap.append(node('p', '连续两次「不准」已静默的规则：', 'note'))
          for (const ruleId of diag.mutedRules) {
            const row = node('div', null, 'split')
            row.append(
              node('span', ruleId),
              button('恢复通知', async () => {
                await api('events/unmute-rule', { appKey: app.key, ruleId })
                await load()
                onUpdated?.()
              }, 'secondary')
            )
            mutedWrap.append(row)
          }
          bits.push(mutedWrap)
        }
      }

      const actions = node('div', null, 'split')
      actions.append(
        button(diag?.needsReconfirm ? '重新确认并生效' : '保存事件订阅', async () => {
          const chosen = checks.filter(c => c.checked).map(c => c.value)
          const excluded = exclInput.value.split(/[,，\s]+/).map(s => s.trim()).filter(Boolean)
          await api('events/consent', { appKey: app.key, consentedKinds: chosen, excludedProjects: excluded })
          await load()
          onUpdated?.()
        }, 'primary'),
        button('撤回事件订阅', async () => {
          await api('events/revoke', { appKey: app.key })
          await load()
          onUpdated?.()
        }, 'secondary')
      )
      bits.push(actions)
      holder.replaceChildren(...bits)
    }

    load().catch(report)
  }

  return { openProposal, buildAppEventsSection }
}
