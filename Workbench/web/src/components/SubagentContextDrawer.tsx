import { useEffect, useId, useRef, useState } from 'react'
import { ArrowUpRight, X } from 'lucide-react'
import type { WorkbenchSeatSubagentCard, WorkbenchSubagentContextResponse } from '../types/workbench'
import { errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import { TranscriptRow } from './Chat'
import { Markdown } from './Markdown'
import { AgentMark, ErrorLine, IconButton } from './ui'

const states = { running: '运行中', completed: '已完成', failed: '失败', attention: '待核对', idle: '空闲' }
const sources = { native: '原生', relay: 'Relay', formation: '编队' }

export function SubagentContextDrawer({ workbench, seatId, card, close }: {
  workbench: Workbench; seatId: string; card: WorkbenchSeatSubagentCard; close: () => void
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  const heading = useId()
  const [context, setContext] = useState<WorkbenchSubagentContextResponse>()
  const [error, setError] = useState('')
  const [revision, setRevision] = useState(0)
  const current = context?.card ?? card
  const fallback = context?.summary || current.outputPreview || current.detail

  useEffect(() => {
    const panel = dialog.current
    panel?.showModal()
    return () => panel?.close()
  }, [])

  useEffect(() => {
    let live = true
    let timer: ReturnType<typeof setTimeout>
    async function load() {
      try {
        const next = await workbench.api.subagentContext(seatId, card.id)
        if (!live) return
        setContext(next)
        setError('')
        if (next.card.source === 'relay' && next.card.state === 'running')
          timer = setTimeout(() => void load(), 4_000)
      } catch (failure) {
        if (live) setError(errorText(failure))
      }
    }
    void load()
    return () => { live = false; clearTimeout(timer) }
  }, [workbench, seatId, card.id, card.state, revision])

  function jump() {
    if (!current.seatId) return
    if (workbench.store.getState().seats.some((seat) => seat.id === current.seatId)) workbench.selectSeat(current.seatId)
    else void workbench.refresh(undefined, current.seatId)
    close()
  }

  return <dialog className="dialog subagent-drawer" ref={dialog} aria-labelledby={heading}
    onCancel={(event) => { event.preventDefault(); close() }} onClick={(event) => { if (event.target === event.currentTarget) close() }}>
    <header className="subagent-drawer-header">
      <AgentMark avatarUrl={current.avatarUrl} provider={current.provider} name={current.agentName} />
      <div><h2 id={heading}>{current.title}</h2>
        <div className="subagent-meta"><span>{current.agentName}</span><span>{context?.sourceLabel ?? sources[current.source]}</span>
          <span className={`subagent-state ${current.state}`}>{states[current.state]}</span></div>
      </div>
      <IconButton label="关闭子代理上下文" onClick={close}><X size={17} /></IconButton>
    </header>
    <div className="subagent-drawer-content">
      {!context && !error && <p role="status" className="muted">正在加载子代理上下文…</p>}
      {error && <><ErrorLine>{error}</ErrorLine><button type="button" className="secondary-button" onClick={() => {
        setError('')
        setRevision((value) => value + 1)
      }}>重试</button></>}
      {context?.items.length ? context.items.map((item) => <TranscriptRow key={item.itemId} item={item} speaker={current.agentName} />)
        : (context || error) && (fallback ? <Markdown text={fallback} /> : <p className="muted">暂无可读上下文</p>)}
    </div>
    {current.seatId && <footer><button type="button" className="secondary-button" aria-label={`打开会话 ${current.title}`} onClick={jump}>
      <ArrowUpRight size={14} />打开关联席位
    </button></footer>}
  </dialog>
}
