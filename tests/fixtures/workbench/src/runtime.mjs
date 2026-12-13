// This same entry is run on a private copy at startup and when the editor opens.
export function openWorkbench(draft) {
  if (draft?.schema !== 1 || typeof draft?.text !== 'string' || draft.text.length > 24000 ||
      !Number.isSafeInteger(draft.revision) || draft.revision < 0)
    throw new Error('INCOMPATIBLE_DRAFT')
  const text = draft.text
  const title = Array.from(text.trim().split(/\n/)[0]).slice(0, 40).join('')
  return { text, revision: draft.revision, title: title || '空白草稿' }
}
