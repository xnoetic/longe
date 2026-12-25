import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { home, root } from './client.mjs'
import { pack } from './local.mjs'

// M6 #136, D-105. Synthetic Shiye Notes package and multi-book seed data in a fresh temp folder.
// Includes two identically named notebooks ("山谷书店") with distinct opaque bookIds and an
// unrelated notebook ("秋日手札") so isolation, rename resilience and zero-leak checks are reproducible.
export function shiyeSeedData() {
  return {
    schema: 1,
    books: [
      {
        id: 'bk_valley_alpha001',
        name: '山谷书店',
        createdAt: '2026-12-20T09:00:00Z',
        updatedAt: '2026-12-25T09:00:00Z',
        notes: [
          {
            id: 'nt_valley_a_0001',
            title: '冬季书单',
            body: '甲本记录：《山中来信》《纸上风物》《冬夜茶话》。本店周五晚举办读书会，入场限 12 人。',
            createdAt: '2026-12-20T09:10:00Z',
            updatedAt: '2026-12-25T09:00:00Z'
          },
          {
            id: 'nt_valley_a_0002',
            title: '展架备注',
            body: '靠窗第一层陈列自然博物与地方志，门口放置借阅卡与铅笔。',
            createdAt: '2026-12-22T11:00:00Z',
            updatedAt: '2026-12-24T15:30:00Z'
          }
        ]
      },
      {
        id: 'bk_valley_beta0002',
        name: '山谷书店',
        createdAt: '2026-12-21T10:00:00Z',
        updatedAt: '2026-12-25T10:00:00Z',
        notes: [
          {
            id: 'nt_valley_b_0001',
            title: '未授权乙本密记',
            body: '乙本秘密哨兵：SHIYEX-UNAUTH-BETA-99142。此本与甲本同名，绝不可在仅授权甲本时泄露。',
            createdAt: '2026-12-21T10:05:00Z',
            updatedAt: '2026-12-25T10:00:00Z'
          }
        ]
      },
      {
        id: 'bk_autumn_gamma003',
        name: '秋日手札',
        createdAt: '2026-12-18T08:00:00Z',
        updatedAt: '2026-12-19T08:00:00Z',
        notes: [
          {
            id: 'nt_autumn_c_0001',
            title: '桂花观察',
            body: '秋日哨兵：SHIYEX-UNAUTH-GAMMA-44801。院中桂树于霜降前一周开花。',
            createdAt: '2026-12-18T08:30:00Z',
            updatedAt: '2026-12-19T08:00:00Z'
          }
        ]
      }
    ]
  }
}

export function shiyeSeed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-shiye-'))
  try {
    const appDir = join(root, 'apps', 'shiye')
    const stage = join(folder, 'stage')
    mkdirSync(stage, { recursive: true, mode: 0o700 })
    copyFileSync(join(appDir, 'longe-plugin.json'), join(stage, 'longe-plugin.json'))
    copyFileSync(join(appDir, 'shiye.html'), join(stage, 'shiye.html'))
    const pkgFile = join(folder, 'shiye-1.0.0.longe')
    const packed = pack(stage, pkgFile)
    rmSync(stage, { recursive: true, force: true })
    const data = shiyeSeedData()
    const seedFile = join(folder, 'shiye-seed-books.json')
    writeFileSync(seedFile, JSON.stringify(data, null, 2) + '\n')
    const publisher = createHash('sha256').update(readFileSync(join(home, 'author.spki'))).digest('hex')
    return {
      folder,
      publisher,
      package: packed.file,
      seedFile,
      interface: 'longe.resource.read@1',
      workerProcess: false,
      books: data.books.map(b => ({ id: b.id, name: b.name, noteCount: b.notes.length })),
      sentinels: {
        authorizedBookId: 'bk_valley_alpha001',
        sameNameUnauthorizedBookId: 'bk_valley_beta0002',
        sameNameSentinel: 'SHIYEX-UNAUTH-BETA-99142',
        otherSentinel: 'SHIYEX-UNAUTH-GAMMA-44801'
      },
      installed: 0
    }
  } catch (error) {
    rmSync(folder, { recursive: true, force: true })
    throw error
  }
}
