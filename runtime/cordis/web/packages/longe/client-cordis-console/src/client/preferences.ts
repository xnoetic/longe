import type { ConfigForm, ConfigFormSnapshot } from '../../../../../packages/client/ui-settings/src/client/config-form-types.js'

/** 控制台自己的浏览器偏好存储。不是 Host settings RPC，也不会声称修改产品设置。 */
export function preferenceScope<T extends object>(key: string, defaults: T, validate: (value: T) => boolean): ConfigForm<T> {
  let revision = 0
  let value = { ...defaults }
  const stored = localStorage.getItem(key)
  if (stored !== null) {
    const parsed: unknown = JSON.parse(stored)
    if (typeof parsed !== 'object' || parsed === null || !validate(parsed as T)) throw new Error(`Invalid console preference ${key}`)
    value = parsed as T
  }
  const listeners = new Set<() => void>()
  let snapshot: ConfigFormSnapshot<T>
  const publish = () => { snapshot = { status: 'ready', value, base: defaults, user: value, revision, writable: false, mode: 'memory' }; for (const fn of listeners) fn() }
  const commit = (candidate: T) => {
    if (!validate(candidate)) throw new Error('Invalid console preference')
    localStorage.setItem(key, JSON.stringify(candidate))
    value = candidate; revision++; publish()
  }
  publish()
  return {
    getSnapshot: () => snapshot,
    subscribe: fn => { listeners.add(fn); return () => { listeners.delete(fn) } },
    set: async (field, selected) => { if (!(field in defaults)) throw new Error('Unknown preference'); commit({ ...value, [field]: selected }); return true },
    unset: async field => { if (!(field in defaults)) throw new Error('Unknown preference'); commit({ ...value, [field]: defaults[field as keyof T] }); return true },
    mutate: async () => { throw new Error('Console preferences accept only declared scalar set/unset operations') },
  }
}
