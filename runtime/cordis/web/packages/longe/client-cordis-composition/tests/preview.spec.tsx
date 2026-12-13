// @vitest-environment jsdom
import type { Context } from '@longe/cordis'
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { createPanelRegistry } from '../../client-cordis-console/src/client/panels.js'
import { CONSOLE_PANELS, type ConsoleFact, type ConsoleState, type ConsoleStore } from '../../client-cordis-console/src/client/shared.js'
import { apply } from '../src/client/index.js'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const valid = { valid: true, rows: [], renderedYaml: 'preview', baseRevision: 7, error: null }

function mountPanel() {
  const panels = createPanelRegistry()
  apply({
    [CONSOLE_PANELS]: panels,
    effect: (setup: () => void) => setup(),
    locale: {
      register: vi.fn(), subscribe: () => () => {}, getSnapshot: () => 'en',
      bind: () => (key: string) => key,
    },
  } as unknown as Context)
  const Panel = panels.list()[0]!.component
  const state = { fibers: [], rows: [], yaml: 'current', disposalRequired: false } as unknown as ConsoleState
  const facts: ConsoleFact[] = []
  const call = vi.fn<ConsoleStore['call']>()
  const refresh = vi.fn(async () => {})
  render(<Panel store={{
    getState: () => state, getFacts: () => facts, getStream: () => ({ status: 'live' }),
    subscribe: () => () => {}, call: call as ConsoleStore['call'], refresh,
  }} />)
  const input = screen.getByRole<HTMLTextAreaElement>('textbox', { name: 'YAML patch' })
  const edit = (value: string) => fireEvent.change(input, { target: { value } })
  const button = (name: string) => screen.getByRole<HTMLButtonElement>('button', { name })
  return { call, refresh, edit, input, button }
}

it('drops a late patch preview and applies only a fresh preview of the edited draft', async () => {
  const { call, refresh, edit, button } = mountPanel()
  const response = Promise.withResolvers<typeof valid>()
  call.mockReturnValueOnce(response.promise)
  fireEvent.click(button('preview'))
  edit('patches: []')
  await act(async () => response.resolve(valid))
  expect(refresh).toHaveBeenCalledTimes(1)
  expect(screen.queryByTestId('patch-preview')).toBeNull()
  expect(screen.queryByRole('status')).toBeNull()
  expect(button('apply').disabled).toBe(true)
  fireEvent.click(button('apply'))
  expect(call).toHaveBeenCalledTimes(1)

  call.mockResolvedValueOnce({ ...valid, baseRevision: 8 })
  await act(async () => { fireEvent.click(button('preview')) })
  expect(button('apply').disabled).toBe(false)
  vi.spyOn(window, 'confirm').mockReturnValue(true)
  call.mockResolvedValueOnce({ completed: true })
  await act(async () => { fireEvent.click(button('apply')) })
  expect(call).toHaveBeenLastCalledWith('patch/apply', { yaml: 'patches: []', baseRevision: 8 })
  expect(button('apply').disabled).toBe(true)
})

it('does not attach a late preview refresh error to the next draft', async () => {
  const { call, refresh, edit, button } = mountPanel()
  const pending = Promise.withResolvers<void>()
  refresh.mockReturnValueOnce(pending.promise)
  call.mockResolvedValueOnce(valid)
  await act(async () => { fireEvent.click(button('preview')) })
  expect(screen.getByTestId('patch-preview')).toBeTruthy()
  edit('new draft')
  await act(async () => pending.reject(new Error('old refresh')))
  expect(screen.queryByRole('alert')).toBeNull()
  expect(button('apply').disabled).toBe(true)
})

it('still reports a submitted write failure after further edits', async () => {
  const { call, edit, button } = mountPanel()
  vi.spyOn(window, 'confirm').mockReturnValue(true)
  const pending = Promise.withResolvers<unknown>()
  call.mockResolvedValueOnce(valid).mockReturnValueOnce(pending.promise)
  await act(async () => { fireEvent.click(button('preview')) })
  fireEvent.click(button('apply'))
  edit('new draft')
  await act(async () => pending.resolve({ completed: false, outcome: 'conflict' }))
  expect(screen.getByRole('alert').textContent).toContain('conflict')
  expect(button('apply').disabled).toBe(true)
})

it.each(['preview', 'env', 'rejection'])('ignores %s after editing away and back', async kind => {
  const { call, input, edit, button } = mountPanel()
  const original = input.value
  const response = Promise.withResolvers<unknown>()
  call.mockReturnValueOnce(response.promise)
  fireEvent.click(button(kind === 'env' ? 'env' : 'preview'))
  edit('another draft')
  edit(original)
  await act(async () => {
    if (kind === 'rejection') response.reject(new Error('obsolete'))
    else response.resolve(kind === 'env' ? { variables: [], resolvedYaml: 'obsolete' } : valid)
  })
  expect(screen.queryByTestId('patch-preview')).toBeNull()
  expect(screen.queryByTestId('env-preview')).toBeNull()
  expect(screen.queryByRole('alert')).toBeNull()
  expect(screen.queryByRole('status')).toBeNull()
  expect(button('preview').disabled).toBe(false)
  expect(button('apply').disabled).toBe(true)
})
