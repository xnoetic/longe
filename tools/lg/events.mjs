import { existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { spawnSync } from 'node:child_process'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { Failure, home } from './client.mjs'

const WAKE_COOLDOWN_MS = 5 * 60 * 1000
const SEVEN_DAYS_MS = 7 * 24 * 60 * 60 * 1000

// Host R-6, R-100, R-101 · #381. Read-only inspection of <home>/event-catalog-v1.json without waking any worker.
export function readEventCatalogLedger(profileHome = home) {
  const file = join(profileHome, 'event-catalog-v1.json')
  if (!existsSync(file)) return { exists: false, readable: true, ledger: null }
  let stat
  try { stat = lstatSync(file) } catch { return { exists: true, readable: false, ledger: null } }
  if (stat.isSymbolicLink() || !stat.isFile()) return { exists: true, readable: false, ledger: null }
  if (stat.size > 4 * 1024 * 1024) return { exists: true, readable: false, ledger: null }
  try {
    const parsed = JSON.parse(readFileSync(file, 'utf8'))
    if (!parsed || parsed.schema !== 1 || !Array.isArray(parsed.consents))
      return { exists: true, readable: false, ledger: null }
    return { exists: true, readable: true, ledger: parsed }
  } catch {
    return { exists: true, readable: false, ledger: null }
  }
}

// Host R-6, R-100, R-101 · #381. Explains why each event-declaring app was or wasn't woken.
// Strictly read-only: never wakes workers, never prints titles, paths, commands or body text.
export function explainEvents(state, ledgerResult, app, nowMs = Date.now()) {
  if (ledgerResult && ledgerResult.readable === false) {
    return {
      action: 'event',
      allowed: false,
      code: 'READ_ONLY',
      reason: '事件订阅账本损坏，无法读取。原文件没有改动。'
    }
  }
  const ledger = ledgerResult?.ledger ?? null
  const apps = Array.isArray(state?.applications) ? state.applications : []
  const byKey = new Map(apps.map(item => [item.key, item]))
  const consents = Array.isArray(ledger?.consents) ? ledger.consents : []
  const consentByKey = new Map(consents.map(c => [c.appKey, c]))

  // Merge apps declaring events in live state with any recorded consent entries.
  const keys = new Set()
  for (const item of apps) {
    if (Array.isArray(item.events) && item.events.length > 0) keys.add(item.key)
  }
  for (const c of consents) keys.add(c.appKey)

  const rows = []
  for (const key of keys) {
    const live = byKey.get(key)
    const consent = consentByKey.get(key)
    const packageId = live?.id ?? consent?.packageId ?? ''
    if (app && packageId !== app && key !== app) continue

    const active = Boolean(live && live.installation?.state === 'active' && live.running)
    const workerState = live?.worker?.state ?? null
    const declaredKinds = live?.events ?? consent?.declaredKinds ?? []
    const consentedKinds = consent?.consentedKinds ?? []
    const excludedProjects = consent?.excludedProjects ?? []
    const revoked = Boolean(consent?.revoked)
    const needsReconfirm = Boolean(consent?.needsReconfirm)
    const pendingNewKinds = consent?.pendingNewKinds ?? []
    const outbox = ledger?.outbox && Array.isArray(ledger.outbox[key]) ? ledger.outbox[key] : []
    const outboxCount = outbox.length
    const scheduledWakeCount = Array.isArray(ledger?.wakes)
      ? ledger.wakes.filter(w => w.appKey === key).length : 0
    const openProposalCount = Array.isArray(ledger?.proposals)
      ? ledger.proposals.filter(p => p.appKey === key && p.status === 'open').length : 0
    const wakesLast7Days = Array.isArray(consent?.recentWakeTimestampsMs)
      ? consent.recentWakeTimestampsMs.filter(ts => nowMs - ts <= SEVEN_DAYS_MS).length : 0
    const mutedRules = consent?.ruleSilences && typeof consent.ruleSilences === 'object'
      ? Object.entries(consent.ruleSilences).filter(([, v]) => v?.muted).map(([k]) => k).sort()
      : []

    let allowed = true
    let code = 'OK'
    let reason = '当前允许按节拍叫醒并投递待发事件。'
    if (!active) {
      allowed = false
      code = 'PROVIDER_STOPPED'
      reason = '应用未在运行（已停用、需修复或已卸载）。'
    } else if (workerState === 'held') {
      allowed = false
      code = 'PROVIDER_STOPPED'
      reason = '后台程序停在「起不来」，请在应用管理点击重试。'
    } else if (revoked) {
      allowed = false
      code = 'DENIED'
      reason = '用户已撤回该应用的事件订阅同意。'
    } else if (needsReconfirm) {
      allowed = false
      code = 'EVENTS_RECONFIRM'
      reason = `升级新增了事件种类（${pendingNewKinds.join('、')}），待重新确认。`
    } else if (consentedKinds.length === 0) {
      allowed = false
      code = 'DENIED'
      reason = '尚未同意任何事件种类。'
    } else if (consent?.lastWakeAtMs > 0 && nowMs - consent.lastWakeAtMs < WAKE_COOLDOWN_MS) {
      allowed = true
      code = 'OK'
      reason = '仍在 5 分钟叫醒冷却期内。'
    } else if (outboxCount === 0) {
      allowed = true
      code = 'OK'
      reason = '当前没有待送达的事件。'
    }

    rows.push({
      action: 'event',
      app: packageId,
      appName: live?.name ?? consent?.appName ?? packageId,
      allowed,
      code,
      reason,
      declaredKinds,
      consentedKinds,
      excludedProjects,
      revoked,
      needsReconfirm,
      ...(pendingNewKinds.length ? { pendingNewKinds } : {}),
      outboxCount,
      scheduledWakeCount,
      openProposalCount,
      wakesLast7Days,
      submittedProposalCount: consent?.submittedProposalCount ?? 0,
      rejectedProposalCount: consent?.rejectedProposalCount ?? 0,
      mutedRules
    })
  }

  if (!rows.length) {
    return {
      action: 'event',
      allowed: false,
      code: 'NO_APP',
      reason: app
        ? '这款应用没有声明事件订阅，或尚未安装。'
        : '当前没有声明事件订阅的应用。'
    }
  }
  return rows.length === 1 ? rows[0] : { applications: rows }
}

// M16 #376/#379/#380/#381. Synthetic offline demo fixture for Host TaskBoard & Taiwei external Git watch.
// Always writes into a fresh temporary folder; never modifies a profile, installs, starts or calls a model.
export function taiweiSeed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-taiwei-'))
  const repoDir = join(folder, 'external-git-repo')
  mkdirSync(repoDir, { recursive: true, mode: 0o700 })

  const runGit = (args) => {
    const res = spawnSync('git', args, {
      cwd: repoDir,
      encoding: 'utf8',
      env: {
        ...process.env,
        GIT_AUTHOR_NAME: 'Longe Synthetic',
        GIT_AUTHOR_EMAIL: 'synthetic@longe.local',
        GIT_COMMITTER_NAME: 'Longe Synthetic',
        GIT_COMMITTER_EMAIL: 'synthetic@longe.local'
      }
    })
    if (res.status !== 0) throw new Failure('UNAVAILABLE', 3, { step: 'git', args })
  }

  runGit(['init', '-b', 'main'])
  writeFileSync(join(repoDir, 'README.md'), '# 太微外部 Git 盯盘合成示例仓\n\n纯合成文件，用于演示每半小时无路径计数扫描。\n')
  runGit(['add', 'README.md'])
  runGit(['-c', 'commit.gpgsign=false', 'commit', '-m', 'init synthetic repo'])
  // Leave one local uncommitted change so the first scan reports count > 0 without storing paths/content.
  writeFileSync(join(repoDir, 'notes.txt'), '本地未提交修改（合成示例）\n')

  const cards = [
    {
      title: '核对本周对外发布清单',
      owner: 'user',
      dueDate: '2026-12-31',
      dailyAsk: false,
      doneCriteria: '在应用管理与拾页确认书稿回执一致'
    },
    {
      title: '运行离线回归并汇总失败原因',
      owner: 'agent',
      dueDate: '2027-01-03T18:00',
      dailyAsk: false,
      doneCriteria: '附上宿主验证通过的命令结果'
    },
    {
      title: '等待合作方确认接口文档版本',
      owner: 'external',
      externalOwnerName: '合作方技术接口人',
      dueDate: '2027-01-05',
      dailyAsk: true,
      doneCriteria: '对方回复确认邮件或纪要指针'
    }
  ]
  const cardsFile = join(folder, 'sample-taskboard-cards.json')
  writeFileSync(cardsFile, JSON.stringify({ schema: 1, cards }, null, 2) + '\n')

  return {
    folder,
    installed: 0,
    externalGitRepo: repoDir,
    sampleCardsFile: cardsFile,
    sampleCardsCount: cards.length,
    bundledTaiweiPackageId: 'ai.longe.taiwei',
    hint: '可在「设置 → 太微治理 → 外部 Git 盯盘」勾选 externalGitRepo 演示每半小时只数件数扫描，在应用管理「随附应用」手动安装太微。'
  }
}
