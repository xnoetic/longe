// D-28, D-42, D-108, D-112, D-142 (#459) / S-10, S-17.
// Trusted Host-rendered Trajectory right-sidebar tab (`longe.panel.trace`).
// Strictly read-only consumption of recorded session events (never triggers model requests);
// all user, model, file, and provider text stays in plain text nodes (zero innerHTML).
import { tokens } from './highlight.js'

const ENDED_PHASES = new Set(['completed', 'declined', 'failed', 'interrupted', 'stopped'])
const KIND_NAMES = { system: '系统', user: '用户', context: '上下文', assistant: '助手', tool: '工具', decision: '决定', summary: '已压缩', error: '中断' }
const EFFECT_STATES = {
  review: '等待审批', approved: '已批准', prepared: '准备写入', issuing: '提交中', published: '已发布',
  rejected: '已拒绝', expired: '已过期', notExecuted: '未执行', unknown: '结果未知'
}
const PROJECT_TOOLS = new Set(['find_files', 'search_text', 'read_file', 'read_tool_output', 'write_file', 'edit_file', 'run_command'])
const isProjectTool = name => PROJECT_TOOLS.has(name)
const TODO_NAMES = { pending: '待办', in_progress: '进行中', completed: '已完成', cancelled: '已取消' }
const MISSING_OUTPUT_REASONS = {
  CLEANED: '完整输出已通过存储清理释放，不再保留原始内容。',
  REVOKED: '会话授权已撤回，完整输出不再可读。',
  STORAGE_PAUSED: '本机存储已暂停保护，完整输出未落盘，仅保留内联片段。',
  NOT_FOUND: '完整输出文件已不存在或已被移走。',
  DENIED: '当前会话无权读取这份完整输出。'
}

const CAUSES = {
  NO_TURN: '当前会话还没有已结束的轮次。',
  WORKSPACE: '项目与当前会话不一致，请在对应项目下新建会话。',
  BAD_INPUT: '请核对输入。',
  DRAFT_CHANGED: '另一个窗口已修改草稿，已保留当前输入。',
  BUSY: '会话正在执行任务。',
  CHANGED: '材料或目标文件已变化。请重新选择并核对版本。',
  CAPACITY: '可用容量不足。请缩小材料范围或选择可用的模型。',
  LIMIT: '内容超出可用范围。',
  NO_EDITOR: '当前无法写入目标文档。',
  DENIED: '当前操作未获授权或会话状态已变化，请核对项目目录与权限后再试。',
  OFFLINE: '暂时连不上 Longe，已保留输入。',
  NO_ROUTE: '请在输入框旁重新选择模型，确认发送范围。',
  NO_SOURCE: '这条智能路由现在没有可用的来源。请核对来源或另选模型。',
  SUSPENDED: '这个模型提供方已停用。请另选模型，或在模型提供方里启用。',
  NO_SAVING: '目前没有可进一步压缩的内容。原记录已保留。',
  TOOL_OPEN: '还有工具结果待核对。',
  NO_PROPOSAL: '模型没有提交可供审阅的文档，未写入文件。请核对要求后重试。',
  NO_EVIDENCE: '模型没有读取所需材料或运行六辔编排，已停止。',
  NO_TABLE: '六辔需要编排表或依赖表，请点击「+」附上文本文件或粘贴到消息里。',
  ROLLBACK_UNVERIFIED: '撤回未验，已停在只读建议，未进入提案或写入。',
  SCOPE_VIOLATED: '循名验实发现超出允许范围的动作，已拒收，未写入文件。',
  RESEARCH_ONLY: '所选传统术式仅作研究，程序默认拒绝执行。',
  UNWIRED_KERNEL: '所选候选内核尚未接入运行态，按规停手。',
  NO_CREDENTIAL: '请先在模型提供方里保存密钥。',
  UNSETTLED: '还有用量待核对，在线请求已暂停。',
  UNKNOWN_USAGE: '未收到最终用量，已暂停在线请求并保留额度预留。',
  SERVER: '模型服务暂不可用。未确认用量前不会再次调用。',
  AUTH: '请在模型连接中核对凭据。',
  BAD_STREAM: '收到不完整或乱序的数据，未继续执行。',
  TRUNCATED: '回复不完整，已停止。请先核对用量。',
  REFUSAL: '模型未接受这项任务。',
  EMPTY_RESPONSE: '模型未返回可用内容。',
  BILLING: '计量与已确认的套餐不符，已暂停。',
  BUDGET: '已达到本次限额。',
  RATE_LIMIT: '服务限制了本次调用。',
  USAGE_LIMIT: '套餐可用额度不足。',
  CHECK_ACCOUNT: '请先在「模型提供方 → OpenCode Go 计量验收」里检查并批准这项任务。',
  NO_SESSION: '会话不存在。',
  READ_ONLY: '历史只读，无法保存新内容。',
  RESULT_UNKNOWN: '写入结果待核对。请按原操作号查看，切勿重新写入。',
  EXPIRED: '本次决定已过期，文件未写入。',
  STORAGE_PAUSED: '本机存储空间不足，已暂停新的写入。这次操作没有执行，输入仍保留在这里。',
  STORAGE: '无法确认本机保存结果，已保留输入。',
  STALE: '会话或授权已更新，请核对后再试。',
  CONFLICT: '请求号与原内容不一致。',
  ATTACHMENT: '附件内容已损坏或丢失，请移除后重新添加。',
  ATTACHMENT_TYPE: '只支持 PNG、JPEG、WebP、GIF 图片和 UTF-8 文本文件。',
  ERASED: '附件内容已由用户删除。',
  ATTACHMENT_BROKEN: '内容为空或不完整，无法读取。',
  NO_IMAGES: '当前模型不支持图片，请换用支持图片的模型或移除图片。',
  IMAGE_DIMENSION_LIMIT: '图片尺寸超出当前模型的单边像素上限。请先裁剪/缩小图片后再添加，或切换至支持更高分辨率上限的模型。',
  ATTACHMENT_LIMIT: '超出上限。图片 20 MB，文本 256 KB，每条消息最多 10 个附件，合计 16 MB。',
  FOLDER: '项目文件夹已移动或改变。请重新选择文件夹后再发送。',
  WORKTREE_CLEANED: '原隔离工作树已清理。为避免误写父项目主目录，请选择重建隔离工作树或确认切换目录。',
  WORKTREE_REBUILD_FAILED: '未能从保留分支重建隔离工作树，请确认父项目和保留分支仍在。',
  TOOL_FAILED: '工具没有完成这次操作。',
  DECISION_FAILED: '本次决定未能完成，请核对原操作。',
  CANCELLED: '已停止本次请求。',
  MODEL_NOT_STARTED: '请求尚未发送。',
  MODEL_OUTCOME_UNKNOWN: '请求已发出，结果未知。',
  INTERRUPTED: '执行已中断。',
  SOURCE_SWITCH: '自动换来源',
  OVERFLOW_COMPACT_RETRY: '上下文超限，已本地压缩后重发一次。',
  STEP_LIMIT: '连续执行已达步数上限，请核对进展后再发新请求。',
  CANCELLATION_UNPROVEN: '停止请求已发出，缺少终止证据，状态待核对。',
  UNSUPPORTED: '当前模型暂不支持这项操作。',
  AGENT_AWAY: '这位 Agent 现在不在案头上。请先把它装上或启用，或者换一位。',
  AGENT_MISSING: '这台电脑上还没有找到它的程序。装好后再发，或者换一位 Agent。',
  AGENT_LOGIN: '它在这台电脑上还没有登录。请在终端里打开它登录一次，再回来发送。',
  AGENT_VERSION: '这台电脑上的版本不认识 Longe 用来保证它只看不写的参数，所以没有启动它。请先更新它，或者换一位 Agent。',
  AGENT_FAILED: '它这次没有做完，也没有留下答复。可以再发一次，或者换一位 Agent。',
  AGENT_SLOW: '它做了十五分钟还没有结束，已经停下。可以把事情拆小一点再交代。',
  MODEL_ERROR: '模型服务拒绝了这次请求。请另选模型，或在模型提供方里核对设置。',
  FORBIDDEN: '账户无权使用这个模型。请另选模型，或核对提供方账户。',
  MODEL: '这个模型当前不可用，请在输入框旁重新选择。',
  TIMEOUT: '等待模型服务超时，请稍后再试。',
  TRANSPORT: '连不上模型服务，请检查网络后再试。',
  STREAM_IDLE: '等待模型输出超时，已停下。请稍后再试，或在高级设置里调整流式静默阈值。',
  UNREACHABLE: '连不上这个地址，请核对「模型提供方」中的服务地址，或确认本机服务已启动。',
  QUOTA: '额度已用尽。请在「用量与额度」查看配额与恢复时间，或切换其他模型。',
  LOOP_REPEATED_CALL: '模型连续多次用同样的参数调用同一工具并得到同样的结果，已停下。可以换个说法、换模型，或直接点继续。',
  LOOP_REASONING: '模型在思考中反复逐字复读同一段话，已停下。可以重试，或换一个模型。',
  LOOP_TOOL_INPUT: '模型生成的工具参数陷入重复循环，已停下。可以换个说法、换模型，或直接点继续。',
  REDIRECT: '模型服务要求跳转到其他地址，已拒绝。请核对提供方地址。',
  UNEXPECTED_ROUTE: '返回结果的模型与所选不符，已停止。',
  INVALID_TOOL_ARGUMENTS: '模型给出的工具参数有误，没有执行。请重试或另选模型。',
  DUPLICATE_CALL: '模型重复提交了同一个工具请求，已停止。',
  LEAKED_TOOL_CALL: '模型将工具调用以正文形式输出，未执行。请重试或另选模型。',
  ANNOUNCED_NOT_DONE: '模型说接下来要继续处理，但这一步没有动手。',
  REVOKED: '原有授权已变更或撤回，请重新确认模型和材料后再发送。',
  CREDENTIAL_CHANGED: '密钥已变更，原授权已撤回。请重新选择模型。',
  KEYCHAIN: '无法读取设备安全存储里的密钥。请解锁后再试。',
  NO_KEYCHAIN: '当前设备没有可用的安全存储。',
  BAD_CREDENTIAL: '保存的密钥格式有误，请在模型提供方里重新保存。',
  SAME_ORIGIN: '所选复核模型与作者同源，请先在受信确认页明确勾选确认。',
  CROSS_PROJECT: '不能把不同项目的会话放进同一个会话组。请先移出冲突项目会话，或单独建组。',
  DUPLICATE_NAME: '已存在同名标签（忽略大小写），请换一个名称。',
  CAPTURE_TOO_LARGE: '单条内容超过 64 KiB 上限，已拒绝收进拾页笔记，未做截断。',
  CONFIRM_REQUIRED: '收进笔记需先在受信确认框中确认。',
  WIRING_MISSING: '工作台与拾页笔记尚未接线，请在确认框中点击「接上并收进」。',
  WIRING_RECONFIRM: '收进笔记接线需要重新确认，请在确认框中确认。',
  PROVIDER_STOPPED: '拾页后台程序暂不可用，请到应用管理检查或重试。',
  PROVIDER_FAILED: '拾页笔记未能完成答复，请重试。',
  PAYLOAD_TOO_LARGE: '单条写入内容超过 64 KiB 上限，未提交。',
  PENDING_LIMIT_EXCEEDED: '单轮待决差异卡已达 10 张上限，请先处理已有差异卡。',
  DELETE_FORBIDDEN: '本接口仅支持修改和新增，禁止删除条目。',
  DIGEST_MISMATCH: '原条目已发生变化，原差异卡已作废，请让 Agent 重读后再提议。',
  CONTENT_MISMATCH: '落盘内容与所接受的文本不一致，已按失败处理，请核对最新内容。',
  OUTCOME_UNKNOWN: '写入结果不明（工作进程中断或超时），未自动重试，请核对最新摘要。',
  STEER_QUEUE_FULL: '排队的插话最多 4 条，合计不能超过一份草稿。请等送达后再发。',
  STEER_WAITING_PLAN: '当前正在等待你确认计划，请先在受信确认页处理计划或填写修改意见，不作为插话排队。',
  STEER_WAITING_DECISION: '当前正在等待你的决定，请先完成当前确认后再发送。'
}

const NOTE_LABELS = {
  accepted: '你', steerAccepted: '补充消息', answer: 'Longe Agent', plan: '拟定计划', declined: '未采纳', published: '已发布',
  review: '文档提案', access: '访问模式', approvedPlan: '已接受计划', revisePlan: '修改计划的意见', answered: '访谈已确认',
  retry: '等待重试', failed: '执行中断', attemptFailed: '已中断的片段', interrupt: '上次执行已中断', stopped: '已终止',
  route: '模型', revoke: '授权', summary: '历史摘录', receipt: '发布回执',
  covenant: '约定卡', covenantAccepted: '已接受约定卡', covenantReturned: '退回约定卡的意见',
  projectPlanReview: '计划契约草案', projectPlanAccepted: '已接受计划契约', reviseProjectPlan: '修改计划的意见',
  projectPlanAmendReview: '计划契约修订草案', projectPlanAmended: '已批准契约修订', reviseProjectPlanAmend: '修改契约修订的意见',
  memorySaved: '个人记忆', memoryProposed: '建议记住', memoryNotice: '记忆提示',
  calendarReminderProposed: '日历提醒提议', workOrder: '宿主打回一次',
  resourceWriteGrant: '外部写入授权', resourceWriteRevoked: '已撤回外部写入授权', resourceWriteProposed: '外部写入差异卡'
}

const STEP_LABELS = {
  accepted: '任务与来源', workOrder: '宿主打回一次', steerAccepted: '插话已排队', steerDelivered: '插话已送达', steerNotDelivered: '插话未送达',
  answer: '答复', plan: '拟定计划', approvedPlan: '接受计划', revisePlan: '继续修改计划', question: '提问', answered: '回答',
  access: '访问模式', erased: '删除附件内容', actionReview: '等待批准', actionApproved: '已批准操作', actionDenied: '已拒绝操作',
  declined: '未采纳', published: '已发布', route: '切换模型', revoke: '已撤回授权', running: '开始任务',
  modelIntent: '准备模型请求', dispatch: '发出请求', settled: '用量', tool: '工具请求', toolStarted: '开始读取',
  modelInterrupted: '请求已中断', review: '文档提案', confirmed: '已记录文档决定', toolResult: '材料来源', toolInterrupted: '读取已中断',
  approved: '已批准', intent: '准备写入', issuing: '提交文档', receipt: '发布回执', unknown: '结果待核对', expired: '授权到期',
  notExecuted: '未执行', grant: '授权范围', covenant: '约定卡', covenantAccepted: '接受约定卡', covenantReturned: '退回约定卡',
  coldRead: '冷读', liupei: '装盘快照',
  projectPlanReview: '拟定计划契约', projectPlanAccepted: '接受计划契约', reviseProjectPlan: '修改计划契约',
  projectPlanAmendReview: '提议修订计划契约', projectPlanAmended: '批准契约修订', reviseProjectPlanAmend: '修改契约修订',
  commandScope: '命令写入范围', commandBackground: '后台命令', commandEnd: '后台命令结果',
  workspaceDiff: '工作区真实改动对账', hostVerifyResult: '宿主独立复验', deviationAttribution: '偏离人工归因',
  coldReviewIntent: '独立冷复核请求', coldReviewRead: '冷复核外发读取', coldReviewResult: '独立冷复核结果',
  coldReviewFailed: '独立冷复核中断', coldReviewTriage: '冷复核消项',
  normsCheckupIntent: '规范冷体检请求', normsCheckupResult: '规范冷体检结果', normsCheckupFailed: '规范冷体检中断',
  memorySaved: '个人记忆直存', memoryProposed: '提交建议记住', memoryNotice: '记忆水位提示',
  calendarReminderProposed: '提议日历提醒',
  pinned_memory_snapshot: '置顶记忆快照', memory_recall_snapshot: '动态召回快照',
  resourceWriteGrant: '授予外部写入提议权', resourceWriteRevoked: '撤回外部写入授权', resourceWriteProposed: '提交外部写入差异卡',
  resourceWriteAccepted: '用户接受外部写入', resourceWriteApplied: '外部写入已落盘', resourceWriteRejected: '用户拒绝外部写入',
  resourceWriteVoided: '外部写入差异卡已作废', resourceWriteUnknown: '外部写入结果不明', resourceWriteReconciled: '外部写入核对最新摘要'
}

function interval(a, b) {
  const ms = new Date(b) - new Date(a)
  return Number.isFinite(ms) && ms >= 0 ? ms : null
}
function emptyTotals() {
  return { requests: 0, tokens: 0, bytes: 0, cached: 0, input: 0, output: 0, unknown: 0, local: 0, provider: 0 }
}
function account(totals, row) {
  totals.requests++
  const u = row.usage
  if (!u) { totals.unknown++; return }
  if (row.local) {
    totals.local++; totals.bytes += u.input + u.output
  } else {
    totals.provider++; totals.tokens += u.input + u.output
    totals.input += u.input; totals.output += u.output; totals.cached += u.cacheRead || 0
  }
}
export function usageLabel(totals) {
  const parts = []
  if (totals.provider) parts.push(totals.tokens.toLocaleString() + ' tok')
  if (totals.local) parts.push(totals.bytes.toLocaleString() + ' 字节（本机）')
  if (totals.unknown) parts.push(totals.unknown + ' 次用量未报告')
  return parts.join(' · ') || '未报告用量'
}
function stepKey(e) { return e.task + '|' + e.step }
const byteLabel = n => n < 1024 ? n + ' B' : n < 1024 * 1024 ? Math.round(n / 1024) + ' KB' : (n / 1024 / 1024).toFixed(1) + ' MB'
const isImageFile = f => f.type !== 'text/plain'
const pretty = value => typeof value === 'string' ? value : JSON.stringify(value, null, 2)

function elapsed(ms) {
  if (ms == null || !Number.isFinite(ms) || ms < 0) return '未记录'
  if (ms < 1000) return Math.round(ms) + ' 毫秒'
  return ms < 60000
    ? Number((ms / 1000).toFixed(2)) + ' 秒'
    : Math.floor(ms / 60000) + ' 分 ' + Math.floor(ms % 60000 / 1000) + ' 秒'
}
function localTime(value, full = false) {
  if (!value) return '未记录'
  const date = new Date(value)
  if (!Number.isFinite(+date)) return '未记录'
  const hhmm = date.toLocaleTimeString('zh-CN', { hour12: false, hour: '2-digit', minute: '2-digit' })
  return full
    ? date.toLocaleDateString('zh-CN') + ' ' + hhmm + ':' + String(date.getSeconds()).padStart(2, '0') + '.' + String(date.getMilliseconds()).padStart(3, '0')
    : hhmm
}

export function buildTrace(events, s = {}) {
  const rows = [], turns = [], requests = [], tools = [], bySeq = new Map(), ratings = new Map()
  const turnOf = new Map(), byStep = new Map(), toolsByStep = new Map(), byOperation = new Map()
  const steersBySeq = new Map(), steersByReq = new Map()
  const totals = emptyTotals(), steps = new Set(), published = new Set()
  let approvals = 0, summaries = 0
  let instruction, previous, latest, contextRequest
  function clock(entry, turn) {
    const stamp = entry.item.runtimeContext
    if (!stamp) return
    const at = stamp.at.replace('T', ' ').replace(/\.\d+/, '')
    const text = ['运行时上下文 · 宿主提供', at + ' · ' + (stamp.zone || '时区名未知'), stamp.platform,
      stamp.gapMinutes != null ? '距上一条消息 ' + stamp.gapMinutes + ' 分钟' : null].filter(Boolean).join('\n')
    add(entry, 'context', text, turn, { key: 'clock-' + entry.seq })
  }
  function add(entry, kind, text, turn, extra = {}) {
    const row = { key: kind + '-' + entry.seq, seq: entry.seq, kind, text, turn, start: entry.time, events: [entry], ...extra }
    rows.push(row)
    bySeq.set(entry.seq, row)
    return row
  }
  function attach(row, entry) {
    row.events.push(entry)
    bySeq.set(entry.seq, row)
  }
  for (const entry of events) {
    const e = entry.item, k = e.kind, doc = e.document
    if (['route', 'summary', 'turnCheckpoint', 'erased', 'revoke'].includes(k)) contextRequest = null
    if (k === 'review' || k === 'plan' || k === 'actionReview' || k === 'projectPlanReview' || k === 'resourceWriteProposed') approvals++
    if (k === 'summary') summaries++
    if (k === 'receipt' && e.task && doc?.state === 'published') published.add(e.task)
    if (k === 'rating') { ratings.set(e.references[0], e.text); continue }
    if (k === 'accepted') {
      const turn = { id: e.task, number: turns.length + 1, seq: entry.seq, start: entry.time, requests: [], tools: [], totals: emptyTotals() }
      turns.push(turn); turnOf.set(e.task, turn)
      clock(entry, turn)
      turn.user = add(entry, 'user', e.text || '（仅附件）', turn, { files: e.attachments })
      if (e.sources?.length) turn.materials = add(entry, 'context', e.sources.map(m => m.name).join('、'), turn, { sources: e.sources })
      continue
    }
    const turn = turnOf.get(e.task)
    if (k === 'steerAccepted') {
      const row = add(entry, 'user', e.text || '（仅附件）', turn, {
        files: e.attachments, phase: '已排队，下一步生效', phaseCode: 'STEER_QUEUED', request: e.request
      })
      steersBySeq.set(entry.seq, row)
      if (e.request) steersByReq.set(e.request, row)
      continue
    }
    if (k === 'steerDelivered' || k === 'steerNotDelivered') {
      const row = (e.references?.[0] && steersBySeq.get(e.references[0])) || (e.request && steersByReq.get(e.request))
      const round = e.step ? e.step.split('/')[0] : ''
      const phase = k === 'steerDelivered' ? (round ? '已送达 · 第 ' + round + ' 步' : '已送达') : '未送达，已退回草稿'
      const phaseCode = k === 'steerDelivered' ? 'STEER_DELIVERED' : 'STEER_NOT_DELIVERED'
      if (row) {
        attach(row, entry)
        row.phase = phase; row.phaseCode = phaseCode; row.end = entry.time
        if (e.step) row.deliveredStep = e.step
        if (e.code) row.code = e.code
      } else {
        add(entry, 'user', e.text || phase, turn, { files: e.attachments, phase, phaseCode, code: e.code })
      }
      continue
    }
    if (k === 'runtimeContext') { clock(entry, turn); continue }
    if (k === 'modelIntent') {
      if (e.options?.instruction && e.options.instruction !== instruction) {
        const first = !instruction
        instruction = e.options.instruction
        const row = add(entry, 'system', first ? '初始系统提示词' : '系统提示词已更新', first ? null : turn,
          { instruction, options: e.options, key: 'system-' + entry.seq })
        if (first) { rows.pop(); rows.unshift(row) }
      }
      const index = requests.length + 1
      const [step, attempt] = e.step.split('/')
      steps.add(e.task + '|' + step)
      const r = add(entry, 'assistant', '准备请求', turn, {
        step, attempt, model: e.model, options: e.options, index,
        tools: [], phase: '准备请求', phaseCode: 'PREPARING', source: e.step, local: e.options?.external === false
      })
      requests.push(r); turn?.requests.push(r); byStep.set(stepKey(e), r)
      contextRequest = r
      continue
    }
    const request = byStep.get(stepKey(e))
    if (request && ['dispatch', 'settled', 'attemptFailed', 'modelInterrupted', 'retry'].includes(k)) {
      attach(request, entry)
      if (k === 'dispatch') {
        request.start = entry.time; request.phase = '请求中'; request.phaseCode = 'DISPATCHED'; request.text = '请求中…'
      } else if (k === 'retry') {
        request.retry = e.text
        if (e.code === 'OVERFLOW_COMPACT_RETRY') request.retryCode = e.code
      } else {
        request.end = entry.time; request.usage = e.usage; request.timing = e.timing
        if (e.providerRequestId) request.providerRequestId = e.providerRequestId
        if (e.providerTraceId) request.providerTraceId = e.providerTraceId
        request.phaseCode = k === 'settled' ? 'SETTLED' : e.code === 'MODEL_NOT_STARTED' ? 'MODEL_NOT_STARTED'
          : e.code === 'MODEL_OUTCOME_UNKNOWN' ? 'MODEL_OUTCOME_UNKNOWN' : e.code === 'CANCELLED' ? 'CANCELLED' : 'INTERRUPTED'
        request.phase = k === 'settled' ? '收到回复' : e.code === 'MODEL_NOT_STARTED' ? '尚未发送'
          : e.code === 'MODEL_OUTCOME_UNKNOWN' ? '结果未知' : e.code === 'CANCELLED' ? '已停止' : '中断'
        request.code = e.code
        request.detail = e.detail || null
        request.resetAt = e.resetAt || null
        request.local = e.code === 'LOCAL_BYTES' || request.local
        request.text = e.text || e.detail || request.phase
        if (request.usage) latest = request
      }
      continue
    }
    if (k === 'tool') {
      const owner = byStep.get(e.task + '|' + e.step.split('/').slice(0, 3).join('/'))
      const source = e.sources?.[0]
      const toolName = e.code || (e.todos ? 'update_todos' : e.method?.kernel === 'liupei_harness' || e.executor === 'liupei' ? 'run_liupei_harness'
        : e.method ? 'analyze_dependencies' : 'read_material')
      const row = add(entry, 'tool', e.text, turn, {
        name: toolName, parent: owner, phase: '已登记', phaseCode: 'REGISTERED',
        sources: e.sources, params: e.code ? { call: e.text } : e.todos ? { items: e.todos } : { materialId: source?.id }, call: e.step
      })
      toolsByStep.set(stepKey(e), row)
      tools.push(row); turn?.tools.push(row)
      if (owner) { owner.tools.push(row); owner.text = '（仅工具调用）' }
      continue
    }
    if (['toolStarted', 'toolResult', 'toolInterrupted'].includes(k)) {
      const row = toolsByStep.get(stepKey(e))
      if (!row) { add(entry, 'error', '调用归属待核对', turn); continue }
      attach(row, entry)
      if (k === 'toolStarted') {
        row.start = entry.time; row.phaseCode = 'RUNNING'
        row.phase = row.name === 'run_liupei_harness' ? '运行六辔编排'
          : row.name === 'analyze_dependencies' ? '运行内核'
          : row.name === 'typeset_manuscript' ? '正在试排'
          : row.name === 'ui_guide' ? '查阅画法'
          : row.name === 'draw_ui' ? '绘制界面'
          : isProjectTool(row.name) ? '进行中' : '正在读取'
      } else {
        row.failed = e.code === 'TOOL_FAILED' || Boolean(e.typeset?.blockingCode)
        row.phaseCode = k === 'toolResult' ? (row.failed ? 'TOOL_FAILED' : 'COMPLETED')
          : e.code === 'TOOL_NOT_STARTED' ? 'TOOL_NOT_STARTED' : 'MODEL_OUTCOME_UNKNOWN'
        row.phase = k === 'toolResult'
          ? (isProjectTool(row.name) || row.name === 'typeset_manuscript' || row.name === 'ui_guide' || row.name === 'draw_ui' || row.failed
            ? (e.text || (row.failed ? '未完成' : '已完成')) : '已完成')
          : e.code === 'TOOL_NOT_STARTED' ? '尚未执行' : '结果未知'
        row.end = entry.time
        if (e.typeset) row.typeset = e.typeset
        row.result = {
          status: row.phase, message: e.text || e.code, source: e.sources?.[0],
          ...(e.finding ? { finding: e.finding } : {}),
          ...(e.typeset ? { typeset: e.typeset } : {})
        }
      }
      continue
    }
    if (doc) {
      const id = e.task + '|' + doc.id
      let row = byOperation.get(id)
      if (!row) {
        row = add(entry, 'tool', '提议修改 ' + doc.target, turn, {
          name: 'propose_document', parent: request,
          params: { targetId: request?.options?.targetId, target: doc.target, proposedDigest: doc.after }
        })
        byOperation.set(id, row); tools.push(row); turn?.tools.push(row)
        if (request) { request.tools.push(row); request.text = '（仅工具调用）' }
      } else attach(row, entry)
      row.document = doc
      row.phaseCode = doc.state === 'unknown' ? 'MODEL_OUTCOME_UNKNOWN' : doc.state
      row.phase = EFFECT_STATES[doc.state] || doc.state
      if (['unknown', 'published', 'expired', 'notExecuted', 'rejected'].includes(doc.state)) {
        row.result = { status: row.phase, operation: doc.id, target: doc.target, before: doc.before, after: doc.after, format: doc.format }
        row.end = entry.time
      }
      if (!ENDED_PHASES.has(e.phase)) continue
    }
    if (['answer', 'plan'].includes(k) && request) {
      request.text = e.text; request.response = entry
      request.phase = k === 'plan' ? '计划' : '已完成'
      request.phaseCode = k === 'plan' ? 'PLAN' : 'COMPLETED'
      attach(request, entry)
    } else if (k === 'summary') {
      add(entry, 'summary', '整理了 ' + (e.references?.length || 0) + ' 条记录 · ' + e.usage.input + ' → ' + e.usage.output + ' 字节（本机）', null, { body: e.text })
    } else if (['coldReviewIntent', 'coldReviewResult', 'coldReviewFailed', 'coldReviewRead', 'coldReviewTriage',
      'normsCheckupIntent', 'normsCheckupResult', 'normsCheckupFailed'].includes(k)) {
      const label = k === 'coldReviewIntent' ? '独立冷复核 · ' + (e.options?.label || e.model || '') + ' · ' + e.text
        : k === 'coldReviewResult' ? '独立冷复核完成 · ' + (e.model || '')
        : k === 'coldReviewFailed' ? '独立冷复核未完成 · ' + (e.text || '')
        : k === 'coldReviewRead' ? '冷复核外发读取 · ' + (e.text || '')
        : k === 'coldReviewTriage' ? '冷复核消项 · ' + (e.text || '')
        : k === 'normsCheckupIntent' ? '规范冷体检 · ' + (e.options?.label || e.model || '')
        : k === 'normsCheckupResult' ? '规范冷体检完成 · ' + (e.model || '')
        : '规范冷体检未完成 · ' + (e.text || '')
      add(entry, k === 'coldReviewFailed' || k === 'normsCheckupFailed' ? 'error' : 'context', label, turn,
        { model: e.model, options: e.options, usage: e.usage, code: e.code })
    } else if (['commandScope', 'commandBackground', 'commandEnd'].includes(k)) {
      const label = k === 'commandScope' ? '命令写入范围' : k === 'commandBackground' ? '后台命令' : '后台命令结果'
      add(entry, ['FAILED', 'UNKNOWN'].includes(e.code) ? 'error' : 'context', label + ' · ' + (e.text || ''), turn, { code: e.code })
    } else if (['hostVerifyResult', 'workspaceDiff', 'deviationAttribution'].includes(k)) {
      const label = k === 'hostVerifyResult' ? '宿主独立复验 · ' + (e.hostVerify?.command || '') + ' · ' + (e.text || '')
        : k === 'workspaceDiff' ? '工作区对账 · ' + (e.workspaceDiff?.gitAvailable ? (e.workspaceDiff.changedPaths?.length || 0) + ' 处变动' : '非 Git 目录')
        : '偏离归因 · ' + (e.text || '')
      add(entry, k === 'hostVerifyResult' && e.code === 'TOOL_FAILED' ? 'error' : 'context', label, turn, { code: e.code })
    } else if (['grant', 'revoke', 'route', 'project', 'access', 'erased', 'resourceWriteGrant', 'resourceWriteRevoked'].includes(k) ||
      (k === 'retry' && e.code === 'SOURCE_SWITCH')) {
      add(entry, 'context', e.text || e.project || '项目', k === 'retry' ? turn : null, { sources: e.sources, code: e.code })
    } else if (['resourceWriteProposed', 'resourceWriteAccepted', 'resourceWriteApplied', 'resourceWriteRejected',
      'resourceWriteVoided', 'resourceWriteUnknown', 'resourceWriteReconciled'].includes(k)) {
      const card = e.resourceWriteCard
      const summary = card
        ? `${STEP_LABELS[k] || k} · ${card.appName}/${card.containerName}/${card.afterTitle} (${card.itemId}) · 提议者 ${card.proposer} · 决定 ${card.decision}`
        : (e.text || STEP_LABELS[k] || k)
      add(entry, k === 'resourceWriteUnknown' ? 'error' : 'decision', summary, turn, {
        code: e.code,
        params: card ? {
          cardId: card.cardId, containerId: card.containerId, itemId: card.itemId, proposer: card.proposer,
          beforeDigest: card.beforeDigest, proposedDigest: card.proposedDigest, newDigest: card.newDigest, decision: card.decision
        } : undefined
      })
    } else if (['approvedPlan', 'revisePlan', 'projectPlanReview', 'projectPlanAccepted', 'reviseProjectPlan',
      'projectPlanAmendReview', 'projectPlanAmended', 'reviseProjectPlanAmend', 'actionReview', 'actionApproved',
      'actionDenied', 'question', 'answered', 'declined', 'published', 'confirmed', 'stopping', 'stopped',
      'failed', 'interrupt', 'attemptFailed', 'answer', 'plan'].includes(k)) {
      const issue = ['failed', 'interrupt', 'attemptFailed'].includes(k)
      add(entry, issue ? 'error' : k === 'answer' || k === 'plan' ? 'assistant' : 'decision',
        e.text || e.detail || NOTE_LABELS[k] || STEP_LABELS[k] || e.code, turn, {
          code: e.code, detail: e.detail || null, resetAt: e.resetAt || null,
          providerRequestId: e.providerRequestId, providerTraceId: e.providerTraceId
        })
    }
    if (turn && ENDED_PHASES.has(e.phase)) {
      turn.end = entry.time; turn.boundary = entry.seq; turn.phase = e.phase
    }
  }
  for (const request of requests) {
    if (!request.end) {
      if (s.orphan || request.turn?.end) { request.phase = '结果待核对'; request.phaseCode = 'PENDING_CHECK'; request.text = request.phase }
      else if (s.attempt === request.source && s.stream) request.text = s.stream
    }
    if (!request.end && !request.turn?.end && s.busy) continue
    account(totals, request)
    if (request.turn) account(request.turn.totals, request)
  }
  for (const row of tools) if (!row.end && (s.orphan || row.turn?.end)) { row.phase = '结果待核对'; row.phaseCode = 'PENDING_CHECK' }
  for (const row of rows) {
    row.ms = row.timing?.elapsedMs ?? interval(row.start, row.end)
    row.lane = row.kind === 'assistant' ? 1 : row.kind === 'tool' ? 2 : 0
    row.preview = row.kind === 'tool' ? [row.name, row.text, '→', row.phase].join(' ') : row.text
    row.title = KIND_NAMES[row.kind] + ' · ' + row.preview.slice(0, 190)
    if (row.turn !== previous) { row.head = true; previous = row.turn }
  }
  return {
    rows, turns, requests, tools, bySeq, ratings, totals, latest, contextRequest,
    stats: { steps: steps.size, approvals, summaries, changedTurns: published.size }
  }
}

export function searchable(row) {
  return [
    row.text, row.preview, row.phase, row.code, row.instruction, row.body,
    row.providerRequestId, row.providerTraceId,
    row.index && '请求 #' + row.index, row.turn && '第 ' + row.turn.number + ' 轮',
    ...row.events.map(e => [
      e.item.text, e.item.kind, STEP_LABELS[e.item.kind], NOTE_LABELS[e.item.kind], e.item.model,
      e.item.code, e.item.providerRequestId, e.item.providerTraceId, JSON.stringify(e.item.sources),
      ...(e.item.attachments || []).map(f => f.name), JSON.stringify(e.item.document),
      JSON.stringify(e.item.resourceWriteCard), JSON.stringify(e.item.typeset), JSON.stringify(e.item.usage)
    ].join(' ')),
    JSON.stringify(row.options), JSON.stringify(row.params), JSON.stringify(row.result)
  ].join('\n').toLocaleLowerCase()
}

export function createTracePanel({
  pane, callService, panelAction, node, button, icon, namedIcon, notice,
  isVisible, isOverlay, unmaximizeOrCollapse
}) {
  const traceUI = { duration: false, folded: new Set(), foldedCalls: new Set(), limit: 180, hits: [], selected: null, detail: null }
  let currentSession = ''
  let events = []
  let schemas = []
  let meta = {}
  let traceKey = ''
  let traceModel = buildTrace([], {})
  let dirty = true
  let stale = false // the recorded events moved on while the panel was out of sight
  let inspected = ''
  let outputReqSeq = 0
  const outputCache = new Map()
  const loadingOutputs = new WeakMap()
  const thumbCache = new Map()

  // Build static shell DOM inside #tracePane
  const emptyEl = node('div', null, 'rpFileEmpty tpEmpty')
  emptyEl.id = 'traceEmpty'
  emptyEl.append(node('p', '当前会话尚无轨迹记录。发送消息后可在这里查看轮次、模型请求、工具调用与计时明细。'))
  emptyEl.hidden = true

  const traceEl = node('section', null, 'tpRoot')
  traceEl.id = 'trace'
  traceEl.setAttribute('aria-label', '会话轨迹')

  const toolsBar = node('div', null, 'tpTools')
  toolsBar.id = 'traceTools'
  toolsBar.setAttribute('role', 'toolbar')
  toolsBar.setAttribute('aria-label', '轨迹工具栏')

  const makeToolBtn = (id, glyph, label, ariaLabel) => {
    const b = node('button', null, 'tpToolBtn')
    b.type = 'button'
    b.id = id
    b.setAttribute('aria-pressed', 'false')
    b.setAttribute('aria-label', ariaLabel)
    b.title = ariaLabel
    b.append(icon(glyph), node('span', label))
    return b
  }
  const durationBtn = makeToolBtn('duration', 'clock', '时长', '使用实际时长')
  const turnsBtn = makeToolBtn('turns', 'collapse', '轮次', '收起所有轮次')
  const callsBtn = makeToolBtn('calls', 'collapse', '调用', '收起所有调用')

  const findLabel = node('label', null, 'tpFind')
  findLabel.id = 'traceFind'
  const searchInput = node('input')
  searchInput.type = 'text'
  searchInput.setAttribute('role', 'searchbox')
  searchInput.setAttribute('aria-label', '搜索轨迹')
  searchInput.id = 'searchTrace'
  searchInput.spellcheck = false
  searchInput.placeholder = '搜索'
  searchInput.maxLength = 180
  searchInput.autocomplete = 'off'
  findLabel.append(icon('search'), searchInput)

  const foundOut = node('output', null, 'tpFound')
  foundOut.id = 'found'
  foundOut.hidden = true

  const prevHitBtn = namedIcon('chevron-up', '上一个匹配项', () => navigateHit(-1))
  prevHitBtn.id = 'prevHit'
  prevHitBtn.className = 'tpHitBtn'
  prevHitBtn.hidden = true

  const nextHitBtn = namedIcon('chevron-down', '下一个匹配项', () => navigateHit(1))
  nextHitBtn.id = 'nextHit'
  nextHitBtn.className = 'tpHitBtn'
  nextHitBtn.hidden = true

  toolsBar.append(durationBtn, turnsBtn, callsBtn, findLabel, foundOut, prevHitBtn, nextHitBtn)

  const timelineEl = node('div', null, 'tpTimeline')
  timelineEl.id = 'timeline'
  timelineEl.setAttribute('role', 'region')
  timelineEl.setAttribute('aria-label', '轨迹时间线')
  const tracksEl = node('div', null, 'tpTracks')
  tracksEl.append(node('span', '输入'), node('span', '模型'), node('span', '工具'))
  const timelineScroll = node('div', null, 'tpTimelineScroll')
  timelineScroll.id = 'timelineScroll'
  const blocksEl = node('div', null, 'tpBlocks')
  blocksEl.id = 'blocks'
  timelineScroll.append(blocksEl)
  timelineEl.append(tracksEl, timelineScroll)

  const ledgerEl = node('div', null, 'tpLedger')
  ledgerEl.id = 'ledger'

  const rowsEl = node('div', null, 'tpRows')
  rowsEl.id = 'rows'
  rowsEl.tabIndex = 0
  rowsEl.setAttribute('aria-label', '轨迹记录')
  const tableEl = node('table')
  tableEl.setAttribute('aria-label', '按轮次查看记录')
  const evidenceEl = node('tbody')
  evidenceEl.id = 'evidence'
  tableEl.append(evidenceEl)
  const noHitsEl = node('p', '没有匹配的记录', 'tpNoHits')
  noHitsEl.id = 'noHits'
  noHitsEl.hidden = true
  const loadRowsBtn = button('加载更多记录', () => { traceUI.limit += 180; renderTrace() }, 'secondary tpLoadRows')
  loadRowsBtn.id = 'loadRows'
  loadRowsBtn.hidden = true
  rowsEl.append(tableEl, noHitsEl, loadRowsBtn)

  const inspectEl = node('aside', null, 'tpInspect')
  inspectEl.id = 'inspect'
  inspectEl.setAttribute('aria-label', '轨迹详情')
  inspectEl.hidden = true
  const inspectHead = node('div', null, 'tpInspectHead')
  const detailKindEl = node('b', null, 'tpTag')
  detailKindEl.id = 'detailKind'
  const detailNameEl = node('span', null, 'tpDetailName')
  detailNameEl.id = 'detailName'
  const closeInspectBtn = namedIcon('close', '关闭轨迹详情', () => collapseDetail())
  closeInspectBtn.id = 'closeInspect'
  closeInspectBtn.className = 'tpCloseInspect'
  inspectHead.append(detailKindEl, detailNameEl, closeInspectBtn)
  const detailTabsEl = node('div', null, 'tpDetailTabs')
  detailTabsEl.id = 'detailTabs'
  detailTabsEl.setAttribute('role', 'tablist')
  detailTabsEl.setAttribute('aria-label', '记录详情')
  const detailBodyEl = node('div', null, 'tpDetailBody')
  detailBodyEl.id = 'detailBody'
  detailBodyEl.tabIndex = 0
  detailBodyEl.setAttribute('role', 'tabpanel')
  inspectEl.append(inspectHead, detailTabsEl, detailBodyEl)

  ledgerEl.append(rowsEl, inspectEl)
  traceEl.append(toolsBar, timelineEl, ledgerEl)
  pane.replaceChildren(emptyEl, traceEl)

  const nearbyThumbs = typeof IntersectionObserver === 'function'
    ? new IntersectionObserver(entries => {
        for (const entry of entries) {
          if (entry.isIntersecting) {
            nearbyThumbs.unobserve(entry.target)
            entry.target._loadThumb?.()
          }
        }
      }, { rootMargin: '240px' })
    : null

  function copyValue(value) {
    const done = ok => { if (ok) notice?.('已复制') }
    const fallback = () => {
      const ta = node('textarea')
      const active = document.activeElement
      ta.value = value
      ta.className = 'tpClip'
      document.body.append(ta)
      ta.focus({ preventScroll: true })
      ta.select()
      let ok = false
      try { ok = document.execCommand('copy') } catch {}
      ta.remove()
      active?.focus({ preventScroll: true })
      done(ok)
    }
    if (navigator.clipboard?.writeText) {
      navigator.clipboard.writeText(value).then(() => done(true), fallback)
    } else {
      fallback()
    }
  }

  function pair(key, value) {
    const row = node('div', null, 'tpPair')
    row.append(node('span', key), node('span', value ?? '未记录'))
    return row
  }

  // D-112 (#302). Read-only identifier row with one-click copy; never triggers model calls.
  function copyablePair(key, value) {
    const row = node('div', null, 'tpPair tpPairCopy')
    const wrap = node('span', null, 'tpPairValue')
    const code = node('code', value, 'tpMonoId')
    const copy = button(null, () => copyValue(value), 'tpCopyIdBtn copyIdBtn')
    copy.append(icon('copy'), node('span', '复制'))
    copy.title = '复制' + key
    copy.setAttribute('aria-label', '复制' + key)
    wrap.append(code, copy)
    row.append(node('span', key), wrap)
    return row
  }

  function highlightInto(pre, text, lang) {
    if (!lang || text.length > 64000) { pre.textContent = text; return }
    for (const [kind, part] of tokens(text, 'a.' + lang)) {
      pre.append(kind ? node('span', part, 'tpCode-' + kind) : part)
    }
  }

  function codeBlock(text, label = '原文', wrap = true, lang = '') {
    const box = node('section', null, 'tpCodebox codebox')
    const bar = node('div', null, 'tpCodeBar')
    const pre = node('pre')
    highlightInto(pre, text, lang)
    const toggle = namedIcon('wrap', '自动换行', () => {
      pre.classList.toggle('wrapLines')
      toggle.setAttribute('aria-pressed', String(pre.classList.contains('wrapLines')))
    })
    toggle.className = 'tpCodeIconBtn'
    toggle.setAttribute('aria-pressed', String(wrap))
    const copyBtn = namedIcon('copy', '复制' + label, () => copyValue(text))
    copyBtn.className = 'tpCodeIconBtn'
    pre.classList.toggle('wrapLines', wrap)
    pre.tabIndex = 0
    bar.append(node('small', label), toggle, copyBtn)
    box.append(bar, pre)
    return box
  }

  function markdown(source) {
    const text = String(source || '')
    if (text.length > 48000) return node('pre', text, 'tpProse')
    const box = node('div', null, 'tpProse prose')
    const lines = text.replaceAll('\r', '').split('\n')
    if (lines.length > 900) return node('pre', text, 'tpProse')
    const tick = String.fromCharCode(96), fence = tick.repeat(3)
    const refButton = (label, uri) => {
      const btn = button(label, () => panelAction({ kind: 'openReference', uri }), 'tpRefLink')
      btn.dataset.refUri = uri
      btn.title = '打开指针 ' + uri
      return btn
    }
    const inline = (target, line) => {
      let start = 0, n = 0
      for (const m of line.matchAll(/\x60([^\x60\r\n]+)\x60|\*\*([^*\n]+)\*\*|~~([^~\n]+)~~|@\[([^\]\r\n]{1,200})\]\((longe:\/\/[a-z][a-z0-9-]{0,31}\/[A-Za-z0-9._:/-]+)\)|(longe:\/\/(?:dengxia|note)\/[A-Za-z0-9._:/-]*[A-Za-z0-9_])/g)) {
        if (++n > 90) break
        target.append(line.slice(start, m.index))
        if (m[1]) target.append(node('code', m[1]))
        else if (m[2]) target.append(node('strong', m[2]))
        else if (m[3]) target.append(node('s', m[3]))
        else if (m[4] && m[5]) target.append(refButton(m[4], m[5]))
        else if (m[6]) target.append(refButton(m[6], m[6]))
        start = m.index + m[0].length
      }
      target.append(line.slice(start))
      return target
    }
    const columns = line => line.trim().replace(/^\||\|$/g, '').split('|').map(v => v.trim())
    let list = null, paragraph = null
    for (let i = 0; i < lines.length; i++) {
      const line = lines[i]
      if (!line.trim()) { list = paragraph = null; continue }
      if (line.startsWith(fence)) {
        const block = []
        while (++i < lines.length && !lines[i].startsWith(fence)) block.push(lines[i])
        const lang = line.slice(3).trim().split(/\s+/)[0].slice(0, 24)
        box.append(codeBlock(block.join('\n'), lang || '代码', false, lang))
      } else if (line.includes('|') && lines[i + 1]?.includes('|') && columns(lines[i + 1]).every(c => /^:?-{3,}:?$/.test(c))) {
        const frame = node('div', null, 'tpTableFrame'), table = node('table')
        const addRow = (txt, kind) => {
          const tr = node('tr')
          for (const val of columns(txt).slice(0, 32)) tr.append(inline(node(kind), val))
          table.append(tr)
        }
        addRow(line, 'th'); i++
        while (lines[i + 1]?.includes('|')) addRow(lines[++i], 'td')
        frame.append(table); frame.tabIndex = 0; box.append(frame)
      } else if (/^#{1,5}\s/.test(line)) {
        box.append(inline(node('h' + Math.min(5, line.indexOf(' ') + 1)), line.slice(line.indexOf(' ') + 1)))
      } else if (/^(\s*[-+*]|\s*\d+\.)\s/.test(line)) {
        const tag = /^\s*\d/.test(line) ? 'ol' : 'ul'
        if (list?.localName !== tag) { list = node(tag); box.append(list) }
        list.append(inline(node('li'), line.replace(/^\s*(?:[-+*]|\d+\.)\s+/, '')))
        paragraph = null; continue
      } else if (line.startsWith('> ')) {
        box.append(inline(node('blockquote'), line.slice(2)))
      } else {
        if (!paragraph) { paragraph = node('p'); box.append(paragraph) }
        else paragraph.append(node('br'))
        inline(paragraph, line); list = null; continue
      }
      list = paragraph = null
    }
    return box
  }

  function todoLines(items) {
    const list = node('ol', null, 'tpTodoList')
    for (const item of items || []) {
      const li = node('li')
      li.dataset.status = item.status || 'pending'
      const mark = node('span', null, 'tpTodoMark')
      if (item.status === 'completed') mark.append(icon('done'))
      li.append(mark, node('span', item.text || ''), node('span', TODO_NAMES[item.status] || '', 'tpVisuallyHidden'))
      list.append(li)
    }
    return list
  }

  async function readAttachmentBase64(file, fromSession) {
    let text = ''
    for (let offset = 0; offset != null;) {
      const part = await callService('attachment', { session: fromSession, id: file.id, offset })
      text += part.data || ''
      offset = part.next
    }
    return text
  }

  function loadThumb(file, fromSession) {
    const cacheKey = fromSession + '|' + file.id
    if (!thumbCache.has(cacheKey)) {
      const promise = (async () => {
        const b64 = await readAttachmentBase64(file, fromSession)
        return 'data:' + file.type + ';base64,' + b64
      })()
      promise.catch(() => thumbCache.delete(cacheKey))
      thumbCache.set(cacheKey, promise)
    }
    return thumbCache.get(cacheKey)
  }

  function fileList(files, large = false) {
    const list = node('div', null, 'tpFiles files')
    list.setAttribute('role', 'group')
    list.setAttribute('aria-label', '附件')
    const erasedSet = new Set(meta.erased || [])
    const fromSession = currentSession
    for (const f of files) {
      if (erasedSet.has(f.id)) {
        const card = node('div', null, 'tpFile file erased')
        const face = node('span', null, 'tpFileFace fileFace')
        const facts = node('span', null, 'tpFileFacts fileFacts')
        face.append(icon(isImageFile(f) ? 'image' : 'file'))
        const b = node('b', f.name)
        b.title = f.name
        facts.append(b, node('small', '内容已删除 · ' + byteLabel(f.size || 0)))
        card.append(face, facts)
        list.append(card)
        continue
      }
      const card = node('div', null, 'tpFile file' + (large && isImageFile(f) ? ' large' : ''))
      card.dataset.file = f.id
      const open = button(null, e => {
        e?.stopPropagation?.()
        panelAction({ kind: 'openAttachment', file: f })
      }, 'tpFileOpen fileOpen')
      open.title = (isImageFile(f) ? '查看原图 · ' : '查看内容 · ') + f.name
      open.setAttribute('aria-label', (isImageFile(f) ? '查看原图 ' : '查看内容 ') + f.name + '，' + byteLabel(f.size || 0))
      const face = node('span', null, 'tpFileFace fileFace')
      const facts = node('span', null, 'tpFileFacts fileFacts')
      facts.append(node('b', f.name), node('small', byteLabel(f.size || 0)))
      open.append(face, facts)
      card.append(open)
      if (isImageFile(f)) {
        face.append(icon('image'))
        const doLoad = () => loadThumb(f, fromSession).then(src => {
          if (!card.isConnected || currentSession !== fromSession) return
          const img = node('img')
          img.alt = ''
          img.src = src
          img.draggable = false
          face.replaceChildren(img)
        }).catch(() => {
          if (card.isConnected && currentSession === fromSession) {
            card.classList.add('lost')
            facts.lastChild.textContent = '附件无法读取 · ' + byteLabel(f.size || 0)
          }
        })
        if (nearbyThumbs) {
          card._loadThumb = doLoad
          nearbyThumbs.observe(card)
        } else doLoad()
      } else {
        face.append(icon('file'))
      }
      list.append(card)
    }
    return list
  }

  async function loadOutput(row, box) {
    if (loadingOutputs.has(box)) return
    const from = currentSession
    const key = from + '|' + row.call
    const req = ++outputReqSeq
    loadingOutputs.set(box, req)
    try {
      if (!outputCache.has(key)) {
        const res = await callService('output', { session: from, step: row.call })
        if (currentSession !== from || !box.isConnected || loadingOutputs.get(box) !== req) return
        if (res?.text == null) {
          const reason = MISSING_OUTPUT_REASONS[res?.status] || '内容不在会话记录里，重启或撤回后不再保留。'
          box.replaceChildren(node('p', reason, 'tpSecondary'))
          return
        }
        outputCache.set(key, { text: res.text, status: res.status || null })
        if (outputCache.size > 60) outputCache.delete(outputCache.keys().next().value)
      }
      if (currentSession !== from || !box.isConnected || loadingOutputs.get(box) !== req) return
      const { text, status } = outputCache.get(key)
      const partial = status ? node('p', '只显示内联片段：' + (MISSING_OUTPUT_REASONS[status] || '完整输出暂时无法读取。'), 'tpSecondary') : null
      const show = (...nodes) => box.replaceChildren(...(partial ? [partial] : []), ...nodes)
      const pre = node('pre', null, 'tpOutputPre')
      pre.tabIndex = 0
      pre.setAttribute('aria-label', row.text + ' 的内容')
      if (['write_file', 'edit_file'].includes(row.name)) {
        for (const line of text.trimEnd().split('\n')) {
          pre.append(node('span', line + '\n', line[0] === '+' ? 'added' : line[0] === '-' ? 'removed' : line.startsWith('@@') ? 'place' : ''))
        }
        show(pre)
        return
      }
      const lines = text.split('\n')
      pre.textContent = text
      if (row.name === 'run_command' && (lines.length > 12 || text.length > 1024)) {
        const bar = node('div', null, 'tpOutputFilter')
        const query = node('input')
        query.type = 'search'
        query.placeholder = '在完整输出中查找…'
        query.setAttribute('aria-label', '在完整输出中查找')
        const count = node('span', '共 ' + lines.length + ' 行', 'tpOutputCount')
        query.oninput = () => {
          const needle = query.value.trim().toLocaleLowerCase()
          if (!needle) {
            pre.textContent = text
            count.textContent = '共 ' + lines.length + ' 行'
            return
          }
          const matched = []
          for (let i = 0; i < lines.length; i++) {
            if (lines[i].toLocaleLowerCase().includes(needle)) matched.push((i + 1) + ': ' + lines[i])
          }
          pre.textContent = matched.length ? matched.join('\n') : '（没有匹配的行）'
          count.textContent = '命中 ' + matched.length + ' / ' + lines.length + ' 行'
        }
        bar.append(query, count)
        show(bar, pre)
        return
      }
      show(pre)
    } catch {
      if (box.isConnected && currentSession === from) box.replaceChildren(node('p', '内容暂时无法读取。', 'tpSecondary'))
    } finally {
      if (loadingOutputs.get(box) === req) loadingOutputs.delete(box)
    }
  }

  function selectTabsIn(container, current) {
    for (const tab of container.querySelectorAll('[role=tab]')) {
      tab.tabIndex = tab === current ? 0 : -1
      tab.setAttribute('aria-selected', String(tab === current))
    }
  }

  function bindTabKeys(container, choose) {
    container.onkeydown = e => {
      if (!['Home', 'End', 'ArrowLeft', 'ArrowRight'].includes(e.key)) return
      const all = [...container.querySelectorAll('[role=tab]')]
      const i = all.indexOf(e.target)
      if (i < 0) return
      e.preventDefault()
      const next = e.key === 'Home' ? 0 : e.key === 'End' ? all.length - 1 : (i + (e.key === 'ArrowRight' ? 1 : -1) + all.length) % all.length
      choose(all[next])
      container.querySelectorAll('[role=tab]')[next]?.focus({ preventScroll: true })
    }
  }

  function pickTrace(row, section = '概述') {
    if (!row) return
    traceUI.selected = row.key
    traceUI.detail = section
    if (row.turn) traceUI.folded.delete(row.turn.id)
    if (row.parent) traceUI.foldedCalls.delete(row.parent.key)
  }

  // Several records (a tool call, a request without an answer) have no message of their own. Offer the closest
  // candidates in order and let the transcript take the first one it actually shows.
  const linkedSeqs = row => [row.response?.seq, ...row.events.map(e => e.seq), row.turn?.seq].filter(Boolean)
  function linkConversation(row) {
    panelAction({ kind: 'scrollMessage', seq: linkedSeqs(row) })
  }

  function locateRow(row, section = '概述', { focus = true, syncChat = false } = {}) {
    if (!row) return
    pickTrace(row, section)
    if (searchInput.value && !traceUI.hits.some(hit => hit.key === row.key)) searchInput.value = ''
    renderTrace()
    const target = rowsEl.querySelector('[aria-selected=true]')
    target?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
    if (syncChat) linkConversation(row)
    if (focus) {
      if (getComputedStyle(inspectEl).position === 'absolute') closeInspectBtn.focus({ preventScroll: true })
      else target?.focus({ preventScroll: true })
    }
  }

  function collapseDetail(restoreFocus = true) {
    const last = rowsEl.querySelector('[aria-selected=true]')
    traceUI.selected = traceUI.detail = null
    inspectEl.hidden = true
    inspected = ''
    detailBodyEl.replaceChildren()
    for (const item of ledgerEl.querySelectorAll('[aria-selected=true]')) item.setAttribute('aria-selected', 'false')
    for (const item of blocksEl.querySelectorAll('[aria-pressed=true]')) item.setAttribute('aria-pressed', 'false')
    if (restoreFocus) last?.focus({ preventScroll: true })
  }

  function barRow(row) {
    const b = button(null, () => locateRow(row, '概述', { focus: true, syncChat: true }), 'block ' + row.kind)
    b.dataset.key = row.key
    b.title = (row.turn ? '第 ' + row.turn.number + ' 轮 · ' : '') + row.title + (row.ms != null ? ' · ' + elapsed(row.ms) : '')
    b.setAttribute('aria-label', b.title)
    b.setAttribute('aria-pressed', String(traceUI.selected === row.key))
    if (row.timing?.firstTextMs != null && row.ms > 0) {
      const indicator = node('span')
      indicator.style.width = Math.max(0, Math.min(100, 100 * row.timing.firstTextMs / row.ms)) + '%'
      b.append(indicator)
    }
    return b
  }

  function renderTimeline(rows, hits, query) {
    const frag = document.createDocumentFragment()
    const timed = traceUI.duration
    const sample = rows.map(row => Math.max(1, row.ms || 0))
    const total = sample.reduce((sum, t) => sum + t, 0) || 1
    const width = timelineScroll.clientWidth
    const space = Math.max(width, rows.length * (width < 450 ? 12 : timed ? 17 : 13))
    blocksEl.style.width = space + 'px'
    const marked = new Set(hits)
    let x = 0, prior
    for (const [i, row] of rows.entries()) {
      const w = timed ? 7 + (space - 7 * rows.length) * sample[i] / total : space / Math.max(1, rows.length)
      const b = barRow(row)
      b.style.left = x + 'px'
      b.style.width = Math.max(4, w - 2) + 'px'
      b.style.top = (5 + 18 * row.lane) + 'px'
      if (prior && prior !== row.turn && row.turn) b.classList.add('newTurn')
      prior = row.turn
      b.classList.toggle('faint', !!query && !marked.has(row))
      frag.append(b)
      x += w
    }
    const old = document.hasFocus() ? blocksEl.querySelector(':focus')?.dataset.key : null
    blocksEl.replaceChildren(frag)
    if (old) blocksEl.querySelector('[data-key="' + old + '"]')?.focus({ preventScroll: true })
    const selected = blocksEl.querySelector('[aria-pressed=true]')
    if (selected) selected.scrollIntoView({ block: 'nearest', inline: 'nearest' })
  }

  function markMatch(dst, text, term) {
    const value = String(text || '')
    const at = term ? value.toLocaleLowerCase().indexOf(term) : -1
    if (at === -1) { dst.textContent = value.slice(0, 600); return }
    dst.append((at > 60 ? '…' : '') + value.slice(Math.max(0, at - 60), at),
      node('mark', value.slice(at, at + term.length)), value.slice(at + term.length, at + term.length + 280))
  }

  function foldButton(key, set, label, onChange) {
    const b = button(label, () => {
      if (set.has(key)) set.delete(key); else set.add(key)
      onChange()
    }, 'fold')
    b.setAttribute('aria-label', label)
    b.setAttribute('aria-expanded', String(!set.has(key)))
    return b
  }

  function traceLine(row, term) {
    const tr = node('tr'), rail = node('td', null, 'rail'), kind = node('td'), content = node('td')
    const selected = traceUI.selected === row.key
    tr.tabIndex = 0
    tr.dataset.key = row.key
    tr.dataset.seq = row.seq
    tr.setAttribute('aria-selected', String(selected))
    tr.setAttribute('aria-label', (row.index ? '请求 ' + row.index + '，' : '') + row.title)
    const focusAfter = () => {
      renderTrace()
      evidenceEl.querySelector('[data-key="' + row.key + '"] .fold')?.focus({ preventScroll: true })
    }
    if (row.kind === 'user') {
      const t = row.turn
      const b = foldButton(t.id, traceUI.folded, '第 ' + t.number + ' 轮', focusAfter)
      b.disabled = !!term
      rail.append(b)
      tr.classList.add('turnStart')
    } else if (row.index) {
      const b = foldButton(row.key, traceUI.foldedCalls, '请求 #' + row.index, focusAfter)
      b.classList.add('stepDot')
      if (term || !row.tools.length) {
        b.disabled = false
        b.removeAttribute('aria-expanded')
        b.onclick = () => locateRow(row, '选项', { focus: true, syncChat: true })
      }
      rail.append(b)
    }
    kind.append(node('span', KIND_NAMES[row.kind], 'tpTag tag ' + row.kind))
    const collapsed = !term && row.turn && traceUI.folded.has(row.turn.id)
    if (collapsed) {
      content.append(node('small', row.turn.requests.length + ' 步 · ' + row.turn.tools.length + ' 次工具调用　'))
    }
    if (row.kind === 'tool') {
      tr.classList.add('toolRow')
      const summary = node('div', null, 'toolSummary')
      const params = node('span'), result = node('span')
      markMatch(params, row.name + ' ' + JSON.stringify(row.params), term)
      markMatch(result, row.phase + ' ' + (row.document?.target || row.sources?.[0]?.name || '') + ' ' + (row.result ? JSON.stringify(row.result) : ''), term)
      summary.append(params, node('small', '→'), result)
      content.append(summary)
    } else {
      const span = node('span')
      markMatch(span, row.preview, term)
      content.append(span)
      if (row.files?.length) content.append(fileList(row.files))
      if (!term && row.tools?.length && traceUI.foldedCalls.has(row.key)) {
        content.append(node('small', ' · ' + row.tools.length + ' 次工具调用'))
      }
    }
    if (term && !content.querySelector('mark')) {
      const match = node('span', null, 'hitText')
      const domain = searchable(row)
      markMatch(match, domain.slice(Math.max(0, domain.indexOf(term) - 20)), term)
      content.prepend(match)
    }
    tr.append(rail, kind, content)
    tr.title = row.title
    tr.onclick = e => {
      if (e.target.closest('button')) return
      if (traceUI.selected === row.key) collapseDetail()
      else locateRow(row, '概述', { focus: true, syncChat: true })
    }
    tr.onkeydown = e => {
      if (e.target !== tr) return
      if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); locateRow(row, '概述', { focus: true, syncChat: true }) }
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault()
        const next = e.key === 'ArrowDown' ? tr.nextElementSibling : tr.previousElementSibling
        next?.focus()
      }
    }
    return tr
  }

  function inspectValue(value, label) {
    const raw = pretty(value), box = codeBlock(raw, label)
    if (!value || typeof value !== 'object' || raw.length > 48000) return box
    const bar = box.firstChild, wrapBtn = bar.children[1], pre = box.lastChild
    const fields = node('div', null, 'jsonFields')
    fields.setAttribute('role', 'group')
    fields.setAttribute('aria-label', label + ' 字段')
    let budget = 400
    function fill(container, object, level) {
      if (level > 12) return false
      for (const [key, entry] of Object.entries(object)) {
        if (--budget < 0) return false
        const name = node('span', Array.isArray(object) ? '[' + key + ']' : key, 'fieldName')
        if (entry !== null && typeof entry === 'object') {
          const group = node('details'), header = node('summary')
          header.append(name, node('small', Object.keys(entry).length + ' 项'))
          group.open = level < 2
          group.append(header)
          if (!fill(group, entry, level + 1)) return false
          container.append(group)
        } else {
          const line = node('div', null, 'fieldPair')
          line.append(name, node('span', JSON.stringify(entry), 'fieldValue'))
          container.append(line)
        }
      }
      return true
    }
    if (!fill(fields, JSON.parse(raw), 0) || !fields.childElementCount) return box
    const source = button('原文', () => {
      const useRaw = fields.isConnected
      source.setAttribute('aria-pressed', String(useRaw))
      wrapBtn.hidden = !useRaw
      if (useRaw) fields.replaceWith(pre)
      else pre.replaceWith(fields)
    }, 'fieldSwitch')
    source.title = '切换 JSON 原文'
    source.setAttribute('aria-pressed', 'false')
    bar.insertBefore(source, wrapBtn)
    wrapBtn.hidden = true
    pre.replaceWith(fields)
    return box
  }

  function inspectRow(row) {
    inspected = inspectSignature(row)
    const parent = row.parent || row, options = parent.options
    const at = row.turn ? '第 ' + row.turn.number + ' 轮' : '会话'
    detailKindEl.className = 'tpTag tag ' + row.kind
    detailKindEl.textContent = row.index ? '请求 #' + row.index : KIND_NAMES[row.kind]
    detailNameEl.textContent = at + (parent.step ? ' · 第 ' + parent.step + ' 步' : '') + (Number(parent.attempt) > 1 ? ' · 尝试 ' + parent.attempt : '')
    const sections = new Map()
    const summary = []
    sections.set('概述', () => summary)
    const display = (key, value, label = key) => sections.set(key, () => [inspectValue(value, label)])
    if (row.phase) summary.push(pair('状态', row.phase))
    if (row.parent) summary.push(button('查看请求 #' + parent.index, () => locateRow(parent, '概述', { focus: true, syncChat: true }), 'rpTextLink'))
    if (row.kind === 'tool') {
      const schema = schemas.find(t => t.function?.name === row.name)
      summary.push(pair('工具', row.name), pair('调用号', row.call || row.document?.id))
      for (const [title, item] of [['参数', row.params], ['结果', row.result || { status: row.phase }]]) {
        summary.push(codeBlock(pretty(item), title))
        display(title, item, title + ' JSON')
      }
      display('Schema', schema || '未记录工具定义', 'Schema')
      if (isProjectTool(row.name)) {
        const box = node('div', null, 'tpCallOutput')
        summary.push(row.result ? button('查看内容', () => loadOutput(row, box), 'secondary tpSmallBtn') : node('p', '尚无结果', 'tpSecondary'), box)
      }
      if (row.name === 'read_material') {
        const id = row.sources?.[0]?.id
        if ((meta.sources || []).some(m => m.id === id)) {
          summary.push(button('查看已授权的原文', () => panelAction({ kind: 'presentMaterial', id }), 'secondary tpSmallBtn'))
        } else {
          summary.push(node('p', '仅保留材料来源和版本。原文需要重新选择。', 'tpSecondary'))
        }
      }
      if (row.name === 'update_todos') summary.unshift(todoLines(row.params?.items))
      if (row.typeset) {
        const ts = row.typeset
        summary.unshift(
          pair('书稿编号', ts.manuscriptId),
          ...(ts.formatVersion ? [pair('灯下格式版本', ts.formatVersion)] : []),
          ...(ts.manuscriptDigest ? [pair('书稿摘要', ts.manuscriptDigest)] : []),
          pair('试排结论', ts.blockingCode ? (ts.blockingMessage || ts.blockingCode)
            : ts.stale ? '试排期间书稿又改过，结果不是这一稿的'
            : (ts.ok ? '通过（0 处问题）' : `发现 ${ts.issueCount || 0} 处问题`))
        )
        if (ts.blockingAction === 'login' || ts.blockingAction === 'consent') {
          summary.unshift(button(
            ts.blockingAction === 'login' ? '登录并连接灯下账户…' : '同意把这份书稿发到灯下试排…',
            () => panelAction({ kind: 'openTypesetSetup', manuscriptId: ts.manuscriptId, action: ts.blockingAction }),
            'primary tpSmallBtn'
          ))
        }
      }
      if (row.document) summary.push(pair('操作号', row.document.id), pair('字节格式', row.document.format))
    } else if (row.kind === 'system') {
      summary.push(node('pre', row.instruction, 'tpSystemPre'))
    } else {
      if (row.kind === 'assistant') summary.push(pair('模型', options?.label || row.model))
      if (row.providerRequestId) summary.push(copyablePair('提供方请求号', row.providerRequestId))
      if (row.providerTraceId) summary.push(copyablePair('提供方追踪号', row.providerTraceId))
      if (row.kind === 'assistant' && options?.effectiveMaxTokens != null) {
        summary.push(pair('实发输出上限', options.maxTokensClamped
          ? options.effectiveMaxTokens.toLocaleString() + '（按余量调低，配置上限 ' + options.reserve.toLocaleString() + '）'
          : options.effectiveMaxTokens.toLocaleString()))
      }
      if (row.code && !['LOCAL_BYTES', 'PROVIDER'].includes(row.code)) summary.push(pair('原因', CAUSES[row.code] || row.code))
      if (row.detail) summary.push(pair('说明', row.detail))
      if (row.retry) summary.push(pair(row.retryCode === 'OVERFLOW_COMPACT_RETRY' ? '溢出恢复' : '重试', row.retry))
      summary.push(markdown(row.body || row.text || '无内容'))
      if (row.files?.length) {
        summary.push(fileList(row.files, true), ...row.files.map(f => pair(f.name, f.type + ' · ' + (f.size || 0).toLocaleString() + ' 字节 · ' + f.digest)))
      }
      if (row.sources) for (const source of row.sources) summary.push(pair(source.name, source.digest))
      display('原始内容', row.body || row.text)
    }
    if (options && row.kind !== 'tool') {
      const { instruction, tools, ...settings } = options
      display('系统提示词', instruction)
      display('工具', schemas.filter(t => (tools || []).includes(t.function?.name)))
      display('选项', { model: parent.model, ...settings })
    }
    if (row.index) {
      sections.set('用量', () => {
        const u = row.usage, unit = row.local ? ' 字节' : ' tok'
        if (!u) return [node('p', '未报告用量', 'tpSecondary')]
        const list = [pair('输入', u.input + unit), pair('输出', u.output + unit)]
        if (row.options?.context) list.push(pair('发送前占用', row.options.context.input + unit))
        if (row.timing?.inputOverrun) list.push(pair('实报超出估算', row.timing.inputOverrun + unit))
        if (!row.local) {
          list.push(pair('推理', u.reasoning + unit), pair('缓存读取', u.cacheRead + unit),
            pair('缓存写入', (u.write5m + u.write1h) + unit))
        }
        list.push(pair('会话累计', usageLabel(traceModel.totals)))
        return list
      })
      if (row.usage) summary.push(pair('本次请求', row.usage.input + ' 输入 · ' + row.usage.output + (row.local ? ' 输出（字节）' : ' 输出（token）')))
      for (const t of row.tools) summary.push(button(t.text + ' · ' + t.phase, () => locateRow(t, '概述', { focus: true, syncChat: true }), 'rpTextLink'))
    }
    if (row.kind === 'tool' || row.index) {
      summary.push(pair('开始时间', localTime(row.start, true)), pair('时长', elapsed(row.ms)))
      sections.set('计时', () => {
        const stamp = button(localTime(row.start, true), () => {
          stamp.textContent = stamp.textContent.includes(':') ? String(+new Date(row.start)) : localTime(row.start, true)
        }, 'rpTextLink')
        stamp.title = '切换本地时间与 Unix 毫秒'
        const list = [stamp, pair('总时长', elapsed(row.ms)), pair('计时来源', row.timing ? '请求计时' : '会话时间戳')]
        if (row.index) {
          const first = row.timing?.firstTextMs
          list.push(pair('首段文本延迟', elapsed(first)))
          if (first != null && row.ms >= first) list.push(pair('生成', elapsed(row.ms - first)))
          if (row.timing?.localStallMs > 0) list.push(pair('本机阻塞', elapsed(row.timing.localStallMs)))
          if (!row.local && row.usage?.output && first != null && row.ms > first) {
            list.push(pair('吞吐量', Math.round(1000 * row.usage.output / (row.ms - first)) + ' tok/s'))
          }
        }
        if (row.document) list.push(node('p', '包含审阅与等待决定的时间。', 'tpSecondary'))
        return list
      })
    }
    sections.set('记录', () => row.events.flatMap(e => [
      pair('#' + e.seq + ' · ' + (STEP_LABELS[e.item.kind] || NOTE_LABELS[e.item.kind] || e.item.kind), localTime(e.time, true)),
      codeBlock(pretty(e.item), '本机记录')
    ]))
    if (row.turn) {
      summary.push(button('在对话中查看', () => {
        if (isOverlay?.()) unmaximizeOrCollapse?.()
        panelAction({ kind: 'goMessage', seq: linkedSeqs(row), focus: true })
      }, 'secondary tpSmallBtn'))
    }
    if (!sections.has(traceUI.detail)) traceUI.detail = '概述'
    const openSection = label => {
      traceUI.detail = label
      const tab = [...detailTabsEl.children].find(t => t.textContent === label)
      selectTabsIn(detailTabsEl, tab)
      tab?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
      detailBodyEl.setAttribute('aria-label', label)
      detailBodyEl.replaceChildren(...sections.get(label)())
      detailBodyEl.scrollTop = 0
    }
    const oldFocus = document.hasFocus() && detailTabsEl.contains(document.activeElement)
    const oldScroll = detailBodyEl.dataset.key === row.key ? detailBodyEl.scrollTop : 0
    detailTabsEl.replaceChildren(...[...sections.keys()].map(label => {
      const tab = button(label, () => openSection(label), 'tpDetailTab')
      tab.setAttribute('role', 'tab')
      tab.setAttribute('aria-controls', 'detailBody')
      return tab
    }))
    bindTabKeys(detailTabsEl, b => openSection(b.textContent))
    openSection(traceUI.detail)
    detailBodyEl.dataset.key = row.key
    detailBodyEl.scrollTop = oldScroll
    if (oldFocus) detailTabsEl.querySelector('[aria-selected=true]')?.focus({ preventScroll: true })
  }

  function inspectSignature(row) {
    return JSON.stringify([row.key, row.phase, row.text, row.code, row.retry, row.end, row.events.length,
      row.tools?.map(t => t.phase), row.index ? traceModel.totals : '', schemas.length, meta.erased, meta.sources])
  }

  function refreshModel() {
    if (!stale) return
    stale = false
    traceModel = buildTrace(events, meta)
  }

  function renderTrace() {
    dirty = false
    refreshModel()
    const { rows, turns, requests } = traceModel
    const empty = !rows.length
    emptyEl.hidden = !empty
    traceEl.hidden = empty
    if (empty) {
      inspectEl.hidden = true
      return
    }
    const term = searchInput.value.trim().toLocaleLowerCase()
    const matching = term ? rows.filter(r => searchable(r).includes(term)) : rows
    traceUI.hits = matching
    const shown = term ? matching : rows.filter(r =>
      (!r.turn || r.kind === 'user' || !traceUI.folded.has(r.turn.id)) &&
      (!r.parent || !traceUI.foldedCalls.has(r.parent.key)))
    const index = shown.findIndex(r => r.key === traceUI.selected)
    if (index >= 0) traceUI.limit = Math.max(traceUI.limit, index + 1)
    const selected = shown[index]
    prevHitBtn.hidden = nextHitBtn.hidden = foundOut.hidden = !term
    prevHitBtn.disabled = nextHitBtn.disabled = !shown.length
    foundOut.textContent = (index < 0 ? '' : (index + 1) + '/') + shown.length
    noHitsEl.hidden = !!shown.length
    loadRowsBtn.hidden = traceUI.limit >= shown.length
    const focusRow = document.hasFocus() ? evidenceEl.querySelector(':focus')?.closest('tr')?.dataset.key : null
    evidenceEl.replaceChildren(...shown.slice(0, traceUI.limit).map(r => traceLine(r, term)))
    if (focusRow) evidenceEl.querySelector('[data-key="' + focusRow + '"]')?.focus({ preventScroll: true })
    renderTimeline(rows, matching, term)
    const actions = [
      [durationBtn, traceUI.duration, '使用等宽操作', '使用实际时长', false],
      [turnsBtn, turns.length > 0 && turns.every(t => traceUI.folded.has(t.id)), '展开所有轮次', '收起所有轮次', !!term || !turns.length],
      [callsBtn, requests.some(r => r.tools.length) && requests.every(r => !r.tools.length || traceUI.foldedCalls.has(r.key)), '展开所有调用', '收起所有调用', !!term || !traceModel.tools.length]
    ]
    for (const [b, pressed, on, off, disabled] of actions) {
      b.title = pressed ? on : off
      b.setAttribute('aria-label', b.title)
      b.setAttribute('aria-pressed', String(pressed))
      b.disabled = disabled
    }
    inspectEl.hidden = !selected
    // A running task re-renders on every poll. Rebuild the detail only when this record changed, so opened
    // output, expanded fields and a text selection survive.
    if (selected) {
      if (inspectSignature(selected) !== inspected || detailTabsEl.querySelector('[aria-selected=true]')?.textContent !== traceUI.detail) {
        inspectRow(selected)
      }
    }
  }

  function navigateHit(dir) {
    const hits = traceUI.hits
    if (!hits.length) return
    const i = hits.findIndex(r => r.key === traceUI.selected)
    locateRow(hits[i < 0 ? (dir < 0 ? hits.length - 1 : 0) : (i + dir + hits.length) % hits.length], '概述', { focus: false, syncChat: true })
  }

  // Event bindings
  durationBtn.onclick = () => { traceUI.duration = !traceUI.duration; renderTrace() }
  turnsBtn.onclick = () => {
    const closed = traceModel.turns.length > 0 && traceModel.turns.every(t => traceUI.folded.has(t.id))
    traceUI.folded = new Set(closed ? [] : traceModel.turns.map(t => t.id))
    renderTrace()
  }
  callsBtn.onclick = () => {
    const closed = traceModel.requests.some(r => r.tools.length) && traceModel.requests.every(r => !r.tools.length || traceUI.foldedCalls.has(r.key))
    traceUI.foldedCalls = new Set(closed ? [] : traceModel.requests.map(r => r.key))
    renderTrace()
  }
  searchInput.oninput = () => { traceUI.selected = null; traceUI.limit = 180; renderTrace(); rowsEl.scrollTop = 0 }
  searchInput.onkeydown = e => {
    if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); navigateHit(e.shiftKey ? -1 : 1) }
    if (e.key === 'Escape') {
      e.preventDefault()
      e.stopPropagation()
      if (searchInput.value) { searchInput.value = ''; searchInput.oninput() }
      else searchInput.blur()
    }
  }

  let dragging = null
  blocksEl.addEventListener('pointerdown', e => { if (e.button === 0) dragging = e.clientX })
  blocksEl.addEventListener('pointermove', e => {
    if (!(e.buttons & 1) || dragging == null || Math.abs(dragging - e.clientX) < 4) return
    const target = e.target.closest('button')
    if (!target || target.dataset.key === traceUI.selected) return
    const row = traceModel.rows.find(r => r.key === target.dataset.key)
    if (row) locateRow(row, '概述', { focus: false, syncChat: true })
  })
  window.addEventListener('pointerup', () => { dragging = null })
  window.addEventListener('pointercancel', () => { dragging = null })
  window.addEventListener('blur', () => { dragging = null })

  if (typeof ResizeObserver === 'function') {
    new ResizeObserver(() => {
      if (isVisible?.() && traceModel.rows.length) renderTimeline(traceModel.rows, traceUI.hits, searchInput.value.trim())
    }).observe(timelineScroll)
  }

  // Keyboard shortcuts when trace panel is active
  document.addEventListener('keydown', e => {
    if (!isVisible?.() || e.isComposing || e.defaultPrevented ||
        document.querySelector('dialog[open],:popover-open,[aria-modal="true"]:not([hidden])')) return
    if (e.key === 'Escape' && !inspectEl.hidden && e.target !== searchInput) {
      e.preventDefault()
      e.stopPropagation()
      collapseDetail(true)
      return
    }
    if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey && e.key.toLowerCase() === 'f' &&
        pane.contains(document.activeElement)) {
      e.preventDefault()
      searchInput.focus()
      searchInput.select()
    }
  }, true)

  function resetState() {
    traceUI.folded.clear()
    traceUI.foldedCalls.clear()
    traceUI.selected = null
    traceUI.detail = null
    traceUI.limit = 180
    traceUI.hits = []
    searchInput.value = ''
    inspectEl.hidden = true
    inspected = ''
    outputCache.clear()
    thumbCache.clear()
    blocksEl.replaceChildren()
    evidenceEl.replaceChildren()
    detailBodyEl.replaceChildren()
    detailTabsEl.replaceChildren()
  }

  return {
    setData(payload) {
      if (!payload || !payload.session) {
        const had = !!currentSession || events.length > 0
        currentSession = ''
        events = []
        schemas = []
        meta = {}
        traceKey = ''
        traceModel = buildTrace([], {})
        stale = false
        resetState()
        if (had || dirty) {
          if (isVisible?.()) renderTrace()
          else dirty = true
        }
        return
      }
      const switched = payload.session !== currentSession || payload.full === true
      if (switched) {
        if (payload.session !== currentSession) resetState()
        currentSession = payload.session
        events = Array.isArray(payload.events) ? [...payload.events] : []
        if (Array.isArray(payload.schemas)) schemas = payload.schemas
        meta = payload.meta || {}
      } else {
        if (Array.isArray(payload.appendedEvents) && payload.appendedEvents.length) {
          const lastSeq = events.at(-1)?.seq || 0
          for (const ev of payload.appendedEvents) {
            if (ev && ev.seq > lastSeq) events.push(ev)
          }
        }
        if (Array.isArray(payload.schemas)) schemas = payload.schemas
        if (payload.meta) meta = payload.meta
      }
      const seq = events.at(-1)?.seq || 0
      const erasedSig = (meta.erased || []).join(',')
      const sourcesSig = (meta.sources || []).map(m => m.id).join(',')
      const nextKey = [currentSession, events.length, seq, meta.busy ? 1 : 0, meta.orphan ? 1 : 0,
        meta.stream?.length || 0, meta.attempt || '', meta.revision || 0, erasedSig, sourcesSig, schemas.length].join('|')
      if (nextKey === traceKey && !switched) return
      traceKey = nextKey
      stale = true
      if (isVisible?.()) renderTrace()
      else dirty = true
    },
    activate() {
      if (dirty || (!evidenceEl.childElementCount && traceModel.rows.length) || (!traceModel.rows.length && emptyEl.hidden)) {
        renderTrace()
      } else if (traceModel.rows.length) {
        renderTimeline(traceModel.rows, traceUI.hits, searchInput.value.trim())
      }
    },
    locate({ key, seq, section = '概述', focus = true } = {}) {
      if (dirty) renderTrace()
      const row = (key && traceModel.rows.find(r => r.key === key)) ||
        (seq != null && (traceModel.bySeq.get(seq) || traceModel.rows.find(r => r.seq === seq))) || null
      if (row) locateRow(row, section, { focus, syncChat: false })
      else if (isVisible?.()) renderTrace()
    },
    refit() {
      if (isVisible?.() && traceModel.rows.length) {
        renderTimeline(traceModel.rows, traceUI.hits, searchInput.value.trim())
      }
    }
  }
}
