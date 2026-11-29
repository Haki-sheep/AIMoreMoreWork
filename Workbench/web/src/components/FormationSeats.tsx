import { Plus, X } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchFormationMemberRequest, WorkbenchFormationRole } from '../../../../Source/Workbench/Contracts/workbench.v1'
import { allowedThinking, defaultThinkingForModel } from '../lib/modelThinking'
import { AgentMark, IconButton } from './ui'

export const formationRoles: Record<WorkbenchFormationRole, string> = {
  coordinator: '统筹', executor: '执行', reviewer: '审核', outsider: '外援', learner: '学习',
}

export type FormationSeat = { id: string; role: WorkbenchFormationRole; targetKey: string; model: string; effort: string }
const roles: WorkbenchFormationRole[] = ['executor', 'reviewer', 'outsider', 'learner']
const limits = { coordinator: 1, executor: 4, reviewer: 63, outsider: 2, learner: 1 }
const desktopModel = (target?: WorkbenchAgentTarget) => target?.provider === 'antigravity' || target?.provider === 'dsh'
const targetOf = (targets: WorkbenchAgentTarget[], row: FormationSeat) => targets.find((target) => target.key === row.targetKey)

export function newFormationSeat(role: WorkbenchFormationRole, targets: WorkbenchAgentTarget[], id: string): FormationSeat {
  const options = role === 'coordinator' ? targets.filter((target) => target.provider === 'codex') : targets
  const target = options.find((entry) => entry.availability === 'ready') ?? options[0]
  return { id, role, targetKey: target?.key ?? '', model: '', effort: '' }
}

function effortOptions(row: FormationSeat, rows: FormationSeat[], targets: WorkbenchAgentTarget[]) {
  const target = targetOf(targets, row)
  if (target?.provider === 'cursor') return allowedThinking(target, row.model)
  if (target?.provider !== 'codex') return []
  const peers = rows.filter((other) => other.id !== row.id && other.role === row.role && targetOf(targets, other)?.provider === 'codex')
  return allowedThinking(target, row.model).filter((effort) => peers.every((peer) => allowedThinking(targetOf(targets, peer), peer.model).includes(effort)))
}

export function formationMembers(rows: FormationSeat[], targets: WorkbenchAgentTarget[]): WorkbenchFormationMemberRequest[] | undefined {
  if (!rows.some((row) => row.role === 'executor') || rows.length > 64 ||
      rows.some((row) => !targetOf(targets, row)) || rows.filter((row) => row.role === 'coordinator').length !== 1) return undefined
  return rows.map((row) => {
    const target = targetOf(targets, row)!
    const effort = effortOptions(row, rows, targets).includes(row.effort) ? row.effort : ''
    const model = desktopModel(target) ? '' : row.model || (target.provider === 'cursor' && effort ? target.defaultModel : '')
    return { role: row.role, instanceId: target.instanceId, model, effort, dispatchMode: 'session' }
  })
}

export function FormationSeats({ rows, targets, update }: {
  rows: FormationSeat[]; targets: WorkbenchAgentTarget[]; update: (rows: FormationSeat[]) => void
}) {
  const count = (role: WorkbenchFormationRole) => rows.filter((row) => row.role === role).length
  const addable = roles.filter((role) => count(role) < limits[role])

  function reconcile(next: FormationSeat[], changed?: FormationSeat) {
    const target = changed && targetOf(targets, changed)
    const shared = target?.provider === 'codex' ? changed : undefined
    update(next.map((row) => {
      const effort = shared && row.role === shared.role && targetOf(targets, row)?.provider === 'codex'
        ? shared.effort : row.effort
      return { ...row, effort: effortOptions(row, next, targets).includes(effort) ? effort : '' }
    }))
  }

  function change(row: FormationSeat, patch: Partial<FormationSeat>, syncEffort = false) {
    const next = { ...row, ...patch }
    reconcile(rows.map((entry) => entry.id === row.id ? next : entry), syncEffort ? next : undefined)
  }

  function changeSeat(row: FormationSeat, patch: Partial<FormationSeat>) {
    const next = { ...row, ...patch }
    const peer = rows.find((entry) => entry.id !== row.id && entry.role === next.role && targetOf(targets, entry)?.provider === 'codex')
    change(row, { ...patch, effort: targetOf(targets, next)?.provider === 'codex' ? peer?.effort ?? '' : '' })
  }

  function addSeat(role: WorkbenchFormationRole) {
    const row = newFormationSeat(role, targets, crypto.randomUUID())
    const peer = rows.find((entry) => entry.role === role && targetOf(targets, entry)?.provider === 'codex')
    reconcile([...rows, { ...row, effort: targetOf(targets, row)?.provider === 'codex' ? peer?.effort ?? '' : '' }])
  }

  return <section className="formation-seats" aria-labelledby="formation-seats-title">
    <header><h3 id="formation-seats-title">席位配置</h3><span className="count">{rows.length} 席</span></header>
    {rows.map((row, index) => {
      const target = targetOf(targets, row)
      const leader = row.role === 'coordinator'
      const name = leader ? '统筹' : `席位 ${index + 1}`
      const options = leader ? targets.filter((entry) => entry.provider === 'codex') : targets
      const effortList = effortOptions(row, rows, targets)
      const defaultEffort = defaultThinkingForModel(target, row.model)
      const models = target ? [...new Set(target.modelList.filter((model) => model && model !== target.defaultModel))] : []
      return <article className="formation-seat" key={row.id} aria-label={name}>
        <header><AgentMark target={target} provider={leader ? 'codex' : undefined} />
          {leader ? <div><strong>统筹</strong><span className="muted">统筹由 Codex 担任</span></div> :
            <select aria-label={`${name}角色`} value={row.role} onChange={(event) => changeSeat(row, { role: event.target.value as WorkbenchFormationRole })}>
              {roles.map((role) => <option key={role} value={role} disabled={role !== row.role && (count(role) >= limits[role] ||
                (row.role === 'executor' && count('executor') === 1))}>{formationRoles[role]}</option>)}
            </select>}
          {!leader && <IconButton label={`移除${name}`} disabled={row.role === 'executor' && count('executor') === 1}
            onClick={() => reconcile(rows.filter((entry) => entry.id !== row.id))}><X size={15} /></IconButton>}
        </header>
        <label>{leader ? '统筹实例' : 'Agent'}<select aria-label={leader ? '统筹实例' : `${name} Agent`} value={row.targetKey}
          onChange={(event) => changeSeat(row, { targetKey: event.target.value, model: '' })}>
          {!options.length && <option value="">{leader ? '未发现 Codex 实例' : '未发现 Agent'}</option>}
          {options.map((entry) => <option key={entry.key} value={entry.key}>{entry.displayName}</option>)}
        </select></label>
        {target && <div className="formation-field-grid">
          {!desktopModel(target) && target.capabilities.supportsModelSelection ? <label>模型<select aria-label={`${name}模型`} value={row.model}
            onChange={(event) => change(row, { model: event.target.value })}>
            <option value="">{target.defaultModel || '实例默认'}</option>
            {models.map((model) => <option key={model}>{model}</option>)}
          </select></label> : target.defaultModel && <div className="formation-readonly" title="沿用原生会话模型"><span>模型 · 桌面端</span><strong className="truncate">{target.defaultModel}</strong></div>}
          {!!effortList.length && <label>思考档位<select aria-label={`${name}思考档位`} value={effortList.includes(row.effort) ? row.effort : ''}
            onChange={(event) => change(row, { effort: event.target.value }, true)}>
            <option value="">{defaultEffort && effortList.includes(defaultEffort) ? defaultEffort : '默认档位'}</option>
            {effortList.map((effort) => <option key={effort}>{effort}</option>)}
          </select></label>}
          {desktopModel(target) && target.defaultThinking && <div className="formation-readonly" title="沿用原生会话思考档位"><span>思考档位 · 桌面端</span><strong>{target.defaultThinking}</strong></div>}
        </div>}
      </article>
    })}
    <div className="formation-add-seats" aria-label="添加席位">
      {addable.map((role) => <button key={role} type="button" className="secondary-button" disabled={rows.length >= 64}
        onClick={() => addSeat(role)}><Plus size={13} />添加{formationRoles[role]}</button>)}
    </div>
  </section>

}
