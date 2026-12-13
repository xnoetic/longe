import type { EntryOptions } from '@longe/cordis-plugin-loader'
import { applyPatches, type PatchOptions, type Warn } from './patch.ts'

export type { PatchOptions } from './patch.ts'

/**
 * S-5, A-33. Legacy config tooling reads only the detached entries. The loader keeps
 * the ownership index as well. Always run the same patch logic for both consumers.
 */
export function applyEntryPatches(
  data: EntryOptions[],
  patches: PatchOptions[] | undefined,
  warn: Warn,
): EntryOptions[] {
  return applyPatches(data, patches, warn).data
}
