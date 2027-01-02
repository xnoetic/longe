import { createHash, randomBytes } from 'node:crypto'
import { chmodSync, copyFileSync, existsSync, lstatSync, mkdirSync, readFileSync, realpathSync, renameSync, unlinkSync, writeFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { Failure, home, root } from './client.mjs'
import { checkHome, pack, seed as baseSeed } from './local.mjs'

// M15 #334 & #341 (S-82..S-84, A-145, A-147). Idempotent Dengxia + Shiye local seed:
// writes signed local packages into <home>/samples/dengxia/ and seeds Shiye's private store
// (<home>/bundled-ai.longe.shiye-v1/private/) without duplicating on re-run:
//   - Mock Dengxia service metadata (3 synthetic books: 2 same-name 山林考略 + 1 group-only 分组秘录)
//   - dengxia-reader-1.0.0.longe (ai.dengxia.reader, full precheck manifest: network/accounts/provides/consumes)
//   - dengxia-imposter-1.0.0.longe (dev.fake.dengxia, for verifying R-87 pointer owner rejection)
//   - dengxia-reader-mock/ (folder targeting http://127.0.0.1:17420, packed automatically when loopback is allowed)
//   - Shiye private store: 2 synthetic notebooks with distinct sourceKeys + 1 synthetic manuscript (schema 2)
// Never installs, starts, or contacts external networks.

const MOCK_ORIGIN = 'http://127.0.0.1:17420'

function sha256Hex(text) {
  return createHash('sha256').update(text, 'utf8').digest('hex')
}

function ensureRegularFile(path) {
  const entry = lstatSync(path)
  if (!entry.isFile() || entry.isSymbolicLink()) throw new Failure('INVALID_TARGET')
}

function ensurePrivateDir(path, parentReal, childName) {
  if (existsSync(path)) {
    const st = lstatSync(path)
    if (!st.isDirectory() || st.isSymbolicLink()) throw new Failure('INVALID_TARGET')
  } else {
    mkdirSync(path, { recursive: true, mode: 0o700 })
  }
  const real = realpathSync(path)
  if (real !== join(parentReal, childName)) throw new Failure('INVALID_TARGET')
  return real
}

function writeAtomicPrivate(targetPath, text) {
  if (existsSync(targetPath)) ensureRegularFile(targetPath)
  const dir = dirname(targetPath)
  const tmp = join(dir, `.seed-${randomBytes(8).toString('hex')}.tmp`)
  try {
    writeFileSync(tmp, text, { encoding: 'utf8', mode: 0o600 })
    if (process.platform !== 'win32') chmodSync(tmp, 0o600)
    renameSync(tmp, targetPath)
  } finally {
    if (existsSync(tmp)) {
      try { unlinkSync(tmp) } catch {}
    }
  }
}

function noteDigest(bookId, note) {
  return sha256Hex(JSON.stringify([bookId, note.id, note.title, note.body, note.updatedAt ?? '']))
}

function bookDigest(book) {
  return sha256Hex(JSON.stringify([book.id, book.name, book.notes.map(n => noteDigest(book.id, n))]))
}

function volumeBody(vol) {
  return vol.paragraphs.map(p => p.text).join('\n\n')
}

function volumeDigest(manuscriptId, vol) {
  return sha256Hex(JSON.stringify([manuscriptId, vol.id, vol.title, volumeBody(vol), vol.updatedAt ?? '']))
}

function manuscriptDigest(ms) {
  return sha256Hex(JSON.stringify([
    ms.id, ms.title, ms.author, ms.summary, ms.coverColor,
    ms.volumes.map(v => volumeDigest(ms.id, v))
  ]))
}

function renderReadableExport(booksById, manuscriptsById, index) {
  const lines = ['# 拾页笔记导出', '']
  if (!index.books.length) {
    lines.push('（暂无已保存的笔记本）')
  } else {
    for (const meta of index.books) {
      const book = booksById.get(meta.id)
      if (!book) continue
      lines.push(`## ${book.name} (${book.id})`)
      if (book.sourceKey) lines.push(`来源书目键：${book.sourceKey}`)
      lines.push('')
      if (!book.notes.length) {
        lines.push('（本笔记本暂无笔记）', '')
        continue
      }
      for (const note of book.notes) {
        lines.push(`### ${note.title} (${note.id})`)
        if (note.updatedAt) lines.push(`更新时间：${note.updatedAt}`)
        lines.push('', note.body, '', '---', '')
      }
    }
  }
  if (index.manuscripts?.length) {
    lines.push('', '# 拾页书稿导出', '')
    for (const meta of index.manuscripts) {
      const ms = manuscriptsById.get(meta.id)
      if (!ms) continue
      lines.push(`## ${ms.title} (${ms.id})`)
      if (ms.author) lines.push(`署名：${ms.author}`)
      if (ms.summary) lines.push(`简介：${ms.summary}`)
      lines.push('')
      for (const vol of ms.volumes) {
        lines.push(`### ${vol.title} (${vol.id})`, '', volumeBody(vol), '', '---', '')
      }
    }
  }
  return lines.join('\n') + '\n'
}

export function buildShiyeDemoFixtures(publisher) {
  const identity = `ai.dengxia.reader@${publisher}`
  const stamp = '2026-12-30T08:00:00Z'
  const books = [
    {
      schema: 2,
      id: 'bk_seed_dengxia_jia',
      name: '山林考略',
      sourceKey: `${identity}/shanlin-jia`,
      isUncategorized: false,
      createdAt: stamp,
      updatedAt: stamp,
      notes: [
        {
          id: 'nt_seed_dengxia_jia_01',
          title: '山林考略（甲本）问答摘记',
          body: '【问】\n卷一开头写松岗清泉一段有何用意？\n\n【答】\n以晨雾松岗与清泉石径起笔，交代全卷地脉与游览次序。\n\n出处：\n- longe://dengxia/shanlin-jia/v1:0-18',
          createdAt: stamp,
          updatedAt: stamp,
          capture: {
            callerIdentity: 'ai.longe.workbench',
            dedupeKey: 'seed:dengxia:shanlin-jia:v1',
            kind: 'qa',
            sourcePointers: ['longe://dengxia/shanlin-jia/v1:0-18'],
            entries: [
              { role: 'question', text: '卷一开头写松岗清泉一段有何用意？' },
              { role: 'answer', text: '以晨雾松岗与清泉石径起笔，交代全卷地脉与游览次序。' }
            ],
            deleted: false,
            userEdited: false
          }
        }
      ]
    },
    {
      schema: 2,
      id: 'bk_seed_dengxia_yi',
      name: '山林考略',
      sourceKey: `${identity}/shanlin-yi`,
      isUncategorized: false,
      createdAt: stamp,
      updatedAt: stamp,
      notes: [
        {
          id: 'nt_seed_dengxia_yi_01',
          title: '山林考略（乙本）异本对照',
          body: '【问】\n同名乙本与甲本为何落在两本笔记本？\n\n【答】\n拾页按「提供方应用身份/容器编号」归类，不按书名混写。\n\n出处：\n- longe://dengxia/shanlin-yi/v1:0-14',
          createdAt: stamp,
          updatedAt: stamp,
          capture: {
            callerIdentity: 'ai.longe.workbench',
            dedupeKey: 'seed:dengxia:shanlin-yi:v1',
            kind: 'qa',
            sourcePointers: ['longe://dengxia/shanlin-yi/v1:0-14'],
            entries: [
              { role: 'question', text: '同名乙本与甲本为何落在两本笔记本？' },
              { role: 'answer', text: '拾页按「提供方应用身份/容器编号」归类，不按书名混写。' }
            ],
            deleted: false,
            userEdited: false
          }
        }
      ]
    }
  ]

  const manuscript = {
    schema: 2,
    id: 'ms_seed_dengxia_01',
    title: '山林研习稿',
    author: '拾页合成作者',
    summary: 'M15 合成演示书稿：由《山林考略》合成笔记整理而成，含两卷纯合成正文与三态段落来源标记。',
    coverColor: 'qingliu',
    sourceBookId: 'bk_seed_dengxia_jia',
    createdAt: stamp,
    updatedAt: stamp,
    volumes: [
      {
        id: 'vol_seed_dengxia_01',
        title: '第一卷',
        createdAt: stamp,
        updatedAt: stamp,
        paragraphs: [
          { id: 'p_seed_dx_0101', text: '## 凡例', provenance: 'human' },
          { id: 'p_seed_dx_0102', text: '本稿全为合成演示文字，按卷首与二级小节排布，供试排与发布验证。', provenance: 'model_edited' }
        ]
      },
      {
        id: 'vol_seed_dengxia_02',
        title: '第二卷',
        createdAt: stamp,
        updatedAt: stamp,
        paragraphs: [
          { id: 'p_seed_dx_0201', text: '## 记游', provenance: 'human' },
          { id: 'p_seed_dx_0202', text: '晨雾散尽后沿石径入林，风声与泉声相和，记于案头备检。', provenance: 'model' }
        ]
      }
    ],
    lastPublished: null,
    lastTypeset: null,
    publishReceipt: null
  }

  return { books, manuscript }
}

/**
 * M15 #341. Idempotently seeds bundled Shiye's real private directory with
 * 2 sourceKey-tagged synthetic notebooks + 1 synthetic manuscript (schema 2).
 * Never overwrites existing books/manuscripts or duplicates on re-run.
 */
export function seedShiyeDemo(profileHome, publisher) {
  const homeReal = realpathSync(profileHome)
  const bundleDir = ensurePrivateDir(join(profileHome, 'bundled-ai.longe.shiye-v1'), homeReal, 'bundled-ai.longe.shiye-v1')
  const privDir = ensurePrivateDir(join(bundleDir, 'private'), bundleDir, 'private')
  const booksDir = ensurePrivateDir(join(privDir, 'books'), privDir, 'books')
  const manuscriptsDir = ensurePrivateDir(join(privDir, 'manuscripts'), privDir, 'manuscripts')

  const indexPath = join(privDir, 'index.json')
  let index = {
    schema: 2,
    revision: 0,
    migrationDismissed: false,
    books: [],
    manuscripts: [],
    captures: {},
    appliedReceipts: []
  }
  if (existsSync(indexPath)) {
    ensureRegularFile(indexPath)
    let parsed
    try { parsed = JSON.parse(readFileSync(indexPath, 'utf8')) } catch { throw new Failure('READ_ONLY') }
    if (!parsed || parsed.schema !== 2 || !Array.isArray(parsed.books)) throw new Failure('READ_ONLY')
    index = {
      schema: 2,
      revision: Number(parsed.revision || 0),
      migrationDismissed: Boolean(parsed.migrationDismissed),
      books: [...parsed.books],
      manuscripts: Array.isArray(parsed.manuscripts) ? [...parsed.manuscripts] : [],
      captures: parsed.captures && typeof parsed.captures === 'object' ? { ...parsed.captures } : {},
      appliedReceipts: Array.isArray(parsed.appliedReceipts) ? [...parsed.appliedReceipts] : []
    }
  }

  const { books, manuscript } = buildShiyeDemoFixtures(publisher)
  let createdBooks = 0
  let createdManuscripts = 0

  for (const book of books) {
    const bookPath = join(booksDir, `${book.id}.json`)
    const inIndex = index.books.some(b => b.id === book.id)
    if (inIndex && existsSync(bookPath)) {
      ensureRegularFile(bookPath)
      continue
    }
    if (!existsSync(bookPath)) {
      writeAtomicPrivate(bookPath, JSON.stringify(book, null, 2) + '\n')
    } else {
      ensureRegularFile(bookPath)
    }
    if (!inIndex) {
      index.books.push({
        id: book.id,
        name: book.name,
        sourceKey: book.sourceKey,
        isUncategorized: book.isUncategorized,
        createdAt: book.createdAt,
        updatedAt: book.updatedAt,
        noteCount: book.notes.length,
        highlightCount: 0,
        digest: bookDigest(book)
      })
    }
    for (const note of book.notes) {
      if (note.capture?.callerIdentity && note.capture?.dedupeKey) {
        const capKey = `${note.capture.callerIdentity}\0${note.capture.dedupeKey}`
        if (!Object.hasOwn(index.captures, capKey)) {
          index.captures[capKey] = { bookId: book.id, noteId: note.id }
        }
      }
    }
    createdBooks++
  }

  const msPath = join(manuscriptsDir, `${manuscript.id}.json`)
  const msInIndex = index.manuscripts.some(m => m.id === manuscript.id)
  if (msInIndex && existsSync(msPath)) {
    ensureRegularFile(msPath)
  } else {
    if (!existsSync(msPath)) {
      writeAtomicPrivate(msPath, JSON.stringify(manuscript, null, 2) + '\n')
    } else {
      ensureRegularFile(msPath)
    }
    if (!msInIndex) {
      index.manuscripts.push({
        id: manuscript.id,
        title: manuscript.title,
        author: manuscript.author,
        summary: manuscript.summary,
        coverColor: manuscript.coverColor,
        sourceBookId: manuscript.sourceBookId,
        createdAt: manuscript.createdAt,
        updatedAt: manuscript.updatedAt,
        volumeCount: manuscript.volumes.length,
        hasLastPublished: false,
        digest: manuscriptDigest(manuscript)
      })
    }
    createdManuscripts++
  }

  if (createdBooks > 0 || createdManuscripts > 0) {
    index.revision += 1
    writeAtomicPrivate(indexPath, JSON.stringify(index, null, 2) + '\n')
    const booksById = new Map()
    for (const meta of index.books) {
      const p = join(booksDir, `${meta.id}.json`)
      if (existsSync(p)) {
        ensureRegularFile(p)
        booksById.set(meta.id, JSON.parse(readFileSync(p, 'utf8')))
      }
    }
    const manuscriptsById = new Map()
    for (const meta of index.manuscripts) {
      const p = join(manuscriptsDir, `${meta.id}.json`)
      if (existsSync(p)) {
        ensureRegularFile(p)
        manuscriptsById.set(meta.id, JSON.parse(readFileSync(p, 'utf8')))
      }
    }
    writeAtomicPrivate(join(privDir, 'notes.txt'), renderReadableExport(booksById, manuscriptsById, index))
  }

  return {
    privateDir: privDir,
    idempotent: true,
    createdBooks,
    createdManuscripts,
    books: books.map(b => ({ id: b.id, name: b.name, sourceKey: b.sourceKey, noteCount: b.notes.length })),
    manuscript: { id: manuscript.id, title: manuscript.title, volumeCount: manuscript.volumes.length }
  }
}

function packIdempotent(sourceDir, destination) {
  if (existsSync(destination)) {
    ensureRegularFile(destination)
    return { file: destination, created: false }
  }
  pack(sourceDir, destination)
  return { file: destination, created: true }
}

function hasLoopbackAllowed(origin) {
  const file = join(home, 'app-network-loopback.json')
  if (!existsSync(file)) return false
  try {
    const data = JSON.parse(readFileSync(file, 'utf8'))
    const origins = Array.isArray(data) ? data : (Array.isArray(data?.origins) ? data.origins : [])
    return origins.includes(origin)
  } catch {
    return false
  }
}

export function dengxiaSeed() {
  checkHome()
  if (!existsSync(home)) throw new Failure('OFFLINE', 3)
  const samplesRoot = join(home, 'samples')
  mkdirSync(samplesRoot, { recursive: true, mode: 0o700 })
  if (lstatSync(samplesRoot).isSymbolicLink() || realpathSync(samplesRoot) !== join(realpathSync(home), 'samples')) {
    throw new Failure('INVALID_TARGET')
  }
  const folder = join(samplesRoot, 'dengxia')
  mkdirSync(folder, { recursive: true, mode: 0o700 })
  if (lstatSync(folder).isSymbolicLink() || realpathSync(folder) !== join(realpathSync(samplesRoot), 'dengxia')) {
    throw new Failure('INVALID_TARGET')
  }

  const readerSrc = join(root, 'tests', 'applications', 'dengxia-reader')
  const imposterSrc = join(root, 'tests', 'applications', 'dengxia-imposter')
  const mockServerScript = join(root, 'tests', 'applications', 'dengxia-mock', 'server.mjs')

  const readerPkg = packIdempotent(readerSrc, join(folder, 'dengxia-reader-1.0.0.longe'))
  const imposterPkg = packIdempotent(imposterSrc, join(folder, 'dengxia-imposter-1.0.0.longe'))

  // Stage a deterministic mock-bound folder targeting http://127.0.0.1:17420 (no duplicate folders on re-run).
  const mockFolder = join(folder, 'dengxia-reader-mock')
  mkdirSync(mockFolder, { recursive: true, mode: 0o700 })
  const baseManifest = JSON.parse(readFileSync(join(readerSrc, 'longe-plugin.json'), 'utf8'))
  const mockManifest = {
    ...baseManifest,
    network: [{ id: 'dengxia', origin: MOCK_ORIGIN, paths: ['/open/v1/'], methods: ['GET'] }]
  }
  delete mockManifest.accounts
  writeFileSync(join(mockFolder, 'longe-plugin.json'), JSON.stringify(mockManifest, null, 2) + '\n')
  copyFileSync(join(readerSrc, 'reader.html'), join(mockFolder, 'reader.html'))

  let mockPkg = null
  if (hasLoopbackAllowed(MOCK_ORIGIN)) {
    mockPkg = packIdempotent(mockFolder, join(folder, 'dengxia-reader-mock-1.0.0.longe'))
  }

  const publisher = createHash('sha256').update(readFileSync(join(home, 'author.spki'))).digest('hex')
  const shiye = seedShiyeDemo(home, publisher)
  const createdCount = Number(readerPkg.created) + Number(imposterPkg.created) + Number(Boolean(mockPkg?.created))

  const info = {
    folder,
    publisher,
    idempotent: true,
    created: createdCount,
    installed: 0,
    packages: {
      reader: {
        file: readerPkg.file,
        packageId: 'ai.dengxia.reader',
        version: '1.0.0',
        created: readerPkg.created,
        expected: 'install_with_full_precheck'
      },
      imposter: {
        file: imposterPkg.file,
        packageId: 'dev.fake.dengxia',
        version: '1.0.0',
        created: imposterPkg.created,
        expected: 'rejected_for_dengxia_pointers'
      },
      ...(mockPkg ? {
        mockReader: {
          file: mockPkg.file,
          packageId: 'ai.dengxia.reader',
          origin: MOCK_ORIGIN,
          created: mockPkg.created
        }
      } : {})
    },
    mockReaderFolder: {
      folder: mockFolder,
      origin: MOCK_ORIGIN,
      note: `在「设置 → 应用管理 → 本机地址」允许 ${MOCK_ORIGIN} 后再打包此文件夹或重跑 ./lg data seed --write。`
    },
    mockServer: {
      script: mockServerScript,
      command: `node ${mockServerScript} 17420`,
      books: ['shanlin-jia', 'shanlin-yi', 'qunzu-miben'],
      bookCatalog: [
        { id: 'shanlin-jia', title: '山林考略', visibility: 'public' },
        { id: 'shanlin-yi', title: '山林考略', visibility: 'public' },
        { id: 'qunzu-miben', title: '分组秘录', visibility: 'group', group: 'yanxi' }
      ],
      askAgent: {
        interface: 'ai.longe.workbench.ask@1', operation: 'offer',
        pointer: 'longe://dengxia/shanlin-jia/v1:0-12', label: '山林考略 · 卷一',
        text: '晨雾起于松岗，清泉落于石', sensitivity: 'public', question: '这段写了什么？',
        guide: '结合本卷上下文解释选段。'
      },
      samplePointers: [
        'longe://dengxia/shanlin-jia/v1',
        'longe://dengxia/shanlin-jia/v1:0-18',
        'longe://dengxia/shanlin-yi/v1:0-14'
      ]
    },
    shiye
  }
  writeFileSync(join(folder, 'seed-info.json'), JSON.stringify(info, null, 2) + '\n')
  return info
}

/**
 * M15 #341. Unified idempotent `./lg data seed --write`:
 * keeps legacy `files: [notebook.longe, tasks.longe]` and `installed: 0`,
 * and in one command produces the complete M15 synthetic demo set:
 *   - mock Dengxia service config (3 books: 2 same-name + 1 group-only)
 *   - minimal reading app (`ai.dengxia.reader`)
 *   - 2 sourceKey-tagged notebooks + 1 manuscript in Shiye's private store
 */
export function unifiedSeed() {
  const base = baseSeed()
  const dx = dengxiaSeed()
  return {
    files: base.files,
    installed: 0,
    idempotent: true,
    dengxia: {
      folder: dx.folder,
      publisher: dx.publisher,
      created: dx.created,
      packages: dx.packages,
      mockReaderFolder: dx.mockReaderFolder,
      mockServer: dx.mockServer
    },
    shiye: dx.shiye
  }
}
