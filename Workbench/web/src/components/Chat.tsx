import { memo, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useStore } from 'zustand'
import { ArrowDown, ArrowUp, Brain, Check, ChevronDown, CircleAlert, CircleCheck, Copy, Inbox, LoaderCircle, Monitor, Paperclip, Pencil, Square, TerminalSquare, Wrench, X } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchApprovalDecision, WorkbenchCommandReceipt, WorkbenchPermissionMode, WorkbenchSeatSession, WorkbenchSendMessageRequest, WorkbenchTranscriptItem } from '../../../../Source/Workbench/Contracts/workbench.v1'
import type { ComposerDraft, Workbench } from '../store/workbenchStore'
import { formationMemberForSeat } from '../store/workbenchStore'
import type { Transcript } from '../store/transcript'
import { ApiError, errorText } from '../lib/api'
import { allowedThinking, baseModelSelection, defaultThinkingForModel } from '../lib/modelThinking'
import { imageMimeTypes } from '../lib/attachment'
import { DraftImages, MessageImages } from './ChatImages'
import { ChatOutputContext, OutputMedia } from './ChatOutput'
import { Markdown } from './Markdown'
import { AgentMark, ErrorLine, IconButton } from './ui'
import { TypewriterMarkdown } from './TypewriterMarkdown'
import { UserInputCard } from './UserInputCard'
import { PlanCard } from './PlanCard'
import { permissionLabels, PermissionPicker } from './PermissionPicker'
import { copyText } from '../lib/clipboard'
import { deliveryIsLocked, editableStoppedMessage, emptyOutgoing, pendingFollowUpQuestion, pendingReceipt } from '../store/outgoing'

const itemLabels = { streaming: '生成中', running: '运行中', pending: '待处理', completed: '已完成', failed: '失败', cancelled: '已停止' }
const receiptLabels = { queued: '已排队', accepted: '已受理', active: '运行中', completed: '已完成', failed: '失败', cancelled: '已停止', deliveryUnknown: '送达状态待确认' }
const clock = new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit' })
const questionMarker = /^<miedeck-questions token=[a-f0-9]{32}>/m

function formattedTime(value: string) {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : clock.format(date)
}

function Approval({ item, workbench, target, online }: {
  item: WorkbenchTranscriptItem; workbench: Workbench; target?: WorkbenchAgentTarget; online: boolean
}) {
  const [waiting, setWaiting] = useState(false)
  const [error, setError] = useState('')
  const approval = item.approval
  if (!approval) return null
  const desktopHint = [approval.title, approval.description, item.text].find((value) => value?.includes('前往桌面处理'))
  const desktopOnly = target?.capabilities.supportsApprovals === false || !!desktopHint
  const pending = !approval.resolved && item.status === 'pending'

  async function decide(decision: WorkbenchApprovalDecision) {
    if (!approval || desktopOnly || waiting || !online) return
    setWaiting(true)
    setError('')
    try {
      await workbench.api.decide(item.seatId, approval.approvalId, decision)
    } catch (failure) {
      setError(errorText(failure))
      setWaiting(false)
    }
  }

  return <article className={`approval-card ${desktopOnly ? 'approval-readonly' : ''} ${pending && !desktopOnly ? 'approval-pending' : ''}`}>
    <div className="approval-title">{desktopOnly ? <Monitor size={17} /> : <CircleAlert size={17} />}<strong>{approval.title || '请求审批'}</strong><span>{approval.resolved ?
      approval.decision === 'approve' ? '已批准' : approval.decision === 'reject' ? '已拒绝' : '已处理' : desktopOnly && pending ? '桌面审批' : itemLabels[item.status]}</span></div>
    {approval.description && <p>{approval.description}</p>}
    {approval.commandText && <pre>{approval.commandText}</pre>}
    {approval.pathText && <p className="mono">{approval.pathText}</p>}
    <ErrorLine>{error}</ErrorLine>
    {pending && desktopOnly && desktopHint !== approval.title && desktopHint !== approval.description &&
      <p className="approval-guidance">{desktopHint || (target ? `前往 ${target.displayName} 桌面端处理此审批` : '前往桌面处理此审批')}</p>}
    {pending && !desktopOnly && <div className="approval-actions">
      <button className="secondary-button" disabled={waiting || !online} onClick={() => void decide('reject')}>拒绝</button>
      <button className="primary-button" disabled={waiting || !online} onClick={() => void decide('approve')}>{waiting ? '正在提交…' : '批准'}</button>
    </div>}
  </article>
}

function MessageCopy({ text, label }: { text: string; label: string }) {
  const [feedback, setFeedback] = useState('')
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const copied = `已复制${label}`
  useEffect(() => () => clearTimeout(timer.current), [])
  async function copy() {
    try { await copyText(text); setFeedback(copied) }
    catch (error) { setFeedback(`复制失败 · ${errorText(error)}`) }
    clearTimeout(timer.current)
    timer.current = setTimeout(() => setFeedback(''), 1_500)
  }
  return <div className="answer-copy">
    <IconButton label={feedback === copied ? feedback : `复制${label}`} onClick={() => void copy()}>
      {feedback === copied ? <Check size={14} /> : <Copy size={14} />}
    </IconButton>
    {feedback && <span className={feedback === copied ? 'sr-only' : 'copy-error'} role="status">{feedback}</span>}
  </div>
}

function UserMessage({ item, actions, resend }: {
  item: WorkbenchTranscriptItem; actions: boolean; resend?: (text: string) => boolean
}) {
  const [draft, setDraft] = useState<string>()
  const [error, setError] = useState('')
  const editButton = useRef<HTMLButtonElement>(null)
  const restoreFocus = useRef(false)
  const images = item.attachments
  useLayoutEffect(() => {
    if (draft === undefined && restoreFocus.current) {
      restoreFocus.current = false
      editButton.current?.focus()
    }
  }, [draft])
  function close(focus = false) { restoreFocus.current = focus; setDraft(undefined); setError('') }
  return <article className="message-user">
    {draft === undefined ? <>
      <div className="user-bubble">
        {!!images?.length && <MessageImages images={images} />}
        {item.text && <p>{item.text}</p>}
      </div>
      {actions && <div className="user-message-actions">
        <time dateTime={item.updatedAt}>{formattedTime(item.updatedAt)}</time>
        {item.text && <MessageCopy text={item.text} label="消息" />}
        {resend && <IconButton ref={editButton} label="修改已停止的消息" onClick={() => setDraft(item.text)}><Pencil size={14} /></IconButton>}
      </div>}
    </> : <form className="user-inline-edit" onSubmit={(event) => {
      event.preventDefault()
      if (resend?.(draft)) close()
      else setError('会话状态已变化，请在轮次结束后重试')
    }}>
      {!!images?.length && <MessageImages images={images} />}
      <textarea autoFocus rows={3} value={draft} aria-label="修改已停止的消息" onChange={(event) => setDraft(event.target.value)}
        onKeyDown={(event) => {
          if (event.key !== 'Escape' || event.nativeEvent.isComposing) return
          event.preventDefault()
          event.stopPropagation()
          close(true)
        }} />
      <ErrorLine>{error}</ErrorLine>
      <div className="user-edit-actions">
        <button type="button" className="secondary-button" onClick={() => close(true)}>取消</button>
        <button type="submit" className="primary-button" aria-label="发送修改" title="作为新一轮发送"
          disabled={!resend || (!draft.trim() && !images?.length)}>发送</button>
      </div>
    </form>}
  </article>
}

export const TranscriptRow = memo(function TranscriptRow({ item, workbench, target, speaker, online = false, typewriter, reveal, copyReply, userActions, resend }: {
  item: WorkbenchTranscriptItem; workbench?: Workbench; target?: WorkbenchAgentTarget; speaker?: string; online?: boolean; typewriter?: boolean; reveal?: boolean;
  copyReply?: boolean; userActions?: boolean; resend?: (text: string) => boolean
}) {
  const status = itemLabels[item.status]
  switch (item.kind) {
    case 'userMessage':
      return <UserMessage item={item} actions={!!userActions} resend={resend} />
    case 'assistantMessage': {
      const markerStart = item.text.search(questionMarker)
      const text = markerStart < 0 ? item.text : item.text.slice(0, markerStart).trimEnd()
      return <article className={`message-assistant ${item.status === 'streaming' ? 'streaming' : ''}`}><header className="message-meta">
        <AgentMark target={target} /><strong>{target?.displayName ?? speaker ?? 'Agent'}</strong><time dateTime={item.updatedAt}>{formattedTime(item.updatedAt)}</time>
        {item.status === 'streaming' && <span className="activity-dot" aria-label={status} />}
      </header><TypewriterMarkdown text={text} streaming={item.status === 'streaming'} enabled={!!typewriter} reveal={!!reveal} />
        {copyReply && markerStart < 0 && <MessageCopy text={text} label="回复" />}
      </article>
    }
    case 'reasoning':
      return <details className={`event-card event-${item.status}`}><summary><Brain size={15} /><strong>思考过程</strong><span className="event-status">{status}</span><ChevronDown size={14} /></summary>
        <div className="event-content"><Markdown text={item.text} /></div>
      </details>
    case 'toolCall':
      return <details className={`event-card event-${item.status} ${item.tool?.isError || item.status === 'failed' ? 'event-error' : ''}`}>
        <summary><Wrench size={15} /><strong className="truncate">{item.tool?.name || item.text || '工具调用'}</strong><span className="event-status">{status}</span><ChevronDown size={14} /></summary>
        <div className="event-content">
          {item.tool?.inputJson && <><h3>入参</h3><pre>{item.tool.inputJson}</pre></>}
          {item.tool?.outputText && <><h3>{item.tool.isError ? '错误输出' : '输出'}</h3><pre>{item.tool.outputText}</pre></>}
          {item.text && item.text !== item.tool?.name && <p>{item.text}</p>}
        </div>
      </details>
    case 'approval':
      return workbench ? <Approval item={item} workbench={workbench} target={target} online={online} /> :
        <div className="system-notice"><CircleAlert size={14} /><span>{item.approval?.title || item.text || '工具审批'}</span></div>
    case 'userInput':
      return item.userInput && <UserInputCard item={item} input={item.userInput} workbench={workbench} online={online} />
    case 'systemNotice':
      return <div className={`system-notice ${item.status === 'failed' ? 'event-error' : ''}`}><CircleAlert size={14} /><span>{item.text}</span></div>
  }
})

function isFailedReceipt(receipt: WorkbenchCommandReceipt) {
  return receipt.state === 'failed' || receipt.state === 'deliveryUnknown'
}

function Receipt({ receipt, routeSeatId, workbench, online }: {
  receipt: WorkbenchCommandReceipt; routeSeatId: string; workbench: Workbench; online: boolean
}) {
  const [waiting, setWaiting] = useState(false)
  const [error, setError] = useState('')
  const errorState = isFailedReceipt(receipt)
  const needsResolve = receipt.state === 'deliveryUnknown'
  const foreignOrigin = receipt.seatId && receipt.seatId !== routeSeatId

  async function resolve(state: 'completed' | 'failed' | 'cancelled') {
    if (!needsResolve || waiting || !online) return
    setWaiting(true)
    setError('')
    try {
      const updated = await workbench.api.resolveReceipt(routeSeatId, receipt.clientRequestId, state, receipt.seatId || routeSeatId)
      workbench.reconcileReceipt(routeSeatId, updated)
    } catch (failure) {
      if (failure instanceof ApiError && failure.status === 404) await workbench.outgoing.refreshDelivery(routeSeatId, true)
      else setError(errorText(failure))
    } finally {
      setWaiting(false)
    }
  }

  async function refreshStatus() {
    setWaiting(true)
    setError('')
    try {
      await workbench.outgoing.refreshDelivery(routeSeatId)
    } finally {
      setWaiting(false)
    }
  }

  return <div className={`receipt ${errorState ? 'event-error' : ''} ${needsResolve ? 'receipt-resolve' : ''}`} role={errorState ? 'status' : undefined}>
    <div className="receipt-line">
      {errorState ? <CircleAlert size={13} /> : receipt.state === 'completed' ? <CircleCheck size={13} /> : <TerminalSquare size={13} />}
      <span className={errorState ? 'receipt-badge' : undefined}>命令{receiptLabels[receipt.state]}</span>
      {needsResolve && <code className="receipt-id">{receipt.clientRequestId}</code>}
      {needsResolve && foreignOrigin && <code className="receipt-id">来源席 {receipt.seatId}</code>}
      {receipt.errorMessage && <span>{receipt.errorMessage}</span>}
    </div>
    {needsResolve && <div className="receipt-actions">
      <button type="button" className="secondary-button receipt-action-button" disabled={waiting || !online}
        onClick={() => void resolve('completed')}>核对已完成</button>
      <button type="button" className="secondary-button receipt-action-button" disabled={waiting || !online}
        onClick={() => void resolve('failed')}>核对失败</button>
      <button type="button" className="secondary-button receipt-action-button" disabled={waiting || !online}
        onClick={() => void resolve('cancelled')}>核对已取消</button>
      <button type="button" className="secondary-button receipt-action-button" disabled={waiting || !online}
        onClick={() => void refreshStatus()}>刷新送达状态</button>
    </div>}
    {error && <ErrorLine>{error}</ErrorLine>}
  </div>
}

function placeReceipts({ items, receipts }: Pick<Transcript, 'items' | 'receipts'>, answeredTurns: Set<string>) {
  const lastItemByTurn = new Map<string, number>()
  const userItemById = new Map<string, number>()
  const userItemByRequestTurn = new Map<string, number>()
  items.forEach((item, index) => {
    if (item.turnId) lastItemByTurn.set(item.turnId, index)
    if (item.kind === 'userMessage') {
      userItemById.set(item.itemId, index)
      if (item.turnId?.startsWith('req:')) userItemByRequestTurn.set(item.turnId, index)
    }
  })

  const byItem = new Map<number, WorkbenchCommandReceipt[]>()
  const unboundFailures: WorkbenchCommandReceipt[] = []
  for (const receipt of receipts) {
    if (receipt.state === 'completed' && receipt.turnId && answeredTurns.has(receipt.turnId)) continue
    const failed = isFailedReceipt(receipt)
    const requestTurn = `req:${receipt.clientRequestId}`
    const turnItem = receipt.turnId ? lastItemByTurn.get(receipt.turnId) : undefined
    const requestItem = failed || receipt.state === 'cancelled' ? userItemById.get(`user:${receipt.clientRequestId}`) ?? userItemByRequestTurn.get(requestTurn) : undefined
    const index = receipt.turnId === requestTurn ? requestItem ?? turnItem : turnItem ?? requestItem
    if (index === undefined) {
      if (failed) unboundFailures.push(receipt)
      continue
    }
    const attached = byItem.get(index)
    if (attached) attached.push(receipt)
    else byItem.set(index, [receipt])
  }
  return { byItem, unboundFailures }
}

type TimelineEntry = { item: WorkbenchTranscriptItem; receipts: WorkbenchCommandReceipt[] }
const emptyReceipts: WorkbenchCommandReceipt[] = []

function groupTimeline(transcript: Pick<Transcript, 'items' | 'receipts'>) {
  const turns: TimelineEntry[][] = []
  let entries: TimelineEntry[] = []
  transcript.items.forEach((item) => {
    const previous = entries.at(-1)?.item
    if (!previous || !item.turnId || item.turnId !== previous.turnId) {
      entries = []
      turns.push(entries)
    }
    entries.push({ item, receipts: emptyReceipts })
  })
  const answeredTurns = new Set<string>()
  for (const turn of turns) {
    const answer = finalResponse(turn)
    if (answer?.item.status === 'completed' && answer.item.turnId) answeredTurns.add(answer.item.turnId)
  }
  const { byItem, unboundFailures } = placeReceipts(transcript, answeredTurns)
  let index = 0
  for (const turn of turns) for (const entry of turn) entry.receipts = byItem.get(index++) ?? emptyReceipts
  return { turns, unboundFailures }
}

const isProcess = (item: WorkbenchTranscriptItem) => item.kind === 'reasoning' || item.kind === 'toolCall' ||
  (item.kind === 'systemNotice' && !!item.turnId && item.status !== 'failed' && item.status !== 'cancelled')
const inProgress = (item: WorkbenchTranscriptItem) => item.status === 'running' || item.status === 'streaming' || item.status === 'pending'

function finalResponse(entries: TimelineEntry[]) {
  let candidate: TimelineEntry | undefined
  let foundTrailingContent = false
  for (let index = entries.length - 1; index >= 0; index--) {
    const entry = entries[index]
    const { item } = entry
    if (item.kind === 'userMessage') break
    if (item.kind === 'assistantMessage' && item.phase === 'final' && item.text.trim()) return entry
    if (foundTrailingContent) continue
    if (item.kind === 'assistantMessage' && item.text.trim()) {
      foundTrailingContent = true
      if (item.phase !== 'commentary') candidate = entry
    } else if (item.kind === 'reasoning' || item.kind === 'toolCall') foundTrailingContent = true
  }
  return candidate
}

function ProcessSteps({ entries, collapse, active, startedAt, workbench, target, online, typewriter, revealThrough }: {
  entries: TimelineEntry[]; collapse: boolean; active: boolean; startedAt: string; workbench: Workbench; target?: WorkbenchAgentTarget; online: boolean
  typewriter: boolean; revealThrough: number
}) {
  const [selection, setSelection] = useState<{ active: boolean; open: boolean }>()
  const [visited, setVisited] = useState(false)
  const id = useId()
  const open = selection?.active === active ? selection.open : !active && !collapse
  const latest = entries.reduce<WorkbenchTranscriptItem | undefined>((current, { item }) => inProgress(item) ? item : current, undefined)
    ?? entries.at(-1)?.item
  const started = Date.parse(startedAt)
  const finished = Date.parse(entries.at(-1)!.item.updatedAt)
  const duration = Math.round((finished - started) / 1_000)
  const label = active ? latest?.kind === 'toolCall' && latest.tool?.name ? `正在调用 · ${latest.tool.name}` : '正在思考'
    : `已思考并执行 ${entries.length} 步`
  return <section className={`process-steps ${active ? 'process-active' : ''}`} aria-label="过程步骤">
    <button type="button" className="process-toggle" aria-controls={id} aria-expanded={open} onClick={() => {
      setVisited(true)
      setSelection({ active, open: !open })
    }}>
      {active ? <LoaderCircle size={14} className="spin" /> : <ChevronDown size={14} className="process-chevron" />}
      <span className="truncate">{label}</span>
      {active ? <small>{entries.length} 步</small> : duration > 0 && <small>用时 {duration}s</small>}
    </button>
    <div className={`process-reveal ${open ? 'expanded' : ''}`} id={id} inert={!open} aria-hidden={!open}>
      <div className="process-clip">{(open || visited) && <div className="process-body">
        {entries.map(({ item }) => <TranscriptRow key={item.itemId} item={item} workbench={workbench} target={target} online={online}
          typewriter={typewriter} reveal={item.seq <= revealThrough} />)}
      </div>}</div>
    </div>
  </section>
}

type TurnProps = { entries: TimelineEntry[]; seatId: string; workbench: Workbench; target?: WorkbenchAgentTarget; online: boolean
  collapse: boolean; typewriter: boolean; active: boolean; revealThrough: number; historical: boolean; editableItemId?: string; detachProcess?: boolean }

function turnProcess(entries: TimelineEntry[]) {
  const answer = finalResponse(entries)
  const process = entries.filter((entry) => isProcess(entry.item) ||
    entry !== answer && entry.item.kind === 'assistantMessage' && !!entry.item.text.trim())
  return { answer, process }
}

const TimelineTurn = memo(function TimelineTurn({ entries, seatId, workbench, target, online, collapse, typewriter, active, revealThrough, historical, editableItemId, detachProcess }: TurnProps) {
  const { answer, process } = turnProcess(entries)
  const processEntries = new Set(process)
  const processAnchor = answer ?? process[0]
  const generated = target?.provider && target.provider !== 'codex' ? [] : process.filter(({ item }) =>
    item.kind === 'toolCall' && item.status === 'completed' && item.tool?.name === 'imageGeneration' && !item.tool.isError &&
    !answer?.item.text.includes(item.itemId))
  return <div className={`timeline-turn ${historical ? 'timeline-history' : ''}`}>
    {entries.flatMap((entry) => {
      const { item, receipts } = entry
      const showEntry = !processEntries.has(entry) && (item.kind !== 'assistantMessage' || entry === answer)
      const rows = []
      if (entry === processAnchor && process.length && !detachProcess) rows.push(<div className="timeline-entry" key="process">
          <ProcessSteps entries={process} collapse={collapse} active={active && !answer || process.some(({ item }) => inProgress(item))}
            startedAt={entries[0].item.updatedAt} workbench={workbench} target={target} online={online} typewriter={typewriter} revealThrough={revealThrough} />
        </div>)
      if (showEntry || receipts.length) rows.push(<div className="timeline-entry" key={`item:${item.itemId}`}>
          {showEntry && <TranscriptRow item={item} workbench={workbench} target={target} online={online} typewriter={typewriter} reveal={item.seq <= revealThrough}
            copyReply={entry === answer && item.status === 'completed' && (item.phase === 'final' || !active)}
            userActions resend={item.itemId === editableItemId ? (text) => workbench.outgoing.resendStoppedMessage(seatId, item.itemId, text) : undefined} />}
          {receipts.map((receipt) => <Receipt key={`${receipt.seatId}:${receipt.clientRequestId}`}
            receipt={receipt} routeSeatId={seatId} workbench={workbench} online={online} />)}
        </div>)
      if (entry === processAnchor && generated.length) rows.push(<div className="timeline-entry generated-outputs" key="generated">
        {generated.map(({ item }) => <OutputMedia key={item.itemId} kind="image" itemId={item.itemId} label="生成的图片" />)}
      </div>)
      return rows
    })}
  </div>
}, (left, right) =>
  left.workbench === right.workbench && left.seatId === right.seatId && left.target === right.target && left.online === right.online &&
  left.collapse === right.collapse && left.typewriter === right.typewriter && left.active === right.active && left.historical === right.historical &&
  left.editableItemId === right.editableItemId && left.detachProcess === right.detachProcess &&
  left.entries.length === right.entries.length && left.entries.every(({ item, receipts }, index) => {
    const next = right.entries[index]
    return item === next.item && receipts.length === next.receipts.length && receipts.every((receipt, i) => receipt === next.receipts[i]) &&
      (item.status !== 'streaming' || (item.seq <= left.revealThrough) === (item.seq <= right.revealThrough))
  }))

export const Chat = memo(function Chat({ workbench, seat, title, target, transcript, online, collapseSteps, typewriter, defaultPermissionMode }: {
  workbench: Workbench; seat: WorkbenchSeatSession; title: string; target?: WorkbenchAgentTarget; transcript: Transcript; online: boolean
  collapseSteps: boolean; typewriter: boolean; defaultPermissionMode: WorkbenchPermissionMode
}) {
  const scroller = useRef<HTMLDivElement>(null)
  const content = useRef<HTMLDivElement>(null)
  const follow = useRef(true)
  const returning = useRef(false)
  const initialWatermark = useRef(transcript.lastSeq)
  const previousOptimistic = useRef('')
  const [away, setAway] = useState(false)
  const outgoing = useStore(workbench.store, (state) => state.outgoing[seat.id] ?? emptyOutgoing)
  const { items, receipts } = transcript
  const observedRunning = useStore(workbench.store, (state) => seat.owner === 'formation' && !!formationMemberForSeat(state, seat)?.running)
  const requirement = useStore(workbench.store, (state) => {
    if (seat.owner !== 'workbench' || !seat.formationMemberId) return undefined
    const group = state.groups.find((entry) => entry.id === seat.groupId)
    return state.formations?.runs.find((run) => run.runId === group?.formationRunId)?.requirement
  })
  const startupFailed = receipts.some((receipt) => receipt.clientRequestId.startsWith('formation-start:') &&
    (receipt.state === 'failed' || receipt.state === 'cancelled'))
  const showRequirement = !!requirement && transcript.ready && (startupFailed ||
    !items.some((item) => item.kind === 'userMessage' && item.text === requirement))
  const { optimistic } = outgoing
  const editableItemId = online ? editableStoppedMessage(seat, transcript, outgoing)?.item.itemId : undefined
  const { turns, unboundFailures } = useMemo(() => groupTimeline({
    items: optimistic.length ? [...items, ...optimistic.filter((item) => !items.some((entry) => entry.itemId === item.itemId))] : items,
    receipts,
  }), [items, receipts, optimistic])
  const revealThrough = Math.max(initialWatermark.current, transcript.snapshotWatermark ?? 0)
  const latest = turns.at(-1)?.[0].item
  const latestReceipt = transcript.receipts.at(-1)
  const activeTurn = latestReceipt?.state === 'active' ? latestReceipt.turnId || latest?.turnId : seat.running && latest?.turnId
  const plan = transcript.plan
  const lastTurn = turns.at(-1)
  const lastProcess = lastTurn && turnProcess(lastTurn)
  // 有计划且本轮仍在执行工具时 过程步骤移到计划卡片下方 轮次出现最终回复后归位
  const detachProcess = !!plan?.steps.length && !!activeTurn && lastTurn?.[0].item.turnId === activeTurn && !lastProcess?.answer && !!lastProcess?.process.length
  const hasContent = turns.length > 0 || unboundFailures.length > 0 || !!plan?.steps.length
  const outputContext = useMemo(() => ({ seatId: seat.id, api: workbench.api }), [seat.id, workbench.api])

  useLayoutEffect(() => {
    const list = scroller.current
    const current = optimistic.at(-1)?.itemId ?? ''
    if (list && current && current !== previousOptimistic.current) {
      returning.current = false
      follow.current = true
      setAway(false)
    }
    previousOptimistic.current = current
    if (list && follow.current && !returning.current) list.scrollTop = list.scrollHeight
  }, [turns, unboundFailures, collapseSteps, optimistic, plan])

  useLayoutEffect(() => {
    const element = content.current
    if (!element || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(() => {
      const list = scroller.current
      if (list && follow.current && !returning.current) list.scrollTop = list.scrollHeight
    })
    observer.observe(element)
    return () => observer.disconnect()
  }, [hasContent])

  useLayoutEffect(() => {
    const list = scroller.current
    if (!list) return
    function finishReturning() {
      if (!list || !returning.current) return
      returning.current = false
      if (follow.current) list.scrollTop = list.scrollHeight
    }
    list.addEventListener('scrollend', finishReturning)
    return () => list.removeEventListener('scrollend', finishReturning)
  }, [])

  function returnToBottom() {
    const list = scroller.current
    if (!list) return
    follow.current = true
    setAway(false)
    const smooth = typeof list.scrollTo === 'function' && !window.matchMedia?.('(prefers-reduced-motion: reduce)').matches
    if (smooth && list.scrollHeight - list.scrollTop - list.clientHeight > 1) {
      returning.current = true
      list.scrollTo({ top: list.scrollHeight, behavior: 'smooth' })
    } else list.scrollTop = list.scrollHeight
  }

  return <div className="chat-main">
    <div className="timeline" ref={scroller} onWheel={(event) => {
      if (event.deltaY < 0 && event.currentTarget.scrollHeight > event.currentTarget.clientHeight) {
        returning.current = false
        follow.current = false
        setAway(true)
      }
    }} onScroll={(event) => {
      const list = event.currentTarget
      const remaining = list.scrollHeight - list.scrollTop - list.clientHeight
      if (returning.current) {
        if (remaining <= 1) returning.current = false
        else return
      }
      follow.current = remaining <= (follow.current ? 48 : 2)
      setAway(!follow.current)
    }}>
      {showRequirement && <details className="formation-requirement" open={!hasContent}>
        <summary>编队需求</summary>
        <Markdown text={requirement} />
        <button type="button" className="secondary-button" onClick={() => workbench.editDraft(seat.id, (draft) => ({ ...draft, prompt: requirement }))}>填入输入框</button>
      </details>}
      {!hasContent && !showRequirement ? <div className="chat-empty">
        <div className="empty-icon"><Inbox size={26} strokeWidth={1.5} /></div>
        <h2>{!transcript.ready && online ? '正在同步会话' : title}</h2>
        <p>{observedRunning ? '席位正在原生 Agent 中执行，正在同步会话…' :
          !transcript.ready ? online ? '正在读取消息历史…' : '连接网关后载入消息历史' : '发送第一条消息以开始工作'}</p>
      </div> : <ChatOutputContext.Provider value={outputContext}><div className="timeline-content" ref={content}>
        {turns.map((entries, index) => <TimelineTurn key={entries[0].item.itemId} entries={entries} seatId={seat.id}
          workbench={workbench} target={target} online={online} collapse={collapseSteps} typewriter={typewriter}
          active={!!activeTurn && entries[0].item.turnId === activeTurn} revealThrough={revealThrough}
          editableItemId={entries.some(({ item }) => item.itemId === editableItemId) ? editableItemId : undefined}
          historical={index < turns.length - 1 && !entries.some(({ item }) => inProgress(item))} detachProcess={detachProcess && index === turns.length - 1} />)}
        {unboundFailures.map((receipt) => <Receipt key={`${receipt.seatId}:${receipt.clientRequestId}`} receipt={receipt} routeSeatId={seat.id} workbench={workbench} online={online} />)}
        {!!plan?.steps.length && <PlanCard key={plan.turnId} steps={plan.steps} title="计划" live={!!activeTurn} />}
        {detachProcess && lastTurn && lastProcess && <div className="plan-activity">
          <ProcessSteps key={`activity:${activeTurn}`} entries={lastProcess.process} collapse={collapseSteps} active startedAt={lastTurn[0].item.updatedAt}
            workbench={workbench} target={target} online={online} typewriter={typewriter} revealThrough={revealThrough} />
        </div>}
      </div></ChatOutputContext.Provider>}
    </div>
    {away && hasContent && <div className="timeline-return"><button type="button" onClick={returnToBottom}>回到底部<ArrowDown size={14} /></button></div>}
    <Composer workbench={workbench} seat={seat} target={target} transcript={transcript} online={online} defaultPermissionMode={defaultPermissionMode} />
  </div>
})

const emptyDraft: ComposerDraft = { prompt: '' }

const Composer = memo(function Composer({ workbench, seat, target, transcript, online, defaultPermissionMode }: {
  workbench: Workbench; seat: WorkbenchSeatSession; target?: WorkbenchAgentTarget; transcript: Transcript; online: boolean; defaultPermissionMode: WorkbenchPermissionMode
}) {
  const draft = useStore(workbench.store, (state) => state.drafts[seat.id] ?? emptyDraft)
  const outgoing = useStore(workbench.store, (state) => state.outgoing[seat.id] ?? emptyOutgoing)
  const legacyPermission = useStore(workbench.store, (state) => state.legacyPermissions[seat.id])
  const followUpMode = useStore(workbench.store, (state) => state.preferences.followUpMode)
  const formationMember = useStore(workbench.store, (state) => formationMemberForSeat(state, seat))
  const cancelling = !!draft.busy
  const input = useRef<HTMLTextAreaElement>(null)
  const filePicker = useRef<HTMLInputElement>(null)
  const [dragging, setDragging] = useState(false)
  const receipt = transcript.receipts.at(-1)
  const current = pendingReceipt(transcript.receipts)
  const active = seat.running || !!current
  const observing = seat.owner === 'formation' && !!formationMember?.running && !seat.running
  const readOnly = seat.archived || seat.nativeFormationSeat || formationMember?.dispatchMode === 'native' || observing ||
    seat.owner === 'relay' || (seat.owner === 'formation' && !seat.formationMemberId)
  const permissionMode = draft.permissionMode ?? seat.permissionMode ?? legacyPermission ?? defaultPermissionMode
  const savedModel = baseModelSelection(target, seat.model || '')
  const model = draft.model ?? savedModel.model
  const thinkingList = allowedThinking(target, model)
  const selectedThinking = draft.thinking ?? (thinkingList.includes(seat.thinking) ? seat.thinking : savedModel.thinking)
  const thinking = thinkingList.includes(selectedThinking) ? selectedThinking : ''
  const defaultThinking = defaultThinkingForModel(target, model)
  const savedThinking = draft.thinking === undefined && (seat.model || '') === model ? seat.thinking : ''
  const managedThinking = savedThinking || (target?.provider === 'cursor' ? undefined : defaultThinking)
  const managedModel = seat.model || (seat.externalSessionId && target?.defaultModel ? `默认 · ${target.defaultModel}` : target?.defaultModel)
  const images = draft.images ?? []
  const supportsImages = target?.capabilities.supportsImages === true
  const canAddImages = supportsImages && !readOnly && online
  const imagesPending = images.some((image) => !image.attachment)
  const deliveryLocked = !!outgoing.delivery || deliveryIsLocked(transcript)
  const questionPending = pendingFollowUpQuestion(transcript)
  const canSend = !readOnly && online && !deliveryLocked && !questionPending && !imagesPending && (!images.length || supportsImages) && (!!draft.prompt.trim() || !!images.length)
  const waitingJobs = outgoing.queue.filter((job) =>
    job.key !== outgoing.sending && job.key !== outgoing.awaiting?.jobKey && job.key !== outgoing.steerAwaiting?.jobKey)
  const failedJob = waitingJobs.find((job) => job.failure)
  const failure = failedJob?.failure
  const delivery = outgoing.delivery
  const hasUnknownReceipts = transcript.receipts.some((receipt) => receipt.state === 'deliveryUnknown')
  const showDeliveryNotice = !!delivery || (transcript.deliveryUnknownPending && !hasUnknownReceipts)

  useLayoutEffect(() => {
    if (!seat.permissionMode) workbench.pinLegacyPermission(seat.id)
  }, [workbench, seat.id, seat.permissionMode])

  function edit(patch: Partial<ComposerDraft>) {
    workbench.editDraft(seat.id, (draft) => ({ ...draft, ...patch }))
  }

  function changeModel(next: string) {
    edit({ model: next, thinking: allowedThinking(target, next).includes(thinking) ? thinking : '' })
  }

  useLayoutEffect(() => {
    const field = input.current
    if (field) {
      field.style.height = 'auto'
      field.style.height = `${Math.min(field.scrollHeight, 190)}px`
    }
  }, [draft.prompt])

  function submit() {
    if (!canSend) return
    const attachmentIds = images.flatMap((image) => image.attachment ? [image.attachment.attachmentId] : [])
    const data = { prompt: draft.prompt.trim() || undefined, model: target?.capabilities.supportsModelSelection ? model : undefined,
      thinking: target && (target.capabilities.supportsThinking || seat.thinking) ? thinking : undefined,
      ...(target?.capabilities.supportsPermissionMode ? { permissionMode } : {}),
      attachmentIds: attachmentIds.length ? attachmentIds : undefined }
    const previous = draft.request
    const request: WorkbenchSendMessageRequest = previous && previous.prompt === data.prompt && previous.model === data.model && previous.thinking === data.thinking &&
      previous.permissionMode === data.permissionMode &&
      JSON.stringify(previous.attachmentIds ?? []) === JSON.stringify(attachmentIds)
      ? previous : { ...data, clientRequestId: crypto.randomUUID() }
    workbench.outgoing.submit(seat.id, request, target?.capabilities.supportsSteer === true)
  }

  async function cancel() {
    if (workbench.store.getState().drafts[seat.id]?.busy || !online) return
    edit({ busy: true, error: '' })
    try {
      await workbench.api.cancel(seat.id)
    } catch (failure) {
      edit({ error: errorText(failure) })
    } finally {
      edit({ busy: false })
    }
  }

  return <div className="composer-region">
    {outgoing.sending && <p className="composer-sending" role="status"><LoaderCircle className="spin" size={13} />正在发送…</p>}
    {receipt && !isFailedReceipt(receipt) &&
      !transcript.items.some((item) => item.turnId && item.turnId === receipt.turnId) && <Receipt receipt={receipt} routeSeatId={seat.id} workbench={workbench} online={online} />}
    {active && target?.capabilities.supportsSteer && followUpMode === 'steer' && !readOnly &&
      <p className="queue-info">本轮权限 · {seat.permissionMode ? permissionLabels[seat.permissionMode] : '等待席位确认'}
        {permissionMode !== seat.permissionMode && ' · 所选权限将在下一轮生效'}</p>}
    {outgoing.info && <p className="queue-info" role="status">{outgoing.info}</p>}
    {showDeliveryNotice && <div className="receipt event-error" role="alert">
      <span>{delivery?.message ?? '服务端仍有待核对的送达记录，发送已暂停'}{delivery?.error && ` · ${delivery.error}`}</span>
      {!hasUnknownReceipts && <button type="button" className="secondary-button receipt-action-button" disabled={!online || delivery?.checking}
        onClick={() => void workbench.outgoing.refreshDelivery(seat.id)}>{delivery?.checking ? '正在刷新…' : '刷新送达状态'}</button>}
    </div>}
    {!!waitingJobs.length && <section className="message-queue" aria-label="待发送队列">
      <header><strong>待发送队列 ({waitingJobs.length})</strong>
        {failedJob && failure && <div className="settings-actions">
          {failure.nextTurn && <button type="button" className="text-button" onClick={() => workbench.outgoing.discard(seat.id, failedJob.key)}>取消</button>}
          <button type="button" className="text-button" disabled={!online || failure.blocked || deliveryLocked}
            onClick={() => workbench.outgoing.retry(seat.id, failedJob.key)}>{failure.nextTurn ? '作为新轮发送' : '重发'}</button>
        </div>}
      </header>
      {failure && <p className="queue-failure" role="alert">{failure.message}</p>}
      <ol>{waitingJobs.map((job, index) => <li key={job.key}>
        <span className="truncate" title={job.prompt}>{job.prompt || `${job.images.length} 张图片`}</span>
        <IconButton label={`移除排队消息 ${index + 1}`} disabled={delivery?.jobKeys.includes(job.key)}
          onClick={() => workbench.outgoing.discard(seat.id, job.key)}><X size={13} /></IconButton>
      </li>)}</ol>
    </section>}
    <ErrorLine>{draft.error}</ErrorLine>
    <form className={`composer ${dragging ? 'composer-dragging' : ''} ${active ? 'composer-active' : ''}`} onSubmit={(event) => { event.preventDefault(); submit() }}
      onDragOver={(event) => {
        if (!Array.from(event.dataTransfer.types ?? []).includes('Files')) return
        event.preventDefault()
        if (canAddImages) setDragging(true)
      }} onDragLeave={(event) => {
        if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) setDragging(false)
      }} onDrop={(event) => {
        setDragging(false)
        const files = Array.from(event.dataTransfer.files ?? [])
        if (!files.length) return
        event.preventDefault()
        if (canAddImages) void workbench.addImages(seat.id, files)
      }}>
      {!!images.length && <DraftImages images={images} disabled={readOnly} remove={(id) => workbench.editDraft(seat.id, (draft) => ({
        ...draft, imageError: '', images: draft.images?.filter((image) => image.id !== id),
      }))} />}
      <ErrorLine>{draft.imageError}</ErrorLine>
      <textarea ref={input} rows={1} value={draft.prompt} readOnly={readOnly} aria-label="消息内容"
        placeholder={observing ? '此席位正在原生 Agent 中执行' : readOnly ? '此席位由编队或联调控制' :
          !online ? '等待网关连接…' : questionPending ? '请先回答或跳过 Agent 的提问' : '给 Agent 发消息…'} onChange={(event) => edit({ prompt: event.target.value })}
        onPaste={(event) => {
          if (!canAddImages) return
          const files = Array.from(event.clipboardData.files ?? [])
          const pasted = files.length ? files : Array.from(event.clipboardData.items ?? []).flatMap((item) => item.getAsFile() ?? [])
          if (!pasted.length) return
          event.preventDefault()
          void workbench.addImages(seat.id, pasted)
        }}
        onKeyDown={(event) => {
          if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing && event.keyCode !== 229) {
            event.preventDefault()
            submit()
          }
        }} />
      <div className="composer-controls">
        <div className="composer-options">
          {target && <AgentMark target={target} />}
          <input ref={filePicker} hidden type="file" accept={imageMimeTypes.join(',')} multiple onChange={(event) => {
            const files = Array.from(event.currentTarget.files ?? [])
            event.currentTarget.value = ''
            if (canAddImages && files.length) void workbench.addImages(seat.id, files)
          }} />
          <span title={supportsImages ? undefined : '此 Agent 暂不支持图片'}><IconButton label="添加图片" disabled={!canAddImages} onClick={() => filePicker.current?.click()}><Paperclip size={15} /></IconButton></span>
          {target?.capabilities.supportsModelSelection && <select aria-label="模型" value={model} disabled={readOnly} onChange={(event) => changeModel(event.target.value)}>
            <option value="">{target.defaultModel ? `默认模型 · ${target.defaultModel}` : '默认模型'}</option>
            {[...new Set([model, ...target.modelList].filter(Boolean))].map((value) => <option key={value}>{value}</option>)}
          </select>}
          {!target?.capabilities.supportsModelSelection && managedModel &&
            <span className="composer-meta-pill" title="模型由原生端控制">{managedModel}</span>}
          {!!thinkingList.length && <select aria-label="思考档位" value={thinking} disabled={readOnly} onChange={(event) => edit({ thinking: event.target.value })}>
            <option value="">{defaultThinking && thinkingList.includes(defaultThinking) ? `默认思考档位 · ${defaultThinking}` : '默认思考档位'}</option>
            {thinkingList.map((value) => <option key={value}>{value}</option>)}
          </select>}
          {!target?.capabilities.supportsThinking && managedThinking &&
            <span className="composer-meta-pill" title="思考档位由原生端控制">{managedThinking}</span>}
          {target && <PermissionPicker value={permissionMode} change={(permissionMode) => edit({ permissionMode })}
            supported={target.capabilities.supportsPermissionMode} disabled={readOnly} descriptions={target.capabilities.permissionModeDescriptions} />}
        </div>
        <div className="composer-buttons">
          {active && <IconButton className="send-button stop-button" label="停止" disabled={cancelling || !online || readOnly || !target?.capabilities.supportsCancel}
            onClick={() => void cancel()}><Square size={14} fill="currentColor" /></IconButton>}
          <button type="submit" className="icon-button send-button" aria-label="发送" title="发送" disabled={!canSend}><ArrowUp size={18} /></button>
        </div>
      </div>
    </form>
    <div className="composer-hint"><kbd>Enter</kbd> 发送 <span>·</span> <kbd>Shift + Enter</kbd> 换行</div>
  </div>
})
