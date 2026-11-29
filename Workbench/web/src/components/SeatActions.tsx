import { useEffect, useRef, useState } from 'react'
import { Archive, Ellipsis, Pencil, Trash2 } from 'lucide-react'
import { IconButton } from './ui'
import { shortcutTitle } from '../lib/shortcuts'

export function SeatActions({ rename, archive, remove, formation, renameShortcut }: { rename: () => void; archive: () => void; remove: () => void; formation: boolean; renameShortcut?: string }) {
  const [open, setOpen] = useState(false)
  const root = useRef<HTMLDivElement>(null)
  const first = useRef<HTMLButtonElement>(null)

  useEffect(() => {
    if (!open) return
    first.current?.focus()
    function dismiss(event: PointerEvent) {
      if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false)
    }
    document.addEventListener('pointerdown', dismiss)
    return () => document.removeEventListener('pointerdown', dismiss)
  }, [open])

  function choose(action: () => void) {
    setOpen(false)
    root.current?.querySelector('button')?.focus()
    action()
  }

  return <div className="seat-action-anchor" ref={root} onKeyDown={(event) => {
    if (!open || event.ctrlKey || event.altKey || event.metaKey || event.repeat) return
    switch (event.key.toLowerCase()) {
      case 'escape': event.preventDefault(); choose(() => {}); break
      case 'r': event.preventDefault(); choose(rename); break
      case 'a': event.preventDefault(); choose(archive); break
    }
  }}>
    <IconButton label="会话操作" aria-expanded={open} onClick={() => setOpen(!open)}><Ellipsis size={19} /></IconButton>
    {open && <div className="seat-action-popover" aria-label="会话快捷操作">
      <button type="button" ref={first} title={shortcutTitle('重命名当前会话', renameShortcut)} onClick={() => choose(rename)}><Pencil size={14} />重命名<kbd>R</kbd></button>
      <button type="button" onClick={() => choose(archive)}><Archive size={14} />{formation ? '归档编队' : '归档'}<kbd>A</kbd></button>
      <button type="button" className="danger-item" onClick={() => choose(remove)}><Trash2 size={14} />永久删除</button>
    </div>}
  </div>
}
