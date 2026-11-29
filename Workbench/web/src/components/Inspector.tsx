import { memo, useEffect, useId, useState } from 'react'
import { useStore } from 'zustand'
import { PanelRightClose } from 'lucide-react'
import type {
  WorkbenchAgentTarget, WorkbenchSeatSession, WorkbenchSeatSubagentCard, WorkbenchSeatSubagentsResponse, WorkbenchWorkspace,
} from '../../../../Source/Workbench/Contracts/workbench.v1'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { relativeTime } from '../lib/time'
import { AgentMark, IconButton } from './ui'
import { paneStyle } from './PaneResize'
import { SubagentContextDrawer } from './SubagentContextDrawer'
import { permissionLabels } from './PermissionPicker'
import GitPanel from './GitPanel'

function Elapsed({ startedAt }: { startedAt: string }) {
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 1_000)
    return () => clearInterval(timer)
  }, [])
  const difference = now - Date.parse(startedAt)
  if (!Number.isFinite(difference) || difference < 0) return null
  const seconds = Math.floor(difference / 1_000)
  return <span className="elapsed">{seconds >= 3600 ? `${Math.floor(seconds / 3600)}h ` : ''}{seconds >= 60 ? `${Math.floor(seconds / 60) % 60}m ` : ''}{seconds % 60}s</span>
}

const SubagentCard = memo(function SubagentCard({ card, open }: { card: WorkbenchSeatSubagentCard; open: (card: WorkbenchSeatSubagentCard) => void }) {
  return <button type="button" className={`subagent-header subagent-${card.state}`} aria-label={card.title} aria-haspopup="dialog" onClick={() => open(card)}>
    <AgentMark avatarUrl={card.avatarUrl} provider={card.provider} name={card.agentName} />
    <strong className="truncate" title={card.title}>{card.title}
      {card.progressNow && (card.state === 'running' || card.state === 'attention') &&
        <small className="subagent-action truncate" title={card.progressNow}>{card.progressNow}</small>}
    </strong>
    {card.state === 'running' ? <Elapsed startedAt={card.startedAt} /> :
      <time dateTime={card.updatedAt} title={card.updatedAt}>{relativeTime(card.updatedAt)}</time>}
  </button>
})

function SubagentGroup({ label, cards, open, empty }: {
  label: string; cards: WorkbenchSeatSubagentCard[]; open: (card: WorkbenchSeatSubagentCard) => void; empty?: string
}) {
  if (!cards.length && empty === undefined) return null
  return <section className="subagent-group" aria-label={label}>
    <h4>{label} · {cards.length}</h4>
    {cards.length ? <div className="subagent-list">{cards.map((card) => <SubagentCard key={card.id} card={card} open={open} />)}</div>
      : empty && <p className="subagent-empty">{empty}</p>}
  </section>
}

function SeatSubagents({ workbench, seatId, active, revision }: { workbench: Workbench; seatId: string; active: boolean; revision: number }) {
  const [result, setResult] = useState<WorkbenchSeatSubagentsResponse>()
  const [failure, setFailure] = useState<{ seatId: string; detail: string }>()
  const [selected, setSelected] = useState<WorkbenchSeatSubagentCard>()
  useEffect(() => {
    if (!seatId || !active) return
    let live = true
    let loading = false
    async function load() {
      if (loading) return
      loading = true
      try {
        const next = await workbench.api.subagents(seatId)
        if (live && next.seatId === seatId) { setResult(next); setFailure(undefined) }
      } catch (error) {
        if (live) setFailure({ seatId, detail: errorText(error) })
      } finally {
        loading = false
      }
    }
    void load()
    const timer = setInterval(() => void load(), 4_000)
    return () => { live = false; clearInterval(timer) }
  }, [workbench, seatId, active, revision])
  const visible = active && result?.seatId === seatId ? result : undefined
  const error = active && failure?.seatId === seatId ? failure.detail : undefined

  return <section className="inspector-card" aria-label="子智能体">
    <header className="inspector-section-header"><h3>子智能体</h3>{visible && <span className="count">{visible.totalCount}</span>}</header>
    {visible ? <>
      <SubagentGroup open={setSelected} label="已开启" empty="没有已开启的子代理" cards={visible.cards.filter((card) => card.state === 'running')} />
      <SubagentGroup open={setSelected} label="完成" empty="" cards={visible.cards.filter((card) => card.state === 'completed')} />
      <SubagentGroup open={setSelected} label="编队成员" cards={visible.cards.filter((card) => card.state === 'idle')} />
      <SubagentGroup open={setSelected} label="异常与待核对" cards={visible.cards.filter((card) => card.state === 'failed' || card.state === 'attention')} />
    </> : <p className="panel-empty" title={error}>{!seatId ? '选择会话后查看子智能体' : !active ? '等待网关连接' : error ? '暂时无法读取子智能体' : '正在读取会话活动…'}</p>}
    {selected && active && <SubagentContextDrawer key={selected.id} workbench={workbench} seatId={seatId}
      card={visible?.cards.find(card => card.id === selected.id) ?? selected} close={() => setSelected(undefined)} />}
  </section>
}

const tabs = { changes: '变更', subagents: '子智能体', session: '会话' } as const
type InspectorTab = keyof typeof tabs

function SessionInfo({ workbench, seat, target }: { workbench: Workbench; seat: WorkbenchSeatSession; target?: WorkbenchAgentTarget }) {
  const items = useStore(workbench.store, (state) => state.transcripts[seat.id]?.items)
  const turns = new Set(items?.flatMap((item) => item.turnId ? [item.turnId] : [])).size
  return <section className="inspector-card" aria-label="会话信息">
    <header className="inspector-section-header"><h3>会话信息</h3>
      <span className={`session-state ${seat.running ? 'running' : ''}`}>{seat.running ? '运行中' : '空闲'}</span></header>
    <dl className="inspector-source">
      <div><dt>模型</dt><dd className="mono">{seat.model || target?.defaultModel || '默认'}</dd></div>
      {seat.thinking && <div><dt>思考</dt><dd className="mono">{seat.thinking}</dd></div>}
      {seat.permissionMode && <div><dt>权限</dt><dd>{permissionLabels[seat.permissionMode]}</dd></div>}
      <div><dt>轮次</dt><dd>{turns}</dd></div>
      <div><dt>消息</dt><dd>{items?.length ?? 0}</dd></div>
      <div><dt>更新</dt><dd><time dateTime={seat.updatedAt}>{relativeTime(seat.updatedAt)}</time></dd></div>
    </dl>
  </section>
}

const tokenFormat = new Intl.NumberFormat('en', { notation: 'compact', maximumFractionDigits: 1 })

function ContextMeter({ workbench, seatId }: { workbench: Workbench; seatId?: string }) {
  const usage = useStore(workbench.store, (state) => seatId ? state.transcripts[seatId]?.contextUsage : undefined)
  const used = usage?.usedTokens
  const capacity = usage?.windowTokens
  const percent = usage?.usedPercentage
  return <section className="context-meter" aria-label="上下文">
    <div><strong>上下文</strong><span>{percent != null ? `${Math.round(percent)}%` : used != null ? '已用' : '暂无数据'}</span></div>
    {percent != null && <progress aria-label="上下文占用" value={Math.min(percent, 100)} max={100} />}
    {used != null && <small title={`${used.toLocaleString()} ${capacity != null ? `/ ${capacity.toLocaleString()} ` : ''}tokens`}>
      {tokenFormat.format(used)}{capacity != null && ` / ${tokenFormat.format(capacity)}`} tokens
    </small>}
  </section>
}

export default function Inspector({ workbench, workspace, seat, target, visible, online, revision, width, close }: {
  workbench: Workbench; workspace?: WorkbenchWorkspace; seat?: WorkbenchSeatSession; target?: WorkbenchAgentTarget;
  visible: boolean; online: boolean; revision: number; width: number; close: () => void
}) {
  const [tab, setTab] = useState<InspectorTab>('changes')
  const id = useId()
  const active = visible && online
  return <aside id="workbench-inspector" className="git-panel inspector" style={paneStyle('inspectorWidth', width)} aria-label="会话检视" hidden={!visible}>
    <header className="panel-header inspector-tabs-header">
      <div className="inspector-tabs" role="tablist" aria-label="检视分类" onKeyDown={(event) => {
        if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return
        event.preventDefault()
        const keys = Object.keys(tabs) as InspectorTab[]
        const next = keys[(keys.indexOf(tab) + keys.length + (event.key === 'ArrowRight' ? 1 : -1)) % keys.length]
        setTab(next)
        document.getElementById(`${id}-${next}-tab`)?.focus()
      }}>
        {(Object.keys(tabs) as InspectorTab[]).map((key) => <button type="button" role="tab" key={key} id={`${id}-${key}-tab`}
          aria-selected={tab === key} aria-controls={`${id}-${key}`} tabIndex={tab === key ? 0 : -1} onClick={() => setTab(key)}>{tabs[key]}</button>)}
      </div>
      <IconButton label="关闭检视面板" onClick={close}><PanelRightClose size={16} /></IconButton>
    </header>
    <ContextMeter workbench={workbench} seatId={seat?.id} />
    <div className="inspector-scroll" role="tabpanel" id={`${id}-changes`} aria-labelledby={`${id}-changes-tab`} hidden={tab !== 'changes'}>
      <GitPanel workbench={workbench} workspaceId={workspace?.id ?? ''} active={active} revision={revision} />
    </div>
    <div className="inspector-scroll" role="tabpanel" id={`${id}-subagents`} aria-labelledby={`${id}-subagents-tab`} hidden={tab !== 'subagents'}>
      <SeatSubagents key={seat?.id} workbench={workbench} seatId={seat?.id ?? ''} active={active} revision={revision} />
    </div>
    <div className="inspector-scroll" role="tabpanel" id={`${id}-session`} aria-labelledby={`${id}-session-tab`} hidden={tab !== 'session'}>
      {seat && <SessionInfo workbench={workbench} seat={seat} target={target} />}
      <section className="inspector-card" aria-label="来源">
        <header className="inspector-section-header"><h3>来源</h3></header>
        {workspace ? <dl className="inspector-source">
          <div><dt>工作区</dt><dd>{workspace.name}</dd></div>
          <div><dt>目录</dt><dd className="mono" title={workspace.rootPath}>{workspace.rootPath}</dd></div>
          {seat && <div><dt>Agent</dt><dd><AgentMark target={target} provider={seat.provider} />{target?.displayName ?? seat.provider}</dd></div>}
        </dl> : <p className="panel-empty">选择工作区后查看来源</p>}
      </section>
    </div>
  </aside>
}
