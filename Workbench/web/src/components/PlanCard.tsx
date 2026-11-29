import { useId, useState } from 'react'
import { Check, ChevronDown, ListChecks } from 'lucide-react'
import type { WorkbenchPlanStep, WorkbenchPlanStepStatus } from '../types/workbench'

export type PlanStepStatus = WorkbenchPlanStepStatus
export type PlanStep = WorkbenchPlanStep

const statusLabels: Record<PlanStepStatus, string> = { pending: '待开始', in_progress: '进行中', completed: '已完成' }

/**
 * 纯展示的计划清单 只负责渲染步骤状态与折叠
 * 步骤数据由调用方从会话事件映射后传入
 */
export function PlanCard({ steps, title = '计划' }: { steps: PlanStep[]; title?: string }) {
  const [collapsed, setCollapsed] = useState(false)
  const id = useId()
  const done = steps.filter((step) => step.status === 'completed').length
  const active = steps.some((step) => step.status === 'in_progress')
  const finished = steps.length > 0 && done === steps.length
  return <section className={`plan-card ${active ? 'plan-active' : ''} ${finished ? 'plan-finished' : ''}`} aria-label={title}>
    <button type="button" className="plan-header" aria-expanded={!collapsed} aria-controls={id} onClick={() => setCollapsed(!collapsed)}>
      {finished ? <Check size={14} className="plan-header-icon" /> : <ListChecks size={14} className="plan-header-icon" />}
      <strong>{title}</strong>
      <span className="plan-count">{done}/{steps.length}</span>
      <span className="plan-progress" aria-hidden="true"><i style={{ width: `${steps.length ? done / steps.length * 100 : 0}%` }} /></span>
      <ChevronDown size={14} className="plan-chevron" />
    </button>
    <div className={`plan-reveal ${collapsed ? '' : 'expanded'}`} id={id} inert={collapsed} aria-hidden={collapsed}>
      <div className="plan-clip">
        <ol className="plan-steps">
          {steps.map((step) => <li key={step.id} className={`plan-step ${step.status}`} aria-current={step.status === 'in_progress' ? 'step' : undefined}>
            <span className="plan-icon" aria-hidden="true">{step.status === 'completed' && <Check size={10} strokeWidth={3.2} />}</span>
            <span className="plan-text">{step.text}</span>
            <span className="sr-only">{statusLabels[step.status]}</span>
          </li>)}
        </ol>
      </div>
    </div>
  </section>
}
