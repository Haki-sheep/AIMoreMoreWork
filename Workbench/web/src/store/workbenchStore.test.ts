import { afterEach, expect, it, vi } from 'vitest'
import type { WorkbenchHistoryResponse, WorkbenchServerWsMessage } from '../../../../Source/Workbench/Contracts/workbench.v1'
import { ApiError, createApi } from '../lib/api'
import { mergePreferencePatch } from '../lib/preferences'
import { bootstrap, event, group, item, otherSeat, seat, timestamp } from '../test/fixtures'
import { TestSocket } from '../test/TestSocket'
import { createWorkbench } from './workbenchStore'

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
  TestSocket.connections = []
})

it('switches seats without refetching, reconnects with the last applied sequence and reattaches terminals', async () => {
  vi.useFakeTimers()
  vi.stubGlobal('WebSocket', TestSocket)
  const api = { ...createApi('test'), bootstrap: vi.fn(async () => bootstrap) }
  const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
  try {
    workbench.start()
    const first = TestSocket.connections[0]
    first.open()
    await Promise.resolve()
    expect(first.sent).toEqual([{ type: 'subscribe', seatId: seat.id, afterSeq: 0 }])
    first.receive({ type: 'seat.snapshot', seat: { ...seat, lastSeq: 2 }, items: [item('old ', { seq: 2 })], receipts: [], watermarkSeq: 2, deliveryUnknownPending: false })
    first.receive({ type: 'seat.event', event: event(3, 'text.delta', { delta: 'text' }) })
    workbench.selectSeat(otherSeat.id)
    workbench.selectSeat(seat.id)
    expect(first.sent.slice(1)).toEqual([
      { type: 'unsubscribe', seatId: seat.id }, { type: 'subscribe', seatId: otherSeat.id, afterSeq: 0 },
      { type: 'unsubscribe', seatId: otherSeat.id }, { type: 'subscribe', seatId: seat.id, afterSeq: 3 },
    ])
    expect(workbench.store.getState().transcripts[seat.id].items[0].text).toBe('old text')
    const historyCount = api.bootstrap.mock.calls.length
    const onMessage = vi.fn()
    const onAttach = vi.fn()
    const detach = workbench.attachTerminal('terminal', onMessage, onAttach)
    first.close()
    expect(workbench.store.getState().connection).toBe('reconnecting')
    await vi.advanceTimersByTimeAsync(500)
    const second = TestSocket.connections[1]
    second.open()
    expect(second.sent).toEqual([
      { type: 'subscribe', seatId: seat.id, afterSeq: 3 }, { type: 'terminal.attach', terminalId: 'terminal' },
    ])
    expect(onAttach).toHaveBeenCalledTimes(2)
    expect(api.bootstrap).toHaveBeenCalledTimes(historyCount + 1)
    const output = { type: 'terminal.output', terminalId: 'terminal', data: 'hello' } as const
    second.receive(output)
    expect(onMessage).toHaveBeenCalledWith(output)
    second.receive({ type: 'seat.snapshot', seat: { ...seat, lastSeq: 5 }, items: [item('old text updated', { seq: 5 })], receipts: [], watermarkSeq: 5, deliveryUnknownPending: false })
    second.receive({ type: 'seat.event', event: event(5, 'text.delta', { delta: 'duplicate' }) })
    second.receive({ type: 'seat.event', event: event(6, 'text.delta', { delta: '!' }) })
    expect(workbench.store.getState().transcripts[seat.id].items[0].text).toBe('old text updated!')
    detach()
    expect(second.sent.at(-1)).toEqual({ type: 'terminal.detach', terminalId: 'terminal' })
  } finally {
    workbench.stop()
  }
})

it('moves the selection during an optimistic archive and restores the group and selection on failure', async () => {
  const next = { ...group, id: 'next' }
  const data = { ...bootstrap, groups: [group, next], seats: [seat, { ...otherSeat, groupId: next.id }] }
  let reject!: (error: Error) => void
  const api = { ...createApi('test'), bootstrap: vi.fn(async () => data),
    archiveGroup: vi.fn(() => new Promise<typeof group>((_, fail) => { reject = fail })) }
  const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
  await workbench.refresh()
  const archive = workbench.archiveGroup(group.id, true)
  expect(workbench.store.getState().seatId).toBe(otherSeat.id)
  expect(workbench.store.getState().groups[0].archived).toBe(true)
  reject(new Error('Archive rejected'))
  await expect(archive).resolves.toBeUndefined()
  expect(workbench.store.getState()).toMatchObject({ seatId: seat.id, notice: 'Archive rejected' })
  expect(workbench.store.getState().groups[0].archived).toBe(false)
  expect(api.bootstrap).toHaveBeenCalledTimes(1)
})

it('serializes and merges preference writes so rapid edits preserve every latest selection', async () => {
  let finishFirst!: (value: typeof bootstrap.preferences) => void
  const first = new Promise<typeof bootstrap.preferences>((resolve) => { finishFirst = resolve })
  const next = { ...bootstrap.preferences, sidebarWidth: 333 }
  const savePreferences = vi.fn<ReturnType<typeof createApi>['savePreferences']>().mockReturnValueOnce(first).mockResolvedValueOnce(next)
  const workbench = createWorkbench({ ...createApi('test'), savePreferences })
  workbench.setPreferences({ theme: 'light' })
  workbench.setPreferences({ theme: 'dark' })
  workbench.setPreferences({ sidebarWidth: 333 })
  expect(workbench.store.getState().theme).toBe('dark')
  expect(savePreferences.mock.calls).toEqual([[{ theme: 'light' }]])
  finishFirst({ ...bootstrap.preferences, theme: 'light' })
  await vi.waitFor(() => expect(savePreferences.mock.calls).toEqual([[{ theme: 'light' }], [{ theme: 'dark', sidebarWidth: 333 }]]))
  expect(workbench.store.getState().theme).toBe('dark')
  expect(workbench.store.getState().preferences.sidebarWidth).toBe(333)
})

it('rolls back the whole failed preference patch and still persists the later queued edit', async () => {
  let reject!: (error: Error) => void
  const savePreferences = vi.fn<ReturnType<typeof createApi>['savePreferences']>()
    .mockImplementationOnce(() => new Promise((_, fail) => { reject = fail }))
    .mockResolvedValueOnce({ ...bootstrap.preferences, followUpMode: 'queue' })
  const workbench = createWorkbench({ ...createApi('test'), savePreferences })
  workbench.setPreferences({ theme: 'light', sidebarWidth: 400, inspectorWidth: 560, defaultPermissionMode: 'full',
    typewriterStreaming: false, collapseStepsByDefault: false })
  workbench.setPreferences({ followUpMode: 'queue' })
  reject(new ApiError(503, '偏好存储不可用'))
  await vi.waitFor(() => expect(workbench.store.getState().preferences).toEqual({ ...bootstrap.preferences, followUpMode: 'queue' }))
  expect(workbench.store.getState().notice).toBe('设置保存失败，已恢复原值 · 偏好存储不可用')
  expect(savePreferences.mock.calls[1]).toEqual([{ followUpMode: 'queue' }])
})

it('preserves independent shortcut edits while an earlier patch is still in flight', async () => {
  let resolveFirst!: (value: typeof bootstrap.preferences) => void
  const first = mergePreferencePatch(bootstrap.preferences, { shortcuts: { toggleSidebar: '' } })
  const savePreferences = vi.fn<ReturnType<typeof createApi>['savePreferences']>()
    .mockImplementationOnce(() => new Promise((resolve) => { resolveFirst = resolve }))
    .mockImplementationOnce(async (patch) => mergePreferencePatch(first, patch))
  const workbench = createWorkbench({ ...createApi('test'), savePreferences })
  workbench.setPreferences({ shortcuts: { toggleSidebar: '' } })
  workbench.setPreferences({ shortcuts: { toggleInspector: 'Ctrl+Shift+L' } })
  workbench.setPreferences({ shortcuts: { focusSearch: 'Ctrl+Shift+K' } })
  expect(workbench.store.getState().preferences.shortcuts).toEqual({ ...bootstrap.preferences.shortcuts,
    toggleSidebar: '', toggleInspector: 'Ctrl+Shift+L', focusSearch: 'Ctrl+Shift+K',
  })
  resolveFirst(first)
  await vi.waitFor(() => expect(savePreferences).toHaveBeenCalledTimes(2))
  expect(savePreferences.mock.calls[1]).toEqual([{ shortcuts: { toggleInspector: 'Ctrl+Shift+L', focusSearch: 'Ctrl+Shift+K' } }])
  await vi.waitFor(() => expect(workbench.store.getState().preferences.shortcuts.focusSearch).toBe('Ctrl+Shift+K'))
})

it('removes optimistic messages when either an event or a snapshot confirms the same canonical user ID', async () => {
  vi.stubGlobal('WebSocket', TestSocket)
  const send = vi.fn<ReturnType<typeof createApi>['send']>(() => new Promise(() => {}))
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap, send }, () => 'ws://127.0.0.1/ws/v1')
  try {
    workbench.start()
    const socket = TestSocket.connections[0]
    socket.open()
    await Promise.resolve()
    const canonical = item('Event has arrived', { itemId: 'user:event', kind: 'userMessage' })
    workbench.editDraft(seat.id, () => ({ prompt: canonical.text }))
    workbench.outgoing.submit(seat.id, { clientRequestId: 'event', prompt: canonical.text }, true)
    expect(workbench.store.getState().outgoing[seat.id].optimistic[0].itemId).toBe(canonical.itemId)
    socket.receive({ type: 'seat.event', event: event(1, 'item.upsert', { item: canonical }, canonical.itemId) })
    expect(workbench.store.getState().outgoing[seat.id].optimistic).toEqual([])
    expect(workbench.store.getState().transcripts[seat.id].items).toHaveLength(1)

    workbench.selectSeat(otherSeat.id)
    const snapshot = item('Snapshot has arrived', { itemId: 'user:snapshot', seatId: otherSeat.id, kind: 'userMessage' })
    workbench.editDraft(otherSeat.id, () => ({ prompt: snapshot.text }))
    workbench.outgoing.submit(otherSeat.id, { clientRequestId: 'snapshot', prompt: snapshot.text }, true)
    socket.receive({ type: 'seat.snapshot', seat: { ...otherSeat, lastSeq: 1 }, items: [snapshot], receipts: [], watermarkSeq: 1, deliveryUnknownPending: false })
    expect(workbench.store.getState().outgoing[otherSeat.id].optimistic).toEqual([])
    expect(workbench.store.getState().transcripts[otherSeat.id].items).toEqual([snapshot])
  } finally { workbench.stop() }
})

it('requires confirmation for a steer submitted while a terminal WebSocket event is settling', async () => {
  vi.stubGlobal('WebSocket', TestSocket)
  const running = { ...seat, running: true, activeTurnId: 'native-turn', permissionMode: 'auto' as const }
  const send = vi.fn<ReturnType<typeof createApi>['send']>(() => new Promise(() => {}))
  const steer = vi.fn<ReturnType<typeof createApi>['steer']>()
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => ({ ...bootstrap, seats: [running] }), send, steer },
    () => 'ws://127.0.0.1/ws/v1')
  try {
    workbench.start()
    const socket = TestSocket.connections[0]
    socket.open()
    await Promise.resolve()
    socket.receive({ type: 'seat.event', event: event(1, 'turn.completed', {}, '') })
    expect(workbench.store.getState().seats[0]).toMatchObject({ running: true, activeTurnId: null })
    workbench.editDraft(seat.id, () => ({ prompt: 'Wait until the backend releases the seat' }))
    workbench.outgoing.submit(seat.id, { clientRequestId: 'waiting', prompt: 'Wait until the backend releases the seat', permissionMode: 'auto' }, true)
    await Promise.resolve()
    expect(steer).not.toHaveBeenCalled()
    expect(send).not.toHaveBeenCalled()
    socket.receive({ type: 'seat.event', event: event(2, 'seat.updated', { seat: { ...running, lastSeq: 2, running: false, activeTurnId: null } }, '') })
    await vi.waitFor(() => expect(workbench.store.getState().outgoing[seat.id].queue[0]).toMatchObject({
      key: 'waiting', mode: 'steer', failure: { nextTurn: true },
    }))
    expect(send).not.toHaveBeenCalled()
    workbench.outgoing.retry(seat.id, 'waiting')
    await vi.waitFor(() => expect(send).toHaveBeenCalledExactlyOnceWith(seat.id, expect.objectContaining({
      prompt: 'Wait until the backend releases the seat',
    })))
    expect(steer).not.toHaveBeenCalled()
  } finally { workbench.stop() }
})

it('pauses the FIFO when an accepted ordinary job later fails over WebSocket', async () => {
  vi.stubGlobal('WebSocket', TestSocket)
  const running = { ...seat, running: true, activeTurnId: 'native-turn', permissionMode: 'auto' as const }
  const send = vi.fn<ReturnType<typeof createApi>['send']>(async (_, request) => ({
    seat: running, receipt: { clientRequestId: request.clientRequestId, seatId: seat.id, state: 'accepted', errorMessage: '', seq: 0, updatedAt: timestamp },
  }))
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap, send }, () => 'ws://127.0.0.1/ws/v1')
  try {
    workbench.start()
    const socket = TestSocket.connections[0]
    socket.open()
    await Promise.resolve()
    for (const key of ['A', 'B']) {
      workbench.editDraft(seat.id, () => ({ prompt: key }))
      workbench.outgoing.submit(seat.id, { clientRequestId: key, prompt: key }, true)
    }
    await vi.waitFor(() => expect(workbench.store.getState().outgoing[seat.id].awaiting?.requestId).toBe('A'))
    socket.receive({ type: 'seat.event', event: event(1, 'receipt.updated', {
      clientRequestId: 'A', seatId: seat.id, state: 'failed', errorMessage: 'late failure', updatedAt: timestamp,
    }, '') })
    socket.receive({ type: 'seat.event', event: event(2, 'seat.updated', { seat: { ...running, lastSeq: 2, running: false, activeTurnId: null } }, '') })
    await vi.waitFor(() => expect(workbench.store.getState().outgoing[seat.id].queue[0]).toMatchObject({
      key: 'A', failure: { message: 'late failure' },
    }))
    expect(send).toHaveBeenCalledTimes(1)
  } finally { workbench.stop() }
})

it('consumes lock authority from WebSocket snapshots without letting an older history check re-lock the seat', async () => {
  vi.stubGlobal('WebSocket', TestSocket)
  let finishHistory!: (snapshot: WorkbenchHistoryResponse) => void
  const history = vi.fn<ReturnType<typeof createApi>['history']>(() => new Promise((resolve) => { finishHistory = resolve }))
  const send = vi.fn<ReturnType<typeof createApi>['send']>().mockRejectedValueOnce(new ApiError(409, '待核对', 'delivery_unknown_pending'))
    .mockImplementation(async (_, request) => ({
      seat, receipt: { clientRequestId: request.clientRequestId, seatId: seat.id, state: 'completed', errorMessage: '', seq: 0, updatedAt: timestamp },
    }))
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap, send, history }, () => 'ws://127.0.0.1/ws/v1')
  try {
    workbench.start()
    const socket = TestSocket.connections[0]
    socket.open()
    await Promise.resolve()
    workbench.editDraft(seat.id, () => ({ prompt: 'Held message' }))
    workbench.outgoing.submit(seat.id, { clientRequestId: 'locked', prompt: 'Held message' }, false)
    await vi.waitFor(() => expect(history).toHaveBeenCalledTimes(1))
    const locked = { seat, items: [], receipts: [], watermarkSeq: 0, deliveryUnknownPending: true }
    socket.receive({ type: 'seat.snapshot', ...locked })
    expect(workbench.store.getState().transcripts[seat.id].deliveryUnknownPending).toBe(true)
    expect(send).toHaveBeenCalledTimes(1)
    socket.receive({ type: 'seat.snapshot', ...locked, deliveryUnknownPending: false })
    await vi.waitFor(() => expect(send).toHaveBeenCalledTimes(2))
    finishHistory(locked)
    await Promise.resolve()
    expect(workbench.store.getState().transcripts[seat.id].deliveryUnknownPending).toBe(false)
    expect(workbench.store.getState().outgoing[seat.id].delivery).toBeUndefined()
  } finally { workbench.stop() }
})

it('drops a foreign delivery card and unlocks sending from a snapshot on the existing WebSocket subscription', async () => {
  vi.stubGlobal('WebSocket', TestSocket)
  const history = vi.fn<ReturnType<typeof createApi>['history']>()
  const send = vi.fn<ReturnType<typeof createApi>['send']>(async (_, request) => ({
    seat, receipt: { clientRequestId: request.clientRequestId, seatId: seat.id, state: 'completed', errorMessage: '', seq: 0, updatedAt: timestamp },
  }))
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap, send, history }, () => 'ws://127.0.0.1/ws/v1')
  try {
    workbench.start()
    const socket = TestSocket.connections[0]
    socket.open()
    await Promise.resolve()
    const snapshot: Omit<Extract<WorkbenchServerWsMessage, { type: 'seat.snapshot' }>, 'deliveryUnknownPending' | 'receipts'> = {
      type: 'seat.snapshot', seat, items: [], watermarkSeq: 0,
    }
    socket.receive({ ...snapshot, deliveryUnknownPending: true, receipts: [{ clientRequestId: 'foreign-request',
      seatId: 'foreign-seat', state: 'deliveryUnknown', errorMessage: '待核对', seq: 8, updatedAt: timestamp }] })
    const currentTranscript = () => workbench.store.getState().transcripts[seat.id]
    expect(currentTranscript().receipts[0].seatId).toBe('foreign-seat')
    workbench.editDraft(seat.id, () => ({ prompt: 'Send after WebSocket release' }))
    const request = { clientRequestId: 'local-request', prompt: 'Send after WebSocket release' }
    workbench.outgoing.submit(seat.id, request, false)
    expect(send).not.toHaveBeenCalled()

    socket.receive({ ...snapshot, deliveryUnknownPending: false, receipts: [] })
    expect(currentTranscript()).toMatchObject({ deliveryUnknownPending: false, receipts: [] })
    expect(workbench.store.getState().outgoing[seat.id]?.delivery).toBeUndefined()
    workbench.outgoing.submit(seat.id, request, false)
    await vi.waitFor(() => expect(send).toHaveBeenCalledExactlyOnceWith(seat.id, request))
    expect(history).not.toHaveBeenCalled()
    expect(socket.sent.filter((message) => message.type === 'subscribe' || message.type === 'unsubscribe'))
      .toEqual([{ type: 'subscribe', seatId: seat.id, afterSeq: 0 }])
  } finally { workbench.stop() }
})
