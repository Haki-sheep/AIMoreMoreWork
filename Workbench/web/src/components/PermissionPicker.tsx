import { useEffect, useId, useRef, useState } from 'react'
import { Check, ChevronDown, Hand, Shield, ShieldAlert } from 'lucide-react'
import type { WorkbenchPermissionMode } from '../../../../Source/Workbench/Contracts/workbench.v1'

export const permissionLabels: Record<WorkbenchPermissionMode, string> = {
  ask: '请求批准', auto: '帮我批准', full: '完全访问权限',
}
const options = [
  { value: 'ask', icon: Hand, description: '编辑外部文件或使用互联网时请求批准' },
  { value: 'auto', icon: Shield, description: '仅对检测到的风险操作请求批准' },
  { value: 'full', icon: ShieldAlert, description: '可访问互联网和电脑上的任何文件，无需工作台批准' },
] as const

export function PermissionPicker({ value, change, supported, disabled, descriptions }: {
  value: WorkbenchPermissionMode; change: (value: WorkbenchPermissionMode) => void; supported: boolean; disabled: boolean
  descriptions?: Partial<Record<WorkbenchPermissionMode, string>>
}) {
  const [open, setOpen] = useState(false)
  const root = useRef<HTMLDivElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const menuId = useId()
  const visible = open && !disabled && supported
  useEffect(() => {
    if (!visible) return
    root.current?.querySelector<HTMLButtonElement>('[aria-checked="true"]')?.focus()
    function dismiss(event: PointerEvent) {
      if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false)
    }
    document.addEventListener('pointerdown', dismiss)
    return () => document.removeEventListener('pointerdown', dismiss)
  }, [visible])

  if (!supported) return <span className="composer-meta-pill permission-readonly"><Shield size={12} />由桌面端控制权限</span>
  const Icon = options.find((option) => option.value === value)!.icon
  return <div className="permission-picker" ref={root} onKeyDown={(event) => {
    if (!visible) return
    if (event.key === 'Escape') {
      event.stopPropagation()
      setOpen(false)
      trigger.current?.focus()
    }
    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp' && event.key !== 'Home' && event.key !== 'End') return
    event.preventDefault()
    const entries = Array.from(root.current?.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]') ?? [])
    const index = entries.findIndex((entry) => entry === document.activeElement)
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? entries.length - 1
      : (index + entries.length + (event.key === 'ArrowDown' ? 1 : -1)) % entries.length
    entries[next]?.focus()
  }}>
    <button type="button" className={`permission-trigger ${value === 'full' ? 'permission-full' : ''}`} ref={trigger}
      aria-label={`访问权限：${permissionLabels[value]}`} aria-haspopup="menu" aria-expanded={visible} aria-controls={visible ? menuId : undefined}
      disabled={disabled} onClick={() => setOpen(!open)}>
      <Icon size={13} /><span>{permissionLabels[value]}</span><ChevronDown size={12} />
    </button>
    {visible && <div className="permission-menu" role="menu" aria-label="访问权限" id={menuId}>
      {options.map(({ value: mode, icon: ModeIcon, description }) => <button key={mode} type="button" role="menuitemradio"
        aria-checked={mode === value} aria-label={permissionLabels[mode]} aria-describedby={`${menuId}-${mode}`}
        className={mode === 'full' ? 'permission-full' : undefined} onClick={() => {
          change(mode)
          setOpen(false)
          trigger.current?.focus()
        }}>
        <ModeIcon size={16} /><span><strong>{permissionLabels[mode]}</strong><small id={`${menuId}-${mode}`}>{descriptions?.[mode] ?? description}</small></span>{mode === value && <Check size={15} />}
      </button>)}
    </div>}
  </div>
}
