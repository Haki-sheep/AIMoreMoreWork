import type {
  WorkbenchApprovalDetail, WorkbenchCommandReceipt, WorkbenchEventEnvelope, WorkbenchHistoryResponse,
  WorkbenchItemKind, WorkbenchItemStatus, WorkbenchPlan, WorkbenchSeatSession, WorkbenchToolDetail, WorkbenchTranscriptItem,
} from '../../../../Source/Workbench/Contracts/workbench.v1'

export interface Transcript {
  ready: boolean
  lastSeq: number
  snapshotWatermark?: number
  snapshotVersion?: number
  deliveryUnknownPending?: boolean
  plan?: WorkbenchPlan
  contextUsage?: WorkbenchHistoryResponse['contextUsage']
  items: WorkbenchTranscriptItem[]
  receipts: WorkbenchCommandReceipt[]
  pending: Record<number, WorkbenchEventEnvelope>
  seatUpdate?: WorkbenchSeatSession
  running?: boolean
  turnBoundarySeq?: number
  turnEndedSeq?: number
}

export const emptyTranscript: Transcript = { ready: false, lastSeq: 0, items: [], receipts: [], pending: {} }
const toolOutputLimit = 256 * 1024

function limitToolOutput(item: WorkbenchTranscriptItem) {
  if (!item.tool || item.tool.outputText.length <= toolOutputLimit) return item
  return { ...item, tool: { ...item.tool, outputText: item.tool.outputText.slice(-toolOutputLimit) } }
}

function appendToolOutput(output: string, delta: string) {
  if (delta.length >= toolOutputLimit) return delta.slice(-toolOutputLimit)
  return output.slice(-(toolOutputLimit - delta.length)) + delta
}

function upsertItem(items: Transcript['items'], item: WorkbenchTranscriptItem) {
  const index = items.findIndex((current) => current.itemId === item.itemId)
  if (index < 0) return [...items, item]
  return items.map((current, i) => i === index ? item : current)
}

export function upsertReceipt(receipts: Transcript['receipts'], receipt: WorkbenchCommandReceipt) {
  const current = receipts.find((entry) => entry.seatId === receipt.seatId && entry.clientRequestId === receipt.clientRequestId)
  if (!current) return [...receipts, receipt]
  if (current.seq > receipt.seq || (current.seq === receipt.seq && current.updatedAt > receipt.updatedAt)) return receipts
  return receipts.map((entry) => entry === current ? receipt : entry)
}

function applyEvent(transcript: Transcript, event: WorkbenchEventEnvelope): Transcript {
  const next = { ...transcript, lastSeq: event.seq }
  const { eventType, payload } = event
  const itemPayload = payload.item as WorkbenchTranscriptItem | undefined
  const itemId = event.itemId || itemPayload?.itemId

  const current = next.items.find((item) => item.itemId === itemId)
  function replaceItem(kind: WorkbenchItemKind, status: WorkbenchItemStatus, patch: Partial<WorkbenchTranscriptItem>) {
    next.items = upsertItem(next.items, limitToolOutput({
      kind, status, text: '', ...current, ...patch, itemId: itemId || patch.itemId || '', seatId: event.seatId,
      turnId: event.turnId || patch.turnId || current?.turnId || '', seq: event.seq, updatedAt: event.timestamp,
    }))
  }

  switch (eventType) {
    case 'context.updated':
      next.contextUsage = payload as WorkbenchHistoryResponse['contextUsage']
      break
    case 'plan.updated': {
      const plan = payload as unknown as WorkbenchPlan
      next.plan = plan.steps.length ? plan : undefined
      break
    }
    case 'text.delta':
    case 'reasoning.delta': {
      const delta = payload.delta ?? payload.text
      if (itemId && typeof delta === 'string') {
        const kind = eventType === 'text.delta' ? 'assistantMessage' : 'reasoning'
        replaceItem(kind, 'streaming', { status: 'streaming', text: (current?.text ?? '') + delta })
      }
      break
    }
    case 'item.upsert': {
      const item = itemPayload ?? payload as unknown as WorkbenchTranscriptItem
      if (itemId && item.kind) replaceItem(item.kind, item.status, item)
      break
    }
    case 'tool.update': {
      const nestedTool = payload.tool ?? itemPayload?.tool
      const update = (nestedTool ?? payload) as Partial<WorkbenchToolDetail>
      const previous = current?.tool
      const delta = typeof payload.outputDelta === 'string' ? payload.outputDelta : undefined
      const { outputText } = update
      const replacesOutput = typeof outputText === 'string' && (nestedTool != null || delta === undefined)
      if (itemId) replaceItem('toolCall', 'running', {
        ...itemPayload,
        text: itemPayload?.text ?? (typeof payload.text === 'string' ? payload.text : current?.text ?? ''),
        status: itemPayload?.status ?? (payload.status as WorkbenchItemStatus | undefined) ?? (update.isError ? 'failed' : current?.status ?? 'running'),
        tool: {
          callId: update.callId ?? previous?.callId ?? itemId,
          name: update.name ?? previous?.name ?? '',
          inputJson: update.inputJson ?? previous?.inputJson ?? '',
          isError: update.isError ?? previous?.isError ?? false,
          outputText: replacesOutput ? outputText : appendToolOutput(previous?.outputText ?? '', delta ?? ''),
        },
      })
      break
    }
    case 'approval.requested':
    case 'approval.resolved': {
      const detail = (payload.approval ?? itemPayload?.approval ?? payload) as Partial<WorkbenchApprovalDetail>
      const approvalId = detail.approvalId ?? current?.approval?.approvalId
      const resolved = eventType === 'approval.resolved'
      const approvalItem = current ?? next.items.find((item) => item.kind === 'approval' && item.approval?.approvalId === approvalId)
      if (itemId && approvalId) {
        const merged: WorkbenchTranscriptItem = {
          itemId: approvalItem?.itemId ?? itemId, seatId: event.seatId, turnId: event.turnId,
          kind: 'approval', text: detail.description ?? '', ...approvalItem, ...itemPayload,
          status: resolved ? 'completed' : 'pending', updatedAt: event.timestamp, seq: event.seq,
          approval: {
            title: '', description: '', kind: '', commandText: '', pathText: '',
            ...approvalItem?.approval, ...detail, approvalId, resolved,
          },
        }
        next.items = upsertItem(next.items, merged)
      }
      break
    }
    case 'receipt.updated': {
      const receipt = (payload.receipt ?? payload) as WorkbenchCommandReceipt
      if (receipt.clientRequestId) next.receipts = upsertReceipt(next.receipts, { ...receipt, seq: event.seq })
      break
    }
    case 'seat.updated':
      next.seatUpdate = (payload.seat ?? payload) as WorkbenchSeatSession
      next.running = next.seatUpdate.running
      break
    case 'turn.started':
      next.running = true
      next.turnBoundarySeq = event.seq
      break
    case 'turn.completed':
    case 'turn.failed':
    case 'turn.cancelled': {
      next.running = false
      next.turnBoundarySeq = event.seq
      next.turnEndedSeq = event.seq
      const status = eventType === 'turn.failed' ? 'failed' : eventType === 'turn.cancelled' ? 'cancelled' : 'completed'
      next.items = next.items.map((item) => item.turnId === event.turnId && !item.userInput?.followUp &&
        (item.status === 'streaming' || item.status === 'running' || item.status === 'pending')
        ? { ...item, status: item.kind === 'userInput' && status === 'completed' ? 'cancelled' : status } : item)
      const receipt = (payload.receipt ?? payload) as Partial<WorkbenchCommandReceipt>
      if (receipt.clientRequestId) next.receipts = upsertReceipt(next.receipts, {
        clientRequestId: receipt.clientRequestId, seatId: event.seatId, turnId: receipt.turnId ?? event.turnId,
        state: receipt.state ?? status, errorMessage: receipt.errorMessage ?? '', seq: event.seq, updatedAt: event.timestamp,
      })
      break
    }
    case 'error':
      replaceItem('systemNotice', 'failed', {
        itemId: itemId || `error-${event.seq}`,
        text: String(payload.message ?? payload.errorMessage ?? '执行失败'),
      })
      break
  }
  return next
}

function drain(transcript: Transcript) {
  let next = transcript
  while (next.pending[next.lastSeq + 1]) {
    const event = next.pending[next.lastSeq + 1]
    delete next.pending[event.seq]
    next = applyEvent(next, event)
  }
  return next
}

export function mergeSnapshot(transcript: Transcript, snapshot: WorkbenchHistoryResponse): Transcript {
  if (snapshot.watermarkSeq < transcript.lastSeq) return transcript
  const pending = Object.fromEntries(Object.entries(transcript.pending)
    .filter(([seq]) => Number(seq) > snapshot.watermarkSeq))
  const receipts = transcript.receipts.filter((receipt) => receipt.seq > snapshot.watermarkSeq &&
    (receipt.seatId === snapshot.seat.id || receipt.state !== 'deliveryUnknown'))
    .reduce(upsertReceipt, snapshot.receipts)
  return drain({
    ready: true, lastSeq: snapshot.watermarkSeq, snapshotWatermark: snapshot.watermarkSeq, snapshotVersion: (transcript.snapshotVersion ?? 0) + 1,
    deliveryUnknownPending: snapshot.deliveryUnknownPending, plan: snapshot.plan, contextUsage: snapshot.contextUsage,
    items: snapshot.items.map(limitToolOutput), receipts,
    pending, seatUpdate: snapshot.seat, running: snapshot.seat.running,
    turnBoundarySeq: transcript.turnBoundarySeq, turnEndedSeq: transcript.turnEndedSeq,
  })
}

export function mergeEvent(transcript: Transcript, event: WorkbenchEventEnvelope): Transcript {
  if (event.eventType === 'snapshot') return mergeSnapshot(transcript, event.payload as unknown as WorkbenchHistoryResponse)
  if (event.seq <= transcript.lastSeq || transcript.pending[event.seq]) return transcript
  return drain({ ...transcript, ready: true, pending: { ...transcript.pending, [event.seq]: event } })
}
