// S-1. Keep the ordinary cold-start check separate from strict isolation.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { constants } from 'node:os'
import { sampleNetwork } from './loopback.mjs'

const local = {address: '127.0.0.1', internal: true}
const external = {address: '192.0.2.1', internal: false}
const denied = () => {
  throw Object.assign(new Error('enumeration denied'), {
    syscall: 'uv_interface_addresses', errno: constants.errno.EPERM
  })
}

test('S-1 / only actual loopback devices qualify for the isolated check', async () => {
  assert.deepEqual(await sampleNetwork('start', true, () => ({lo: [local]})),
    {stage: 'start', loopbackOnly: true, observation: 'interfaces'})
  const mixed = () => ({lo: [local], other: [external]})
  assert.equal((await sampleNetwork('start', false, mixed)).loopbackOnly, false)
  await assert.rejects(sampleNetwork('start', true, mixed), /External interface present/)
  await assert.rejects(sampleNetwork('start', false, () => ({})), /IPv4 loopback required/)
})

test('S-1 / a successful bind proves only loopback availability', async () => {
  assert.deepEqual(await sampleNetwork('empty', false, denied),
    {stage: 'empty', loopbackOnly: null, observation: 'loopback-bind-only'})
  await assert.rejects(sampleNetwork('empty', true, denied), /enumeration denied/)
})

test('S-1 / propagate unexpected device errors', async () => {
  const failed = () => { throw new Error('unexpected failure') }
  await assert.rejects(sampleNetwork('start', false, failed), /unexpected failure/)
})
