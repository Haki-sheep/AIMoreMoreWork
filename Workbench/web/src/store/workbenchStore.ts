import { createStore } from 'zustand/vanilla'
import { WORKBENCH_PROTOCOL_VERSION } from '../types/workbench'
import type {
  WorkbenchBootstrapResponse, WorkbenchCommandReceipt, WorkbenchEventEnvelope, WorkbenchFormationsResponse, WorkbenchHistoryResponse,
  WorkbenchImageAttachment, WorkbenchThreadGroup, WorkbenchWorkspace,
  WorkbenchSeatSession, WorkbenchSendMessageRequest, WorkbenchServerWsMessage,
  WorkbenchPermissionMode, WorkbenchPreferences,
} from '../types/workbench'
import { ApiError, createApi, createAuthenticationBootstrap, errorText, readToken, webSocketUrl } from '../lib/api'
import type { WorkbenchApi } from '../lib/api'
import { defaultPreferences, mergePreferencePatch } from '../lib/preferences'
import { createWsClient } from '../lib/wsClient'
import type { ConnectionState } from '../lib/wsClient'
import { emptyTranscript, mergeEvent, mergeSnapshot, upsertReceipt } from './transcript'
import { imageMimeTypes, maxImageBytes, maxImages, readImage } from '../lib/attachment'
import type { Transcript } from './transcript'
import { createOutgoing } from './outgoing'
import type { OutgoingSeat } from './outgoing'
import { createSettingsInventory } from './settingsInventory'

export interface WorkbenchState extends Omit<WorkbenchBootstrapResponse, 'protocolVersion'> {
  workspaceId: string
  seatId: string
  transcripts: Record<string, Transcript>
  drafts: Record<string, ComposerDraft>
  outgoing: Record<string, OutgoingSeat>
  legacyPermissions: Record<string, WorkbenchPermissionMode>
  connection: ConnectionState
  bootstrapReady: boolean
  bootstrapError: string
  notice: string
  formations?: WorkbenchFormationsResponse
  archivingGroupIds: string[]
  preferencesCheck?: { checking: boolean; detail: string }
}

export interface DraftImage {
  id: string
  fileName: string
  attachment?: WorkbenchImageAttachment
  error?: string
}

export interface ComposerDraft {
  prompt: string
  model?: string
  thinking?: string
  permissionMode?: WorkbenchPermissionMode
  request?: WorkbenchSendMessageRequest
  busy?: boolean
  error?: string
  images?: DraftImage[]
  imageError?: string
}

type TerminalMessage = Extract<WorkbenchServerWsMessage, { type: 'terminal.output' | 'terminal.exit' }>

type Topology = Pick<WorkbenchState, 'workspaces' | 'groups' | 'seats'>

export function formationMemberForSeat(state: Pick<WorkbenchState, 'groups' | 'formations'>, seat: WorkbenchSeatSession) {
  const runId = state.groups.find((group) => group.id === seat.groupId)?.formationRunId
  return state.formations?.runs.find((run) => run.runId === runId)?.members.find((member) => member.id === seat.formationMemberId)
}

function upsert<T extends { id: string }>(items: T[], next: T) {
  return items.some((item) => item.id === next.id) ? items.map((item) => item.id === next.id ? next : item) : [next, ...items]
}

export function createWorkbench(providedApi?: WorkbenchApi, socketUrl = () => webSocketUrl(readToken())) {
  const api = providedApi ?? createApi(readToken)
  const settings = createSettingsInventory(api)
  const prepareAuthentication = providedApi ? undefined : createAuthenticationBootstrap(api.exchangeCode)
  const store = createStore<WorkbenchState>(() => ({
    workspaces: [], groups: [], seats: [], targets: [], workspaceId: '', seatId: '', transcripts: {}, drafts: {}, outgoing: {}, legacyPermissions: {},
    connection: 'offline', bootstrapReady: false, bootstrapError: '', notice: '', archivingGroupIds: [], preferences: defaultPreferences,
  }))
  const terminalChannels = new Map<string, { onMessage: (message: TerminalMessage) => void; onAttach: () => void }>()
  const gapTimers = new Map<string, ReturnType<typeof setTimeout>>()
  let bootVersion = 0
  let startupVersion = 0
  let resumeBootstrap = false
  let preloadedSettings = false
  const archiveChanges = new Map<string, boolean>()
  let formationVersion = 0
  let formationTimer: ReturnType<typeof setTimeout> | undefined
  let observedFormationSeat = ''
  let preferencesVersion = 0
  let queuedPreferences: Partial<WorkbenchPreferences> | undefined
  let savingPreferences: Partial<WorkbenchPreferences> | undefined
  let savedPreferences = defaultPreferences
  let savedTheme: WorkbenchState['theme']
  let checkingPreferences: Promise<void> | undefined

  function checkPreferences() {
    const check = store.getState().preferencesCheck
    if (!check || checkingPreferences) return checkingPreferences
    store.setState({ preferencesCheck: { ...check, checking: true } })
    checkingPreferences = api.preferences().then((saved) => {
      checkingPreferences = undefined
      preferencesVersion++
      savedPreferences = saved
      savedTheme = saved.theme
      store.setState({ preferences: saved, theme: saved.theme, preferencesCheck: undefined, notice: '已从服务端核对最新设置' })
      flushPreferences()
    }, (error: unknown) => {
      checkingPreferences = undefined
      store.setState({ preferencesCheck: { checking: false, detail: errorText(error) } })
    })
    return checkingPreferences
  }

  function flushPreferences() {
    if (savingPreferences || !queuedPreferences || store.getState().preferencesCheck) return
    const patch = queuedPreferences
    queuedPreferences = undefined
    savingPreferences = patch
    void api.savePreferences(patch).then((saved) => {
      savingPreferences = undefined
      preferencesVersion++
      savedPreferences = saved
      savedTheme = saved.theme
      const preferences = mergePreferencePatch(saved, queuedPreferences)
      store.setState({ preferences, theme: preferences.theme })
      flushPreferences()
    }, (error: unknown) => {
      savingPreferences = undefined
      preferencesVersion++
      if (!(error instanceof ApiError) || error.status < 400 || error.status >= 600) {
        store.setState({ preferencesCheck: { checking: false, detail: errorText(error) } })
        void checkPreferences()
        return
      }
      store.setState({
        preferences: mergePreferencePatch(savedPreferences, queuedPreferences),
        theme: queuedPreferences?.theme ?? savedTheme,
        notice: `设置保存失败，已恢复原值 · ${errorText(error)}`,
      })
      flushPreferences()
    })
  }

  function setPreferences(patch: Partial<WorkbenchPreferences>) {
    if (store.getState().preferencesCheck) return
    if (!savingPreferences && !queuedPreferences) {
      savedPreferences = store.getState().preferences
      savedTheme = store.getState().theme
    }
    preferencesVersion++
    store.setState((state) => ({ preferences: mergePreferencePatch(state.preferences, patch), theme: patch.theme ?? state.theme }))
    queuedPreferences = mergePreferencePatch(queuedPreferences ?? {}, patch)
    flushPreferences()
  }

  async function refreshFormations() {
    const version = ++formationVersion
    const formations = await api.formations()
    if (version === formationVersion) store.setState({ formations })
    return formations
  }

  async function syncFormationView() {
    const before = store.getState()
    if (before.connection !== 'online' || !before.bootstrapReady || !before.groups.some((group) => group.formationRunId && !group.archived)) return
    const formations = await refreshFormations()
    const current = store.getState()
    if (current.formations !== formations) return
    const seat = current.seats.find((entry) => entry.id === current.seatId)
    const member = seat && formationMemberForSeat(current, seat)
    if (!seat || seat.archived || seat.running || !member?.sessionId || member.role === 'coordinator' || member.dispatchMode !== 'session') {
      observedFormationSeat = ''
      return
    }
    const revision = JSON.stringify([seat.id, member.sessionId, member.lastAttemptId, !!member.running])
    if (revision === observedFormationSeat && !member.running) return
    const observed = await api.history(seat.id)
    if (store.getState().seatId !== seat.id) return
    receiveSnapshot(observed)
    observedFormationSeat = revision
  }

  function scheduleFormationView(version: number) {
    if (version !== startupVersion) return
    formationTimer = setTimeout(() => {
      formationTimer = undefined
      void syncFormationView().catch(reportError).finally(() => scheduleFormationView(version))
    }, 2_500)
  }

  function updateTranscript(seatId: string, update: (transcript: Transcript) => Transcript) {
    store.setState((state) => {
      if (state.bootstrapReady && !state.seats.some((seat) => seat.id === seatId)) return state
      const previous = state.transcripts[seatId] ?? emptyTranscript
      const next = update(previous)
      if (next === previous) return state
      const seats = state.seats.map((seat) => {
        if (seat.id !== seatId) return seat
        const hasUpdate = next.seatUpdate && next.seatUpdate !== previous.seatUpdate && next.seatUpdate.lastSeq >= seat.lastSeq
        const boundary = next.turnBoundarySeq !== previous.turnBoundarySeq && (next.turnBoundarySeq ?? 0) >= seat.lastSeq
        const update = hasUpdate ? next.seatUpdate : undefined
        const boundaryAfterUpdate = boundary && (next.turnBoundarySeq ?? 0) > (update?.lastSeq ?? -1)
        const running = boundaryAfterUpdate && next.running ? true : update?.running ?? seat.running
        const activeTurnId = !running || boundaryAfterUpdate ? null : update ? update.activeTurnId ?? null : seat.activeTurnId
        return { ...seat, ...update, running, activeTurnId, lastSeq: Math.max(seat.lastSeq, next.lastSeq) }
      })
      const outgoing = state.outgoing[seatId]
      const optimistic = outgoing?.optimistic.filter((item) => !next.items.some((serverItem) => serverItem.itemId === item.itemId) &&
        !next.receipts.some((receipt) => `user:${receipt.clientRequestId}` === item.itemId &&
          (receipt.state === 'failed' || receipt.state === 'deliveryUnknown' || receipt.state === 'cancelled')))
      return { transcripts: { ...state.transcripts, [seatId]: next }, seats,
        ...(outgoing && optimistic && optimistic.length !== outgoing.optimistic.length &&
          { outgoing: { ...state.outgoing, [seatId]: { ...outgoing, optimistic } } }) }
    })
  }

  function receiveSnapshot(snapshot: WorkbenchHistoryResponse) {
    updateTranscript(snapshot.seat.id, (transcript) => mergeSnapshot(transcript, snapshot))
    outgoing.settleDelivery(snapshot.seat.id)
  }

  function receiveEvent(event: WorkbenchEventEnvelope) {
    if (event.version !== WORKBENCH_PROTOCOL_VERSION) {
      reportError('收到不兼容的工作台事件')
      return
    }
    updateTranscript(event.seatId, (transcript) => mergeEvent(transcript, event))
    const next = store.getState().transcripts[event.seatId]
    if (next && Object.keys(next.pending).length && !gapTimers.has(event.seatId)) {
      gapTimers.set(event.seatId, setTimeout(() => {
        gapTimers.delete(event.seatId)
        if (!Object.keys(store.getState().transcripts[event.seatId]?.pending ?? {}).length) return
        void api.history(event.seatId).then(receiveSnapshot, reportError)
      }, 400))
    }
  }

  function reportError(error: unknown) {
    store.setState({ notice: errorText(error) })
  }

  function subscribe(seatId: string) {
    if (!seatId) return
    const afterSeq = store.getState().transcripts[seatId]?.lastSeq ?? 0
    ws.send({ type: 'subscribe', seatId, afterSeq })
  }

  function selectSeat(seatId: string) {
    const state = store.getState()
    if (state.seatId === seatId) return
    const seat = state.seats.find((entry) => entry.id === seatId)
    if (seatId && (!seat || seat.archived || state.groups.some((group) => group.id === seat.groupId && group.archived))) return
    observedFormationSeat = ''
    store.setState({ seatId, workspaceId: seat?.workspaceId ?? state.workspaceId })
    syncSubscription(state.seatId, seatId)
  }

  function syncSubscription(previous: string, next: string) {
    if (previous === next) return
    if (previous) ws.send({ type: 'unsubscribe', seatId: previous })
    subscribe(next)
  }

  function patchTopology(patch: Partial<Topology>, project?: string, preferredSeat?: string) {
    bootVersion++
    const state = store.getState()
    const workspaces = patch.workspaces ?? state.workspaces
    const groups = patch.groups ?? state.groups
    const seats = patch.seats ?? state.seats
    const activeGroups = new Set(groups.filter((group) => !group.archived).map((group) => group.id))
    const active = seats.filter((seat) => !seat.archived && activeGroups.has(seat.groupId))
    const workspaceId = project ?? (workspaces.some((workspace) => workspace.id === state.workspaceId) ? state.workspaceId : workspaces[0]?.id ?? '')
    const selected = active.find((seat) => seat.id === preferredSeat) ?? active.find((seat) => seat.id === state.seatId && seat.workspaceId === workspaceId)
      ?? active.find((seat) => seat.workspaceId === workspaceId) ?? (state.seatId && !project ? active[0] : undefined)
    const seatId = selected?.id ?? ''
    const seatIds = new Set(seats.map((seat) => seat.id))
    const keepSeats = <T>(entries: Record<string, T>) => Object.fromEntries(Object.entries(entries).filter(([id]) => seatIds.has(id)))
    store.setState({ ...patch, workspaceId: selected?.workspaceId ?? workspaceId, seatId,
      ...(patch.seats ? { transcripts: keepSeats(state.transcripts), drafts: keepSeats(state.drafts), outgoing: keepSeats(state.outgoing),
        legacyPermissions: keepSeats(state.legacyPermissions) } : {}) })
    syncSubscription(state.seatId, seatId)
  }

  function hasSharedSession(selected: WorkbenchSeatSession[], seats: WorkbenchSeatSession[]) {
    return selected.some(item => item.externalSessionId && seats.some(other => other.groupId !== item.groupId &&
      other.externalSessionId === item.externalSessionId && other.instanceId === item.instanceId && other.provider === item.provider))
  }

  async function archiveGroup(groupId: string, archived: boolean) {
    if (archiveChanges.has(groupId)) return
    const previous = store.getState()
    const group = previous.groups.find((entry) => entry.id === groupId)
    if (!group) return
    archiveChanges.set(groupId, archived)
    store.setState({ archivingGroupIds: [...archiveChanges.keys()] })
    patchTopology({ groups: upsert(previous.groups, { ...group, archived }) })
    const fallbackSeat = store.getState().seatId
    try {
      const updated = await api.archiveGroup(groupId, archived)
      const groups = store.getState().groups
      if (groups.some((entry) => entry.id === groupId)) patchTopology({ groups: upsert(groups, updated) })
      if (group.formationRunId) void refreshFormations().catch(reportError)
      if (hasSharedSession(previous.seats.filter(seat => seat.groupId === groupId), previous.seats)) void refresh().catch(reportError)
    } catch (error) {
      const current = store.getState()
      const existing = current.groups.find((entry) => entry.id === groupId)
      if (existing) patchTopology({ groups: upsert(current.groups, { ...existing, archived: group.archived }) }, undefined,
        current.seatId === fallbackSeat && current.seats.some((seat) => seat.id === previous.seatId && seat.groupId === groupId) ? previous.seatId : undefined)
      reportError(error)
    } finally {
      archiveChanges.delete(groupId)
      store.setState({ archivingGroupIds: [...archiveChanges.keys()] })
    }
  }

  function editDraft(seatId: string, update: (draft: ComposerDraft) => ComposerDraft) {
    store.setState((state) => state.seats.some((seat) => seat.id === seatId)
      ? { drafts: { ...state.drafts, [seatId]: update(state.drafts[seatId] ?? { prompt: '' }) } } : state)
  }

  async function addImages(seatId: string, files: File[]) {
    const state = store.getState()
    const seat = state.seats.find((entry) => entry.id === seatId)
    if (!seat || state.drafts[seatId]?.busy) return
    const target = state.targets.find((entry) => entry.provider === seat.provider && entry.instanceId === seat.instanceId)
    if (!target?.capabilities.supportsImages) return
    const queue: { image: DraftImage; file: File }[] = []
    const problems = new Set<string>()
    const existing = state.drafts[seatId]?.images?.length ?? 0
    for (const file of files) {
      if (!imageMimeTypes.includes(file.type)) problems.add('请选择 PNG、JPEG、WebP 或 GIF 图片')
      else if (file.size > maxImageBytes) problems.add('单张图片最多 10 MiB')
      else if (existing + queue.length >= maxImages) problems.add('每条消息最多 8 张图片')
      else queue.push({ image: { id: crypto.randomUUID(), fileName: file.name }, file })
    }
    editDraft(seatId, (draft) => ({ ...draft, imageError: [...problems].join(' · '), images: [...draft.images ?? [], ...queue.map(({ image }) => image)] }))
    for (const { image, file } of queue) {
      if (!store.getState().drafts[seatId]?.images?.some((item) => item.id === image.id)) continue
      let result: Partial<DraftImage>
      try {
        const dataBase64 = await readImage(file)
        if (!store.getState().drafts[seatId]?.images?.some((item) => item.id === image.id)) continue
        result = { attachment: await api.uploadAttachment(seatId, { fileName: file.name, mimeType: file.type, dataBase64 }) }
      } catch (failure) {
        result = { error: errorText(failure) }
      }
      editDraft(seatId, (draft) => ({ ...draft, images: draft.images?.map((item) => item.id === image.id ? { ...item, ...result } : item) }))
    }
  }

  async function renameEntry(entry: { kind: 'group' | 'seat'; id: string }, title: string) {
    if (entry.kind === 'group') {
      const next = await api.renameGroup(entry.id, title)
      const groups = store.getState().groups
      if (groups.some((group) => group.id === next.id)) patchTopology({ groups: upsert(groups, next) })
      return
    }
    const next = await api.renameSeat(entry.id, title)
    const seats = store.getState().seats
    const current = seats.find((seat) => seat.id === next.id)
    if (current) patchTopology({ seats: upsert(seats, current.lastSeq > next.lastSeq ? { ...current, title: next.title } : next) })
  }

  async function deleteEntry(entry: { kind: 'workspace' | 'group' | 'seat'; id: string }) {
    const { kind, id } = entry
    if (kind === 'workspace') await api.removeWorkspace(id)
    else if (kind === 'group') await api.deleteGroup(id)
    else await api.deleteSeat(id)
    const { workspaces, groups, seats } = store.getState()
    const removedSeat = kind === 'seat' ? seats.find((seat) => seat.id === id) : undefined
    const singleGroup = groups.find((group) => group.id === removedSeat?.groupId && group.kind === 'single' && seats.filter((seat) => seat.groupId === group.id).length === 1)
    const remainingGroups = groups.filter((group) => !(kind === 'workspace' && group.workspaceId === id) && !(kind === 'group' && group.id === id) && group.id !== singleGroup?.id)
    const remainingIds = new Set(remainingGroups.map((group) => group.id))
    patchTopology({ workspaces: kind === 'workspace' ? workspaces.filter((workspace) => workspace.id !== id) : workspaces,
      groups: remainingGroups, seats: seats.filter((seat) => remainingIds.has(seat.groupId) && !(kind === 'seat' && seat.id === id)) })
    if (kind !== 'workspace' && hasSharedSession(seats.filter(seat => kind === 'group' ? seat.groupId === id : seat.id === id), seats))
      void refresh().catch(reportError)
    if (kind === 'group' && groups.some(group => group.id === id && group.formationRunId)) void refreshFormations().catch(reportError)
  }

  function selectWorkspace(workspaceId: string) {
    const state = store.getState()
    if (state.workspaceId === workspaceId) return
    store.setState({ workspaceId })
    selectSeat(state.seats.find((seat) => seat.workspaceId === workspaceId &&
      !seat.archived && state.groups.some((group) => group.id === seat.groupId && !group.archived))?.id ?? '')
  }

  async function refresh(preferredWorkspace?: string, preferredSeat?: string, includeFormations = false) {
    const version = ++bootVersion
    const incomingPreferencesVersion = preferencesVersion
    try {
      const data = await api.bootstrap()
      if (version !== bootVersion) return false
      if (data.protocolVersion !== WORKBENCH_PROTOCOL_VERSION) throw new Error(`网关协议 ${data.protocolVersion} 与工作台版本不兼容`)
      const state = store.getState()
      const groups = data.groups.map((group) => ({ ...group, archived: archiveChanges.get(group.id) ?? group.archived }))
      let workspaceId = [preferredWorkspace, state.workspaceId].find((id) => data.workspaces.some((workspace) => workspace.id === id))
        ?? data.workspaces[0]?.id ?? ''
      const seats = data.seats.map((seat) => {
        const existing = state.seats.find((entry) => entry.id === seat.id)
        return existing && existing.lastSeq > seat.lastSeq ? existing : seat
      })
      const activeGroupIds = new Set(groups.filter((group) => !group.archived).map((group) => group.id))
      const active = seats.filter((seat) => !seat.archived && activeGroupIds.has(seat.groupId))
      const available = active.filter((seat) => seat.workspaceId === workspaceId)
      const selected = active.find((seat) => seat.id === preferredSeat) ?? available.find((seat) => seat.id === state.seatId)
        ?? available[0] ?? (state.seatId && !preferredWorkspace ? active[0] : undefined)
      if (selected) workspaceId = selected.workspaceId
      const transcripts = Object.fromEntries(Object.entries(state.transcripts).filter(([id]) => seats.some((seat) => seat.id === id)))
      const drafts = Object.fromEntries(Object.entries(state.drafts).filter(([id]) => seats.some((seat) => seat.id === id)))
      const outgoing = Object.fromEntries(Object.entries(state.outgoing).filter(([id]) => seats.some((seat) => seat.id === id)))
      const useServerPreferences = incomingPreferencesVersion === preferencesVersion && !state.preferencesCheck
      if (useServerPreferences) {
        savedPreferences = data.preferences
        savedTheme = data.preferences.theme
      }
      const preferences = useServerPreferences
        ? mergePreferencePatch(mergePreferencePatch(savedPreferences, savingPreferences), queuedPreferences) : state.preferences
      const theme = useServerPreferences ? preferences.theme : state.theme
      const legacyPermissions = Object.fromEntries(seats.filter((seat) => !seat.permissionMode)
        .map((seat) => [seat.id, state.legacyPermissions[seat.id] ?? preferences.defaultPermissionMode]))
      store.setState({ workspaces: data.workspaces, groups, seats, targets: data.targets,
        workspaceId, transcripts, drafts, outgoing, legacyPermissions, bootstrapReady: true, bootstrapError: '',
        preferences, theme })
      selectSeat(selected?.id ?? '')
      if (!preloadedSettings) {
        preloadedSettings = true
        void settings.preload()
      }
      if (includeFormations || data.groups.some((group) => group.formationRunId)) await refreshFormations().catch(reportError)
      return true
    } catch (error) {
      if (version === bootVersion) store.setState({ bootstrapError: errorText(error) })
      return false
    }
  }

  const ws = createWsClient({
    url: socketUrl,
    onState(connection) {
      if (connection === 'reconnecting') resumeBootstrap = true
      store.setState({ connection })
    },
    onOpen() {
      void checkPreferences()
      flushPreferences()
      subscribe(store.getState().seatId)
      for (const [terminalId, channel] of terminalChannels) {
        ws.send({ type: 'terminal.attach', terminalId })
        channel.onAttach()
      }
      if (resumeBootstrap) void refresh()
      resumeBootstrap = false
    },
    onMessage(message) {
      switch (message.type) {
        case 'seat.event': receiveEvent(message.event); break
        case 'seat.snapshot': receiveSnapshot(message); break
        case 'targets.updated': store.setState({ targets: message.targets }); break
        case 'terminal.output':
        case 'terminal.exit': terminalChannels.get(message.terminalId)?.onMessage(message); break
        case 'error': reportError(message.message); break
      }
    },
    onError: reportError,
  })

  function reconcileSend(seat: WorkbenchSeatSession, receipt: WorkbenchCommandReceipt) {
    store.setState((state) => ({ seats: state.seats.map((existing) =>
      existing.id === seat.id && existing.lastSeq <= seat.lastSeq ? seat : existing) }))
    updateTranscript(seat.id, (transcript) => ({ ...transcript, receipts: upsertReceipt(transcript.receipts, receipt) }))
  }
  const outgoing = createOutgoing(store, api, ({ seat, receipt }) => reconcileSend(seat, receipt), receiveSnapshot)

  return {
    store, api, settings, outgoing, refresh, refreshFormations, syncFormationView, reportError, selectWorkspace, selectSeat, setPreferences, checkPreferences, editDraft, addImages, archiveGroup, renameEntry, deleteEntry,
    async archiveSeat(seatId: string, archived: boolean) {
      const updated = await api.archiveSeat(seatId, archived)
      patchTopology({ seats: upsert(store.getState().seats, updated) })
    },
    pinLegacyPermission(seatId: string) {
      store.setState((state) => state.legacyPermissions[seatId] ? state : {
        legacyPermissions: { ...state.legacyPermissions, [seatId]: state.preferences.defaultPermissionMode },
      })
    },
    saveWorkspace(workspace: WorkbenchWorkspace, select = true) {
      patchTopology({ workspaces: upsert(store.getState().workspaces, workspace) }, select ? workspace.id : undefined)
    },
    saveWorkspaces(workspaces: WorkbenchWorkspace[]) {
      patchTopology({ workspaces: workspaces.reduce(upsert, store.getState().workspaces) })
    },
    saveSession(group: WorkbenchThreadGroup, seat: WorkbenchSeatSession, select = true) {
      const state = store.getState()
      const patch = { groups: upsert(state.groups, group), seats: upsert(state.seats, seat) }
      if (select) patchTopology(patch, seat.workspaceId, seat.id)
      else {
        bootVersion++
        store.setState(patch)
      }
      if (!seat.permissionMode) store.setState({ legacyPermissions: { ...store.getState().legacyPermissions, [seat.id]: state.preferences.defaultPermissionMode } })
    },
    start() {
      const version = ++startupVersion
      if (formationTimer) clearTimeout(formationTimer)
      const authentication = prepareAuthentication?.()
      function connect() {
        if (version !== startupVersion) return
        resumeBootstrap = false
        void refresh()
        ws.start()
        scheduleFormationView(version)
      }
      if (!authentication) {
        connect()
        return
      }
      ws.stop()
      store.setState({ connection: 'connecting', bootstrapError: '' })
      void authentication.then(connect, (error: unknown) => {
        if (version === startupVersion) store.setState({ connection: 'offline', bootstrapError: errorText(error) })
      })
    },
    stop() {
      startupVersion++
      if (formationTimer) clearTimeout(formationTimer)
      formationTimer = undefined
      observedFormationSeat = ''
      bootVersion++
      formationVersion++
      for (const timer of gapTimers.values()) clearTimeout(timer)
      gapTimers.clear()
      outgoing.stop()
      ws.stop()
    },
    reconcileSend,
    reconcileReceipt(seatId: string, receipt: WorkbenchCommandReceipt) {
      updateTranscript(seatId, (transcript) => ({ ...transcript, receipts: upsertReceipt(transcript.receipts, receipt) }))
      void outgoing.refreshDelivery(seatId, true)
      store.setState((state) => {
        const draft = state.drafts[seatId]
        return draft?.error ? { drafts: { ...state.drafts, [seatId]: { ...draft, error: '' } } } : state
      })
    },
    attachTerminal(terminalId: string, onMessage: (message: TerminalMessage) => void, onAttach: () => void) {
      terminalChannels.set(terminalId, { onMessage, onAttach })
      if (ws.send({ type: 'terminal.attach', terminalId })) onAttach()
      return () => {
        terminalChannels.delete(terminalId)
        ws.send({ type: 'terminal.detach', terminalId })
      }
    },
    terminalInput: (terminalId: string, data: string) => ws.send({ type: 'terminal.input', terminalId, data }),
    resizeTerminal: (terminalId: string, columns: number, rows: number) =>
      ws.send({ type: 'terminal.resize', terminalId, columns, rows }),
  }
}

export type Workbench = ReturnType<typeof createWorkbench>
