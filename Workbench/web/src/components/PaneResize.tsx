import { useRef } from 'react'
import type { CSSProperties } from 'react'
import { paneLimits } from '../lib/preferences'

type Pane = keyof typeof paneLimits
const panes = { sidebarWidth: 'workbench-sidebar', inspectorWidth: 'workbench-inspector' }
export const desktopWidth = 780
const conversationMin = 420
/** 主画布内缩的外边距与描边合计宽度 */
export const chromeGutter = 18
const sidebarMin = 190
const inspectorMin = 220
export const threePaneWidth = conversationMin + sidebarMin + inspectorMin + chromeGutter

export function paneWidths(viewport: number, sidebar: number, inspector: number, sidebarOpen: boolean, inspectorOpen: boolean) {
  if (viewport < desktopWidth) return { sidebar, inspector, sidebarMax: sidebar, inspectorMax: inspector }
  const available = viewport - conversationMin - chromeGutter
  if (sidebarOpen && inspectorOpen && sidebar + inspector > available) {
    const scale = (available - sidebarMin - inspectorMin) / (sidebar - sidebarMin + inspector - inspectorMin)
    sidebar = sidebarMin + Math.round((sidebar - sidebarMin) * scale)
    inspector = available - sidebar
  } else {
    if (sidebarOpen) sidebar = Math.min(sidebar, available)
    if (inspectorOpen) inspector = Math.min(inspector, available)
  }
  return { sidebar, inspector, sidebarMax: available - (inspectorOpen ? inspector : 0), inspectorMax: available - (sidebarOpen ? sidebar : 0) }
}

export function paneStyle(pane: Pane, width: number): CSSProperties {
  return { [paneLimits[pane].css]: `${width}px` } as CSSProperties
}

export function PaneResize({ pane, width, maxWidth, save, disabled = false }: { pane: Pane; width: number; maxWidth: number; save: (width: number) => void; disabled?: boolean }) {
  const drag = useRef<{ pointer: number; x: number; start: number; width: number } | null>(null)
  const limits = paneLimits[pane]
  const min = Math.min(limits.min, width)
  const max = Math.min(limits.max, maxWidth)
  const locked = disabled || max <= min || max < limits.min
  const direction = pane === 'sidebarWidth' ? 1 : -1

  function clamp(value: number) {
    return Math.min(max, Math.max(min, Math.round(value)))
  }

  function saveWidth(value: number) {
    if (value !== width) save(Math.max(limits.min, value))
  }

  function preview(handle: HTMLDivElement, value: number) {
    document.getElementById(panes[pane])?.style.setProperty(limits.css, `${value}px`)
    handle.style.setProperty(limits.css, `${value}px`)
    handle.setAttribute('aria-valuenow', String(value))
  }

  function finish(handle: HTMLDivElement, pointer: number, commit: boolean) {
    const current = drag.current
    if (!current || current.pointer !== pointer) return
    drag.current = null
    handle.classList.remove('resizing')
    preview(handle, width)
    if (commit && !locked) saveWidth(clamp(current.width))
  }

  return <div className={`pane-resize pane-resize-${pane}`} style={paneStyle(pane, width)} role="separator"
    aria-orientation="vertical" aria-label={limits.label} aria-controls={panes[pane]}
    aria-valuemin={min} aria-valuemax={max} aria-valuenow={width} aria-disabled={locked} tabIndex={locked ? -1 : 0}
    onPointerDown={(event) => {
      if (locked || event.button !== 0 || drag.current) return
      const handle = event.currentTarget
      drag.current = { pointer: event.pointerId, x: event.clientX, start: width, width }
      handle.setPointerCapture(event.pointerId)
      handle.classList.add('resizing')
    }}
    onPointerMove={(event) => {
      const current = drag.current
      if (!current || current.pointer !== event.pointerId) return
      current.width = clamp(current.start + (event.clientX - current.x) * direction)
      preview(event.currentTarget, current.width)
    }}
    onPointerUp={(event) => finish(event.currentTarget, event.pointerId, true)}
    onPointerCancel={(event) => finish(event.currentTarget, event.pointerId, false)}
    onLostPointerCapture={(event) => finish(event.currentTarget, event.pointerId, false)}
    onKeyDown={(event) => {
      if (locked || event.ctrlKey || event.altKey || event.metaKey) return
      const step = event.shiftKey ? 1 : 10
      const next = event.key === 'Home' ? min : event.key === 'End' ? max
        : event.key === 'ArrowLeft' ? width - step * direction
        : event.key === 'ArrowRight' ? width + step * direction : undefined
      if (next === undefined) return
      event.preventDefault()
      saveWidth(clamp(next))
    }} />
}
