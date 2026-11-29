import { useState } from 'react'
import { ArrowUpRight, ChevronDown } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchQuotaWindow, WorkbenchTargetQuota } from '../../../../Source/Workbench/Contracts/workbench.v1'
import { AgentMark, IconButton } from './ui'

export const agentStatusLabels = { ready: '已连接', offline: '离线', needsLogin: '需登录', unavailable: '不可用' }
const resetDate = new Intl.DateTimeFormat('zh-CN', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' })

export function QuotaRing({ percent }: { percent: number }) {
  const remaining = Math.max(0, Math.min(100, percent))
  const tone = remaining >= 50 ? 'quota-good' : remaining >= 20 ? 'quota-mid' : 'quota-low'
  return <span className={`quota-ring ${tone}`} aria-label={`剩余额度 ${remaining}%`}>
    <svg viewBox="0 0 20 20" width="18" height="18" aria-hidden="true">
      <circle className="quota-track" cx="10" cy="10" r="7.5" /><circle cx="10" cy="10" r="7.5" pathLength="100"
        strokeDasharray={`${remaining} 100`} transform="rotate(-90 10 10)" />
    </svg><span>{remaining}%</span>
  </span>
}

function resetLabel(window: WorkbenchQuotaWindow) {
  if (window.resetText) return window.resetText
  if (!window.resetAt) return ''
  const date = new Date(window.resetAt)
  return Number.isNaN(date.getTime()) ? '' : `重置 ${resetDate.format(date)}`
}

export function QuotaDetails({ quota }: { quota: WorkbenchTargetQuota }) {
  const groups = new Map<string, WorkbenchQuotaWindow[]>()
  for (const window of quota.windows) {
    const name = window.group || ''
    const entries = groups.get(name)
    if (entries) entries.push(window)
    else groups.set(name, [window])
  }
  return <div className="quota-detail">
    {quota.planName && <p className="quota-heading">{quota.planName}</p>}
    {[...groups].map(([group, windows]) => <section key={group}>
      {group && <h3>{group}</h3>}
      {windows.map((window, index) => <div className="quota-window" key={`${window.label}:${index}`}>
        <span>{window.label}</span><strong>{window.remainingPercent}% 剩余</strong>
        {resetLabel(window) && <small>{resetLabel(window)}</small>}
      </div>)}
    </section>)}
    {quota.detail && <p className="muted">{quota.detail}</p>}
  </div>
}

export function canOpenDesktop(target: WorkbenchAgentTarget) {
  return target.capabilities.supportsLaunchDesktop && (target.provider === 'antigravity' || target.provider === 'dsh')
}

export function AgentStatusRow({ target, reconnect, reconnecting }: { target: WorkbenchAgentTarget; reconnect: () => void; reconnecting: boolean }) {
  const [quotaOpen, setQuotaOpen] = useState(false)
  const quota = target.quota
  const content = <>
    <AgentMark target={target} /><span className="agent-name">
      <span className="agent-name-line"><span className="truncate">{target.displayName}</span>{quota?.planName && <span className="quota-plan" title={quota.planName}>{quota.planName}</span>}</span>
      {target.defaultModel && <span className="agent-model truncate" title={target.defaultModel}>{target.defaultModel}</span>}
    </span>
    <span className={`state-dot target-${target.availability}`} role="img" aria-label={agentStatusLabels[target.availability]}
      title={target.statusDetail || agentStatusLabels[target.availability]} />
    {typeof quota?.primaryPercent === 'number' && <QuotaRing percent={quota.primaryPercent} />}
  </>
  return <div className="agent-entry">
    <div className="agent-row">
      {quota ? <button type="button" className="agent-identity" aria-label={`${target.displayName} 额度明细`} aria-expanded={quotaOpen} onClick={() => setQuotaOpen(!quotaOpen)}>
        {content}<ChevronDown size={11} className="quota-chevron" />
      </button> : <div className="agent-identity">{content}</div>}
      {(canOpenDesktop(target) || target.availability !== 'ready') && <IconButton label={`${canOpenDesktop(target) ? '打开' : '重连'} ${target.displayName}`} disabled={reconnecting} onClick={reconnect}><ArrowUpRight size={15} /></IconButton>}
    </div>
    {quota && quotaOpen && <QuotaDetails quota={quota} />}
  </div>
}
