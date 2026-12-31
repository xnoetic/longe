import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { home, root } from './client.mjs'
import { pack } from './local.mjs'

// M6 #136, D-105, M15 #332, M15 #333. Synthetic Shiye Notes seed data and legacy-identity pure-page fixture package.
// Bundled Shiye (apps/shiye) now ships with Longe using Longe.Shiye.Worker & private directory storage.
// This seed command builds a legacy-identity pure-page Shiye package (tests/applications/legacy-shiye),
// multi-book data (two same-name "山谷书店" + "秋日手札"), a 1-char corrupted draft sample, AND synthetic
// sourceKey-tagged notebooks (#333 M15-9: two same-name books with distinct <providerIdentity>/<containerId>
// sourceKeys plus an uncategorized book) for verifying capture, grouping, renaming, and key-rotation rebinding.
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

export function shiyeSourceKeySeedData() {
  const dengxiaFp = 'a'.repeat(64)
  const altFp = 'b'.repeat(64)
  return {
    schema: 2,
    books: [
      {
        id: 'bk_source_suwen_01',
        name: '黄帝内经·素问',
        sourceKey: `ai.dengxia.reader@${dengxiaFp}/suwen`,
        isUncategorized: false,
        createdAt: '2026-12-26T09:00:00Z',
        updatedAt: '2026-12-26T09:00:00Z',
        notes: [
          {
            id: 'nt_source_suwen_01',
            title: '四气调神大论问答',
            body: '【问】\n春三月如何养生？\n\n【答】\n夜卧早起，广步于庭，以使志生。\n\n出处：\n- longe://dengxia/suwen/suwen-02:1-4',
            createdAt: '2026-12-26T09:05:00Z',
            updatedAt: '2026-12-26T09:05:00Z'
          }
        ]
      },
      {
        id: 'bk_source_suwen_02',
        name: '黄帝内经·素问',
        sourceKey: `ai.dengxia.reader@${altFp}/suwen-edition-b`,
        isUncategorized: false,
        createdAt: '2026-12-26T10:00:00Z',
        updatedAt: '2026-12-26T10:00:00Z',
        notes: [
          {
            id: 'nt_source_suwen_02',
            title: '另一版本同名书笔记',
            body: '【问】\n同名异键书目应落在独立笔记本。\n\n【答】\n此本与另一部同名书的来源书目键不同，互不混写。',
            createdAt: '2026-12-26T10:05:00Z',
            updatedAt: '2026-12-26T10:05:00Z'
          }
        ]
      },
      {
        id: 'bk_source_uncat_03',
        name: '未归类',
        sourceKey: null,
        isUncategorized: true,
        createdAt: '2026-12-26T11:00:00Z',
        updatedAt: '2026-12-26T11:00:00Z',
        notes: [
          {
            id: 'nt_source_uncat_01',
            title: '无书目出处问答',
            body: '【问】\n不带书目出处的问答会落在哪里？\n\n【答】\n落在「未归类」笔记本中。',
            createdAt: '2026-12-26T11:05:00Z',
            updatedAt: '2026-12-26T11:05:00Z'
          }
        ]
      }
    ]
  }
}

export function shiyeManuscriptSeedData() {
  return {
    schema: 2,
    manuscripts: [
      {
        id: 'ms_mountain_notes01',
        title: '山谷读书札记',
        author: '拾页合成作者',
        summary: '合成三卷书稿样例，覆盖人写、模型写与模型写经人修改三种来源标记与上次发布稿空占位。',
        coverColor: 'qingliu',
        sourceBookId: 'bk_valley_alpha001',
        createdAt: '2026-12-28T09:00:00Z',
        updatedAt: '2026-12-28T09:00:00Z',
        lastPublished: null,
        volumes: [
          {
            id: 'vol_mountain_0001',
            title: '第一卷·冬日书单',
            createdAt: '2026-12-28T09:00:00Z',
            updatedAt: '2026-12-28T09:00:00Z',
            paragraphs: [
              { id: 'p_m_v1_0001', text: '甲本记录：《山中来信》《纸上风物》《冬夜茶话》。', provenance: 'human' },
              { id: 'p_m_v1_0002', text: '本周五晚举办读书会，入场限十二人，需提前留座。', provenance: 'model' }
            ]
          },
          {
            id: 'vol_mountain_0002',
            title: '第二卷·展架陈列',
            createdAt: '2026-12-28T09:05:00Z',
            updatedAt: '2026-12-28T09:05:00Z',
            paragraphs: [
              { id: 'p_m_v2_0001', text: '靠窗第一层陈列自然博物与地方志，门口置借阅卡与铅笔。', provenance: 'model_edited' }
            ]
          },
          {
            id: 'vol_mountain_0003',
            title: '第三卷·霜降补记',
            createdAt: '2026-12-28T09:10:00Z',
            updatedAt: '2026-12-28T09:10:00Z',
            paragraphs: [
              { id: 'p_m_v3_0001', text: '院中桂树于霜降前一周开花，茶室留有干桂一罐。', provenance: 'human' }
            ]
          }
        ]
      },
      {
        id: 'ms_typeset_demo_02',
        title: '山谷试排示例稿',
        author: '拾页合成作者',
        summary: '合成三卷带三处典型灯下格式问题的书稿，供 #339 试排与「灯下排版」技能验收（幂等固定编号）。',
        coverColor: 'zhusha',
        sourceBookId: null,
        createdAt: '2026-12-29T09:00:00Z',
        updatedAt: '2026-12-29T09:00:00Z',
        lastPublished: null,
        volumes: [
          {
            id: 'vol_typeset_0001',
            title: '第一卷·立意与凡例',
            createdAt: '2026-12-29T09:00:00Z',
            updatedAt: '2026-12-29T09:00:00Z',
            paragraphs: [
              { id: 'p_ts_v1_0001', text: '## 凡例', provenance: 'human' },
              { id: 'p_ts_v1_0002', text: '本书试排检查须遵循**灯下书稿格式**，不得夹带通用加粗语法。', provenance: 'human' }
            ]
          },
          {
            id: 'vol_typeset_0002',
            title: '第二卷·篇目层级',
            createdAt: '2026-12-29T09:05:00Z',
            updatedAt: '2026-12-29T09:05:00Z',
            paragraphs: [
              { id: 'p_ts_v2_0001', text: '#### 四级标题示例', provenance: 'human' },
              { id: 'p_ts_v2_0002', text: '正文中只允许使用二级与三级标题，不应出现四级标题。', provenance: 'human' }
            ]
          },
          {
            id: 'vol_typeset_0003',
            title: '第三卷·夹注校勘',
            createdAt: '2026-12-29T09:10:00Z',
            updatedAt: '2026-12-29T09:10:00Z',
            paragraphs: [
              { id: 'p_ts_v3_0001', text: '## 校记', provenance: 'human' },
              { id: 'p_ts_v3_0002', text: '此处夹注忘写右括号（见山谷抄本卷三，试排应能指出未闭合括号。', provenance: 'human' }
            ]
          }
        ]
      }
    ]
  }
}

export function shiyeSeed() {
  const folder = mkdtempSync(join(tmpdir(), 'longe-shiye-'))
  try {
    const legacyDir = join(root, 'tests', 'applications', 'legacy-shiye')
    const stage = join(folder, 'stage')
    mkdirSync(stage, { recursive: true, mode: 0o700 })
    copyFileSync(join(legacyDir, 'longe-plugin.json'), join(stage, 'longe-plugin.json'))
    copyFileSync(join(legacyDir, 'shiye.html'), join(stage, 'shiye.html'))
    const pkgFile = join(folder, 'legacy-shiye-1.0.0.longe')
    const packed = pack(stage, pkgFile)
    rmSync(stage, { recursive: true, force: true })
    const data = shiyeSeedData()
    const rawJson = JSON.stringify(data, null, 2) + '\n'
    const seedFile = join(folder, 'shiye-seed-books.json')
    writeFileSync(seedFile, rawJson)
    const sourceKeyData = shiyeSourceKeySeedData()
    const sourceKeySeedFile = join(folder, 'shiye-source-key-books.json')
    writeFileSync(sourceKeySeedFile, JSON.stringify(sourceKeyData, null, 2) + '\n')
    const manuscriptData = shiyeManuscriptSeedData()
    const manuscriptSeedFile = join(folder, 'shiye-manuscript-seed.json')
    writeFileSync(manuscriptSeedFile, JSON.stringify(manuscriptData, null, 2) + '\n')
    // One-character corrupted sample for R-9 migration corruption interception tests.
    const corruptedSeedFile = join(folder, 'shiye-corrupted-draft.json')
    writeFileSync(corruptedSeedFile, rawJson.replace('"books":', '"bookx":'))
    const publisher = createHash('sha256').update(readFileSync(join(home, 'author.spki'))).digest('hex')
    return {
      folder,
      publisher,
      bundled: true,
      workerProcess: true,
      package: packed.file,
      legacyPackage: packed.file,
      seedFile,
      sourceKeySeedFile,
      manuscriptSeedFile,
      corruptedSeedFile,
      interface: 'longe.resource.read@1',
      captureInterface: 'longe.note.capture@1',
      writeInterface: 'longe.resource.write@1',
      books: data.books.map(b => ({ id: b.id, name: b.name, noteCount: b.notes.length })),
      sourceKeyBooks: sourceKeyData.books.map(b => ({ id: b.id, name: b.name, sourceKey: b.sourceKey, noteCount: b.notes.length })),
      manuscripts: manuscriptData.manuscripts.map(m => ({ id: m.id, title: m.title, coverColor: m.coverColor, volumeCount: m.volumes.length })),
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
