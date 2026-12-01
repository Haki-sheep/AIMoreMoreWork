import { useEffect, useId, useRef, useState } from 'react'
import type { ComponentPropsWithRef, ReactNode } from 'react'
import { Layers3, X } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchProviderKind, WorkbenchSeatSession } from '../../../../Source/Workbench/Contracts/workbench.v1'
import { useHostAppAvatar } from '../lib/hostWindow'

export function IconButton({ label, className = '', children, ...props }: ComponentPropsWithRef<'button'> & { label: string }) {
  return <button type="button" title={label} aria-label={label} className={`icon-button ${className}`} {...props}>{children}</button>
}

const avatars: Partial<Record<WorkbenchProviderKind, string>> = {
  codex: 'codex', claude: 'claude', dsh: 'deepseek', antigravity: 'gemini', cursor: 'grok',
}

function Avatar({ url, fallback }: { url?: string; fallback: ReactNode }) {
  const [failedUrl, setFailedUrl] = useState('')
  return url && failedUrl !== url ? <img src={url} alt="" loading="lazy" decoding="async" onError={() => setFailedUrl(url)} /> : fallback
}

export function BrandMark() {
  const url = useHostAppAvatar()
  return <span className="brand-mark" aria-hidden="true"><Avatar url={url} fallback={<Layers3 size={19} />} /></span>
}

export function AgentMark({ target, provider, name: fallbackName, avatarUrl }: { target?: WorkbenchAgentTarget; provider?: WorkbenchProviderKind | null; name?: string; avatarUrl?: string }) {
  const name = target?.displayName || fallbackName || provider || 'Agent'
  const kind = target?.provider ?? provider
  const url = avatarUrl || target?.avatarUrl || (kind && avatars[kind] ? `/avatars/${avatars[kind]}.png` : undefined)
  return <span className="agent-mark" title={name} aria-hidden="true">
    <Avatar url={url} fallback={target?.badge || name.slice(0, 2).toUpperCase()} />
  </span>
}

export function seatTarget(seat: WorkbenchSeatSession, targets: WorkbenchAgentTarget[]) {
  return targets.find((target) => target.provider === seat.provider && target.instanceId === seat.instanceId)
}

export function Dialog({ title, children, close, className = '' }: { title: string; children: ReactNode; close?: () => void; className?: string }) {
  const ref = useRef<HTMLDialogElement>(null)
  const id = useId()
  useEffect(() => {
    const dialog = ref.current
    dialog?.showModal()
    return () => dialog?.close()
  }, [])

  return <dialog ref={ref} className={`dialog ${className}`} aria-labelledby={id} onCancel={(event) => { event.preventDefault(); close?.() }}>
    <div className="dialog-header"><h2 id={id}>{title}</h2>{close && <IconButton label="关闭" onClick={close}><X size={17} /></IconButton>}</div>
    {children}
  </dialog>
}

export function ErrorLine({ children }: { children: ReactNode }) {
  return children ? <div className="error-line" role="alert">{children}</div> : null
}
