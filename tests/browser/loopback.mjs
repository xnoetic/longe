// S-1. An unavailable device list must never be interpreted as offline.
import assert from 'node:assert/strict'
import { once } from 'node:events'
import { createServer } from 'node:net'
import { constants, networkInterfaces } from 'node:os'

export async function sampleNetwork(stage, strict, enumerate = networkInterfaces) {
  let interfaces
  try {
    interfaces = enumerate()
  } catch (error) {
    const denied = error?.syscall === 'uv_interface_addresses' &&
      [constants.errno.EPERM, constants.errno.EACCES].includes(Math.abs(error.errno))
    if (!denied || strict) throw error

    // Restricted Linux sessions can allow the local Host but deny interface enumeration.
    // Prove the exact bind we require, leave external connectivity explicitly unknown.
    const server = createServer(socket => socket.destroy())
    try {
      server.listen(0, '127.0.0.1')
      await once(server, 'listening')
      assert.equal(server.address().address, '127.0.0.1')
    } finally {
      if (server.listening) await new Promise(resolve => server.close(resolve))
    }
    return {stage, loopbackOnly: null, observation: 'loopback-bind-only'}
  }
  const addresses = Object.values(interfaces).flat().filter(Boolean)
  assert.ok(addresses.some(a => a.internal && a.address === '127.0.0.1'), 'IPv4 loopback required')
  const loopbackOnly = addresses.every(a => a.internal === true)
  if (strict) assert.ok(loopbackOnly, 'External interface present at ' + stage)
  return {stage, loopbackOnly, observation: 'interfaces'}
}
