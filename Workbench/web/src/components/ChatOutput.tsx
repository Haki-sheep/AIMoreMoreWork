import { createContext, useContext, useEffect, useLayoutEffect, useRef, useState } from 'react'
import type { KeyboardEvent, MouseEvent } from 'react'
import { createPortal } from 'react-dom'
import { Copy, ExternalLink, FolderOpen, Image as ImageIcon } from 'lucide-react'
import type { WorkbenchOutputPreview, WorkbenchOutputReference } from '../types/workbench'
import { errorText } from '../lib/api'
import type { WorkbenchApi } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { openWebOutput } from '../lib/outputLinks'
import type { MediaKind, OutputLink } from '../lib/outputLinks'
import { Dialog } from './ui'

export const ChatOutputContext = createContext<{ seatId: string; api: WorkbenchApi } | undefined>(undefined)

type MenuAction = { label: string; icon: typeof Copy; run: () => void | Promise<void> }
export type OutputMenuState = { x: number; y: number; anchor: HTMLElement; actions: MenuAction[] }

export function openOutputMenu(event: MouseEvent | KeyboardEvent, anchor: HTMLElement, actions: MenuAction[]) {
  if ('key' in event && event.key !== 'ContextMenu' && !(event.shiftKey && event.key === 'F10')) return
  event.preventDefault()
  event.stopPropagation()
  if ('clientX' in event) return { x: event.clientX, y: event.clientY, anchor, actions }
  const rect = anchor.getBoundingClientRect()
  return { x: rect.left, y: rect.bottom, anchor, actions }
}

export function OutputMenu({ menu, close, onError }: {
  menu: OutputMenuState; close: () => void; onError: (error: unknown) => void
}) {
  const root = useRef<HTMLDivElement>(null)
  const { anchor, x, y } = menu
  useLayoutEffect(() => {
    const element = root.current
    if (!element) return
    element.style.left = Math.max(4, Math.min(x, window.innerWidth - element.offsetWidth - 4)) + 'px'
    element.style.top = Math.max(4, Math.min(y, window.innerHeight - element.offsetHeight - 4)) + 'px'
    element.querySelector('button')?.focus()
  }, [menu, x, y])
  useEffect(() => {
    function outside(event: PointerEvent) {
      if (!root.current?.contains(event.target as Node)) close()
    }
    document.addEventListener('pointerdown', outside)
    return () => document.removeEventListener('pointerdown', outside)
  }, [close])

  function restoreFocus() {
    close()
    anchor.focus({ preventScroll: true })
  }

  return createPortal(<div ref={root} className="output-menu" role="menu" aria-label="输出操作" onKeyDown={(event) => {
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      restoreFocus()
    } else if (event.key === 'Tab') close()
    else if (['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) {
      event.preventDefault()
      const buttons = Array.from(event.currentTarget.querySelectorAll('button'))
      const current = buttons.indexOf(document.activeElement as HTMLButtonElement)
      const next = event.key === 'Home' ? 0 : event.key === 'End' ? buttons.length - 1
        : (current + buttons.length + (event.key === 'ArrowDown' ? 1 : -1)) % buttons.length
      buttons[next]?.focus()
    }
  }}>
    {menu.actions.map(({ label, icon: Icon, run }) => <button type="button" role="menuitem" key={label} onClick={async () => {
      restoreFocus()
      try { await run() } catch (error) { onError(error) }
    }}><Icon size={14} />{label}</button>)}
  </div>, anchor.closest('dialog[open]') ?? document.body)
}

export function outputLinkActions(link: OutputLink, reveal: () => void | Promise<void>): MenuAction[] {
  return 'path' in link ? [
    { label: '在资源管理器中显示', icon: FolderOpen, run: reveal },
    { label: '复制文件路径', icon: Copy, run: () => copyText(link.path) },
  ] : [
    { label: '在浏览器中打开', icon: ExternalLink, run: () => openWebOutput(link.url) },
    { label: '复制链接', icon: Copy, run: () => copyText(link.url) },
  ]
}

export function OutputMedia({ kind, link, itemId, label }: {
  kind: MediaKind; link?: OutputLink; itemId?: string; label: string
}) {
  const context = useContext(ChatOutputContext)
  const node = useRef<HTMLSpanElement>(null)
  const [near, setNear] = useState(typeof IntersectionObserver === 'undefined')
  const [resolved, setResolved] = useState<WorkbenchOutputPreview>()
  const [menu, setMenu] = useState<OutputMenuState>()
  const [zoom, setZoom] = useState(false)
  const [error, setError] = useState('')
  const [previewFailed, setPreviewFailed] = useState(false)
  const path = link && 'path' in link ? link.path : undefined
  const remote = link && 'url' in link ? link.url : undefined
  const source = remote ?? resolved?.url
  const title = path ?? resolved?.path ?? remote ?? label

  useEffect(() => {
    const element = node.current
    if (near || !element) return
    const observer = new IntersectionObserver((entries) => {
      if (entries.some((entry) => entry.isIntersecting)) setNear(true)
    }, { rootMargin: '320px' })
    observer.observe(element)
    return () => observer.disconnect()
  }, [near])

  useEffect(() => {
    if (!near || remote || !context || (!path && !itemId)) return
    let current = true
    void context.api.previewOutput(context.seatId, path ? { path } : { itemId: itemId! }).then((preview) => {
      if (current) setResolved(preview)
    }).catch((failure) => {
      if (current) setError(errorText(failure))
    })
    return () => { current = false }
  }, [near, remote, context, path, itemId])

  function showMenu(event: MouseEvent | KeyboardEvent) {
    const reference: WorkbenchOutputReference | undefined = path ? { path } : itemId ? { itemId } : undefined
    const savedPath = path ?? resolved?.path
    const actions = remote ? outputLinkActions({ url: remote }, () => {})
      : reference && context ? [
        { label: '在资源管理器中显示', icon: FolderOpen, run: () => context.api.revealOutput(context.seatId, reference) },
        ...(savedPath ? [{ label: '复制文件路径', icon: Copy, run: () => copyText(savedPath) }] : []),
      ] : []
    if (kind === 'image' && source && !previewFailed)
      actions.unshift({ label: '查看大图', icon: ImageIcon, run: () => setZoom(true) })
    const anchor = event.target instanceof Element ? event.target.closest('button, video, audio') ?? node.current : node.current
    if (!(anchor instanceof HTMLElement) || !actions.length) return
    const opened = openOutputMenu(event, anchor, actions)
    if (opened) setMenu(opened)
  }

  const fail = () => { setPreviewFailed(true); setError('无法预览此媒体，文件可能已移动或格式不受支持') }
  return <span ref={node} className="chat-output" title={title} onContextMenu={showMenu} onKeyDown={showMenu} tabIndex={kind === 'image' && source && !previewFailed ? undefined : 0}>
    {source && !previewFailed ? kind === 'image' ? <button type="button" className="output-image-button" aria-label={label} onClick={() => setZoom(true)}>
        <img src={source} alt={label} loading="lazy" decoding="async" referrerPolicy="no-referrer" onError={fail} />
      </button> : kind === 'video' ? <video src={source} aria-label={label} controls playsInline preload="metadata" onError={fail} />
        : <audio src={source} aria-label={label} controls preload="metadata" onError={fail} />
      : <span className="output-placeholder">{label}{!error && !remote && context ? ' · 正在载入预览' : ''}</span>}
    {error && <span className="copy-error" role="status">{error}</span>}
    {zoom && source && createPortal(<Dialog title={label} className="image-dialog" close={() => setZoom(false)}>
      <img src={source} alt={label} referrerPolicy="no-referrer" />
    </Dialog>, document.body)}
    {menu && <OutputMenu menu={menu} close={() => setMenu(undefined)} onError={(failure) => setError(errorText(failure))} />}
  </span>
}
