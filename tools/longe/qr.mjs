// M18 (#428). QR codes (ISO/IEC 18004) for terminal output: byte mode, error correction level L, versions 1–10.
// That holds 271 bytes, and a browser pairing link has about 150.

// Per version: [data bytes per block for each block], error correction bytes per block, alignment centres.
const VERSIONS = [
  [[19], 7, []],
  [[34], 10, [6, 18]],
  [[55], 15, [6, 22]],
  [[80], 20, [6, 26]],
  [[108], 26, [6, 30]],
  [[68, 68], 18, [6, 34]],
  [[78, 78], 20, [6, 22, 38]],
  [[97, 97], 24, [6, 24, 42]],
  [[116, 116], 30, [6, 26, 46]],
  [[68, 68, 69, 69], 18, [6, 28, 50]],
]

function multiply(a, b) {
  let out = 0
  for (let i = 7; i >= 0; i--) {
    out = (out << 1) ^ ((out >> 7) * 0x11d)
    out ^= ((b >> i) & 1) * a
  }
  return out
}

function remainder(data, degree) {
  const divisor = Array(degree).fill(0)
  divisor[degree - 1] = 1
  let root = 1
  for (let i = 0; i < degree; i++) {
    for (let j = 0; j < degree; j++) {
      divisor[j] = multiply(divisor[j], root) ^ (divisor[j + 1] ?? 0)
    }
    root = multiply(root, 2)
  }
  const rest = Array(degree).fill(0)
  for (const byte of data) {
    const factor = byte ^ rest.shift()
    rest.push(0)
    divisor.forEach((d, i) => { rest[i] ^= multiply(d, factor) })
  }
  return rest
}

function codewords(bytes, version) {
  const [blocks, ecc] = VERSIONS[version - 1]
  const capacity = blocks.reduce((a, b) => a + b)
  const bits = []
  const put = (value, length) => { for (let i = length - 1; i >= 0; i--) bits.push((value >> i) & 1) }
  put(4, 4)
  put(bytes.length, version < 10 ? 8 : 16)
  for (const b of bytes) put(b, 8)
  put(0, Math.min(4, capacity * 8 - bits.length))
  while (bits.length % 8) bits.push(0)
  const data = []
  for (let i = 0; i < bits.length; i += 8) data.push(parseInt(bits.slice(i, i + 8).join(''), 2))
  for (let pad = 0xec; data.length < capacity; pad ^= 0xec ^ 0x11) data.push(pad)

  let at = 0
  const parts = blocks.map(n => data.slice(at, at += n))
  const checks = parts.map(p => remainder(p, ecc))
  const out = []
  for (let i = 0; i < Math.max(...blocks); i++) for (const p of parts) if (i < p.length) out.push(p[i])
  for (let i = 0; i < ecc; i++) for (const c of checks) out.push(c[i])
  return out
}

/** The code as rows of booleans, true for dark, without the quiet zone. */
export function qrMatrix(text) {
  const bytes = Buffer.from(String(text), 'utf8')
  const index = VERSIONS.findIndex(([blocks], i) =>
    bytes.length + (i < 9 ? 2 : 3) <= blocks.reduce((a, b) => a + b))
  if (index < 0) return null
  const version = index + 1
  const size = version * 4 + 17
  const dark = Array.from({ length: size }, () => Array(size).fill(false))
  const fixed = Array.from({ length: size }, () => Array(size).fill(false))
  const set = (row, col, value) => {
    if (row < 0 || col < 0 || row >= size || col >= size) return
    dark[row][col] = Boolean(value)
    fixed[row][col] = true
  }

  for (let i = 0; i < size; i++) { set(6, i, i % 2 === 0); set(i, 6, i % 2 === 0) }
  for (const [r, c] of [[3, 3], [3, size - 4], [size - 4, 3]]) {
    for (let y = -4; y <= 4; y++) {
      for (let x = -4; x <= 4; x++) {
        const ring = Math.max(Math.abs(x), Math.abs(y))
        set(r + y, c + x, ring !== 2 && ring !== 4)
      }
    }
  }
  const centres = VERSIONS[index][2]
  const last = centres.at(-1)
  for (const r of centres) {
    for (const c of centres) {
      if ((r === 6 && c === 6) || (r === 6 && c === last) || (r === last && c === 6)) continue
      for (let y = -2; y <= 2; y++) for (let x = -2; x <= 2; x++) set(r + y, c + x, Math.max(Math.abs(x), Math.abs(y)) !== 1)
    }
  }

  // Level L with mask 0. Every reader takes the mask from here, so a fixed one is valid.
  let check = 0b01000
  for (let i = 0; i < 10; i++) check = (check << 1) ^ ((check >> 9) * 0x537)
  const format = ((0b01000 << 10) | check) ^ 0x5412
  for (let i = 0; i < 15; i++) {
    const bit = (format >> i) & 1
    if (i < 6) set(i, 8, bit)
    else if (i < 8) set(i + 1, 8, bit)
    else if (i === 8) set(8, 7, bit)
    else set(8, 14 - i, bit)
    if (i < 8) set(8, size - 1 - i, bit)
    else set(size - 15 + i, 8, bit)
  }
  set(size - 8, 8, true)
  if (version >= 7) {
    let rest = version
    for (let i = 0; i < 12; i++) rest = (rest << 1) ^ ((rest >> 11) * 0x1f25)
    const info = (version << 12) | rest
    for (let i = 0; i < 18; i++) {
      const a = size - 11 + i % 3
      const b = Math.floor(i / 3)
      set(a, b, (info >> i) & 1)
      set(b, a, (info >> i) & 1)
    }
  }

  const words = codewords(bytes, version)
  let bit = 0
  for (let right = size - 1; right >= 1; right -= 2) {
    if (right === 6) right = 5
    for (let step = 0; step < size; step++) {
      const row = ((right + 1) & 2) === 0 ? size - 1 - step : step
      for (const col of [right, right - 1]) {
        if (fixed[row][col]) continue
        const value = bit < words.length * 8 ? (words[bit >> 3] >> (7 - (bit & 7))) & 1 : 0
        bit++
        dark[row][col] = (value ^ ((row + col) % 2 === 0 ? 1 : 0)) === 1
      }
    }
  }
  return dark
}

/** Half-block text. Colours are set explicitly, because on a dark terminal plain blocks come out inverted. */
export function renderTextQr(text) {
  const matrix = qrMatrix(text)
  if (!matrix) return ''
  const quiet = 4
  const at = (r, c) => matrix[r - quiet]?.[c - quiet] ?? false
  const size = matrix.length + quiet * 2
  const lines = []
  for (let r = 0; r < size; r += 2) {
    let line = ''
    for (let c = 0; c < size; c++) {
      const top = at(r, c)
      const bottom = at(r + 1, c)
      line += top && bottom ? '█' : top ? '▀' : bottom ? '▄' : ' '
    }
    lines.push(`\x1b[30;107m${line}\x1b[0m`)
  }
  return lines.join('\n')
}
