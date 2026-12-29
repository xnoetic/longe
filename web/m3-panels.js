// S-28 / R-63 (#46). Trusted Host dialog launched from the built-in
// Help & Tutorial reader. Zero model calls until explicitly routed; zero file reads before workspace selection.
import { backdropClose, icon, node, toggle } from './controls.js'
import { TRANSFER_EXAMPLE } from './lesson-core.js'

const errorMessages = {
  DENIED: '当前缺少这项权限或授权已撤回，操作已拒绝且未修改任何文件。',
  NO_ROUTE: '这里还不能把材料发给模型，没有发送。',
  BAD_PATH: '请选择本人拥有的普通目录与文件，不能包含链接或上级路径。',
  BAD_INPUT: '请核对输入的工作区、语义包、文件路径与候选文档。',
  NOT_TEXT: '只支持有效的 UTF-8 文本文件。',
  MIXED_LINES: '候选文档包含混合换行（LF 与 CRLF），没有写入。',
  UNCHANGED: '候选内容与原件完全相同，没有需要写入的改动。',
  BATCH_REJECTED: '每次只能批准一份文档。',
  PRACTICE_CONTAMINATION: '候选内容混入了练习字面量或合成编号，已拒绝写入项目。',
  CROSS_WORKSPACE: '候选内容包含其他工作区的专有文本，已拒绝跨工作区写入。',
  CHANGED: '预览之后文件已被改动，没有写入。请按当前版本重算差异。',
  STALE: '预览绑定已过期或状态已变化，请重新核对后再决定。'
}

const msgFor = err => errorMessages[err?.code || err] || err?.message || '操作未能完成，请重试。'

function field(label, placeholder = '', type = 'text', value = '') {
  const wrap = node('label', label, 'm3Field')
  const el = type === 'textarea' ? document.createElement('textarea') : document.createElement('input')
  if (type !== 'textarea') el.type = type
  else el.rows = 4
  el.placeholder = placeholder
  el.value = value
  el.autocomplete = 'off'
  el.spellcheck = false
  wrap.append(el)
  return { wrap, el }
}

function btn(text, cls, onclick) {
  const b = node('button', text, cls)
  b.type = 'button'
  b.onclick = onclick
  return b
}

function chip(label, tone = '') {
  return node('span', label, 'm3Chip' + (tone ? ' ' + tone : ''))
}

function makeDialog(id, titleText, returnFocus) {
  const existing = document.getElementById(id)
  if (existing) existing.remove()
  const dlg = node('dialog', null, 'm3Dialog')
  dlg.id = id
  dlg.setAttribute('aria-labelledby', id + 'Title')
  const bar = node('div', null, 'm3Bar')
  const heading = node('h2', titleText)
  heading.id = id + 'Title'
  heading.tabIndex = -1
  const closeBtn = btn('关闭', 'secondary m3Close', () => close())
  bar.append(heading, closeBtn)
  const body = node('div', null, 'm3Body')
  const problem = node('p', '', 'm3Problem')
  problem.setAttribute('role', 'alert')
  problem.hidden = true
  const footer = node('div', null, 'm3Footer')
  dlg.append(bar, problem, body, footer)
  document.body.append(dlg)

  let closed = false
  function close() {
    if (closed) return
    closed = true
    if (dlg.open) dlg.close()
    dlg.remove()
    if (returnFocus?.isConnected && returnFocus.getClientRects().length) {
      returnFocus.focus({ preventScroll: true })
    }
  }
  dlg.addEventListener('cancel', e => { e.preventDefault(); close() })
  backdropClose(dlg, close)
  dlg.showModal()
  heading.focus({ preventScroll: true })
  return {
    dlg, body, footer, problem, heading, close,
    showError(err) {
      problem.textContent = typeof err === 'string' ? err : msgFor(err)
      problem.hidden = !problem.textContent
    }
  }
}

export function mountM3Panels({ api }) {
  // --- #46 (S-28): 带到我的项目 ---
  async function openTransfer(returnFocus) {
    const ui = makeDialog('m3TransferDialog', '带到我的项目', returnFocus)
    let session = null
    let draftConfig = {
      workspaceRoot: '',
      semanticPackage: 'semantics',
      files: 'semantics/rules.md\nsemantics/decisions.md',
      discover: true,
      readLocal: true,
      writeFiles: true,
      runVerification: true,
      foreignMarkers: '',
      target1: 'semantics/rules.md',
      content1: '# 规则\n\n区分首次未装与主动卸载，主动卸载后不自动装回。\n',
      target2: '',
      content2: ''
    }

    function renderHandoff() {
      ui.showError('')
      ui.heading.textContent = '带到我的项目'
      const card = node('div', null, 'm3Card')
      card.append(
        node('p', '尚未选择项目，未读取任何文件。', 'm3Notice'),
        node('h3', '迁移的是「找反例的方法」'),
        node('p', `会议室练习里：「${TRANSFER_EXAMPLE.lessonClaim}」会在最小间隔规则下失败（${TRANSFER_EXAMPLE.lessonCounterexample}）。`),
        node('p', `换到你的项目里（例如「${TRANSFER_EXAMPLE.projectQuestion}」）：${TRANSFER_EXAMPLE.projectRuleContrast}。`),
        node('p', TRANSFER_EXAMPLE.whatMoves, 'm3Hint')
      )
      ui.body.replaceChildren(card)
      ui.footer.replaceChildren(
        btn('取消', 'secondary', () => ui.close()),
        btn('选择工作区与文件', 'primary', renderConfigure)
      )
    }

    function renderConfigure() {
      ui.showError('')
      ui.heading.textContent = '选择工作区、语义包与权限'
      const ws = field('工作区目录（绝对路径）', '/path/to/project', 'text', draftConfig.workspaceRoot)
      const pkg = field('语义包目录（相对路径）', 'semantics', 'text', draftConfig.semanticPackage)
      const files = field('要读取的具体文件（每行一个相对路径）', 'semantics/rules.md', 'textarea', draftConfig.files)
      const foreign = field('隔离检查：禁入的其他工作区专有文本（可选，每行一条）', '例如另一项目的专有规则句子', 'textarea', draftConfig.foreignMarkers)
      const discover = toggle('自动发现 AGENTS.md 等说明文件（遇到链接会跳过并列出）', draftConfig.discover)
      const pRead = toggle('权限：读本机材料', draftConfig.readLocal)
      const pWrite = toggle('权限：写文件（仍需逐份批准）', draftConfig.writeFiles)
      const pVerify = toggle('权限：核对写入结果', draftConfig.runVerification)
      const t1 = field('候选文档 1 目标（相对路径）', 'semantics/rules.md', 'text', draftConfig.target1)
      const c1 = field('候选文档 1 内容（UTF-8）', '', 'textarea', draftConfig.content1)
      const t2 = field('候选文档 2 目标（可选）', 'semantics/notes.md', 'text', draftConfig.target2)
      const c2 = field('候选文档 2 内容（可选）', '', 'textarea', draftConfig.content2)

      const permBox = node('div', null, 'm3Grid')
      permBox.append(pRead.box, pWrite.box, pVerify.box)
      const details = node('details', null, 'm3Details')
      details.append(node('summary', '第二份候选与跨工作区隔离标记（可选）'), t2.wrap, c2.wrap, foreign.wrap)
      ui.body.replaceChildren(
        ws.wrap, pkg.wrap, files.wrap, discover.box,
        node('h3', '分项权限（分别核对，互不替代）'), permBox,
        node('h3', '候选文档（每次只批准一份）'), t1.wrap, c1.wrap, details
      )

      const saveDraft = () => {
        draftConfig = {
          workspaceRoot: ws.el.value.trim(),
          semanticPackage: pkg.el.value.trim(),
          files: files.el.value,
          discover: discover.item.checked,
          readLocal: pRead.item.checked,
          writeFiles: pWrite.item.checked,
          runVerification: pVerify.item.checked,
          foreignMarkers: foreign.el.value,
          target1: t1.el.value.trim(),
          content1: c1.el.value,
          target2: t2.el.value.trim(),
          content2: c2.el.value
        }
      }

      ui.footer.replaceChildren(
        btn('返回上一步', 'secondary', () => { saveDraft(); renderHandoff() }),
        btn('取消', 'secondary', () => ui.close()),
        btn('预览差异', 'primary', async () => {
          saveDraft()
          ui.showError('')
          const candidates = [{ target: draftConfig.target1, content: draftConfig.content1 }]
          if (draftConfig.target2 && draftConfig.content2) {
            candidates.push({ target: draftConfig.target2, content: draftConfig.content2 })
          }
          try {
            session = await api('m3/transfer/preview', {
              workspaceRoot: draftConfig.workspaceRoot,
              semanticPackage: draftConfig.semanticPackage,
              files: draftConfig.files.split('\n').map(x => x.trim()).filter(Boolean),
              candidates,
              permissions: {
                readLocal: draftConfig.readLocal,
                sendToModel: false,
                writeFiles: draftConfig.writeFiles,
                runVerification: draftConfig.runVerification
              },
              discoverInstructions: draftConfig.discover,
              foreignWorkspaceMarkers: draftConfig.foreignMarkers.split('\n').map(x => x.trim()).filter(Boolean)
            })
            renderReview()
          } catch (err) {
            ui.showError(err)
          }
        })
      )
    }

    function renderReview() {
      ui.showError('')
      ui.heading.textContent = '逐份审阅差异与决定写入'
      const summary = node('div', null, 'm3SummaryRow')
      summary.append(
        chip(session.progressLabel, session.progress === 'partial' ? 'warn' : session.progress === 'complete' ? 'ok' : ''),
        chip(`读 ${session.readCount} / 写 ${session.writeCount} / 核对 ${session.verifyCount}`),
        session.meaningDefined ? chip('已定含义（未写）') : null,
        session.planAccepted ? chip('已接受计划（未写）') : null,
        session.revoked ? chip('已撤权', 'bad') : null
      )
      const meta = node('div', null, 'm3Card')
      meta.append(
        node('p', `工作区：${session.workspaceRoot} · 语义包：${session.semanticPackage}`),
        node('p', `已读材料：${session.selectedFiles.join('、') || '无'}`),
        session.skippedLinks.length
          ? node('p', `未读取（是链接，已跳过）：${session.skippedLinks.join('、')}`, 'm3Warn')
          : node('p', '未发现需跳过的说明链接。', 'm3Hint'),
        node('p', `复用项目既有裁定：${session.reusedDecisionIds.join('、') || '未检测到'}`),
        session.existingEquivalentRules.length
          ? node('p', `已有同义规则（只引用）：${session.existingEquivalentRules.join('；')}`)
          : null
      )

      const stepRow = node('div', null, 'm3ActionRow')
      stepRow.append(
        btn('定下含义（不写入）', 'secondary', async () => {
          try { session = await api('m3/transfer/meaning', { transferId: session.transferId }); renderReview() }
          catch (err) { ui.showError(err) }
        }),
        btn('接受计划（不写入）', 'secondary', async () => {
          try { session = await api('m3/transfer/plan', { transferId: session.transferId }); renderReview() }
          catch (err) { ui.showError(err) }
        }),
        btn('核对文件与预期是否一致', 'secondary', async () => {
          try { session = await api('m3/transfer/verify', { transferId: session.transferId }); renderReview() }
          catch (err) { ui.showError(err) }
        }),
        btn('撤权', 'remove', async () => {
          try { session = await api('m3/transfer/revoke', { transferId: session.transferId }); renderReview() }
          catch (err) { ui.showError(err) }
        })
      )

      const cards = session.candidates.map(c => {
        const card = node('section', null, 'm3Card m3Candidate')
        card.dataset.candidateTarget = c.target
        const head = node('div', null, 'm3CandHead')
        head.append(
          node('strong', c.target),
          chip(c.format),
          chip(
            c.state === 'published' ? '已发布' :
            c.state === 'rejected' ? '已拒绝' :
            c.state === 'stale' ? '原件已漂移' : '待决定',
            c.state === 'published' ? 'ok' : c.state === 'stale' ? 'bad' : ''
          )
        )
        const diffBox = node('div', null, 'm3Diff')
        for (const row of c.diffRows) {
          const line = node('div', null, 'm3DiffLine ' + (row.mark === '-' ? 'gone' : row.mark === '+' ? 'came' : ''))
          line.append(node('b', row.mark === '-' ? '删' : row.mark === '+' ? '加' : ' '), node('span', row.text))
          diffBox.append(line)
        }
        const full = node('details', null, 'm3Details')
        full.append(
          node('summary', '查看完整原文与候选内容'),
          node('small', `原件摘要 ${c.beforeDigest.slice(0, 12)} · 候选摘要 ${c.afterDigest.slice(0, 12)}`),
          node('pre', c.originalText || '（新文件，无原文）'),
          node('pre', c.candidateText)
        )
        const actions = node('div', null, 'm3ActionRow')
        if (c.state === 'published') {
          actions.append(node('small', `已发布回执：${c.receiptId}`, 'm3Ok'))
        } else if (c.state === 'stale' || c.needsRecompute) {
          actions.append(
            node('small', c.errorMessage || '原件已改变，零写入。', 'm3Warn'),
            btn('按当前版本重算', 'secondary', async () => {
              try {
                session = await api('m3/transfer/recompute', {
                  transferId: session.transferId, candidateId: c.candidateId, content: c.candidateText
                })
                renderReview()
              } catch (err) { ui.showError(err) }
            })
          )
        } else if (c.state === 'rejected') {
          actions.append(node('small', c.errorMessage || '已拒绝，文件逐字节不变。', 'm3Hint'))
        } else {
          actions.append(
            btn('拒绝写入', 'secondary', async () => {
              try {
                session = await api('m3/transfer/reject', { transferId: session.transferId, candidateId: c.candidateId })
                renderReview()
              } catch (err) { ui.showError(err) }
            }),
            btn('批准写入此文件', 'primary', async () => {
              try {
                session = await api('m3/transfer/approve', {
                  transferId: session.transferId,
                  candidateIds: [c.candidateId],
                  expectedBinding: c.binding,
                  expectedWorkspaceScope: session.workspaceScope,
                  expectedTarget: c.target,
                  expectedBaseVersion: c.baseVersion,
                  expectedBeforeDigest: c.beforeDigest,
                  expectedAfterDigest: c.afterDigest,
                  writePermission: !!session.permissions.writeFiles
                })
                renderReview()
              } catch (err) { ui.showError(err) }
            })
          )
        }
        card.append(head, diffBox, full, actions)
        return card
      })

      ui.body.replaceChildren(summary, meta, stepRow, ...cards)
      ui.footer.replaceChildren(
        btn('重新选择', 'secondary', renderConfigure),
        btn('取消并返回练习', 'secondary', async () => {
          try { if (session && !session.cancelled) await api('m3/transfer/cancel', { transferId: session.transferId }) }
          catch {}
          ui.close()
        })
      )
    }

    renderHandoff()
  }

  window.addEventListener('longe:open-m3-transfer', e => openTransfer(e.detail?.returnFocus || null))
  return { openTransfer }
}
