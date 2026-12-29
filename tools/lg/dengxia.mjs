import { createHash } from 'node:crypto'
import { copyFileSync, existsSync, lstatSync, mkdirSync, readFileSync, realpathSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { Failure, home, root } from './client.mjs'
import { checkHome, pack } from './local.mjs'

// M15 #334 (S-82..S-84, A-145, A-147). Idempotent Dengxia local seed command:
// writes signed local packages into <home>/samples/dengxia/ without duplicating on re-run:
//   - dengxia-reader-1.0.0.longe (ai.dengxia.reader, full precheck manifest: network/accounts/provides/consumes)
//   - dengxia-imposter-1.0.0.longe (dev.fake.dengxia, for verifying R-87 pointer owner rejection)
//   - dengxia-reader-mock/ (folder targeting http://127.0.0.1:17420, packed as dengxia-reader-mock-1.0.0.longe
//     automatically when http://127.0.0.1:17420 is already in developer-loopback.json)
// Never installs, starts, or contacts external networks.

const MOCK_ORIGIN = 'http://127.0.0.1:17420'

function ensureRegularFile(path) {
  const entry = lstatSync(path)
  if (!entry.isFile() || entry.isSymbolicLink()) throw new Failure('INVALID_TARGET')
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
  const file = join(home, 'developer-loopback.json')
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
      note: `在「设置 → 应用管理 → 开发者模式」允许 ${MOCK_ORIGIN} 后再打包此文件夹或重跑 ./lg data seed dengxia --write。`
    },
    mockServer: {
      script: mockServerScript,
      command: `node ${mockServerScript} 17420`,
      books: ['shanlin-jia', 'shanlin-yi', 'qunzu-miben'],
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
    }
  }
  writeFileSync(join(folder, 'seed-info.json'), JSON.stringify(info, null, 2) + '\n')
  return info
}
