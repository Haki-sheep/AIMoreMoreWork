import { useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { Archive, Ellipsis, Pencil, Pin, PinOff, X } from 'lucide-react'
import { IconButton } from './ui'

export function WorkspaceActions({ name, pinned, hasChats, pin, edit, archive, remove }: {
  name: string; pinned: boolean; hasChats: boolean; pin: () => void; edit: () => void; archive: () => void; remove: () => void
}) {
  const anchor = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)
  const [position, setPosition] = useState<{ left: number; top: number } | null>(null)

  useEffect(() => {
    if (!position) return
    menu.current?.querySelector('button')?.focus()
    function dismiss(event: PointerEvent) {
      if (event.target instanceof Node && !menu.current?.contains(event.target) && !anchor.current?.contains(event.target)) close()
    }
    function close() { setPosition(null) }
    document.addEventListener('pointerdown', dismiss)
    window.addEventListener('resize', close)
    window.addEventListener('scroll', close, true)
    return () => {
      document.removeEventListener('pointerdown', dismiss)
      window.removeEventListener('resize', close)
      window.removeEventListener('scroll', close, true)
    }
  }, [position])

  function choose(action?: () => void) {
    setPosition(null)
    anchor.current?.focus()
    action?.()
  }

  return <>
    <IconButton ref={anchor} label={`项目操作 ${name}`} aria-expanded={!!position} onClick={(event) => {
      const rect = event.currentTarget.getBoundingClientRect()
      setPosition(position ? null : { left: Math.max(8, rect.right - 172), top: rect.bottom + 150 < window.innerHeight ? rect.bottom + 4 : Math.max(8, rect.top - 150) })
    }}><Ellipsis size={15} /></IconButton>
    {position && createPortal(<div className="seat-action-popover workspace-action-popover" role="group" aria-label={`${name} 项目操作`} ref={menu} style={position}
      onKeyDown={(event) => { if (event.key === 'Escape') { event.preventDefault(); choose() } }}>
      <button type="button" onClick={() => choose(pin)}>{pinned ? <PinOff size={14} /> : <Pin size={14} />}{pinned ? '取消置顶' : '置顶'}</button>
      <button type="button" onClick={() => choose(edit)}><Pencil size={14} />编辑</button>
      <button type="button" disabled={!hasChats} onClick={() => choose(archive)}><Archive size={14} />归档聊天</button>
      <button type="button" className="danger-item" onClick={() => choose(remove)}><X size={14} />移除项目</button>
    </div>, document.body)}
  </>
}
