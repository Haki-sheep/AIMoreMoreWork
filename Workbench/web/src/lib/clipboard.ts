export async function copyText(text: string) {
  if (navigator.clipboard?.writeText) {
    try { await navigator.clipboard.writeText(text); return }
    catch (error) { if (typeof document.execCommand !== 'function') throw error }
  }
  const field = document.createElement('textarea')
  const anchor = document.activeElement
  field.value = text
  field.readOnly = true
  field.style.cssText = 'position:fixed;left:0;top:0;opacity:0;pointer-events:none'
  const container = anchor?.closest('dialog[open]') ?? document.body
  container.append(field)
  try {
    field.select()
    if (!document.execCommand?.('copy')) throw new Error('浏览器未允许写入剪贴板')
  } finally {
    field.remove()
    if (anchor instanceof HTMLElement) anchor.focus({ preventScroll: true })
  }
}
