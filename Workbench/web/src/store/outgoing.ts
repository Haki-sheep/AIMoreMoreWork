import type { StoreApi } from 'zustand/vanilla'
import { ApiError, errorText } from '../lib/api'
import type { WorkbenchApi } from '../lib/api'
import type {
  WorkbenchCommandReceipt, WorkbenchHistoryResponse, WorkbenchSeatSession, WorkbenchSendMessageRequest,
  WorkbenchSendMessageResponse, WorkbenchTranscriptItem,
} from '../types/workbench'
import type { ComposerDraft, DraftImage, WorkbenchState } from './workbenchStore'
import type { Transcript } from './transcript'

type SteerIntent = {
  expectedTurnId?: string
  initialRequestId?: string
  endedSeq?: number
  snapshotVersion?: number
  waitForChange?: string
  recheckSameTurn?: boolean
}
type MessageJob = {
  key: string
  request: WorkbenchSendMessageRequest
  prompt: string
  images: DraftImage[]
  restoreDraft: boolean
  failure?: QueueFailure
} & ({ mode: 'send'; steer?: undefined } | { mode: 'steer'; steer: SteerIntent })
type DispatchableJob = Extract<MessageJob, { mode: 'send' }> |
  (Extract<MessageJob, { mode: 'steer' }> & { steer: { expectedTurnId: string } })
type QueueFailure = { message: string; retryWithNewId?: boolean; nextTurn?: boolean; blocked?: boolean }
type AwaitingReceipt = { jobKey: string; requestId: string }
type DeliveryCheck = { message: string; jobKeys: string[]; snapshotVersion: number; checking?: boolean; error?: string }

export interface OutgoingSeat {
  queue: MessageJob[]
  optimistic: WorkbenchTranscriptItem[]
  sending?: string
  awaiting?: AwaitingReceipt
  steerAwaiting?: AwaitingReceipt
  delivery?: DeliveryCheck
  info?: string
}

export const emptyOutgoing: OutgoingSeat = { queue: [], optimistic: [] }

export function pendingReceipt(receipts: WorkbenchCommandReceipt[]) {
  return receipts.find((receipt) => receipt.state === 'active' || receipt.state === 'accepted' || receipt.state === 'queued')
}

export function deliveryIsLocked(transcript?: Transcript) {
  return transcript?.deliveryUnknownPending === true || !!transcript?.receipts.some((receipt) => receipt.state === 'deliveryUnknown')
}

export function pendingFollowUpQuestion(transcript?: Transcript) {
  return transcript?.items.some((item) => item.status === 'pending' && item.userInput?.followUp) ?? false
}

export function editableStoppedMessage(seat: WorkbenchSeatSession, transcript: Transcript | undefined, outgoing: OutgoingSeat) {
  if (!transcript || seat.running || seat.archived || seat.nativeFormationSeat || seat.owner === 'relay' || outgoing.sending ||
    outgoing.awaiting || outgoing.steerAwaiting || outgoing.optimistic.length || outgoing.delivery ||
    deliveryIsLocked(transcript) || pendingReceipt(transcript.receipts)) return
  let index = transcript.items.length - 1
  while (index >= 0 && transcript.items[index].kind !== 'userMessage') index--
  const item = transcript.items[index]
  if (!item || item.seatId !== seat.id) return
  const receipt = transcript.receipts.find((entry) => entry.seatId === seat.id && entry.state === 'cancelled' &&
    (item.itemId === `user:${entry.clientRequestId}` || item.turnId === `req:${entry.clientRequestId}`))
  if (!receipt) return
  const head = outgoing.queue[0]
  if (head && (!head.failure || head.request.clientRequestId !== receipt.clientRequestId)) return
  return { item, head }
}

function terminalFailure(receipt: WorkbenchCommandReceipt) {
  return receipt.state === 'failed' || receipt.state === 'cancelled'
}

function optimisticItem(seatId: string, job: MessageJob): WorkbenchTranscriptItem {
  const attachments = job.images.flatMap((image) => image.attachment ? [image.attachment] : [])
  return {
    itemId: `user:${job.request.clientRequestId}`, seatId, turnId: '', kind: 'userMessage',
    status: 'completed', text: job.request.prompt ?? '', seq: 0, updatedAt: new Date().toISOString(),
    attachments: attachments.length ? attachments : undefined,
  }
}

function errorCode(error: unknown, code: string, status = 409) {
  return error instanceof ApiError && error.status === status && error.code === code
}

const turnVersion = (seat: WorkbenchSeatSession) => JSON.stringify([seat.running, seat.activeTurnId ?? null, seat.updatedAt])
const mismatchMessage = '目标轮次已变化，引导待确认'
const endedMessage = '原轮已结束，引导待确认'
const uncertainTurnMessage = '无法证实仍是原轮，引导待确认'

export function createOutgoing(store: StoreApi<WorkbenchState>, api: WorkbenchApi, accept: (result: WorkbenchSendMessageResponse) => void,
  receiveHistory: (result: WorkbenchHistoryResponse) => void) {
  let scheduled = false
  let backgroundTimer: ReturnType<typeof setTimeout> | undefined
  const checkingHistory = new Set<string>()

  function update(seatId: string, change: (outgoing: OutgoingSeat) => OutgoingSeat, draft?: (draft: ComposerDraft) => ComposerDraft) {
    store.setState((state) => {
      if (!state.seats.some((seat) => seat.id === seatId)) return state
      const previous = state.outgoing[seatId] ?? emptyOutgoing
      const next = change(previous)
      if (next === previous && !draft) return state
      return {
        outgoing: { ...state.outgoing, [seatId]: next },
        ...(draft && { drafts: { ...state.drafts, [seatId]: draft(state.drafts[seatId] ?? { prompt: '' }) } }),
      }
    })
  }

  function removeOptimistic(outgoing: OutgoingSeat, job: MessageJob) {
    return outgoing.optimistic.filter((item) => item.itemId !== `user:${job.request.clientRequestId}`)
  }

  function changeJob(outgoing: OutgoingSeat, job: MessageJob) {
    return outgoing.queue.map((entry) => entry.key === job.key ? job : entry)
  }

  function releaseRequest(outgoing: OutgoingSeat, job: MessageJob): OutgoingSeat {
    return {
      ...outgoing, sending: outgoing.sending === job.key ? undefined : outgoing.sending,
      awaiting: outgoing.awaiting?.jobKey === job.key ? undefined : outgoing.awaiting,
      steerAwaiting: outgoing.steerAwaiting?.jobKey === job.key ? undefined : outgoing.steerAwaiting,
    }
  }

  function fail(seatId: string, job: MessageJob, failure: QueueFailure, downgrade = false) {
    const draft = store.getState().drafts[seatId]
    const outgoing = store.getState().outgoing[seatId]
    if (!outgoing?.queue.some((entry) => entry.key === job.key)) return
    const restore = job.restoreDraft && outgoing.queue.length === 1 && !draft?.prompt && !draft?.images?.length && !failure.nextTurn && !failure.blocked
    update(seatId, (outgoing) => ({
      ...releaseRequest(outgoing, job), info: undefined,
      optimistic: removeOptimistic(outgoing, job), queue: restore ? [] : changeJob(outgoing, { ...job, failure }),
    }), (draft) => ({
      ...draft, ...(downgrade && { permissionMode: 'full' }),
      ...(restore && {
        prompt: job.prompt, images: job.images, error: failure.message,
        request: failure.retryWithNewId || downgrade ? undefined : job.request,
      }),
    }))
  }

  function finish(seatId: string, job: MessageJob) {
    update(seatId, (outgoing) => ({
      ...releaseRequest(outgoing, job), info: undefined,
      queue: outgoing.queue.filter((entry) => entry.key !== job.key),
    }))
  }

  function settleDelivery(seatId: string) {
    const state = store.getState()
    const outgoing = state.outgoing[seatId]
    const blocker = outgoing?.delivery
    const transcript = state.transcripts[seatId]
    if (!blocker || transcript?.deliveryUnknownPending !== false ||
      (transcript.snapshotVersion ?? 0) <= blocker.snapshotVersion || deliveryIsLocked(transcript)) return

    const jobs = outgoing.queue.filter((job) => blocker.jobKeys.includes(job.key))
    const settled = jobs.map((job) => ({
      job, receipt: transcript.receipts.find((receipt) => receipt.seatId === seatId && receipt.clientRequestId === job.request.clientRequestId),
    }))
    if (settled.some(({ receipt }) => !receipt || (receipt.state !== 'completed' && !terminalFailure(receipt)))) return
    update(seatId, (outgoing) => ({ ...outgoing, delivery: undefined }))
    for (const { job, receipt } of settled) {
      if (receipt?.state === 'completed') finish(seatId, job)
      else fail(seatId, { ...job, restoreDraft: false }, {
        message: '已核对未送达，请重发或移除此消息', retryWithNewId: true, nextTurn: job.mode === 'steer',
      })
    }
  }

  async function refreshDelivery(seatId: string, afterResolution = false) {
    const state = store.getState()
    const transcript = state.transcripts[seatId]
    const blocker = state.outgoing[seatId]?.delivery
    if (!blocker && !deliveryIsLocked(transcript)) return
    if (blocker?.checking && !afterResolution) return
    const check: DeliveryCheck = {
      message: blocker?.message ?? '服务端仍有待核对的送达记录，发送已暂停',
      jobKeys: blocker?.jobKeys ?? [],
      snapshotVersion: transcript?.snapshotVersion ?? 0,
      checking: true,
    }
    update(seatId, (outgoing) => ({ ...outgoing, delivery: check }))
    try {
      const history = await api.history(seatId)
      if (store.getState().outgoing[seatId]?.delivery !== check) return
      receiveHistory(history)
      settleDelivery(seatId)
      update(seatId, (outgoing) => outgoing.delivery === check ? { ...outgoing, delivery: { ...check, checking: false } } : outgoing)
    } catch (error) {
      update(seatId, (outgoing) => outgoing.delivery === check ? { ...outgoing, delivery: { ...check, checking: false, error: errorText(error) } } : outgoing)
    }
  }

  function blockDelivery(seatId: string, job: MessageJob, message: string, ownReceipt: boolean) {
    const previous = store.getState().outgoing[seatId]?.delivery
    const jobKeys = previous?.jobKeys ?? []
    update(seatId, (outgoing) => ({
      ...releaseRequest(outgoing, job), info: undefined, optimistic: removeOptimistic(outgoing, job),
      delivery: { message, jobKeys: ownReceipt && !jobKeys.includes(job.key) ? [...jobKeys, job.key] : jobKeys,
        snapshotVersion: store.getState().transcripts[seatId]?.snapshotVersion ?? 0 },
    }))
    void refreshDelivery(seatId)
  }

  async function syncTurn(seatId: string) {
    try {
      receiveHistory(await api.history(seatId))
      return true
    } catch (error) {
      update(seatId, (outgoing) => ({ ...outgoing, info: `等待同步轮次 · ${errorText(error)}` }))
      return false
    }
  }

  function waitForTurn(seatId: string, job: MessageJob, observed: WorkbenchSeatSession) {
    if (job.mode !== 'steer') return
    const latest = store.getState().seats.find((seat) => seat.id === seatId)
    const intent = { ...job.steer, waitForChange: turnVersion(observed) }
    const next: MessageJob = { ...job, steer: latest && turnVersion(latest) !== intent.waitForChange ? job.steer : intent, restoreDraft: false }
    update(seatId, (outgoing) => ({
      ...outgoing, queue: changeJob(outgoing, next), sending: undefined, optimistic: removeOptimistic(outgoing, job),
      info: '当前轮次正在启动或收尾，等待状态更新',
    }))
    void syncTurn(seatId)
  }

  async function transmit(seatId: string, initial: DispatchableJob, observed: WorkbenchSeatSession) {
    let job: MessageJob = initial
    try {
      let response: WorkbenchSendMessageResponse
      if (initial.mode === 'steer') {
        const { expectedTurnId } = initial.steer
        const { clientRequestId, prompt, attachmentIds } = job.request
        try {
          response = await api.steer(seatId, { clientRequestId, prompt, attachmentIds, expectedTurnId })
        } catch (error) {
          if (errorCode(error, 'steer_turn_not_ready')) {
            waitForTurn(seatId, job, observed)
            return
          }
          if (errorCode(error, 'steer_turn_mismatch')) {
            fail(seatId, job, { message: mismatchMessage, nextTurn: true, retryWithNewId: true })
            void syncTurn(seatId)
            return
          }
          if (errorCode(error, 'steer_not_supported')) {
            fail(seatId, job, { message: '当前 Agent 不支持引导，引导待确认', nextTurn: true })
            return
          }
          if (!errorCode(error, 'seat_not_running')) throw error
          fail(seatId, job, { message: endedMessage, nextTurn: true })
          void syncTurn(seatId)
          return
        }
      } else response = await api.send(seatId, job.request)
      accept(response)
      if (response.receipt.state === 'deliveryUnknown') {
        blockDelivery(seatId, job, response.receipt.errorMessage || '送达状态待核对，队列已暂停', true)
        return
      }
      if (terminalFailure(response.receipt)) {
        fail(seatId, job, { message: response.receipt.errorMessage || '消息发送失败', retryWithNewId: true })
        return
      }
      if (response.receipt.state !== 'completed') {
        update(seatId, (outgoing) => ({
          ...releaseRequest(outgoing, job),
          [job.mode === 'send' ? 'awaiting' : 'steerAwaiting']: { jobKey: job.key, requestId: job.request.clientRequestId },
        }))
      } else finish(seatId, job)
      if (!job.steer && store.getState().seats.find((seat) => seat.id === seatId)?.permissionMode === job.request.permissionMode) {
        update(seatId, (outgoing) => outgoing, (draft) =>
          draft.permissionMode === job.request.permissionMode ? { ...draft, permissionMode: undefined } : draft)
      }
    } catch (error) {
      if (errorCode(error, 'user_input_pending') && await syncTurn(seatId)) {
        update(seatId, (outgoing) => ({ ...releaseRequest(outgoing, job), optimistic: removeOptimistic(outgoing, job) }))
        return
      }
      if (errorCode(error, 'delivery_unknown_pending') || errorCode(error, 'steer_delivery_unknown', 502)) {
        blockDelivery(seatId, job, errorText(error), errorCode(error, 'steer_delivery_unknown', 502))
        return
      }
      const downgrade = errorCode(error, 'cursor_permission_downgrade_unsupported')
      if (job.mode === 'steer' && !(error instanceof ApiError)) {
        job = { ...job, steer: { ...job.steer, recheckSameTurn: true }, restoreDraft: false }
      }
      fail(seatId, job, {
        message: downgrade ? 'Cursor 已在完全访问下持久化，无法原地降权，请新建会话' : errorText(error),
        retryWithNewId: errorCode(error, 'steer_rejected'), blocked: downgrade && !job.restoreDraft,
      }, downgrade)
    }
  }

  function drainQueue(seatId: string) {
    settleDelivery(seatId)
    const state = store.getState()
    if (state.connection !== 'online' || !state.bootstrapReady || state.bootstrapError) return
    const outgoing = state.outgoing[seatId]
    if (!outgoing?.queue.length) return
    const seat = state.seats.find((entry) => entry.id === seatId)
    if (!seat || seat.archived || state.groups.some((group) => group.id === seat.groupId && group.archived)) return
    const transcript = state.transcripts[seatId]
    const receipts = transcript?.receipts ?? []
    for (const waiting of [outgoing.awaiting, outgoing.steerAwaiting]) {
      if (!waiting) continue
      const job = outgoing.queue.find((entry) => entry.key === waiting.jobKey)
      const receipt = receipts.find((entry) => entry.seatId === seatId && entry.clientRequestId === waiting.requestId)
      if (!job || !receipt) continue
      if (receipt.state === 'deliveryUnknown') {
        blockDelivery(seatId, job, receipt.errorMessage || '送达状态待核对，队列已暂停', true)
        return
      }
      if (terminalFailure(receipt)) {
        fail(seatId, { ...job, restoreDraft: false }, { message: receipt.errorMessage || '排队消息发送失败', retryWithNewId: true })
        return
      }
      if (receipt.state === 'completed') {
        finish(seatId, job)
        return
      }
    }
    if (outgoing.sending || outgoing.steerAwaiting || outgoing.delivery || deliveryIsLocked(transcript) || pendingFollowUpQuestion(transcript)) return
    const head = outgoing.awaiting
      ? (seat.running && seat.activeTurnId ? outgoing.queue.find((job) => job.mode === 'steer') : undefined)
      : outgoing.queue[0]
    if (!head || head.failure) return
    const running = seat.running || !!pendingReceipt(receipts)
    let job: DispatchableJob
    if (head.steer) {
      const { expectedTurnId, initialRequestId, endedSeq, snapshotVersion, waitForChange, recheckSameTurn } = head.steer
      const active = seat.activeTurnId
      const initialReceipt = receipts.find((receipt) => receipt.clientRequestId === initialRequestId && receipt.seatId === seatId)
      const newerSnapshot = (transcript?.snapshotVersion ?? 0) > (snapshotVersion ?? 0)
      const originalTurnEnded = (!seat.running && (newerSnapshot || !running)) || (!expectedTurnId &&
        ((endedSeq ?? 0) !== (transcript?.turnEndedSeq ?? 0) ||
          (initialReceipt && (terminalFailure(initialReceipt) || initialReceipt.state === 'completed'))))
      const missingIdentity = !expectedTurnId && (active ? initialReceipt?.turnId !== active : newerSnapshot && !initialReceipt)
      let message: string | undefined
      if (originalTurnEnded) message = endedMessage
      else if (expectedTurnId && active && active !== expectedTurnId) message = mismatchMessage
      else if (missingIdentity) message = uncertainTurnMessage
      else if (seat.permissionMode !== head.request.permissionMode) message = '本轮权限已变化，引导待确认'
      if (message) {
        fail(seatId, head, { message: recheckSameTurn ? '上条引导的送达未获确认，请先核对原生会话' : message,
          nextTurn: !recheckSameTurn, retryWithNewId: !recheckSameTurn, blocked: recheckSameTurn })
        return
      }
      if (!active || waitForChange === turnVersion(seat)) return
      job = { ...head, steer: { ...head.steer, expectedTurnId: active, waitForChange: undefined } }
    } else {
      if (running) return
      job = head
    }
    const item = optimisticItem(seatId, job)
    update(seatId, (outgoing) => ({
      ...outgoing, queue: changeJob(outgoing, job), sending: job.key, info: undefined,
      optimistic: transcript?.items.some((entry) => entry.itemId === item.itemId) ? outgoing.optimistic : [...removeOptimistic(outgoing, job), item],
    }))
    void transmit(seatId, job, seat)
  }

  function submit(seatId: string, request: WorkbenchSendMessageRequest, supportsSteer: boolean) {
    const state = store.getState()
    const seat = state.seats.find((entry) => entry.id === seatId)
    const draft = state.drafts[seatId]
    if (!seat || !draft || (!draft.prompt.trim() && !draft.images?.length)) return
    const outgoing = state.outgoing[seatId] ?? emptyOutgoing
    const transcript = state.transcripts[seatId]
    const receipts = transcript?.receipts ?? []
    if (outgoing.delivery || deliveryIsLocked(transcript) || pendingFollowUpQuestion(transcript)) return
    const initial = pendingReceipt(receipts)
    const running = seat.running || !!initial
    const steerMode = running && state.preferences.followUpMode === 'steer'
    const changedPermission = steerMode && supportsSteer && seat.permissionMode !== request.permissionMode
    const steer = steerMode && supportsSteer && !changedPermission ? {
      expectedTurnId: seat.activeTurnId || undefined, initialRequestId: initial?.clientRequestId, endedSeq: transcript?.turnEndedSeq,
      snapshotVersion: transcript?.snapshotVersion,
    } : undefined
    const restoreDraft = !outgoing.queue.length && (!running || !!steer?.expectedTurnId)
    const base = { key: request.clientRequestId, request, prompt: draft.prompt, images: draft.images ?? [], restoreDraft }
    const job: MessageJob = steer ? { ...base, mode: 'steer', steer } : { ...base, mode: 'send' }
    const info = changedPermission ? '本轮使用原权限，新权限消息将在下一轮发送'
      : steerMode && !supportsSteer ? '当前 Agent 不支持引导，已加入待发送队列'
        : steer && !steer.expectedTurnId
          ? steer.initialRequestId ? '正在等待轮次启动，可用时继续引导' : '等待同步轮次，确认同轮后才会引导'
          : undefined
    update(seatId, (outgoing) => ({ ...outgoing, queue: [...outgoing.queue, job], info: info ?? outgoing.info }),
      (draft) => ({ ...draft, prompt: '', request: undefined, images: [], imageError: '', error: '' }))
    drainQueue(seatId)
  }

  function resendStoppedMessage(seatId: string, itemId: string, text: string) {
    const state = store.getState()
    const seat = state.seats.find((entry) => entry.id === seatId)
    if (!seat || seat.archived || state.connection !== 'online' || !state.bootstrapReady || state.bootstrapError ||
      state.groups.some((group) => group.id === seat.groupId && group.archived)) return false
    const stopped = editableStoppedMessage(seat, state.transcripts[seatId], state.outgoing[seatId] ?? emptyOutgoing)
    if (stopped?.item.itemId !== itemId) return false
    const prompt = text.trim()
    const attachments = stopped.item.attachments ?? []
    if (!prompt && !attachments.length) return false
    const request: WorkbenchSendMessageRequest = { ...stopped.head?.request, clientRequestId: crypto.randomUUID(),
      prompt: prompt || undefined, attachmentIds: attachments.length ? attachments.map(({ attachmentId }) => attachmentId) : undefined }
    const job: MessageJob = { mode: 'send', key: request.clientRequestId, request, prompt: text,
      images: attachments.map((attachment) => ({ id: attachment.attachmentId, fileName: attachment.fileName, attachment })), restoreDraft: false }
    update(seatId, (outgoing) => ({ ...outgoing, queue: [job, ...outgoing.queue.slice(stopped.head ? 1 : 0)], info: undefined }))
    drainQueue(seatId)
    return true
  }

  function scan() {
    scheduled = false
    const state = store.getState()
    if (state.connection !== 'online' || !state.bootstrapReady || state.bootstrapError) return
    drainQueue(state.seatId)
    function needsHistory(current: WorkbenchState, id: string, outgoing: OutgoingSeat) {
      return id !== current.seatId && outgoing.queue.length && !outgoing.sending && !outgoing.delivery &&
        (outgoing.awaiting || outgoing.steerAwaiting || !outgoing.queue[0].failure) &&
        current.seats.some((seat) => seat.id === id && !seat.archived && current.groups.some((group) => group.id === seat.groupId && !group.archived))
    }
    if (backgroundTimer || !Object.entries(state.outgoing).some(([id, outgoing]) => needsHistory(state, id, outgoing))) return
    backgroundTimer = setTimeout(() => {
      backgroundTimer = undefined
      const current = store.getState()
      if (current.connection !== 'online' || current.bootstrapError) return
      for (const [id, outgoing] of Object.entries(current.outgoing)) {
        if (!needsHistory(current, id, outgoing) || checkingHistory.has(id)) continue
        checkingHistory.add(id)
        void syncTurn(id).then((fresh) => { if (fresh) drainQueue(id) }).finally(() => { checkingHistory.delete(id); schedule() })
      }
    }, 1_500)
  }

  function schedule() {
    if (scheduled) return
    scheduled = true
    queueMicrotask(scan)
  }

  store.subscribe((state, previous) => {
    if (state.outgoing !== previous.outgoing || state.transcripts !== previous.transcripts || state.seatId !== previous.seatId ||
      state.seats !== previous.seats || state.connection !== previous.connection || state.bootstrapReady !== previous.bootstrapReady ||
      state.bootstrapError !== previous.bootstrapError) schedule()
  })

  return {
    submit, resendStoppedMessage, refreshDelivery, settleDelivery,
    discard(seatId: string, key: string) {
      update(seatId, (outgoing) => {
        if (outgoing.sending === key || outgoing.awaiting?.jobKey === key || outgoing.steerAwaiting?.jobKey === key ||
          outgoing.delivery?.jobKeys.includes(key)) return outgoing
        return { ...outgoing, queue: outgoing.queue.filter((job) => job.key !== key) }
      })
    },
    retry(seatId: string, key: string) {
      update(seatId, (outgoing) => {
        const job = outgoing.queue.find((entry) => entry.failure)
        const failure = job?.failure
        if (!job || job.key !== key || !failure || failure.blocked || outgoing.delivery) return outgoing
        const request = failure.retryWithNewId ? { ...job.request, clientRequestId: crypto.randomUUID() } : job.request
        const next: MessageJob = failure.nextTurn ? { ...job, mode: 'send', steer: undefined } : job
        return { ...outgoing, info: undefined,
          queue: changeJob(outgoing, { ...next, request, restoreDraft: false, failure: undefined }) }
      }, (draft) => ({ ...draft, error: '' }))
    },
    stop() {
      clearTimeout(backgroundTimer)
      backgroundTimer = undefined
    },
  }
}
