// @vitest-environment jsdom

import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterAll, afterEach, beforeAll, expect, it, vi } from 'vitest'
import type { WorkbenchBootstrapResponse, WorkbenchFormationSummary, WorkbenchImageAttachment, WorkbenchProviderKind } from '../../../Source/Workbench/Contracts/workbench.v1'
import indexHtml from '../index.html?raw'
import { App } from './App'
import { ApiError, createApi } from './lib/api'
import { fontStorageKey } from './lib/font'
import { defaultShortcuts, mergePreferencePatch } from './lib/preferences'
import type { WorkbenchApi } from './lib/api'
import { formationMembers } from './components/FormationSeats'
import { TypewriterMarkdown } from './components/TypewriterMarkdown'
import type { WorkbenchEcosystemResponse as EcosystemResponse, WorkbenchPlan, WorkbenchSendMessageResponse } from './types/workbench'
import { createWorkbench } from './store/workbenchStore'
import { emptyTranscript } from './store/transcript'
import { bootstrap, event, group, item, otherSeat, seat, target, timestamp, workspace } from './test/fixtures'
import { TestSocket } from './test/TestSocket'

const dialogPrototype = HTMLDialogElement.prototype
const originalDialogMethods = ['showModal', 'close'].map((name) => [name, Object.getOwnPropertyDescriptor(dialogPrototype, name)] as const)
beforeAll(() => {
  Object.defineProperties(dialogPrototype, {
    showModal: { configurable: true, value(this: HTMLDialogElement) { this.open = true } },
    close: { configurable: true, value(this: HTMLDialogElement) { this.open = false } },
  })
})
afterAll(() => {
  for (const [name, descriptor] of originalDialogMethods) {
    if (descriptor) Object.defineProperty(dialogPrototype, name, descriptor)
    else Reflect.deleteProperty(dialogPrototype, name)
  }
})
afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  TestSocket.connections = []
  delete window.__WORKBENCH_CONFIG__
  window.localStorage.clear()
  for (const property of ['--font-sans', '--mono', '--font-size']) document.documentElement.style.removeProperty(property)
  delete document.documentElement.dataset.theme
})

function openWorkbench(data: WorkbenchBootstrapResponse = bootstrap, api: Partial<WorkbenchApi> = {}) {
  let preferences = data.preferences
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => data,
    savePreferences: async (patch) => (preferences = mergePreferencePatch(preferences, patch)), ...api }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({ ...data, workspaceId: data.workspaces[0]?.id ?? '', seatId: data.seats[0]?.id ?? '',
    bootstrapReady: true, connection: 'online' })
  return workbench
}

function sidebar() {
  return within(screen.getByRole('complementary', { name: '工作区与会话' }))
}

it('shows context in the default inspector tab and follows the selected seat and latest reported window', async () => {
  vi.stubGlobal('WebSocket', TestSocket)
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap,
    gitStatus: async () => ({ workspaceId: workspace.id, rootPath: workspace.rootPath, isGitRepository: false,
      isEmptyRepo: false, branch: '', headSha: '', fileList: [] }) }, () => 'ws://127.0.0.1/ws/v1')
  render(<App workbench={workbench} />)
  const socket = TestSocket.connections[0]
  await act(async () => socket.open())
  fireEvent.click(screen.getByRole('button', { name: 'Git Diff' }))
  const meter = within(await screen.findByRole('region', { name: '上下文' }))
  expect(meter.getByText('暂无数据')).toBeTruthy()
  act(() => socket.receive({ type: 'seat.event', event: event(1, 'context.updated',
    { usedTokens: 426000, windowTokens: 1000000, usedPercentage: 42.6 }, '') }))
  expect(meter.getByText('426K / 1M tokens')).toBeTruthy()
  expect(meter.getByText('43%')).toBeTruthy()
  fireEvent.click(meter.getByRole('button', { name: '上下文明细' }))
  expect(meter.getByText('剩余空间')).toBeTruthy()
  expect(meter.getByTitle('574,000 tokens')).toBeTruthy()
  fireEvent.click(screen.getByRole('tab', { name: '会话' }))
  act(() => socket.receive({ type: 'seat.snapshot', seat, items: [], receipts: [], watermarkSeq: 2,
    deliveryUnknownPending: false, contextUsage: { usedPercentage: 7 } }))
  expect(meter.getByRole('progressbar')).toHaveProperty('value', 7)
  act(() => workbench.selectSeat(otherSeat.id))
  const otherMeter = within(screen.getByRole('region', { name: '上下文' }))
  expect(otherMeter.getByText('暂无数据')).toBeTruthy()
  expect(otherMeter.queryByRole('progressbar')).toBeNull()
})

it('loads native categories only when expanded and discards them on a seat switch', async () => {
  const claude = { ...seat, provider: 'claude' as const, externalSessionId: 'native-claude' }
  const contextUsage = vi.fn<WorkbenchApi['contextUsage']>(async () => ({ usage: { usedTokens: 400, windowTokens: 1000,
    usedPercentage: 40, details: [{ group: '占用分类', name: 'MCP tools', tokens: 35 },
      { group: 'MCP 工具', name: '示例工具', tokens: 35 }] } }))
  const workbench = openWorkbench({ ...bootstrap, seats: [claude, otherSeat] }, { contextUsage })
  render(<App workbench={workbench} />)
  fireEvent.click(screen.getByRole('button', { name: 'Git Diff' }))
  const meter = within(await screen.findByRole('region', { name: '上下文' }))
  expect(contextUsage).not.toHaveBeenCalled()
  fireEvent.click(meter.getByRole('button', { name: '上下文明细' }))
  expect(await meter.findByText('3.5%')).toBeTruthy()
  expect(contextUsage).toHaveBeenCalledExactlyOnceWith(claude.id)
  fireEvent.click(meter.getByText('MCP 工具 · 1'))
  expect(meter.getByText('示例工具')).toBeTruthy()
  act(() => workbench.selectSeat(otherSeat.id))
  expect(within(screen.getByRole('region', { name: '上下文' })).queryByText('示例工具')).toBeNull()
})

it('renders the latest plan above the composer and isolates snapshots and updates by seat', async () => {
  vi.stubGlobal('WebSocket', TestSocket)
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap }, () => 'ws://127.0.0.1/ws/v1')
  const firstPlan: WorkbenchPlan = { turnId: 'turn', steps: [
    { id: 'review', text: 'Inspect the project', status: 'in_progress' }, { id: 'test', text: 'Run the tests', status: 'pending' },
  ] }
  const completed: WorkbenchPlan = { ...firstPlan, steps: firstPlan.steps.map((step) => ({ ...step, status: 'completed' })) }
  render(<App workbench={workbench} />)
  const socket = TestSocket.connections[0]
  await act(async () => socket.open())
  expect(screen.queryByRole('region', { name: '计划' })).toBeNull()
  act(() => socket.receive({ type: 'seat.snapshot', seat: { ...seat, running: true, activeTurnId: 'turn' }, items: [],
    receipts: [{ clientRequestId: 'plan-request', seatId: seat.id, turnId: 'turn', state: 'active', errorMessage: '', seq: 0, updatedAt: timestamp }],
    watermarkSeq: 0, deliveryUnknownPending: false }))
  act(() => socket.receive({ type: 'seat.event', event: event(1, 'plan.updated', { ...firstPlan }, '') }))
  const card = screen.getByRole('region', { name: '计划' })
  expect(card.closest('.timeline')?.nextElementSibling?.classList.contains('composer-region')).toBe(true)
  expect(within(card).getByText('Inspect the project').closest('li')?.getAttribute('aria-current')).toBe('step')

  fireEvent.click(sidebar().getByRole('button', { name: 'Second seat' }))
  expect(screen.queryByRole('region', { name: '计划' })).toBeNull()
  act(() => socket.receive({ type: 'seat.snapshot', seat: otherSeat, items: [], receipts: [], watermarkSeq: 4,
    deliveryUnknownPending: false, plan: { turnId: 'other-turn', steps: [{ id: 'prepare', text: 'Prepare another seat', status: 'pending' }] } }))
  expect(within(screen.getByRole('region', { name: '计划' })).getByText('Prepare another seat')).toBeTruthy()
  fireEvent.click(sidebar().getByRole('button', { name: seat.title }))
  expect(within(screen.getByRole('region', { name: '计划' })).getByText('Inspect the project')).toBeTruthy()

  act(() => socket.receive({ type: 'seat.snapshot', seat, items: [], receipts: [], watermarkSeq: 3, deliveryUnknownPending: false, plan: completed }))
  act(() => socket.receive({ type: 'seat.event', event: event(2, 'plan.updated', { ...firstPlan }, '') }))
  expect(within(screen.getByRole('region', { name: '计划' })).getByText('2/2')).toBeTruthy()
  act(() => socket.receive({ type: 'seat.event', event: event(4, 'plan.updated', { turnId: 'turn', steps: [] }, '') }))
  expect(screen.queryByRole('region', { name: '计划' })).toBeNull()
  expect(workbench.store.getState().transcripts[otherSeat.id].plan?.turnId).toBe('other-turn')
})

it('submits a native selection and private custom answer through the question card', async () => {
  const answerUserInput = vi.fn<WorkbenchApi['answerUserInput']>(async () => {})
  const running = { ...seat, running: true, activeTurnId: 'turn' }
  const workbench = openWorkbench({ ...bootstrap, seats: [running, otherSeat] }, { answerUserInput })
  const request = item('', { kind: 'userInput', status: 'pending', itemId: 'input:test', userInput: { followUp: false, questions: [
    { id: 'mode', header: '模式', question: '选择执行方式', options: [{ label: '分步执行', description: '逐项确认' }], isOther: false, isSecret: false },
    { id: 'value', header: '', question: '附加信息', options: [], isOther: false, isSecret: true },
  ] } })
  workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [request] } } })
  render(<App workbench={workbench} />)
  const card = within(screen.getByRole('article', { name: 'Agent 提问' }))
  const submit = card.getByRole('button', { name: '提交答案' })
  expect(submit).toHaveProperty('disabled', true)
  fireEvent.click(card.getByRole('radio', { name: /分步执行/ }))
  const secret = card.getByLabelText('附加信息')
  expect(secret).toHaveProperty('type', 'password')
  fireEvent.change(secret, { target: { value: 'private input' } })
  fireEvent.click(submit)
  expect(await card.findByText('已提交')).toBeTruthy()
  expect(answerUserInput).toHaveBeenCalledExactlyOnceWith(seat.id, 'input:test', { answers: { mode: '分步执行', value: 'private input' } })
  expect(card.queryByLabelText('附加信息')).toBeNull()
})

it('lets a non-native Agent ask for another answer and keeps the composer paused until dismissing or answering', async () => {
  const answerUserInput = vi.fn<WorkbenchApi['answerUserInput']>(async () => {})
  const claude = { ...seat, provider: 'claude' as const }
  const workbench = openWorkbench({ ...bootstrap, seats: [claude, otherSeat] }, { answerUserInput })
  const request = item('', { kind: 'userInput', status: 'pending', itemId: 'input:follow-up', userInput: { followUp: true, questions: [
    { id: 'mode', header: '模式', question: '选择执行方式', options: [{ label: '分步执行', description: '' }], isOther: true, isSecret: false },
  ] } })
  workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [request] } } })
  render(<App workbench={workbench} />)
  const card = within(screen.getByRole('article', { name: 'Agent 提问' }))
  const composer = screen.getByRole('textbox', { name: '消息内容' })
  fireEvent.change(composer, { target: { value: 'keep my draft' } })
  expect(screen.getByRole('button', { name: '发送' })).toHaveProperty('disabled', true)
  fireEvent.click(card.getByRole('radio', { name: '其他（自定义）' }))
  expect(card.getByRole('textbox', { name: '选择执行方式' })).toBeTruthy()
  fireEvent.click(card.getByRole('button', { name: '跳过提问' }))
  expect(await card.findByText('提问已结束')).toBeTruthy()
  expect(answerUserInput).toHaveBeenCalledExactlyOnceWith(seat.id, 'input:follow-up', { dismiss: true })
  act(() => workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [{ ...request, status: 'cancelled' }] } } }))
  expect(screen.getByRole('button', { name: '发送' })).toHaveProperty('disabled', false)
  expect(composer).toHaveProperty('value', 'keep my draft')
})

it('persists both themes and synchronizes them with the WebView2 title bar', () => {
  const postMessage = vi.fn()
  vi.stubGlobal('chrome', { webview: { postMessage } })
  const workbench = openWorkbench()
  const view = render(<App workbench={workbench} />)
  expect(document.documentElement.dataset.theme).toBe('dark')
  expect(postMessage).toHaveBeenCalledWith({ type: 'theme', theme: 'dark' })
  fireEvent.click(sidebar().getByRole('button', { name: '切换至浅色主题' }))
  expect(document.documentElement.dataset.theme).toBe('light')
  expect(window.localStorage.getItem('workbench.theme')).toBe('light')
  expect(postMessage).toHaveBeenLastCalledWith({ type: 'theme', theme: 'light' })
  view.unmount()
  render(<App workbench={workbench} />)
  expect(document.documentElement.dataset.theme).toBe('light')
  expect(sidebar().getByRole('button', { name: '切换至深色主题' })).toBeTruthy()
})

it('paints the injected theme and sends it first on a fresh origin before bootstrap returns', async () => {
  const postMessage = vi.fn()
  vi.stubGlobal('chrome', { webview: { postMessage } })
  window.__WORKBENCH_CONFIG__ = { theme: 'light' }
  window.localStorage.clear()
  document.documentElement.dataset.theme = 'dark'

  const page = new DOMParser().parseFromString(indexHtml, 'text/html')
  const earlyScript = page.getElementById('workbench-theme-bootstrap')?.textContent
  expect(earlyScript).toBeTruthy()
  new Function('window', 'document', earlyScript!)(window, document)
  expect(document.documentElement.dataset.theme).toBe('light')
  expect(window.localStorage.getItem('workbench.theme')).toBeNull()
  expect(postMessage).not.toHaveBeenCalled()

  let finishBootstrap!: (data: WorkbenchBootstrapResponse) => void
  const response = new Promise<WorkbenchBootstrapResponse>((resolve) => { finishBootstrap = resolve })
  const workbench = openWorkbench(bootstrap, { bootstrap: () => response })
  vi.mocked(workbench.start).mockImplementation(() => { void workbench.refresh() })
  render(<App workbench={workbench} />)
  expect(document.documentElement.dataset.theme).toBe('light')
  expect(postMessage).toHaveBeenNthCalledWith(1, { type: 'theme', theme: 'light' })

  await act(async () => { finishBootstrap({ ...bootstrap, preferences: { ...bootstrap.preferences, theme: 'light' } }); await response })
  expect(document.documentElement.dataset.theme).toBe('light')
  expect(window.localStorage.getItem('workbench.theme')).toBe('light')
  expect(postMessage.mock.calls).toEqual([[{ type: 'theme', theme: 'light' }]])
})

it('restores the server theme and keeps a local choice when an older bootstrap completes', async () => {
  const postMessage = vi.fn()
  vi.stubGlobal('chrome', { webview: { postMessage } })
  const savePreferences = vi.fn<WorkbenchApi['savePreferences']>(async (patch) => ({ ...bootstrap.preferences, ...patch }))
  const light = { ...bootstrap, preferences: { ...bootstrap.preferences, theme: 'light' as const } }
  let finishBootstrap!: (value: WorkbenchBootstrapResponse) => void
  const delayedBootstrap = new Promise<WorkbenchBootstrapResponse>((resolve) => { finishBootstrap = resolve })
  const bootstrapApi = vi.fn<WorkbenchApi['bootstrap']>()
    .mockResolvedValueOnce(light)
    .mockReturnValueOnce(delayedBootstrap)
  const workbench = openWorkbench(bootstrap, { bootstrap: bootstrapApi, savePreferences })
  render(<App workbench={workbench} />)
  expect(document.documentElement.dataset.theme).toBe('dark')
  await act(async () => { await workbench.refresh() })
  expect(document.documentElement.dataset.theme).toBe('light')
  expect(window.localStorage.getItem('workbench.theme')).toBe('light')
  expect(postMessage).toHaveBeenLastCalledWith({ type: 'theme', theme: 'light' })
  expect(savePreferences).not.toHaveBeenCalled()

  const pending = workbench.refresh()
  fireEvent.click(sidebar().getByRole('button', { name: '切换至深色主题' }))
  expect(document.documentElement.dataset.theme).toBe('dark')
  expect(savePreferences).toHaveBeenCalledExactlyOnceWith({ theme: 'dark' })
  await act(async () => { finishBootstrap(light); await pending })
  expect(document.documentElement.dataset.theme).toBe('dark')
  expect(postMessage).toHaveBeenLastCalledWith({ type: 'theme', theme: 'dark' })
})

it('keeps an ambiguous theme marked unconfirmed and allows an authoritative retry', async () => {
  const savePreferences = vi.fn<WorkbenchApi['savePreferences']>().mockRejectedValue(new TypeError('Failed to fetch'))
  const preferences = vi.fn<WorkbenchApi['preferences']>().mockRejectedValueOnce(new TypeError('Gateway unreachable'))
    .mockResolvedValueOnce(bootstrap.preferences)
  const workbench = openWorkbench(bootstrap, { savePreferences, preferences })
  workbench.store.setState({ connection: 'offline' })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '切换至浅色主题' }))
  await waitFor(() => expect(savePreferences).toHaveBeenCalledWith({ theme: 'light' }))
  expect(await screen.findByText('设置待核对 · Gateway unreachable')).toBeTruthy()
  expect(window.localStorage.getItem('workbench.theme')).toBe('light')
  expect(screen.queryByText(/已恢复原值/)).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: '重新核对' }))
  expect(await screen.findByText('已从服务端核对最新设置')).toBeTruthy()
  expect(window.localStorage.getItem('workbench.theme')).toBe('dark')
})

it('archives a group, selects the next seat, restores the group and confirms permanent deletion', async () => {
  const single = { ...group, id: 'single', kind: 'single' as const, title: seat.title }
  const next = { ...group, id: 'next', kind: 'single' as const, title: otherSeat.title }
  const data = { ...bootstrap, groups: [single, next], seats: [{ ...seat, groupId: single.id }, { ...otherSeat, groupId: next.id }] }
  const archiveGroup = vi.fn<WorkbenchApi['archiveGroup']>(async (id, archived) => {
    const group = data.groups.find((entry) => entry.id === id)!
    group.archived = archived
    data.groups = [...data.groups]
    return group
  })
  const deleteGroup = vi.fn<WorkbenchApi['deleteGroup']>(async (id) => {
    data.groups = data.groups.filter((group) => group.id !== id)
    data.seats = data.seats.filter((seat) => seat.groupId !== id)
  })
  const workbench = openWorkbench(data, { archiveGroup, deleteGroup })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '归档 First seat' }))
  await waitFor(() => expect(workbench.store.getState().seatId).toBe(otherSeat.id))
  expect(archiveGroup).toHaveBeenCalledWith(single.id, true)
  expect(sidebar().queryByText('已归档')).toBeNull()
  fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
  const settings = within(await screen.findByRole('dialog', { name: '设置' }))
  fireEvent.click(settings.getByRole('button', { name: '已归档的聊天' }))
  const search = settings.getByRole('searchbox', { name: '搜索已归档的聊天' })
  fireEvent.change(search, { target: { value: 'unknown' } })
  expect(settings.getByText('没有匹配的归档聊天')).toBeTruthy()
  fireEvent.change(search, { target: { value: workspace.name } })
  const restore = settings.getByRole('button', { name: '恢复 First seat' })
  await waitFor(() => expect(restore).toHaveProperty('disabled', false))
  fireEvent.click(restore)
  await waitFor(() => expect(sidebar().getByRole('button', { name: 'First seat' })).toBeTruthy())
  expect(archiveGroup).toHaveBeenCalledWith(single.id, false)
  fireEvent.click(settings.getByRole('button', { name: '关闭' }))
  await waitFor(() => expect(sidebar().getByRole('button', { name: '归档 First seat' })).toHaveProperty('disabled', false))
  fireEvent.click(sidebar().getByRole('button', { name: '归档 First seat' }))
  fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
  const reopened = within(await screen.findByRole('dialog', { name: '设置' }))
  fireEvent.click(reopened.getByRole('button', { name: '已归档的聊天' }))
  const remove = await reopened.findByRole('button', { name: '永久删除 First seat' })
  await waitFor(() => expect(remove).toHaveProperty('disabled', false))
  fireEvent.click(remove)
  expect(deleteGroup).not.toHaveBeenCalled()
  fireEvent.click(reopened.getByRole('button', { name: '确认永久删除' }))
  await waitFor(() => expect(deleteGroup).toHaveBeenCalledExactlyOnceWith(single.id))
  await waitFor(() => expect(workbench.store.getState().groups).toEqual([next]))
})

it('archives and restores one formation session while retaining whole-formation archive', async () => {
  const archivedGroup = { ...group, archived: true }
  let currentGroup = group
  let currentSeat = { ...seat, archived: false }
  const archiveGroup = vi.fn<WorkbenchApi['archiveGroup']>(async () => (currentGroup = archivedGroup))
  const archiveSeat = vi.fn<WorkbenchApi['archiveSeat']>(async (_, archived) => (currentSeat = { ...currentSeat, archived }))
  const workbench = openWorkbench(bootstrap, { archiveGroup, archiveSeat,
    bootstrap: async () => ({ ...bootstrap, groups: [currentGroup], seats: [currentSeat, otherSeat] }) })
  render(<App workbench={workbench} />)
  expect(sidebar().getByRole('button', { name: '重命名 First seat' })).toBeTruthy()
  fireEvent.click(sidebar().getByRole('button', { name: '归档 First seat' }))
  await waitFor(() => expect(sidebar().queryByRole('button', { name: 'First seat' })).toBeNull())
  expect(sidebar().getByRole('button', { name: 'Second seat' })).toBeTruthy()
  expect(archiveSeat).toHaveBeenCalledExactlyOnceWith(seat.id, true)
  expect(archiveGroup).not.toHaveBeenCalled()
  fireEvent.click(sidebar().getByRole('button', { name: '已归档的聊天' }))
  fireEvent.click(await screen.findByRole('button', { name: '恢复 First seat' }))
  await waitFor(() => expect(archiveSeat).toHaveBeenLastCalledWith(seat.id, false))
  fireEvent.click(within(screen.getByRole('dialog', { name: '设置' })).getByRole('button', { name: '关闭' }))
  await waitFor(() => expect(sidebar().getByRole('button', { name: 'First seat' })).toBeTruthy())
  fireEvent.click(sidebar().getByRole('button', { name: '归档 Review team' }))
  expect(archiveGroup).toHaveBeenCalledExactlyOnceWith(group.id, true)
  await waitFor(() => expect(sidebar().queryByRole('button', { name: 'First seat' })).toBeNull())
})

it('creates and selects the directory returned by the native folder picker', async () => {
  const added = { ...workspace, id: 'picked', name: 'Picked', rootPath: 'C:\\Picked' }
  const pickFolder = vi.fn<WorkbenchApi['pickFolder']>(async () => ({ supported: true, cancelled: false, path: added.rootPath }))
  const addWorkspace = vi.fn<WorkbenchApi['addWorkspace']>(async () => added)
  const workbench = openWorkbench(bootstrap, { pickFolder, addWorkspace, bootstrap: async () => ({ ...bootstrap, workspaces: [workspace, added] }) })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '添加工作区' }))
  await waitFor(() => expect(workbench.store.getState().workspaceId).toBe(added.id))
  expect(addWorkspace).toHaveBeenCalledExactlyOnceWith(added.rootPath)
  expect(screen.queryByRole('dialog')).toBeNull()
})

it('returns quietly when folder selection is cancelled', async () => {
  const pickFolder = vi.fn<WorkbenchApi['pickFolder']>(async () => ({ supported: true, cancelled: true }))
  const addWorkspace = vi.fn<WorkbenchApi['addWorkspace']>()
  render(<App workbench={openWorkbench(bootstrap, { pickFolder, addWorkspace })} />)
  const add = sidebar().getByRole('button', { name: '添加工作区' }) as HTMLButtonElement
  fireEvent.click(add)
  await waitFor(() => expect(add.disabled).toBe(false))
  expect(pickFolder).toHaveBeenCalledTimes(1)
  expect(addWorkspace).not.toHaveBeenCalled()
  expect(screen.queryByRole('dialog')).toBeNull()
})

it('opens the manual dialog when native picking is unavailable and fills it when browsing is supported', async () => {
  const pickFolder = vi.fn<WorkbenchApi['pickFolder']>()
    .mockResolvedValueOnce({ supported: false, cancelled: false })
    .mockResolvedValueOnce({ supported: true, cancelled: false, path: 'C:\\Browse' })
  render(<App workbench={openWorkbench(bootstrap, { pickFolder })} />)
  fireEvent.click(sidebar().getByRole('button', { name: '添加工作区' }))
  const dialog = within(await screen.findByRole('dialog', { name: '添加工作区' }))
  fireEvent.click(dialog.getByRole('button', { name: '浏览文件夹' }))
  await waitFor(() => expect(dialog.getByRole('textbox', { name: '工作区目录' })).toHaveProperty('value', 'C:\\Browse'))
})

it('scopes the inspector to the current seat, opens a linked child across projects and keeps the sidebar filters', async () => {
  const secondWorkspace = { ...workspace, id: 'second-workspace', name: 'Second project' }
  const secondGroup = { ...group, id: 'second-group', workspaceId: secondWorkspace.id, title: 'Second team' }
  const secondSeat = { ...otherSeat, running: true, workspaceId: secondWorkspace.id, groupId: secondGroup.id }
  const subagents = vi.fn<WorkbenchApi['subagents']>(async (seatId) => ({ seatId, runningCount: seatId === seat.id ? 1 : 0, totalCount: 1, updatedAt: timestamp,
    cards: seatId === seat.id ? [{ id: 'r1', source: 'relay', state: 'running', title: 'Child on first seat', provider: 'claude', avatarUrl: '/avatars/claude.png', agentName: 'Claude',
      stage: '执行中', detail: 'Reviewing', progressNow: '检查回报解析', outputPreview: 'First preview', seatId: secondSeat.id, startedAt: timestamp, updatedAt: timestamp }] :
      [{ id: 's1', source: 'native', state: 'completed', title: 'Child on second seat', agentName: 'Codex', stage: '完成', detail: '', startedAt: timestamp, updatedAt: timestamp }] }))
  const gitStatus = vi.fn<WorkbenchApi['gitStatus']>(async (workspaceId) => ({ workspaceId, rootPath: workspace.rootPath,
    isGitRepository: false, isEmptyRepo: false, branch: '', headSha: '', fileList: [] }))
  const subagentContext = vi.fn<WorkbenchApi['subagentContext']>(async (seatId, id) => ({
    card: { id, source: 'relay', state: 'running', title: 'Child on first seat', provider: 'claude', agentName: 'Claude',
      stage: '执行中', detail: '原始提示', seatId: secondSeat.id, updatedAt: timestamp, startedAt: timestamp },
    items: [item('**First preview**', { seatId, itemId: 'child-answer' })], sourceLabel: 'Relay 子代理', updatedAt: timestamp,
  }))
  const workbench = openWorkbench({ ...bootstrap, workspaces: [workspace, secondWorkspace], groups: [group, secondGroup], seats: [seat, secondSeat] },
    { subagents, gitStatus, subagentContext })
  render(<App workbench={workbench} />)
  expect(sidebar().queryByText('Child on first seat')).toBeNull()
  expect(subagents).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: 'Git Diff' }))
  const inspector = within(screen.getByRole('complementary', { name: '会话检视' }))
  expect(await inspector.findByText('当前目录未初始化 Git')).toBeTruthy()
  fireEvent.click(inspector.getByRole('tab', { name: '子智能体' }))
  const child = await inspector.findByRole('button', { name: 'Child on first seat' })
  expect(child.querySelector('img')?.getAttribute('src')).toBe('/avatars/claude.png')
  expect(within(child).getByText('检查回报解析')).toBeTruthy()
  expect(inspector.queryByText('First preview')).toBeNull()
  fireEvent.click(child)
  const drawer = within(await screen.findByRole('dialog', { name: 'Child on first seat' }))
  expect(await drawer.findByText('First preview')).toHaveProperty('tagName', 'STRONG')
  expect(drawer.getByText('Relay 子代理')).toBeTruthy()
  expect(subagentContext).toHaveBeenCalledExactlyOnceWith(seat.id, 'r1')
  fireEvent.click(drawer.getByRole('button', { name: '打开会话 Child on first seat' }))
  expect(workbench.store.getState().workspaceId).toBe(secondWorkspace.id)
  expect(inspector.queryByText('Child on first seat')).toBeNull()
  expect(await inspector.findByText('Child on second seat')).toBeTruthy()
  expect(subagents.mock.calls).toEqual([[seat.id], [secondSeat.id]])
  fireEvent.click(sidebar().getByRole('button', { name: '运行中' }))
  expect(sidebar().queryByRole('button', { name: 'First seat' })).toBeNull()
  expect(sidebar().getByRole('button', { name: 'Second seat' }).getAttribute('aria-current')).toBe('page')
  fireEvent.click(sidebar().getByRole('button', { name: '全部' }))
  fireEvent.change(sidebar().getByRole('searchbox'), { target: { value: 'second team' } })
  expect(sidebar().queryByRole('button', { name: 'First seat' })).toBeNull()
  expect(sidebar().getByRole('button', { name: 'Second seat' })).toBeTruthy()
  act(() => workbench.store.setState({ connection: 'reconnecting' }))
  expect(inspector.getByText('等待网关连接')).toBeTruthy()
  expect(inspector.queryByText('Child on second seat')).toBeNull()
})

it('shows an idle formation member without counting it as running or completed', async () => {
  const subagents: WorkbenchApi['subagents'] = async (seatId) => ({
    seatId, runningCount: 1, totalCount: 2, updatedAt: timestamp,
    cards: [
      { id: 'formation:running', source: 'formation', state: 'running', title: 'Working teammate', agentName: 'Codex',
        stage: '执行中', detail: '', startedAt: timestamp, updatedAt: timestamp },
      { id: 'formation:idle', source: 'formation', state: 'idle', title: 'Idle teammate', agentName: 'Cursor',
        stage: '空闲', detail: '', startedAt: timestamp, updatedAt: timestamp },
    ],
  })
  const gitStatus: WorkbenchApi['gitStatus'] = async (workspaceId) => ({
    workspaceId, rootPath: workspace.rootPath, isGitRepository: false, isEmptyRepo: false, branch: '', headSha: '', fileList: [],
  })
  const subagentContext: WorkbenchApi['subagentContext'] = async (seatId, id) => ({
    card: (await subagents(seatId)).cards.find((card) => card.id === id)!, items: [], summary: '暂无派单', sourceLabel: '编队', updatedAt: timestamp,
  })
  render(<App workbench={openWorkbench(bootstrap, { subagents, gitStatus, subagentContext })} />)
  fireEvent.click(screen.getByRole('button', { name: 'Git Diff' }))
  fireEvent.click(await screen.findByRole('tab', { name: '子智能体' }))
  const subagentPanel = within(await screen.findByRole('region', { name: '子智能体' }))
  expect(await subagentPanel.findByText('已开启 · 1')).toBeTruthy()
  expect(subagentPanel.getByText('编队成员 · 1')).toBeTruthy()
  expect(subagentPanel.getByText('完成 · 0')).toBeTruthy()
  fireEvent.click(subagentPanel.getByRole('button', { name: 'Working teammate' }))
  const running = await screen.findByRole('dialog', { name: 'Working teammate' })
  expect(within(running).getByText('运行中').classList.contains('running')).toBe(true)
  fireEvent(running, new Event('cancel', { cancelable: true }))
  expect(screen.queryByRole('dialog', { name: 'Working teammate' })).toBeNull()
  fireEvent.click(subagentPanel.getByRole('button', { name: 'Idle teammate' }))
  const idle = await screen.findByRole('dialog', { name: 'Idle teammate' })
  expect(within(idle).getByText('空闲').classList.contains('idle')).toBe(true)
  expect(within(idle).queryByText(/^已完成$|^运行中$/)).toBeNull()
  expect(await within(idle).findByText('暂无派单')).toBeTruthy()
  fireEvent.click(idle)
  expect(screen.queryByRole('dialog', { name: 'Idle teammate' })).toBeNull()
})

it('renders original agent and app avatars and falls back accessibly on an image error', () => {
  render(<App workbench={openWorkbench({ ...bootstrap, targets: [{ ...target, avatarUrl: '/avatars/codex.png' }] })} />)
  const button = sidebar().getByRole('button', { name: 'Second seat' })
  const avatar = button.querySelector('img')!
  expect(avatar.getAttribute('src')).toBe('/avatars/codex.png')
  expect(avatar.closest('[aria-hidden="true"]')).toBeTruthy()
  expect(document.querySelector('.brand-mark img')?.getAttribute('src')).toBe('/avatars/app.png')
  fireEvent.error(avatar)
  expect(button.querySelector('img')).toBeNull()
  expect(within(button).getByText('CX')).toBeTruthy()
  expect(sidebar().getByRole('button', { name: 'Second seat' })).toBe(button)
})

const providers: WorkbenchProviderKind[] = ['codex', 'antigravity', 'cursor', 'claude', 'dsh']
it.each(providers)('shows model and thinking controls or managed defaults for %s', (provider) => {
  const canSelect = provider !== 'dsh'
  const providerTarget = { ...target, provider, defaultModel: canSelect ? `${provider}-default` : 'deepseek-v4.1-flash', defaultThinking: 'high',
    capabilities: { ...target.capabilities, supportsThinking: canSelect, supportsModelSelection: canSelect },
    modelList: ['model-a', 'model-a', 'model-b'], thinkingList: ['low', 'medium', 'high', 'xhigh'],
    modelThinkingDict: provider === 'claude' ? {} : undefined }
  render(<App workbench={openWorkbench({ ...bootstrap, targets: [providerTarget], seats: [{ ...seat, provider, model: '', thinking: '' }] })} />)
  if (canSelect) {
    const model = within(screen.getByRole('combobox', { name: '模型' }))
    expect(model.getByRole('option', { name: `默认模型 · ${provider}-default` })).toBeTruthy()
    expect(model.getAllByRole('option', { name: 'model-a' })).toHaveLength(1)
    expect(within(screen.getByRole('combobox', { name: '思考档位' })).getByRole('option', { name: 'xhigh' })).toBeTruthy()
  } else {
    expect(screen.getByTitle('模型由原生端控制').textContent).toBe('deepseek-v4.1-flash')
    expect(screen.getByTitle('思考档位由原生端控制').textContent).toBe('high')
  }
})

it('uses exact then case-insensitive model capabilities, clears incompatible drafts and sends an empty thinking override', async () => {
  const selectedTarget = { ...target, defaultThinking: 'high', modelList: ['model-a', 'model-b', 'disabled', 'unlisted'],
    modelThinkingDict: { 'MODEL-A': ['low'], 'model-a': ['high'], 'MODEL-B': ['low'], disabled: [] } }
  const send = vi.fn<WorkbenchApi['send']>().mockRejectedValue(new Error('test send complete'))
  const workbench = openWorkbench({ ...bootstrap, targets: [selectedTarget] }, { send })
  render(<App workbench={workbench} />)
  const model = screen.getByRole('combobox', { name: '模型' })
  const thinking = () => screen.getByRole('combobox', { name: '思考档位' })
  expect(thinking()).toHaveProperty('value', 'high')
  expect(within(thinking()).queryByRole('option', { name: 'low' })).toBeNull()
  fireEvent.change(model, { target: { value: 'model-b' } })
  expect(thinking()).toHaveProperty('value', '')
  expect(workbench.store.getState().drafts[seat.id].thinking).toBe('')
  expect(within(thinking()).getByRole('option', { name: 'low' })).toBeTruthy()
  expect(within(thinking()).queryByRole('option', { name: 'high' })).toBeNull()
  fireEvent.change(thinking(), { target: { value: 'low' } })
  fireEvent.change(model, { target: { value: 'unlisted' } })
  expect(screen.queryByRole('combobox', { name: '思考档位' })).toBeNull()
  fireEvent.change(model, { target: { value: 'disabled' } })
  expect(screen.queryByRole('combobox', { name: '思考档位' })).toBeNull()
  const input = screen.getByRole('textbox', { name: '消息内容' })
  fireEvent.change(input, { target: { value: 'Check this model' } })
  fireEvent.keyDown(input, { key: 'Enter' })
  await waitFor(() => expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({ model: 'disabled', thinking: '' })))
})

it.each(['cursor', 'antigravity'] as const)('labels an attached %s default honestly and suppresses stale fixed thinking', (provider) => {
  const attached = { ...seat, provider, owner: 'external' as const, externalSessionId: 'external', model: '', thinking: '' }
  const selectedTarget = { ...target, provider, defaultModel: 'model-a', defaultThinking: 'high',
    capabilities: { ...target.capabilities, supportsThinking: false } }
  render(<App workbench={openWorkbench({ ...bootstrap, seats: [attached], targets: [selectedTarget] })} />)
  expect(screen.getByRole('option', { name: '默认模型 · model-a' })).toHaveProperty('selected', true)
  if (provider === 'antigravity') expect(screen.getByTitle('思考档位由原生端控制').textContent).toBe('high')
  else expect(screen.queryByTitle('思考档位由原生端控制')).toBeNull()
  fireEvent.change(screen.getByRole('combobox', { name: '模型' }), { target: { value: 'model-b' } })
  expect(screen.queryByTitle('思考档位由原生端控制')).toBeNull()
})

function formationFixture() {
  const linkedGroup = { ...group, formationRunId: 'run-1' }
  const linkedSeat = { ...otherSeat, formationMemberId: 'director' }
  const run: WorkbenchFormationSummary = { runId: 'run-1', theme: 'Release team', state: 'active', status: 'inProgress', setupOnly: true,
    archived: false, maxParallel: 2, memberCount: 1, runningCount: 0, createdAt: timestamp,
    members: [{ id: 'director', role: 'coordinator', displayName: 'Lead', instanceId: target.instanceId, provider: 'codex', model: '', effort: '', dispatchMode: 'coordinator' }],
  }
  const feed = { runs: [run], templates: [{ id: 'template', name: 'Saved template', version: 1, memberCount: 2, maxParallel: 1 }],
    presets: [{ id: 'basic', name: '基础编队', description: '统筹和执行', roles: ['coordinator', 'executor'] as const }] }
  return { run, result: { formation: run, group: linkedGroup, seats: [seat, linkedSeat] }, formations: {
    ...feed, presets: feed.presets.map((preset) => ({ ...preset, roles: [...preset.roles] })),
  } }
}

it('shows a native formation turn on the original seat and releases the composer when it finishes', async () => {
  const { formations, result, run } = formationFixture()
  const executor = { ...seat, owner: 'formation' as const, formationMemberId: 'worker' }
  const native = { ...executor, externalSessionId: 'native-worker' }
  let running = true
  const readFormations = () => ({ ...formations, runs: [{ ...run, members: [{
    ...run.members[0], id: 'worker', role: 'executor' as const, dispatchMode: 'session' as const,
    running, sessionId: native.externalSessionId, lastAttemptId: 'assigned-run',
  }] }] })
  const history = vi.fn<WorkbenchApi['history']>(async () => ({ seat: native, receipts: [], watermarkSeq: 0,
    items: [item('原生会话里的执行消息')], deliveryUnknownPending: false }))
  const workbench = openWorkbench({ ...bootstrap, groups: [result.group], seats: [executor] }, { formations: async () => readFormations(), history })
  render(<App workbench={workbench} />)

  await act(async () => workbench.syncFormationView())
  expect(history).toHaveBeenCalledExactlyOnceWith(seat.id)
  expect(screen.getByText('原生会话里的执行消息')).toBeTruthy()
  expect(sidebar().getByTitle('运行中')).toBeTruthy()
  expect(screen.getByRole('textbox', { name: '消息内容' })).toHaveProperty('readOnly', true)

  running = false
  await act(async () => workbench.syncFormationView())
  expect(sidebar().queryByTitle('运行中')).toBeNull()
  expect(screen.getByRole('textbox', { name: '消息内容' })).toHaveProperty('readOnly', false)
})

it('creates a preset formation with coordinator options and selects that coordinator', async () => {
  const { formations, result } = formationFixture()
  const createFormation = vi.fn<WorkbenchApi['createFormation']>(async () => result)
  const workbench = openWorkbench(bootstrap, { formations: async () => formations, createFormation,
    bootstrap: async () => ({ ...bootstrap, groups: [result.group], seats: result.seats }) })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '拉编队' }))
  const dialog = within(await screen.findByRole('dialog', { name: '编队' }))
  fireEvent.change(await dialog.findByRole('textbox', { name: '主题' }), { target: { value: 'Work plan' } })
  fireEvent.change(dialog.getByRole('combobox', { name: '统筹模型' }), { target: { value: 'model-b' } })
  fireEvent.change(dialog.getByRole('combobox', { name: '统筹思考档位' }), { target: { value: 'high' } })
  fireEvent.click(dialog.getByRole('button', { name: '创建编队' }))
  await waitFor(() => expect(workbench.store.getState().seatId).toBe(otherSeat.id))
  expect(createFormation).toHaveBeenCalledWith({ workspaceId: workspace.id, theme: 'Work plan', requirement: undefined,
    members: [{ role: 'coordinator', instanceId: target.instanceId, model: 'model-b', effort: 'high', dispatchMode: 'session' },
      { role: 'executor', instanceId: target.instanceId, model: '', effort: '', dispatchMode: 'session' }] })
})

it('lists and attaches a formation and applies the pause and resume actions', async () => {
  const { formations, result, run } = formationFixture()
  const attachFormation = vi.fn<WorkbenchApi['attachFormation']>(async () => result)
  const formationAction = vi.fn<WorkbenchApi['formationAction']>(async (_id, action) => {
    const updated = { ...run, state: action === 'pause' ? 'paused' as const : 'active' as const }
    formations.runs = [updated]
    return updated
  })
  const workbench = openWorkbench(bootstrap, { formations: async () => formations, formationAction, attachFormation,
    bootstrap: async () => ({ ...bootstrap, seats: result.seats }) })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '拉编队' }))
  const dialog = within(screen.getByRole('dialog', { name: '编队' }))
  fireEvent.click(dialog.getByRole('button', { name: '已有编队' }))
  expect(await dialog.findByText('Release team')).toBeTruthy()
  fireEvent.click(dialog.getByRole('button', { name: '暂停' }))
  const resume = await dialog.findByRole('button', { name: '恢复' }) as HTMLButtonElement
  await waitFor(() => expect(resume.disabled).toBe(false))
  fireEvent.click(resume)
  await waitFor(() => expect(formationAction.mock.calls).toEqual([['run-1', 'pause'], ['run-1', 'resume']]))
  await waitFor(() => expect((dialog.getByRole('button', { name: '挂载到工作区' }) as HTMLButtonElement).disabled).toBe(false))
  fireEvent.click(dialog.getByRole('button', { name: '挂载到工作区' }))
  await waitFor(() => expect(workbench.store.getState().seatId).toBe(otherSeat.id))
  expect(attachFormation).toHaveBeenCalledExactlyOnceWith(run.runId, workspace.id)
})

it('clears incompatible coordinator effort when creating from a preset', async () => {
  const { formations, result } = formationFixture()
  const createFormation = vi.fn<WorkbenchApi['createFormation']>(async () => result)
  const selectedTarget = { ...target, modelThinkingDict: { 'model-a': ['high'], 'model-b': ['low'] } }
  const workbench = openWorkbench({ ...bootstrap, targets: [selectedTarget] }, { formations: async () => formations, createFormation,
    bootstrap: async () => ({ ...bootstrap, groups: [result.group], seats: result.seats }) })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '拉编队' }))
  const dialog = within(await screen.findByRole('dialog', { name: '编队' }))
  const effort = await dialog.findByRole('combobox', { name: '统筹思考档位' })
  fireEvent.change(effort, { target: { value: 'high' } })
  fireEvent.change(dialog.getByRole('combobox', { name: '统筹模型' }), { target: { value: 'model-b' } })
  expect(effort).toHaveProperty('value', '')
  expect(within(effort).queryByRole('option', { name: 'high' })).toBeNull()
  fireEvent.click(dialog.getByRole('button', { name: '创建编队' }))
  await waitFor(() => expect(createFormation.mock.calls[0]?.[0].members?.[0]).toMatchObject({ model: 'model-b', effort: '' }))
})

it('restores an archived linked formation when the listing hides archived runs', async () => {
  const { formations, result, run } = formationFixture()
  let linkedGroup = { ...result.group, archived: true }
  const formationAction = vi.fn<WorkbenchApi['formationAction']>(async () => {
    linkedGroup = { ...linkedGroup, archived: false }
    return { ...run, groupId: linkedGroup.id }
  })
  const formationsApi = vi.fn<WorkbenchApi['formations']>(async () => ({ ...formations, runs: linkedGroup.archived ? [] : [{ ...run, groupId: linkedGroup.id }] }))
  const workbench = openWorkbench({ ...bootstrap, groups: [linkedGroup] }, { formations: formationsApi, formationAction,
    bootstrap: async () => ({ ...bootstrap, groups: [linkedGroup] }) })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '拉编队' }))
  const dialog = within(await screen.findByRole('dialog', { name: '编队' }))
  fireEvent.click(dialog.getByRole('button', { name: '已有编队' }))
  fireEvent.click(dialog.getByRole('button', { name: '取消归档' }))
  await waitFor(() => expect(formationAction).toHaveBeenCalledExactlyOnceWith(run.runId, 'unarchive'))
  expect(await dialog.findByRole('button', { name: '打开编队' })).toBeTruthy()
  expect(formationsApi).toHaveBeenCalledTimes(2)
})

function attachment(fileName: string): WorkbenchImageAttachment {
  return { attachmentId: fileName, fileName, mimeType: 'image/png', sizeBytes: 1, url: `/attachments/${fileName}` }
}

it('keeps pasted and dropped images in draft order across seats, sends only images and previews history', async () => {
  const first = attachment('pasted.png')
  const second = attachment('dropped.png')
  let completeUpload!: (image: WorkbenchImageAttachment) => void
  const uploadAttachment = vi.fn<WorkbenchApi['uploadAttachment']>().mockImplementationOnce(() =>
    new Promise((resolve) => { completeUpload = resolve })).mockResolvedValueOnce(second)
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => ({ seat, receipt: {
    seatId: seat.id, clientRequestId: request.clientRequestId, errorMessage: '', state: 'accepted', seq: 0, updatedAt: timestamp,
  } }))
  const workbench = openWorkbench(bootstrap, { uploadAttachment, send })
  render(<App workbench={workbench} />)
  const input = screen.getByRole('textbox', { name: '消息内容' })
  const composer = input.closest('form')!
  const file = (name: string) => new File(['a'], name, { type: 'image/png' })
  fireEvent.paste(input, { clipboardData: { files: [file(first.fileName)] } })
  await waitFor(() => expect(uploadAttachment).toHaveBeenCalledWith(seat.id, { fileName: first.fileName, mimeType: 'image/png', dataBase64: 'YQ==' }))
  fireEvent.dragOver(composer, { dataTransfer: { types: ['Files'] } })
  expect(composer.classList.contains('composer-dragging')).toBe(true)
  fireEvent.drop(composer, { dataTransfer: { files: [file(second.fileName)] } })
  expect(composer.classList.contains('composer-dragging')).toBe(false)
  expect(screen.getByRole('button', { name: '发送' })).toHaveProperty('disabled', true)
  expect(await screen.findByRole('button', { name: '预览图片 dropped.png' })).toBeTruthy()
  expect(workbench.store.getState().drafts[seat.id].images?.map((image) => image.fileName)).toEqual([first.fileName, second.fileName])
  fireEvent.click(sidebar().getByRole('button', { name: otherSeat.title }))
  expect(screen.queryByRole('button', { name: '预览图片 dropped.png' })).toBeNull()
  fireEvent.click(sidebar().getByRole('button', { name: seat.title }))
  expect(screen.getByRole('button', { name: '移除图片 pasted.png' })).toBeTruthy()
  await act(async () => completeUpload(first))
  expect(screen.getByRole('button', { name: '发送' })).toHaveProperty('disabled', false)
  fireEvent.click(screen.getByRole('button', { name: '发送' }))
  await waitFor(() => expect(workbench.store.getState().drafts[seat.id].images).toEqual([]))
  expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({ prompt: undefined, attachmentIds: [first.attachmentId, second.attachmentId],
    clientRequestId: expect.any(String) }))
  act(() => workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, items: [
    item('', { itemId: `user:${send.mock.calls[0][1].clientRequestId}`, kind: 'userMessage', attachments: [first, second] }),
  ] } } }))
  fireEvent.click(screen.getByRole('button', { name: '预览图片 pasted.png' }))
  expect(within(screen.getByRole('dialog', { name: 'pasted.png' })).getByRole('img').getAttribute('src')).toBe(first.url)
})

it('rejects oversized picker images and disables the image picker for unsupported agents', () => {
  const uploadAttachment = vi.fn<WorkbenchApi['uploadAttachment']>()
  const workbench = openWorkbench(bootstrap, { uploadAttachment })
  const { container } = render(<App workbench={workbench} />)
  const picker = container.querySelector<HTMLInputElement>('input[type=file]')!
  expect(picker.accept).toBe('image/png,image/jpeg,image/webp,image/gif')
  expect(picker.multiple).toBe(true)
  const image = new File([], 'large.png', { type: 'image/png' })
  Object.defineProperty(image, 'size', { value: 11 * 1024 * 1024 })
  fireEvent.change(picker, { target: { files: [image] } })
  expect(screen.getByText(/10 MiB/)).toBeTruthy()
  expect(uploadAttachment).not.toHaveBeenCalled()
  act(() => workbench.store.setState({ targets: [{ ...target, capabilities: { ...target.capabilities, supportsImages: false } }] }))
  expect(screen.getByRole('button', { name: '添加图片' })).toHaveProperty('disabled', true)
  expect(screen.getByTitle('此 Agent 暂不支持图片')).toBeTruthy()
})

it('opens the desktop for each local agent and keeps quota details independent', async () => {
  const quotaTarget = { ...target, quota: { planName: 'Google AI Pro', primaryPercent: 50, windows: [
    { group: 'Gemini Models', label: 'Weekly', remainingPercent: 50, resetText: '明天重置' },
    { group: 'Gemini Models', label: '5h', remainingPercent: 77 },
    { group: 'Claude and GPT models', label: 'Weekly', remainingPercent: 100 },
  ] } }
  const offline = { ...target, key: 'cursor', provider: 'cursor' as const, instanceId: 'cursor', displayName: 'Cursor CLI', availability: 'offline' as const }
  const login = { ...target, key: 'dsh', provider: 'dsh' as const, instanceId: 'dsh', displayName: 'DeepSeek Harness', availability: 'needsLogin' as const }
  const second = { ...target, key: 'codex:second', instanceId: 'second', displayName: 'Codex实例2' }
  const claude = { ...target, key: 'claude', provider: 'claude' as const, instanceId: 'claude', displayName: 'Claude Code' }
  const ag = { ...target, key: 'antigravity', provider: 'antigravity' as const, instanceId: 'antigravity', displayName: 'Antigravity App' }
  const values = [quotaTarget, second, claude, offline, login, ag]
  const targets = vi.fn<WorkbenchApi['targets']>(async () => values)
  const launch = vi.fn<WorkbenchApi['launch']>().mockResolvedValue(undefined)
  render(<App workbench={openWorkbench({ ...bootstrap, targets: values }, { launch, targets })} />)
  fireEvent.click(sidebar().getByText('本机 Agent'))
  expect(sidebar().queryByText(/^Ready$|^Offline$|^NeedsLogin$|^Unavailable$/)).toBeNull()
  expect(sidebar().getAllByRole('img', { name: '已连接' })).toHaveLength(4)
  expect(sidebar().getByRole('img', { name: '离线' }).classList.contains('target-offline')).toBe(true)
  expect(sidebar().getByRole('img', { name: '需登录' }).classList.contains('target-needsLogin')).toBe(true)
  const quota = sidebar().getByRole('button', { name: 'Local Codex 额度明细' })
  expect(quota.querySelector('svg circle[pathLength="100"]')?.getAttribute('stroke-dasharray')).toBe('50 100')
  fireEvent.click(quota)
  expect(sidebar().getByText('Gemini Models')).toBeTruthy()
  expect(sidebar().getByText('明天重置')).toBeTruthy()
  expect(sidebar().getByText('100% 剩余')).toBeTruthy()
  expect(launch).not.toHaveBeenCalled()
  for (const [index, row] of values.entries()) {
    fireEvent.click(sidebar().getByRole('button', { name: `打开 ${row.displayName}` }))
    await waitFor(() => expect(targets).toHaveBeenCalledTimes(index + 1))
    expect(launch).toHaveBeenNthCalledWith(index + 1, row)
  }
  expect(quota.getAttribute('aria-expanded')).toBe('true')
  fireEvent.click(sidebar().getByRole('button', { name: '新建会话' }))
  const dialog = within(screen.getByRole('dialog', { name: '新建会话' }))
  expect(dialog.getByRole('option', { name: 'Local Codex' })).toBeTruthy()
  expect(dialog.getByRole('option', { name: 'Cursor CLI（离线）' })).toBeTruthy()
})

it('sends the title to the newly created seat and opens either desktop from an already connected target', async () => {
  const ag = { ...target, key: 'antigravity', instanceId: 'antigravity', provider: 'antigravity' as const, displayName: 'Antigravity' }
  const dsh = { ...ag, key: 'dsh', instanceId: 'dsh', provider: 'dsh' as const, displayName: 'DeepSeek Harness' }
  const saved = { ...seat, id: 'fresh-seat', provider: ag.provider, instanceId: ag.instanceId, title: '临时测试B' }
  const launch = vi.fn<WorkbenchApi['launch']>().mockResolvedValue(undefined)
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId, saved))
  const workbench = openWorkbench({ ...bootstrap, targets: [ag, dsh] }, {
    createGroup: async () => ({ group, seat: saved }), send, launch, targets: async () => [ag, dsh] })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '新建会话' }))
  const dialog = within(screen.getByRole('dialog', { name: '新建会话' }))
  fireEvent.change(dialog.getByRole('textbox'), { target: { value: '临时测试B' } })
  fireEvent.click(dialog.getByRole('button', { name: '创建会话' }))
  await waitFor(() => expect(send).toHaveBeenCalledExactlyOnceWith('fresh-seat', expect.objectContaining({ prompt: '临时测试B' })))
  expect(launch).not.toHaveBeenCalled()
  fireEvent.click(sidebar().getByText('本机 Agent'))
  for (const entry of [ag, dsh]) {
    fireEvent.click(sidebar().getByRole('button', { name: '打开 ' + entry.displayName }))
    await waitFor(() => expect(launch).toHaveBeenCalledWith(entry))
  }
})

it('expands the local Agent list across the complete sidebar footer below its controls', () => {
  const agent = { ...target, displayName: 'Antigravity App', quota: { planName: 'Google AI Pro', primaryPercent: 50, windows: [] } }
  render(<App workbench={openWorkbench({ ...bootstrap, targets: [agent] })} />)
  const tray = sidebar().getByRole('button', { name: '本机 Agent' })
  expect(sidebar().queryByRole('region', { name: '本机 Agent 列表' })).toBeNull()
  fireEvent.click(tray)
  expect(tray.getAttribute('aria-expanded')).toBe('true')
  const list = sidebar().getByRole('region', { name: '本机 Agent 列表' })
  expect(list.parentElement).toBe(tray.parentElement)
  expect(list.parentElement).toBe(sidebar().getByRole('button', { name: '设置' }).parentElement)
  expect(list.classList.contains('agent-scroll')).toBe(true)
  expect(within(list).getByText('Antigravity App')).toBeTruthy()
  expect(within(list).getByText('Google AI Pro')).toBeTruthy()
})

it('uses the header menu keyboard shortcut to rename and patches the seat without a reload', async () => {
  const renameSeat = vi.fn<WorkbenchApi['renameSeat']>(async (_, title) => ({ ...seat, title }))
  const reload = vi.fn(async () => bootstrap)
  render(<App workbench={openWorkbench(bootstrap, { renameSeat, bootstrap: reload })} />)
  fireEvent.click(screen.getByRole('button', { name: '会话操作' }))
  const menuEntry = screen.getByRole('button', { name: '重命名 R' })
  expect(screen.getByRole('button', { name: '归档编队 A' })).toBeTruthy()
  expect(screen.getByRole('button', { name: '永久删除' })).toBeTruthy()
  fireEvent.keyDown(menuEntry, { key: 'r' })
  const dialog = within(screen.getByRole('dialog', { name: '重命名会话' }))
  fireEvent.change(dialog.getByRole('textbox'), { target: { value: 'New title' } })
  fireEvent.click(dialog.getByRole('button', { name: '保存' }))
  expect(await sidebar().findByRole('button', { name: 'New title' })).toBeTruthy()
  expect(renameSeat).toHaveBeenCalledExactlyOnceWith(seat.id, 'New title')
  expect(reload).not.toHaveBeenCalled()
})

it('configures a formation across all five agents and shares effort between Codex seats in the same role', async () => {
  const { formations, result } = formationFixture()
  function provider(kind: WorkbenchProviderKind, defaultModel: string) {
    return { ...target, key: kind, instanceId: kind, provider: kind, displayName: kind, defaultModel, modelList: [defaultModel, `${defaultModel}-plus`],
      defaultThinking: 'high', modelThinkingDict: { [defaultModel]: ['medium', 'high'] } }
  }
  const cursor = { ...provider('cursor', 'grok-4.7-fast'), modelList: ['grok-4.7-fast', 'claude-sonnet-4-6-thinking'],
    modelThinkingDict: { 'grok-4.7-fast': ['high'], 'claude-sonnet-4-6-thinking': ['medium'] } }
  const agents = [target, provider('claude', 'sonnet'), cursor, provider('antigravity', 'gemini-4-neon'), provider('dsh', 'deepseek-v4.1-flash')]
  const createFormation = vi.fn<WorkbenchApi['createFormation']>(async () => result)
  const workbench = openWorkbench({ ...bootstrap, targets: agents }, { formations: async () => formations, createFormation,
    bootstrap: async () => ({ ...bootstrap, groups: [result.group], seats: result.seats }) })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '拉编队' }))
  const dialog = within(screen.getByRole('dialog', { name: '编队' }))
  const effort = await dialog.findByRole('combobox', { name: '席位 2思考档位' })
  const coordinator = dialog.getByRole('combobox', { name: '统筹实例' })
  fireEvent.change(coordinator, { target: { value: 'dsh' } })
  expect(dialog.queryByRole('combobox', { name: '统筹模型' })).toBeNull()
  fireEvent.change(coordinator, { target: { value: 'claude' } })
  fireEvent.change(dialog.getByRole('combobox', { name: '统筹模型' }), { target: { value: 'sonnet-plus' } })
  fireEvent.change(effort, { target: { value: 'high' } })
  fireEvent.click(dialog.getByRole('button', { name: '添加执行' }))
  expect(dialog.getByRole('combobox', { name: '席位 3思考档位' })).toHaveProperty('value', 'high')
  fireEvent.change(dialog.getByRole('combobox', { name: '席位 3思考档位' }), { target: { value: 'low' } })
  expect(effort).toHaveProperty('value', 'low')
  fireEvent.click(dialog.getByRole('button', { name: '添加审核' }))
  fireEvent.click(dialog.getByRole('button', { name: '添加外援' }))
  fireEvent.click(dialog.getByRole('button', { name: '添加学习' }))
  fireEvent.click(dialog.getByRole('button', { name: '添加外援' }))
  for (const [number, kind] of [[4, 'cursor'], [5, 'antigravity'], [6, 'dsh'], [7, 'claude']]) {
    fireEvent.change(dialog.getByRole('combobox', { name: `席位 ${number} Agent` }), { target: { value: kind } })
  }
  fireEvent.change(dialog.getByRole('combobox', { name: '席位 4模型' }), { target: { value: 'claude-sonnet-4-6-thinking' } })
  fireEvent.change(dialog.getByRole('combobox', { name: '席位 4思考档位' }), { target: { value: 'medium' } })
  fireEvent.change(dialog.getByRole('combobox', { name: '席位 7模型' }), { target: { value: 'sonnet-plus' } })
  expect(dialog.getByText('gemini-4-neon')).toBeTruthy()
  expect(dialog.getByText('deepseek-v4.1-flash')).toBeTruthy()
  expect(dialog.queryByRole('combobox', { name: '席位 5模型' })).toBeNull()
  expect(dialog.queryByRole('button', { name: '添加学习' })).toBeNull()
  fireEvent.click(dialog.getByRole('button', { name: '创建编队' }))
  await waitFor(() => expect(createFormation).toHaveBeenCalledTimes(1))
  expect(createFormation.mock.calls[0][0].members?.map(({ role, instanceId, model, effort }) => [role, instanceId, model, effort])).toEqual([
    ['coordinator', 'claude', 'sonnet-plus', ''], ['executor', target.instanceId, '', 'low'], ['executor', target.instanceId, '', 'low'],
    ['reviewer', 'cursor', 'claude-sonnet-4-6-thinking', 'medium'], ['outsider', 'antigravity', '', ''], ['learner', 'dsh', '', ''], ['outsider', 'claude', 'sonnet-plus', ''],
  ])
})

it('normalizes a historical Cursor variant and presents one model with its current allowed efforts', () => {
  const cursor = { ...target, key: 'cursor', provider: 'cursor' as const, instanceId: 'cursor', defaultModel: 'grok-4.7',
    defaultThinking: 'medium', modelList: ['grok-4.7', 'grok-4.7-fast', 'composer-2.5'],
    modelThinkingDict: { 'grok-4.7': ['low', 'medium'], 'grok-4.7-fast': ['high'], 'composer-2.5': [] } }
  const legacySeat = { ...seat, provider: cursor.provider, instanceId: cursor.instanceId, model: 'GROK-4.7-HIGH-FAST', thinking: 'medium' }
  render(<App workbench={openWorkbench({ ...bootstrap, seats: [legacySeat, otherSeat], targets: [cursor] })} />)
  const model = screen.getByRole('combobox', { name: '模型' })
  expect(model).toHaveProperty('value', 'grok-4.7-fast')
  expect(within(model).getAllByRole('option', { name: 'grok-4.7-fast' })).toHaveLength(1)
  expect(within(model).queryByRole('option', { name: /high-fast/i })).toBeNull()
  expect(screen.getByRole('combobox', { name: '思考档位' })).toHaveProperty('value', 'high')
  fireEvent.change(model, { target: { value: 'composer-2.5' } })
  expect(screen.queryByRole('combobox', { name: '思考档位' })).toBeNull()
})

it('sends Cursor’s base default model with an explicit effort and leaves untouched defaults to the gateway', () => {
  const cursor = { ...target, key: 'cursor', provider: 'cursor' as const, instanceId: 'cursor', defaultModel: 'gpt-5.3-codex-fast',
    modelThinkingDict: { 'gpt-5.3-codex-fast': ['medium'] } }
  const coordinator = { id: 'lead', role: 'coordinator' as const, targetKey: target.key, model: '', effort: '' }
  const executor = { id: 'worker', role: 'executor' as const, targetKey: cursor.key, model: '', effort: '' }
  expect(formationMembers([coordinator, { ...executor, effort: 'medium' }], [target, cursor])?.[1]).toMatchObject({
    model: 'gpt-5.3-codex-fast', effort: 'medium',
  })
  expect(formationMembers([coordinator, executor], [target, cursor])?.[1]).toMatchObject({ model: '', effort: '' })
})

it('previews pane widths during a pointer drag and saves on release and arrow keys', async () => {
  vi.stubGlobal('innerWidth', 1280)
  const preferences = { ...bootstrap.preferences, sidebarWidth: 290, inspectorWidth: 350 }
  let saved = preferences
  const savePreferences = vi.fn<WorkbenchApi['savePreferences']>(async (patch) => (saved = { ...saved, ...patch }))
  const workbench = openWorkbench({ ...bootstrap, preferences }, { savePreferences })
  render(<App workbench={workbench} />)
  const panel = screen.getByRole('complementary', { name: '工作区与会话' })
  const separator = screen.getByRole('separator', { name: '侧栏宽度' })
  expect(panel.style.getPropertyValue('--sidebar-width')).toBe('290px')
  Object.defineProperty(separator, 'setPointerCapture', { value: vi.fn() })
  const pointer = (type: string, clientX: number) => {
    const event = new MouseEvent(type, { bubbles: true, button: 0, clientX })
    Object.defineProperty(event, 'pointerId', { value: 1 })
    fireEvent(separator, event)
  }
  pointer('pointerdown', 290)
  pointer('pointermove', 352)
  expect(separator.getAttribute('aria-valuenow')).toBe('352')
  expect(panel.style.getPropertyValue('--sidebar-width')).toBe('352px')
  expect(savePreferences).not.toHaveBeenCalled()
  pointer('pointerup', 352)
  expect(savePreferences).toHaveBeenCalledExactlyOnceWith({ sidebarWidth: 352 })
  fireEvent.click(screen.getByRole('button', { name: 'Git Diff' }))
  const inspector = await screen.findByRole('complementary', { name: '会话检视' })
  expect(inspector.style.getPropertyValue('--inspector-width')).toBe('350px')
  fireEvent.keyDown(screen.getByRole('separator', { name: '检视栏宽度' }), { key: 'ArrowLeft' })
  await waitFor(() => expect(savePreferences).toHaveBeenLastCalledWith({ inspectorWidth: 360 }))
  expect(inspector.style.getPropertyValue('--inspector-width')).toBe('360px')
})

it('discloses the running process, collapses it when the answer lands and hides the duplicate completion receipt', () => {
  const runningSeat = { ...seat, running: true }
  const workbench = openWorkbench({ ...bootstrap, seats: [runningSeat, otherSeat] })
  const transcript = { ...emptyTranscript, ready: true, items: [
    item('Review the project', { itemId: 'user', kind: 'userMessage' }),
    item('Read files first', { itemId: 'reason', kind: 'reasoning' }),
    item('', { itemId: 'tool', kind: 'toolCall', status: 'running',
      tool: { callId: 'tool', name: 'read_file', inputJson: '{}', outputText: '', isError: false } }),
  ] }
  workbench.store.setState({ transcripts: { [seat.id]: transcript } })
  render(<App workbench={workbench} />)
  const running = screen.getByRole('button', { name: /read_file.*2 步/ })
  expect(running.getAttribute('aria-expanded')).toBe('false')
  fireEvent.click(running)
  expect(screen.getByText('思考过程')).toBeTruthy()
  expect(running.getAttribute('aria-expanded')).toBe('true')
  act(() => workbench.store.setState({ seats: [seat, otherSeat], transcripts: { [seat.id]: { ...transcript,
    items: [...transcript.items.map((entry) => ({ ...entry, status: 'completed' as const })), item('Here is the final answer')],
    receipts: [{ clientRequestId: 'request', seatId: seat.id, turnId: 'turn', state: 'completed', errorMessage: '', seq: 4, updatedAt: timestamp }],
  } } }))
  const completed = screen.getByRole('button', { name: '已思考并执行 2 步' })
  expect(completed.getAttribute('aria-expanded')).toBe('false')
  expect(screen.getByText('Here is the final answer')).toBeTruthy()
  expect(screen.queryByText('命令已完成')).toBeNull()
  fireEvent.click(completed)
  expect(completed.getAttribute('aria-expanded')).toBe('true')
  fireEvent.click(completed)
  expect(completed.getAttribute('aria-expanded')).toBe('false')
})

it('types an incoming burst incrementally and flushes or cancels when streaming or history changes', () => {
  const frames = new Map<number, FrameRequestCallback>()
  let next = 0
  vi.spyOn(window, 'requestAnimationFrame').mockImplementation((handler) => { frames.set(++next, handler); return next })
  vi.spyOn(window, 'cancelAnimationFrame').mockImplementation((id) => { frames.delete(id) })
  const text = 'A Snapshot burst arrives with a whole sentence at once.'
  const { container, rerender, unmount } = render(<TypewriterMarkdown text={text} streaming enabled reveal={false} />)
  expect(container.textContent).toBe('')
  const step = (now: number) => act(() => {
    for (const [id, callback] of [...frames]) { frames.delete(id); callback(now) }
  })
  step(20)
  expect(container.textContent?.trim()).toBe('A')
  step(60)
  expect(container.textContent?.trim()).not.toBe(text)
  rerender(<TypewriterMarkdown text={text} streaming={false} enabled reveal={false} />)
  expect(container.textContent?.trim()).toBe(text)
  expect(frames.size).toBe(0)
  rerender(<TypewriterMarkdown text={`${text} Additional historical text.`} streaming enabled reveal />)
  expect(container.textContent).toContain('Additional historical text.')
  rerender(<TypewriterMarkdown text={`${text} Additional historical text. New live text.`} streaming enabled reveal={false} />)
  expect(frames.size).toBe(1)
  unmount()
  expect(frames.size).toBe(0)
})

it('keeps the scroll position while reading history and offers a return to the latest message', () => {
  const workbench = openWorkbench()
  workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [item('First answer')] } } })
  const { container } = render(<App workbench={workbench} />)
  const timeline = container.querySelector<HTMLDivElement>('.timeline')!
  const scrollTo = vi.fn()
  Object.defineProperties(timeline, { scrollHeight: { value: 800 }, clientHeight: { value: 400 }, scrollTo: { value: scrollTo } })
  timeline.scrollTop = 400
  fireEvent.wheel(timeline, { deltaY: -20 })
  timeline.scrollTop = 380
  fireEvent.scroll(timeline)
  const jump = screen.getByRole('button', { name: '回到底部' })
  act(() => workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [item('New answer')] } } }))
  expect(timeline.scrollTop).toBe(380)
  fireEvent.click(jump)
  expect(scrollTo).toHaveBeenCalledWith({ top: 800, behavior: 'smooth' })
  expect(screen.queryByRole('button', { name: '回到底部' })).toBeNull()
})

it('inherits permissions, exposes all three choices and sends a seat override only to supported agents', async () => {
  const desktop = { ...target, key: 'dsh', instanceId: 'dsh', provider: 'dsh' as const,
    capabilities: { ...target.capabilities, supportsPermissionMode: false } }
  const desktopSeat = { ...otherSeat, instanceId: desktop.instanceId, provider: desktop.provider }
  const send = vi.fn<WorkbenchApi['send']>(async (id, request) => ({
    seat: id === seat.id ? seat : desktopSeat, receipt: { clientRequestId: request.clientRequestId, seatId: id, state: 'completed', errorMessage: '', seq: 1, updatedAt: timestamp },
  }))
  const workbench = openWorkbench({ ...bootstrap, seats: [seat, desktopSeat], targets: [target, desktop],
    preferences: { ...bootstrap.preferences, defaultPermissionMode: 'ask' } }, { send })
  render(<App workbench={workbench} />)
  fireEvent.click(screen.getByRole('button', { name: '访问权限：请求批准' }))
  const menu = within(screen.getByRole('menu', { name: '访问权限' }))
  expect(menu.getByRole('menuitemradio', { name: /请求批准/ }).getAttribute('aria-checked')).toBe('true')
  expect(menu.getByRole('menuitemradio', { name: /帮我批准/ })).toBeTruthy()
  fireEvent.click(menu.getByRole('menuitemradio', { name: /完全访问权限/ }))
  expect(screen.getByRole('button', { name: '访问权限：完全访问权限' })).toBeTruthy()
  fireEvent.change(screen.getByRole('textbox', { name: '消息内容' }), { target: { value: 'Hello' } })
  fireEvent.click(screen.getByRole('button', { name: '发送' }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({ permissionMode: 'full' })))
  fireEvent.click(sidebar().getByRole('button', { name: desktopSeat.title }))
  expect(screen.getByText('由桌面端控制权限')).toBeTruthy()
  expect(screen.queryByRole('button', { name: /^访问权限/ })).toBeNull()
  fireEvent.change(screen.getByRole('textbox', { name: '消息内容' }), { target: { value: 'Desktop' } })
  fireEvent.click(screen.getByRole('button', { name: '发送' }))
  await waitFor(() => expect(send).toHaveBeenCalledTimes(2))
  expect(send.mock.calls[1][1]).not.toHaveProperty('permissionMode')
})

it('persists interface and monospace fonts and body size and restores defaults', async () => {
  let preferences = bootstrap.preferences
  const savePreferences = vi.fn<WorkbenchApi['savePreferences']>(async (patch) => (preferences = mergePreferencePatch(preferences, patch)))
  const fonts = vi.fn<WorkbenchApi['fonts']>(async () => ({ fonts: ['Segoe UI Variable', 'Cascadia Code', 'Installed Local Family'] }))
  render(<App workbench={openWorkbench(bootstrap, { savePreferences, fonts })} />)
  fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
  const dialog = within(await screen.findByRole('dialog', { name: '设置' }))
  const card = within(dialog.getByRole('group', { name: '字体与排版' }))
  const sans = card.getByRole('combobox', { name: '界面字体' })
  const mono = card.getByRole('combobox', { name: '代码与终端字体' })
  const size = card.getByRole('combobox', { name: '正文字号' })
  expect(await within(sans).findByRole('group', { name: '本机已安装字体' })).toBeTruthy()
  expect(within(sans).getByRole('group', { name: '推荐字体' })).toBeTruthy()
  expect(within(mono).getByRole('option', { name: 'Cascadia Code' })).toBeTruthy()
  expect(within(size).getAllByRole('option').map((option) => (option as HTMLOptionElement).value))
    .toEqual(['12', '13', '14', '15', '16', '17', '18', '19', '20'])
  expect(fonts).toHaveBeenCalledTimes(1)

  fireEvent.change(sans, { target: { value: 'Installed Local Family' } })
  await waitFor(() => expect(preferences.fontFamily).toBe('Installed Local Family'))
  fireEvent.change(mono, { target: { value: 'Cascadia Code' } })
  await waitFor(() => expect(preferences.monoFontFamily).toBe('Cascadia Code'))
  fireEvent.change(size, { target: { value: '20' } })
  await waitFor(() => expect(preferences.fontSize).toBe(20))
  expect(savePreferences.mock.calls).toEqual([[{ fontFamily: 'Installed Local Family' }], [{ monoFontFamily: 'Cascadia Code' }], [{ fontSize: 20 }]])
  const root = document.documentElement.style
  expect(root.getPropertyValue('--font-sans')).toBe('"Installed Local Family", var(--font-sans-default)')
  expect(root.getPropertyValue('--mono')).toBe('"Cascadia Code", var(--font-mono-default)')
  expect(root.getPropertyValue('--font-size')).toBe('20px')
  expect(JSON.parse(window.localStorage.getItem(fontStorageKey)!)).toEqual({ fontFamily: 'Installed Local Family', monoFontFamily: 'Cascadia Code', fontSize: 20 })
  expect(card.getByLabelText('字体实时预览').textContent).toContain('size: 20')

  fireEvent.click(card.getByRole('button', { name: '恢复默认字体' }))
  const defaults = { fontFamily: '', monoFontFamily: '', fontSize: 14 }
  await waitFor(() => expect(savePreferences).toHaveBeenLastCalledWith(defaults))
  expect(root.getPropertyValue('--font-sans')).toBe('var(--font-sans-default)')
  expect(root.getPropertyValue('--mono')).toBe('var(--font-mono-default)')
  expect(root.getPropertyValue('--font-size')).toBe('14px')
  expect(JSON.parse(window.localStorage.getItem(fontStorageKey)!)).toEqual(defaults)
})

it.each(['empty', 'failed', 'no stub'])('keeps recommended font choices when the font endpoint is %s', async (mode) => {
  const fonts = vi.fn<WorkbenchApi['fonts']>(async () => {
    if (mode === 'failed') throw new ApiError(404, '暂无系统字体接口')
    return { fonts: [] }
  })
  const workbench = openWorkbench(bootstrap, mode === 'no stub' ? { fonts: undefined } : { fonts })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
  const dialog = within(await screen.findByRole('dialog', { name: '设置' }))
  const sans = dialog.getByRole('combobox', { name: '界面字体' })
  expect(within(sans).getByRole('option', { name: 'Microsoft YaHei UI' })).toBeTruthy()
  expect(within(sans).queryByRole('group', { name: '本机已安装字体' })).toBeNull()
  expect(fonts).toHaveBeenCalledTimes(mode === 'no stub' ? 0 : 1)
})

it('keeps the cached font on the first frame until the gateway provides saved typography', async () => {
  const base = { fontFamily: 'Cached Face', monoFontFamily: 'Cached Mono', fontSize: 18 }
  window.localStorage.setItem(fontStorageKey, JSON.stringify(base))
  const page = new DOMParser().parseFromString(indexHtml, 'text/html')
  new Function('window', 'document', page.getElementById('workbench-theme-bootstrap')!.textContent!)(window, document)
  let finish!: (data: WorkbenchBootstrapResponse) => void
  const workbench = openWorkbench(bootstrap, { bootstrap: () => new Promise((resolve) => { finish = resolve }) })
  workbench.store.setState({ bootstrapReady: false })
  vi.mocked(workbench.start).mockImplementation(() => { void workbench.refresh() })
  render(<App workbench={workbench} />)
  const style = document.documentElement.style
  expect(style.getPropertyValue('--font-sans')).toContain('Cached Face')
  expect(JSON.parse(window.localStorage.getItem(fontStorageKey)!)).toEqual(base)
  await act(async () => finish({ ...bootstrap, preferences: { ...bootstrap.preferences, fontFamily: 'Saved Face', monoFontFamily: 'Saved Mono', fontSize: 16 } }))
  expect(style.getPropertyValue('--font-sans')).toContain('Saved Face')
  expect(style.getPropertyValue('--mono')).toContain('Saved Mono')
  expect(style.getPropertyValue('--font-size')).toBe('16px')
})

it('edits, opens, copies, previews and syncs rules from the independent Rule page', async () => {
  const source = 'C:/library/AGENTS.md'
  const original = '# Shared rules'
  const cursor = { agent: 'Cursor', path: 'C:/cursor/rules/workbench.mdc', available: true,
    format: 'mdc' as const, note: 'Cursor 项目规则', exists: true, inSync: false, isSource: false }
  let rules: EcosystemResponse['rules'] = { ruleSource: source, exists: true, content: original, sizeBytes: 14, updatedAt: timestamp,
    issues: ['请手动导入 OpenCode'], targets: [cursor,
      { ...cursor, agent: 'Codex', path: source, format: 'md', inSync: true, isSource: true },
      { ...cursor, agent: 'Claude', path: 'C:/claude/CLAUDE.md', format: 'md', exists: false },
      { ...cursor, agent: 'DSH', path: 'C:/dsh/AGENTS.md', format: 'md', inSync: true },
      { ...cursor, agent: 'OpenCode', path: '', format: 'manual', exists: false },
      { ...cursor, agent: 'Gemini', path: 'C:/gemini/AGENTS.md', format: 'md', available: false },
    ] }
  const loadRules = vi.fn(() => rules)
  const settingsSection: WorkbenchApi['settingsSection'] = async (section) => ({ agents: [], skills: {
    skillSource: '', ruleSource: source, primarySkillSource: '', items: [], primaryItems: [], targets: [], issues: [],
  }, get rules() { return loadRules() }, mcp: [] })[section]
  const saveRuleSource = vi.fn<WorkbenchApi['saveRuleSource']>(async (content) => (rules = { ...rules, content, sizeBytes: content.length }))
  const openRule = vi.fn<WorkbenchApi['openRule']>(async (kind) => ({ kind, path: kind === 'file' ? source : 'C:/library' }))
  let finishPreview!: (value: Awaited<ReturnType<WorkbenchApi['syncRules']>>) => void
  const previewResult = { sourcePath: source, succeeded: true, dryRun: true, targets: [{ agent: 'Cursor', path: cursor.path, status: 'updated' as const }] }
  const syncRules = vi.fn<WorkbenchApi['syncRules']>()
    .mockImplementationOnce(() => new Promise((resolve) => { finishPreview = resolve }))
    .mockImplementationOnce(async () => {
      rules = { ...rules, targets: rules.targets.map((entry) => entry.agent === 'Cursor' ? { ...entry, inSync: true } : entry) }
      return { ...previewResult, dryRun: false, backupPath: 'C:/backup/rules' }
    }).mockRejectedValueOnce(new ApiError(409, '全局规则同步失败'))
  const writeText = vi.fn(async () => {})
  vi.stubGlobal('navigator', Object.assign(Object.create(navigator), { clipboard: { writeText } }))
  render(<App workbench={openWorkbench(bootstrap, { settingsSection, saveRuleSource, openRule, syncRules, fonts: async () => ({ fonts: [] }) })} />)
  fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
  const dialog = within(await screen.findByRole('dialog', { name: '设置' }))
  const nav = within(dialog.getByRole('navigation', { name: '设置分类' }))
  expect(nav.getAllByRole('button').map((button) => button.textContent)).toEqual(['常规', '快捷键', '已归档的聊天', 'Agent', 'Rule', 'Skill', 'MCP'])
  fireEvent.click(nav.getByRole('button', { name: 'Rule' }))
  const field = await dialog.findByRole('textbox', { name: '规则正文' })
  expect(field).toHaveProperty('value', original)
  const sourceCard = within(dialog.getByRole('region', { name: '源规则' }))
  expect(sourceCard.getByText(source)).toBeTruthy()
  expect(sourceCard.getByText('14 B')).toBeTruthy()
  expect(sourceCard.getByTitle(timestamp)).toBeTruthy()
  expect(dialog.getByText('请手动导入 OpenCode')).toBeTruthy()
  const targets = within(dialog.getByRole('region', { name: '全局规则目标' }))
  for (const label of ['规则源', '已同步', '待更新', '未创建', '手动导入', '不可用', 'mdc']) expect(targets.getByText(label)).toBeTruthy()
  expect(targets.getAllByRole('checkbox')).toHaveLength(3)
  expect(targets.getByRole('checkbox', { name: '同步 Cursor' })).toHaveProperty('checked', true)

  fireEvent.click(sourceCard.getByRole('button', { name: '打开文件' }))
  expect(await dialog.findByText(`已打开 ${source}`)).toBeTruthy()
  fireEvent.click(sourceCard.getByRole('button', { name: '打开所在目录' }))
  expect(await dialog.findByText('已打开 C:/library')).toBeTruthy()
  expect(openRule.mock.calls).toEqual([['file'], ['folder']])
  fireEvent.click(sourceCard.getByRole('button', { name: '复制源规则' }))
  expect(await dialog.findByText('已复制源规则')).toBeTruthy()
  expect(writeText).toHaveBeenCalledExactlyOnceWith(original)

  const preview = targets.getByRole('button', { name: '预览变更' })
  const sync = targets.getByRole('button', { name: '同步所选规则' })
  fireEvent.change(field, { target: { value: '# Unsaved' } })
  expect(dialog.getByText(/有未保存的更改/)).toBeTruthy()
  expect(sync).toHaveProperty('disabled', true)
  fireEvent.click(dialog.getByRole('button', { name: '撤销更改' }))
  expect(field).toHaveProperty('value', original)
  const changed = '# Saved shared rules'
  fireEvent.change(field, { target: { value: changed } })
  fireEvent.click(dialog.getByRole('button', { name: '保存规则' }))
  expect(await dialog.findByText('规则已保存')).toBeTruthy()
  expect(saveRuleSource).toHaveBeenCalledExactlyOnceWith(changed)
  expect(sourceCard.getByText(`${changed.length} B`)).toBeTruthy()
  expect(dialog.queryByText(/有未保存的更改/)).toBeNull()

  fireEvent.click(targets.getByRole('checkbox', { name: '同步 Claude' }))
  fireEvent.click(targets.getByRole('checkbox', { name: '同步 DSH' }))
  fireEvent.click(preview)
  expect(syncRules).toHaveBeenLastCalledWith({ agents: ['Cursor'], dryRun: true })
  expect(preview).toHaveProperty('disabled', true)
  expect(sync).toHaveProperty('disabled', true)
  await act(async () => finishPreview(previewResult))
  expect(within(await dialog.findByRole('region', { name: '预览结果' })).getByText('将更新')).toBeTruthy()
  expect(loadRules).toHaveBeenCalledTimes(1)
  fireEvent.click(sync)
  const result = within(await dialog.findByRole('region', { name: '同步结果' }))
  expect(result.getByText('已更新')).toBeTruthy()
  expect(result.getByText('备份 C:/backup/rules')).toBeTruthy()
  expect(syncRules).toHaveBeenLastCalledWith({ agents: ['Cursor'], dryRun: false })
  await waitFor(() => expect(targets.getAllByText('已同步')).toHaveLength(2))
  expect(loadRules).toHaveBeenCalledTimes(2)
  fireEvent.click(sync)
  expect(await dialog.findByRole('alert')).toHaveProperty('textContent', '全局规则同步失败')
  expect(sync).toHaveProperty('disabled', false)

  fireEvent.click(nav.getByRole('button', { name: 'Skill' }))
  fireEvent.click(nav.getByRole('button', { name: 'Rule' }))
  expect(dialog.getByRole('textbox', { name: '规则正文' })).toHaveProperty('value', changed)
})

it('persists General settings and shows the ecosystem Agent, Skill and MCP operations', async () => {
  const data: EcosystemResponse = {
    agents: [{ id: 'primary', name: 'Codex Primary', provider: 'codex', availability: 'ready', homePath: 'C:/agent-home',
      defaultModel: 'model-a', quota: { planName: 'Pro', primaryPercent: 35, windows: [{ label: 'Weekly', remainingPercent: 35 }] },
      statusDetail: '已登录', canOpenDataDirectory: true, configStatus: 'available', configFiles: [] }],
    skills: { skillSource: 'C:/library', ruleSource: 'C:/rules.md', primarySkillSource: 'C:/primary',
      items: [{ name: 'Repository Review', description: 'Review changes', path: 'C:/library/review', excluded: false }],
      primaryItems: [], targets: [{ target: 'Codex', kind: 'skill', path: 'C:/primary/skills', available: true }], issues: [] },
    rules: { ruleSource: 'C:/rules.md', exists: true, content: '# Rules', sizeBytes: 7, targets: [], issues: [] },
    mcp: [{ agent: 'Codex', name: 'File index', command: 'indexer', enabled: true, argsSummary: '2 个参数', env: { API_TOKEN: 'secret-must-stay-hidden' } }],
  }
  const settingsSection: WorkbenchApi['settingsSection'] = async (section) => data[section]
  const openAgentData = vi.fn(async () => ({ id: 'primary', path: 'C:/agent-home' }))
  const syncSkills = vi.fn<WorkbenchApi['syncSkills']>(async ({ includeRules }) => ({ succeeded: true, skillSource: 'C:/library', ruleSource: 'C:/rules.md', scope: 'all',
    includedRules: !!includeRules, targets: [{ target: 'Codex', kind: 'skill', path: 'C:/primary/skills', status: 'applied', backupPath: 'C:/backup' }] }))
  let preferences = { ...bootstrap.preferences, sidebarWidth: 340, inspectorWidth: 400 }
  const savePreferences = vi.fn<WorkbenchApi['savePreferences']>(async (patch) => (preferences = { ...preferences, ...patch }))
  render(<App workbench={openWorkbench({ ...bootstrap, preferences }, { savePreferences, settingsSection, openAgentData, syncSkills })} />)
  fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
  const dialogNode = await screen.findByRole('dialog', { name: '设置' })
  const dialog = within(dialogNode)
  fireEvent.change(dialog.getByRole('combobox', { name: /外观主题/ }), { target: { value: 'light' } })
  fireEvent.change(dialog.getByRole('combobox', { name: /默认访问权限/ }), { target: { value: 'ask' } })
  fireEvent.click(dialog.getByRole('switch', { name: '默认折叠过程步骤' }))
  fireEvent.click(dialog.getByRole('switch', { name: '打字机流式输出' }))
  fireEvent.click(dialog.getByRole('button', { name: '重置宽度' }))
  fireEvent.change(dialog.getByRole('combobox', { name: '后续消息模式' }), { target: { value: 'queue' } })
  await waitFor(() => expect(preferences).toMatchObject({ theme: 'light', defaultPermissionMode: 'ask', collapseStepsByDefault: false,
    typewriterStreaming: false, sidebarWidth: 260, inspectorWidth: 320, followUpMode: 'queue' }))
  expect(document.documentElement.dataset.theme).toBe('light')
  fireEvent.click(dialog.getByRole('button', { name: 'Agent' }))
  expect(await dialog.findByText('Codex Primary')).toBeTruthy()
  fireEvent.click(dialog.getByText('额度明细'))
  expect(dialog.getByText('35% 剩余')).toBeTruthy()
  fireEvent.click(dialog.getByRole('button', { name: '打开数据目录' }))
  expect(await dialog.findByText('已打开 C:/agent-home')).toBeTruthy()
  expect(openAgentData).toHaveBeenCalledExactlyOnceWith('primary')
  fireEvent.click(dialog.getByRole('button', { name: 'Skill' }))
  expect(await dialog.findByText('C:/rules.md')).toBeTruthy()
  fireEvent.change(dialog.getByRole('combobox', { name: '同步来源' }), { target: { value: 'library' } })
  expect(dialog.getByText('Repository Review')).toBeTruthy()
  const rules = dialog.getByRole('checkbox', { name: /同时同步全局规则/ })
  expect(rules).toHaveProperty('checked', false)
  fireEvent.click(dialog.getByRole('button', { name: '一键同步所有 Agent Skill' }))
  expect(await dialog.findByText('备份 C:/backup')).toBeTruthy()
  expect(dialog.getByText('仅同步 Skill')).toBeTruthy()
  expect(syncSkills).toHaveBeenCalledExactlyOnceWith({ source: 'library', scope: 'all', includeRules: false })
  fireEvent.click(rules)
  fireEvent.click(dialog.getByRole('button', { name: '一键同步所有 Agent Skill' }))
  expect(await dialog.findByText('已包含全局规则')).toBeTruthy()
  expect(syncSkills).toHaveBeenLastCalledWith({ source: 'library', scope: 'all', includeRules: true })
  fireEvent.click(dialog.getByRole('button', { name: 'MCP' }))
  expect(await dialog.findByText('File index')).toBeTruthy()
  expect(dialog.getByText('2 个参数')).toBeTruthy()
  fireEvent.click(dialog.getByText('环境变量'))
  expect(dialog.getByText('API_TOKEN=••••')).toBeTruthy()
  expect(dialog.queryByText(/secret-must-stay-hidden/)).toBeNull()
  fireEvent.change(dialog.getByRole('searchbox', { name: '搜索 MCP 服务' }), { target: { value: 'unknown' } })
  expect(dialog.getByText('没有匹配的 MCP 服务')).toBeTruthy()
  fireEvent(dialogNode, new Event('cancel', { cancelable: true }))
  expect(screen.queryByRole('dialog', { name: '设置' })).toBeNull()
})

function compose(text: string) {
  const input = screen.getByRole('textbox', { name: '消息内容' })
  fireEvent.change(input, { target: { value: text } })
  fireEvent.keyDown(input, { key: 'Enter' })
  return input
}

const sendResult = (clientRequestId: string, nextSeat = seat, state: WorkbenchSendMessageResponse['receipt']['state'] = 'completed'): WorkbenchSendMessageResponse => ({
  seat: nextSeat, receipt: { clientRequestId, seatId: nextSeat.id, state, errorMessage: '', seq: nextSeat.lastSeq, updatedAt: timestamp },
})

it('retains the failed in-flight A as the FIFO head when B was queued during A', async () => {
  let reject!: (error: Error) => void
  const send = vi.fn<WorkbenchApi['send']>().mockImplementationOnce(() => new Promise((_, fail) => { reject = fail }))
    .mockImplementation(async (_, request) => sendResult(request.clientRequestId))
  render(<App workbench={openWorkbench(bootstrap, { send })} />)
  compose('FIFO A')
  compose('FIFO B')
  await act(async () => reject(new Error('A failed')))
  const queue = within(screen.getByRole('region', { name: '待发送队列' }))
  expect(queue.getByRole('alert').textContent).toBe('A failed')
  expect(queue.getAllByRole('listitem').map((entry) => entry.textContent)).toEqual(['FIFO A', 'FIFO B'])
  fireEvent.click(queue.getByRole('button', { name: '重发' }))
  await waitFor(() => expect(send.mock.calls.map(([, request]) => request.prompt)).toEqual(['FIFO A', 'FIFO A', 'FIFO B']))
  expect(send.mock.calls[1][1].clientRequestId).toBe(send.mock.calls[0][1].clientRequestId)
})

it('keeps an accepted ordinary A at the FIFO head until its late failure and retries A before B', async () => {
  let acceptA!: (result: WorkbenchSendMessageResponse) => void
  const running = { ...seat, running: true, activeTurnId: 'turn-A', permissionMode: 'auto' as const }
  const send = vi.fn<WorkbenchApi['send']>().mockImplementationOnce(() => new Promise((resolve) => { acceptA = resolve }))
    .mockImplementation(async (_, request) => sendResult(request.clientRequestId, { ...seat, lastSeq: 3 }))
  const steer = vi.fn<WorkbenchApi['steer']>(async (_, request) => sendResult(request.clientRequestId, running))
  const workbench = openWorkbench(bootstrap, { send, steer })
  render(<App workbench={workbench} />)
  const image = attachment('head.png')
  act(() => workbench.editDraft(seat.id, () => ({ prompt: '', images: [{ id: 'img-head', fileName: image.fileName, attachment: image }] })))
  compose('Accepted A')
  compose('Ordinary B')
  const original = send.mock.calls[0][1]
  await act(async () => acceptA(sendResult(original.clientRequestId, running, 'accepted')))
  expect(workbench.store.getState().outgoing[seat.id].queue.map((job) => job.prompt)).toEqual(['Accepted A', 'Ordinary B'])
  compose('Guide A')
  await waitFor(() => expect(steer).toHaveBeenCalledExactlyOnceWith(seat.id, expect.objectContaining({ prompt: 'Guide A', expectedTurnId: 'turn-A' })))
  expect(send).toHaveBeenCalledTimes(1)

  const idle = { ...running, running: false, activeTurnId: null, lastSeq: 2 }
  const failed = { ...sendResult(original.clientRequestId, idle, 'failed').receipt, errorMessage: 'A failed after acceptance' }
  act(() => workbench.reconcileSend(idle, failed))
  const queue = within(screen.getByRole('region', { name: '待发送队列' }))
  expect(await queue.findByRole('alert')).toHaveProperty('textContent', failed.errorMessage)
  expect(queue.getAllByRole('listitem').map((entry) => entry.textContent)).toEqual(['Accepted A', 'Ordinary B'])
  expect(send).toHaveBeenCalledTimes(1)
  fireEvent.click(queue.getByRole('button', { name: '重发' }))
  await waitFor(() => expect(send.mock.calls.map(([, request]) => request.prompt)).toEqual(['Accepted A', 'Accepted A', 'Ordinary B']))
  expect(send.mock.calls[1][1]).toEqual({ ...original, clientRequestId: expect.any(String) })
  expect(send.mock.calls[1][1].clientRequestId).not.toBe(original.clientRequestId)
})

it('automatically recovers when the first history says an external delivery lock has already cleared', async () => {
  const send = vi.fn<WorkbenchApi['send']>().mockRejectedValueOnce(new ApiError(409, '外部待核对', 'delivery_unknown_pending'))
    .mockImplementation(async (_, request) => sendResult(request.clientRequestId))
  const history = vi.fn<WorkbenchApi['history']>(async () => ({
    seat, items: [], receipts: [], watermarkSeq: 0, deliveryUnknownPending: false,
  }))
  const workbench = openWorkbench(bootstrap, { send, history })
  render(<App workbench={workbench} />)
  compose('Send after foreign release')
  await waitFor(() => expect(send).toHaveBeenCalledTimes(2))
  expect(history).toHaveBeenCalledExactlyOnceWith(seat.id)
  expect(send.mock.calls[1]).toEqual(send.mock.calls[0])
  expect(workbench.store.getState().outgoing[seat.id].delivery).toBeUndefined()
  expect(screen.queryByText(/服务端尚未确认送达锁已解除|外部待核对/)).toBeNull()
  expect(screen.getAllByText('Send after foreign release')).toHaveLength(1)
})

it.each(['manual refresh', 'resolve 404'] as const)('clears a stale foreign delivery card after %s', async (action) => {
  const foreign = { ...sendResult('old-request', seat, 'deliveryUnknown').receipt, seatId: 'foreign-seat', seq: 8 }
  const history = vi.fn<WorkbenchApi['history']>(async () => ({
    seat, items: [], receipts: [], watermarkSeq: 0, deliveryUnknownPending: false,
  }))
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId))
  const resolveReceipt = vi.fn<WorkbenchApi['resolveReceipt']>().mockRejectedValue(new ApiError(404, '回执已经移除'))
  const workbench = openWorkbench(bootstrap, { history, send, resolveReceipt })
  workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, snapshotVersion: 1,
    deliveryUnknownPending: true, receipts: [foreign] } } })
  render(<App workbench={workbench} />)

  const refresh = screen.getByRole('button', { name: '刷新送达状态' })
  expect(refresh).toHaveProperty('disabled', false)
  expect(screen.getByText('来源席 foreign-seat')).toBeTruthy()
  compose('Send after history confirms release')
  expect(send).not.toHaveBeenCalled()

  fireEvent.click(action === 'manual refresh' ? refresh : screen.getByRole('button', { name: '核对失败' }))
  await waitFor(() => expect(screen.queryByText('来源席 foreign-seat')).toBeNull())
  expect(history).toHaveBeenCalledExactlyOnceWith(seat.id)
  if (action === 'resolve 404') expect(resolveReceipt).toHaveBeenCalledExactlyOnceWith(seat.id, foreign.clientRequestId, 'failed', foreign.seatId)
  else expect(resolveReceipt).not.toHaveBeenCalled()
  expect(screen.queryByText('回执已经移除')).toBeNull()
  expect(workbench.store.getState().outgoing[seat.id].delivery).toBeUndefined()

  fireEvent.click(screen.getByRole('button', { name: '发送' }))
  await waitFor(() => expect(send).toHaveBeenCalledExactlyOnceWith(seat.id, expect.objectContaining({ prompt: 'Send after history confirms release' })))
})

it('serializes consecutive steers without changing B into a new message or losing its pinned native turn', async () => {
  const running = { ...seat, running: true, activeTurnId: 'same-turn', permissionMode: 'auto' as const }
  let finish!: (result: WorkbenchSendMessageResponse) => void
  const steer = vi.fn<WorkbenchApi['steer']>().mockImplementationOnce(() => new Promise((resolve) => { finish = resolve }))
    .mockImplementation(async (_, request) => sendResult(request.clientRequestId, running))
  const send = vi.fn<WorkbenchApi['send']>()
  const workbench = openWorkbench({ ...bootstrap, seats: [running] }, { steer, send })
  render(<App workbench={workbench} />)
  compose('Steer A')
  compose('Steer B')
  expect(steer).toHaveBeenCalledTimes(1)
  expect(workbench.store.getState().outgoing[seat.id].queue[1]).toMatchObject({ mode: 'steer', steer: { expectedTurnId: 'same-turn' } })
  const first = steer.mock.calls[0][1]
  await act(async () => finish(sendResult(first.clientRequestId, running)))
  await waitFor(() => expect(steer.mock.calls.map(([, request]) => [request.prompt, request.expectedTurnId]))
    .toEqual([['Steer A', 'same-turn'], ['Steer B', 'same-turn']]))
  expect(send).not.toHaveBeenCalled()
})

it('pauses a queued steer B after the original turn ends and sends it only with explicit confirmation', async () => {
  const running = { ...seat, running: true, activeTurnId: 'T1', permissionMode: 'auto' as const }
  let finish!: (result: WorkbenchSendMessageResponse) => void
  const steer = vi.fn<WorkbenchApi['steer']>(() => new Promise((resolve) => { finish = resolve }))
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId))
  const workbench = openWorkbench({ ...bootstrap, seats: [running] }, { steer, send })
  render(<App workbench={workbench} />)
  compose('T1 steer A')
  const image = attachment('follow-up.png')
  act(() => workbench.editDraft(seat.id, (draft) => ({ ...draft, images: [{ id: 'follow-up-draft', fileName: image.fileName, attachment: image }] })))
  compose('T1 steer B')
  const queuedB = workbench.store.getState().outgoing[seat.id].queue[1]
  expect(queuedB).toMatchObject({ mode: 'steer', steer: { expectedTurnId: 'T1' } })
  await act(async () => finish(sendResult(steer.mock.calls[0][1].clientRequestId, { ...running, running: false, activeTurnId: null })))
  const queue = within(screen.getByRole('region', { name: '待发送队列' }))
  expect(await queue.findByText('原轮已结束，引导待确认')).toBeTruthy()
  expect(queue.getByText('T1 steer B')).toBeTruthy()
  expect(queue.getByRole('button', { name: '取消' })).toBeTruthy()
  expect(steer).toHaveBeenCalledTimes(1)
  expect(send).not.toHaveBeenCalled()
  fireEvent.click(queue.getByRole('button', { name: '作为新轮发送' }))
  await waitFor(() => expect(send).toHaveBeenCalledExactlyOnceWith(seat.id, expect.objectContaining({
    prompt: queuedB.prompt, attachmentIds: [image.attachmentId], permissionMode: 'auto',
  })))
})

it('queues a running permission change as a normal next turn even when native steering is available', async () => {
  const running = { ...seat, running: true, activeTurnId: 'native-turn', permissionMode: 'ask' as const }
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId))
  const steer = vi.fn<WorkbenchApi['steer']>()
  const workbench = openWorkbench({ ...bootstrap, seats: [running] }, { send, steer })
  render(<App workbench={workbench} />)
  fireEvent.click(screen.getByRole('button', { name: '访问权限：请求批准' }))
  fireEvent.click(screen.getByRole('menuitemradio', { name: '完全访问权限' }))
  compose('New permission')
  expect(screen.getByText('本轮使用原权限，新权限消息将在下一轮发送')).toBeTruthy()
  expect(screen.getByText('本轮权限 · 请求批准 · 所选权限将在下一轮生效')).toBeTruthy()
  expect(steer).not.toHaveBeenCalled()
  expect(send).not.toHaveBeenCalled()
  act(() => workbench.store.setState({ seats: [{ ...running, running: false, activeTurnId: null }] }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({ prompt: 'New permission', permissionMode: 'full' })))
})

it('waits for a native turn ID and retries a not-ready steer only after the running seat state changes', async () => {
  const starting = { ...seat, running: true, activeTurnId: null, permissionMode: 'auto' as const }
  const ready = { ...starting, activeTurnId: 'native-ready' }
  const accepted = { ...sendResult('known-request', starting, 'accepted').receipt, turnId: 'req:known-request' }
  const active = { ...accepted, turnId: ready.activeTurnId, state: 'active' as const, seq: 1 }
  const steer = vi.fn<WorkbenchApi['steer']>().mockRejectedValueOnce(new ApiError(409, '启动或收尾', 'steer_turn_not_ready'))
    .mockImplementation(async (_, request) => sendResult(request.clientRequestId, ready))
  const send = vi.fn<WorkbenchApi['send']>()
  const history = vi.fn<WorkbenchApi['history']>(async () => ({ seat: ready, items: [], receipts: [active], watermarkSeq: 1, deliveryUnknownPending: false }))
  const workbench = openWorkbench({ ...bootstrap, seats: [starting] }, { send, steer, history })
  workbench.reconcileSend(starting, accepted)
  render(<App workbench={workbench} />)
  compose('Wait for native readiness')
  expect(steer).not.toHaveBeenCalled()
  expect(send).not.toHaveBeenCalled()
  expect(screen.getByText('正在等待轮次启动，可用时继续引导')).toBeTruthy()
  act(() => workbench.reconcileSend(ready, active))
  await waitFor(() => expect(history).toHaveBeenCalledExactlyOnceWith(seat.id))
  expect(steer).toHaveBeenCalledTimes(1)
  const first = steer.mock.calls[0][1]
  act(() => workbench.store.setState({ seats: [{ ...ready, updatedAt: '2026-11-27T06:00:01Z' }] }))
  await waitFor(() => expect(steer).toHaveBeenCalledTimes(2))
  expect(steer.mock.calls[1][1]).toEqual({ ...first, expectedTurnId: 'native-ready' })
  expect(send).not.toHaveBeenCalled()
})

it.each([
  { running: false, activeTurnId: null, message: '原轮已结束，引导待确认' },
  { running: true, activeTurnId: 'native-B', message: '无法证实仍是原轮，引导待确认' },
  { running: true, activeTurnId: null, message: '无法证实仍是原轮，引导待确认' },
])('keeps unverified pre-history steers for confirmation after the first WebSocket snapshot ($running, $activeTurnId)', async ({ running, activeTurnId, message }) => {
  vi.stubGlobal('WebSocket', TestSocket)
  const starting = { ...seat, running: true, activeTurnId: null, permissionMode: 'auto' as const, lastSeq: 1 }
  const snapshotSeat = { ...starting, running, activeTurnId, lastSeq: 2 }
  const idle = { ...snapshotSeat, running: false, activeTurnId: null, lastSeq: 3 }
  const original = { ...sendResult('original-A', snapshotSeat).receipt, turnId: 'native-A' }
  const steer = vi.fn<WorkbenchApi['steer']>()
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId, idle))
  const history = vi.fn<WorkbenchApi['history']>()
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => ({ ...bootstrap, seats: [starting] }),
    steer, send, history }, () => 'ws://127.0.0.1/ws/v1')
  render(<App workbench={workbench} />)
  const socket = TestSocket.connections[0]
  await act(async () => socket.open())
  expect(socket.sent).toContainEqual({ type: 'subscribe', seatId: seat.id, afterSeq: 0 })
  expect(workbench.store.getState().transcripts[seat.id]?.snapshotVersion).toBeUndefined()
  expect(workbench.store.getState().seats[0]).toMatchObject({ running: true, activeTurnId: null })

  compose('Guide B before the first snapshot')
  const queued = () => workbench.store.getState().outgoing[seat.id].queue[0]
  expect(queued()).toMatchObject({ mode: 'steer', steer: { expectedTurnId: undefined, initialRequestId: undefined } })
  expect(screen.queryByRole('button', { name: '作为新轮发送' })).toBeNull()
  act(() => socket.receive({ type: 'seat.snapshot', seat: snapshotSeat, items: [], receipts: [original],
    watermarkSeq: snapshotSeat.lastSeq, deliveryUnknownPending: false }))

  const queue = within(screen.getByRole('region', { name: '待发送队列' }))
  expect(await queue.findByRole('alert')).toHaveProperty('textContent', message)
  expect(queued()).toMatchObject({ mode: 'steer', failure: { nextTurn: true } })
  expect(queue.getByText('Guide B before the first snapshot')).toBeTruthy()
  expect(queue.getByRole('button', { name: '取消' })).toBeTruthy()
  expect(steer).not.toHaveBeenCalled()
  expect(send).not.toHaveBeenCalled()

  if (running) {
    act(() => socket.receive({ type: 'seat.snapshot', seat: idle, items: [], receipts: [original],
      watermarkSeq: idle.lastSeq, deliveryUnknownPending: false }))
    expect(send).not.toHaveBeenCalled()
  }
  fireEvent.click(queue.getByRole('button', { name: '作为新轮发送' }))
  await waitFor(() => expect(send).toHaveBeenCalledExactlyOnceWith(seat.id,
    expect.objectContaining({ prompt: 'Guide B before the first snapshot', permissionMode: 'auto' })))
  expect(steer).not.toHaveBeenCalled()
  expect(history).not.toHaveBeenCalled()
})

it.each([false, true])('requires confirmation when the startup request ends before a native turn ID (seat running: %s)', async (nextRunning) => {
  const starting = { ...seat, running: true, activeTurnId: null, permissionMode: 'auto' as const, lastSeq: 1 }
  const accepted = sendResult('startup-A', starting, 'accepted').receipt
  const steer = vi.fn<WorkbenchApi['steer']>()
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId, { ...seat, lastSeq: 3 }))
  const workbench = openWorkbench({ ...bootstrap, seats: [starting] }, { steer, send })
  act(() => workbench.reconcileSend(starting, accepted))
  render(<App workbench={workbench} />)
  compose('Guide B before a native turn ID')
  expect(workbench.store.getState().outgoing[seat.id].queue[0].steer?.initialRequestId).toBe(accepted.clientRequestId)

  const ended = { ...starting, running: nextRunning, lastSeq: 2 }
  act(() => workbench.reconcileSend(ended, { ...accepted, state: 'cancelled', seq: 2 }))
  const queue = within(screen.getByRole('region', { name: '待发送队列' }))
  expect(await queue.findByText('原轮已结束，引导待确认')).toBeTruthy()
  expect(queue.getByText('Guide B before a native turn ID')).toBeTruthy()
  expect(steer).not.toHaveBeenCalled()
  expect(send).not.toHaveBeenCalled()

  fireEvent.click(queue.getByRole('button', { name: '作为新轮发送' }))
  if (nextRunning) {
    expect(send).not.toHaveBeenCalled()
    act(() => workbench.store.setState({ seats: [{ ...ended, running: false }] }))
  }
  await waitFor(() => expect(send).toHaveBeenCalledExactlyOnceWith(seat.id,
    expect.objectContaining({ prompt: 'Guide B before a native turn ID' })))
  await waitFor(() => expect(screen.queryByRole('region', { name: '待发送队列' })).toBeNull())
  compose('Fresh message after the seat is idle')
  expect(send.mock.calls.map(([, request]) => request.prompt)).toEqual(['Guide B before a native turn ID', 'Fresh message after the seat is idle'])
  expect(steer).not.toHaveBeenCalled()
})

it('keeps a mismatched steer queued until the user explicitly changes it to a new-turn send', async () => {
  const running = { ...seat, running: true, activeTurnId: 'old-native', permissionMode: 'auto' as const }
  const changed = { ...running, activeTurnId: 'new-native', lastSeq: 2 }
  const history = vi.fn<WorkbenchApi['history']>(async () => ({ seat: changed, items: [], receipts: [], watermarkSeq: 2, deliveryUnknownPending: false }))
  const steer = vi.fn<WorkbenchApi['steer']>().mockRejectedValue(new ApiError(409, 'Mismatch', 'steer_turn_mismatch'))
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId))
  const workbench = openWorkbench({ ...bootstrap, seats: [running] }, { history, steer, send })
  render(<App workbench={workbench} />)
  compose('Never guide a different turn')
  expect(await screen.findByText('目标轮次已变化，引导待确认')).toBeTruthy()
  expect(steer).toHaveBeenCalledTimes(1)
  expect(send).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: '作为新轮发送' }))
  expect(send).not.toHaveBeenCalled()
  act(() => workbench.store.setState({ seats: [{ ...changed, running: false, activeTurnId: null }] }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({ prompt: 'Never guide a different turn' })))
})

it.each([['delivery_unknown_pending', 409], ['steer_delivery_unknown', 502]] as const)(
  'refreshes and renders the durable lock for %s and pauses sends until it is resolved', async (code, status) => {
    const running = { ...seat, running: true, activeTurnId: 'native-turn', permissionMode: 'auto' as const }
    const steer = vi.fn<WorkbenchApi['steer']>().mockRejectedValueOnce(new ApiError(status, '需要核对原生会话', code))
      .mockImplementation(async (_, request) => sendResult(request.clientRequestId, running))
    const send = vi.fn<WorkbenchApi['send']>()
    const lockId = () => status === 409 ? 'foreign-original' : steer.mock.calls[0][1].clientRequestId
    const resolveReceipt = vi.fn<WorkbenchApi['resolveReceipt']>(async (_, clientRequestId, state, originSeatId) => ({
      clientRequestId, seatId: originSeatId!, state, errorMessage: '', seq: 2, updatedAt: timestamp,
    }))
    const history = vi.fn<WorkbenchApi['history']>(async () => ({
      seat: { ...running, lastSeq: resolveReceipt.mock.calls.length ? 2 : 1 }, items: [], watermarkSeq: resolveReceipt.mock.calls.length ? 2 : 1,
      deliveryUnknownPending: !resolveReceipt.mock.calls.length,
      receipts: [{ clientRequestId: lockId(), seatId: status === 409 ? 'foreign-seat' : seat.id,
        state: resolveReceipt.mock.calls.length ? 'failed' : 'deliveryUnknown', errorMessage: '请核对送达', seq: resolveReceipt.mock.calls.length ? 2 : 1, updatedAt: timestamp }],
    }))
    render(<App workbench={openWorkbench({ ...bootstrap, seats: [running] }, { history, steer, send, resolveReceipt })} />)
    compose('Wait on delivery')
    const resolve = await screen.findByRole('button', { name: '核对失败' })
    expect(history).toHaveBeenCalledWith(seat.id)
    const input = screen.getByRole('textbox', { name: '消息内容' })
    fireEvent.change(input, { target: { value: 'Do not bypass the lock' } })
    expect(screen.getByRole('button', { name: '发送' })).toHaveProperty('disabled', true)
    expect(steer).toHaveBeenCalledTimes(1)
    expect(send).not.toHaveBeenCalled()
    fireEvent.click(resolve)
    await waitFor(() => expect(history).toHaveBeenCalledTimes(2))
    if (status === 409) await waitFor(() => expect(steer).toHaveBeenCalledTimes(2))
    else {
      expect(await screen.findByText('已核对未送达，请重发或移除此消息')).toBeTruthy()
      expect(steer).toHaveBeenCalledTimes(1)
    }
  },
)

it('uses the server Full default when the PUT persisted but the response was lost', async () => {
  let persisted = { ...bootstrap.preferences, defaultPermissionMode: 'ask' as const } as typeof bootstrap.preferences
  const savePreferences = vi.fn<WorkbenchApi['savePreferences']>(async (patch) => {
    persisted = { ...persisted, ...patch }
    throw new TypeError('Connection closed after commit')
  })
  const preferences = vi.fn<WorkbenchApi['preferences']>(async () => persisted)
  render(<App workbench={openWorkbench({ ...bootstrap, preferences: persisted }, { savePreferences, preferences })} />)
  fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
  const settings = within(await screen.findByRole('dialog', { name: '设置' }))
  const mode = settings.getByRole('combobox', { name: /默认访问权限/ })
  fireEvent.change(mode, { target: { value: 'full' } })
  await waitFor(() => expect(preferences).toHaveBeenCalledTimes(1))
  expect(await settings.findByText('已从服务端核对最新设置')).toBeTruthy()
  expect(mode).toHaveProperty('value', 'full')
  expect(settings.queryByText(/已恢复原值/)).toBeNull()
})

it.each([1024, 1280, 1380])('keeps all desktop panes docked with at least 420px for conversation at %ipx', async (width) => {
  vi.stubGlobal('innerWidth', width)
  const preferences = { ...bootstrap.preferences, sidebarWidth: 420, inspectorWidth: 560 }
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId))
  const { container } = render(<App workbench={openWorkbench({ ...bootstrap, preferences }, { send })} />)
  const toggle = screen.getByRole('button', { name: 'Git Diff' })
  expect(toggle.getAttribute('aria-pressed')).toBe('false')
  fireEvent.click(toggle)
  const inspector = await screen.findByRole('complementary', { name: '会话检视' })
  const nav = sidebar().getByRole('button', { name: '收起侧边栏' }).closest('.sidebar') as HTMLElement
  const leftWidth = parseInt(nav.style.getPropertyValue('--sidebar-width'), 10)
  const rightWidth = parseInt(inspector.style.getPropertyValue('--inspector-width'), 10)
  expect(width - leftWidth - rightWidth).toBeGreaterThanOrEqual(420)
  expect(leftWidth).toBeGreaterThanOrEqual(190)
  expect(rightWidth).toBeGreaterThanOrEqual(220)
  expect(nav.parentElement).toBe(container.querySelector('.workspace-main')?.parentElement)
  expect(inspector.parentElement).toBe(container.querySelector('.conversation-column')?.parentElement)
  expect(screen.queryByRole('button', { name: '收起检视浮层' })).toBeNull()
  const resize = screen.getByRole('separator', { name: '检视栏宽度' })
  expect(Number(resize.getAttribute('aria-valuemax'))).toBeLessThanOrEqual(width - 420 - leftWidth)
  const input = screen.getByRole('textbox', { name: '消息内容' })
  fireEvent.change(input, { target: { value: 'Composer stays accessible' } })
  fireEvent.click(screen.getByRole('button', { name: '发送' }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({ prompt: 'Composer stays accessible' })))
  fireEvent.click(screen.getByRole('button', { name: '关闭检视面板' }))
  expect(toggle.getAttribute('aria-pressed')).toBe('false')
})

it.each([780, 829])('shows only one docked side pane at %ipx', async (width) => {
  vi.stubGlobal('innerWidth', width)
  render(<App workbench={openWorkbench()} />)
  expect(sidebar()).toBeTruthy()
  fireEvent.keyDown(window, { key: 'l', ctrlKey: true })
  const inspector = await screen.findByRole('complementary', { name: '会话检视' })
  expect(width - parseInt(inspector.style.getPropertyValue('--inspector-width'), 10)).toBeGreaterThanOrEqual(420)
  expect(screen.queryByRole('complementary', { name: '工作区与会话' })).toBeNull()
  fireEvent.keyDown(window, { key: 'b', ctrlKey: true })
  expect(sidebar()).toBeTruthy()
  expect(screen.queryByRole('complementary', { name: '会话检视' })).toBeNull()
})

it('starts docked at 1446px without a dismiss overlay', async () => {
  vi.stubGlobal('innerWidth', 1446)
  render(<App workbench={openWorkbench()} />)
  expect(screen.getByRole('button', { name: 'Git Diff' }).getAttribute('aria-pressed')).toBe('true')
  expect(screen.queryByRole('button', { name: '收起检视浮层' })).toBeNull()
  expect(await screen.findByRole('button', { name: '关闭检视面板' })).toBeTruthy()
})

it('handles the seven default commands globally and ignores bare F2 while editing', async () => {
  vi.stubGlobal('innerWidth', 1280)
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(null)
  render(<App workbench={openWorkbench(bootstrap, { terminals: async () => [] })} />)
  const input = screen.getByRole('textbox', { name: '消息内容' })
  input.focus()
  expect(fireEvent.keyDown(input, { key: 'b', ctrlKey: true })).toBe(false)
  expect(screen.getByRole('button', { name: '展开侧边栏' }).title).toBe('展开左侧栏 (Ctrl+B)')
  expect(fireEvent.keyDown(input, { key: 'l', ctrlKey: true })).toBe(false)
  const inspectorToggle = screen.getByRole('button', { name: 'Git Diff' })
  expect(inspectorToggle.title).toBe('检视面板 (Ctrl+L)')
  expect(inspectorToggle.getAttribute('aria-pressed')).toBe('true')
  fireEvent.keyDown(input, { key: 'l', ctrlKey: true })
  expect(inspectorToggle.getAttribute('aria-pressed')).toBe('false')
  fireEvent.keyDown(input, { key: '`', ctrlKey: true })
  expect(screen.getByRole('button', { name: '终端' }).getAttribute('aria-pressed')).toBe('true')
  expect(await screen.findByRole('region', { name: '内置终端' })).toBeTruthy()
  fireEvent.keyDown(input, { key: 'k', ctrlKey: true })
  expect(document.activeElement).toBe(sidebar().getByRole('searchbox', { name: '搜索项目与会话' }))

  fireEvent.keyDown(input, { key: 'F2' })
  expect(screen.queryByRole('dialog', { name: '重命名会话' })).toBeNull()
  fireEvent.keyDown(document.body, { key: 'F2' })
  fireEvent.click(within(screen.getByRole('dialog', { name: '重命名会话' })).getByRole('button', { name: '关闭' }))
  fireEvent.keyDown(input, { key: 'n', ctrlKey: true })
  fireEvent.click(within(screen.getByRole('dialog', { name: '新建会话' })).getByRole('button', { name: '关闭' }))
  fireEvent.keyDown(input, { key: ',', ctrlKey: true })
  const settings = await screen.findByRole('dialog', { name: '设置' })
  fireEvent.keyDown(settings, { key: ',', ctrlKey: true })
  expect(screen.queryByRole('dialog', { name: '设置' })).toBeNull()
})

it('records, disables and resets bindings and reports local conflicts and server rejection', async () => {
  let persisted = bootstrap.preferences
  const savePreferences = vi.fn<WorkbenchApi['savePreferences']>(async (patch) => (persisted = mergePreferencePatch(persisted, patch)))
  const workbench = openWorkbench(bootstrap, { savePreferences })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
  const settings = within(await screen.findByRole('dialog', { name: '设置' }))
  fireEvent.click(settings.getByRole('button', { name: '快捷键' }))
  const record = settings.getByRole('button', { name: '录制切换左侧栏' })
  expect(settings.getAllByRole('button', { name: /^录制/ })).toHaveLength(7)

  fireEvent.click(record)
  expect(record.textContent).toBe('按下新快捷键，Esc 取消')
  fireEvent.keyDown(record, { key: 'Escape' })
  expect(record.getAttribute('aria-pressed')).toBe('false')
  fireEvent.click(record)
  fireEvent.keyDown(record, { key: 'l', ctrlKey: true })
  expect(settings.getByText('Ctrl+L 已用于「切换右侧检视栏」')).toBeTruthy()
  expect(screen.getByRole('button', { name: 'Git Diff' }).getAttribute('aria-pressed')).toBe('false')
  expect(savePreferences).not.toHaveBeenCalled()

  fireEvent.click(record)
  fireEvent.keyDown(record, { key: 'q', ctrlKey: true, altKey: true, shiftKey: true, metaKey: true })
  const combo = 'Ctrl+Alt+Shift+Meta+Q'
  await waitFor(() => expect(savePreferences).toHaveBeenLastCalledWith({ shortcuts: { toggleSidebar: combo } }))
  expect(sidebar().getByRole('button', { name: '收起侧边栏' }).title).toContain(combo)
  expect(workbench.store.getState().preferences.shortcuts.toggleInspector).toBe('Ctrl+L')
  fireEvent.click(settings.getByRole('button', { name: '禁用切换左侧栏' }))
  await waitFor(() => expect(savePreferences).toHaveBeenLastCalledWith({ shortcuts: { toggleSidebar: '' } }))
  expect(settings.getByText('已禁用')).toBeTruthy()
  fireEvent.click(settings.getByRole('button', { name: '恢复默认切换左侧栏' }))
  await waitFor(() => expect(savePreferences).toHaveBeenLastCalledWith({ shortcuts: { toggleSidebar: 'Ctrl+B' } }))
  fireEvent.click(settings.getByRole('button', { name: '恢复全部默认' }))
  await waitFor(() => expect(savePreferences).toHaveBeenLastCalledWith({ shortcuts: defaultShortcuts }))

  savePreferences.mockRejectedValueOnce(new ApiError(400, '快捷键被系统保留'))
  fireEvent.click(record)
  fireEvent.keyDown(record, { key: 'y', ctrlKey: true })
  expect(await settings.findByText(/设置保存失败.*快捷键被系统保留/)).toBeTruthy()
  expect(record.getAttribute('aria-pressed')).toBe('false')
  expect(workbench.store.getState().preferences.shortcuts).toEqual(defaultShortcuts)
})

it('shows a single optimistic bubble before HTTP settles and deduplicates the canonical item', async () => {
  let finish!: (result: WorkbenchSendMessageResponse) => void
  const send = vi.fn<WorkbenchApi['send']>(() => new Promise((resolve) => { finish = resolve }))
  const workbench = openWorkbench(bootstrap, { send })
  render(<App workbench={workbench} />)
  const input = compose('Optimistic first frame')
  expect(input).toHaveProperty('value', '')
  expect(screen.getByText('Optimistic first frame').closest('.user-bubble')).toBeTruthy()
  expect(screen.getByText('正在发送…')).toBeTruthy()
  const id = send.mock.calls[0][1].clientRequestId
  act(() => workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [
    item('Optimistic first frame', { itemId: `user:${id}`, kind: 'userMessage' }),
  ] } } }))
  expect(screen.getAllByText('Optimistic first frame')).toHaveLength(1)
  await act(async () => finish(sendResult(id)))
  expect(screen.getAllByText('Optimistic first frame')).toHaveLength(1)
  expect(screen.queryByText('正在发送…')).toBeNull()
})

it('removes a rejected optimistic bubble, restores the exact draft and attachment and reuses its request ID', async () => {
  let reject!: (error: Error) => void
  const send = vi.fn<WorkbenchApi['send']>()
    .mockImplementationOnce(() => new Promise((_, fail) => { reject = fail }))
    .mockImplementation(async (_, request) => sendResult(request.clientRequestId))
  const image = attachment('pending.png')
  const images = [{ id: 'draft-img', fileName: image.fileName, attachment: image }]
  const workbench = openWorkbench(bootstrap, { send })
  workbench.store.setState({ drafts: { [seat.id]: { prompt: ' draft to restore ', images } } })
  render(<App workbench={workbench} />)
  fireEvent.click(screen.getByRole('button', { name: '发送' }))
  expect(screen.getByRole('textbox', { name: '消息内容' })).toHaveProperty('value', '')
  expect(screen.getByText('draft to restore').closest('.user-bubble')).toBeTruthy()
  expect(screen.queryByRole('button', { name: '移除图片 pending.png' })).toBeNull()
  await act(async () => reject(new Error('网关断开')))
  expect(within(document.querySelector('.timeline') as HTMLElement).queryByText('draft to restore')).toBeNull()
  expect(screen.getByRole('textbox', { name: '消息内容' })).toHaveProperty('value', ' draft to restore ')
  expect(workbench.store.getState().drafts[seat.id]?.images).toEqual(images)
  expect(screen.getByRole('alert')).toHaveProperty('textContent', '网关断开')
  fireEvent.click(screen.getByRole('button', { name: '发送' }))
  await waitFor(() => expect(send.mock.calls[1]).toEqual(send.mock.calls[0]))
})

it('keeps stored seat permissions across default changes and restores full access when Cursor rejects a downgrade', async () => {
  const cursor = { ...target, provider: 'cursor' as const, instanceId: 'cursor',
    capabilities: { ...target.capabilities, permissionModeDescriptions: { ask: 'Cursor 专属请求说明' } } }
  const cursorSeat = { ...seat, provider: cursor.provider, instanceId: cursor.instanceId, permissionMode: 'full' as const }
  const send = vi.fn<WorkbenchApi['send']>().mockRejectedValue(new ApiError(409, '拒绝', 'cursor_permission_downgrade_unsupported'))
  const workbench = openWorkbench({ ...bootstrap, seats: [cursorSeat, otherSeat], targets: [cursor] }, { send })
  render(<App workbench={workbench} />)
  await act(async () => workbench.setPreferences({ defaultPermissionMode: 'ask' }))
  fireEvent.click(screen.getByRole('button', { name: '访问权限：完全访问权限' }))
  expect(screen.getByText('Cursor 专属请求说明')).toBeTruthy()
  fireEvent.click(screen.getByRole('menuitemradio', { name: '请求批准' }))
  compose('Try a lower mode')
  expect(await screen.findByText('Cursor 已在完全访问下持久化，无法原地降权，请新建会话')).toBeTruthy()
  expect(screen.getByRole('button', { name: '访问权限：完全访问权限' })).toBeTruthy()
  expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({ permissionMode: 'ask' }))
})

it('steers on a running seat with a separate Stop button and excludes model and permission from the steer wire shape', async () => {
  const runningSeat = { ...seat, running: true, activeTurnId: 'native-turn', permissionMode: 'ask' as const }
  const steer = vi.fn<WorkbenchApi['steer']>(async (_, request) => sendResult(request.clientRequestId, runningSeat))
  const send = vi.fn<WorkbenchApi['send']>()
  const cancel = vi.fn<WorkbenchApi['cancel']>(async () => {})
  render(<App workbench={openWorkbench({ ...bootstrap, seats: [runningSeat] }, { steer, send, cancel })} />)
  const input = compose('Guide the running turn')
  expect(input).toHaveProperty('readOnly', false)
  expect(steer).toHaveBeenCalledWith(seat.id, { clientRequestId: expect.any(String), prompt: 'Guide the running turn', attachmentIds: undefined, expectedTurnId: 'native-turn' })
  expect(screen.getByText('本轮权限 · 请求批准')).toBeTruthy()
  expect(send).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: '停止' }))
  expect(cancel).toHaveBeenCalledExactlyOnceWith(seat.id)
  await waitFor(() => expect(screen.queryByText('正在发送…')).toBeNull())
})

it('edits the last message inline only after the turn stops and resends it with its images and a fresh request ID', async () => {
  const running = { ...seat, running: true, activeTurnId: 'native-original', lastSeq: 1 }
  const idle = { ...seat, running: false, activeTurnId: null, lastSeq: 3 }
  const send = vi.fn<WorkbenchApi['send']>()
    .mockImplementationOnce(async (_, { clientRequestId }) => sendResult(clientRequestId, running, 'accepted'))
    .mockImplementation(async (_, { clientRequestId }) => sendResult(clientRequestId, idle))
  const cancel = vi.fn<WorkbenchApi['cancel']>(async () => {})
  const steer = vi.fn<WorkbenchApi['steer']>()
  const image = attachment('keep.png')
  const workbench = openWorkbench(bootstrap, { send, cancel, steer })
  render(<App workbench={workbench} />)
  act(() => workbench.editDraft(seat.id, () => ({ prompt: '', images: [{ id: 'image', fileName: image.fileName, attachment: image }] })))
  const input = compose('Original stopped message')
  const original = send.mock.calls[0][1]
  await waitFor(() => expect(workbench.store.getState().outgoing[seat.id].awaiting?.requestId).toBe(original.clientRequestId))
  const bubble = item('Original stopped message', { itemId: `user:${original.clientRequestId}`, turnId: 'native-original',
    kind: 'userMessage', attachments: [image], seq: 2 })
  act(() => workbench.store.setState(({ transcripts }) => ({ transcripts: {
    ...transcripts, [seat.id]: { ...transcripts[seat.id], items: [bubble] },
  } })))
  fireEvent.change(input, { target: { value: 'Separate composer draft' } })
  fireEvent.click(screen.getByRole('button', { name: '停止' }))
  expect(cancel).toHaveBeenCalledExactlyOnceWith(seat.id)
  expect(screen.queryByRole('button', { name: '修改已停止的消息' })).toBeNull()
  await act(async () => { workbench.reconcileSend(idle, { ...sendResult(original.clientRequestId, idle, 'cancelled').receipt, turnId: bubble.turnId }) })

  fireEvent.click(await screen.findByRole('button', { name: '修改已停止的消息' }))
  let field = screen.getByRole('textbox', { name: '修改已停止的消息' })
  expect(field).toHaveProperty('value', 'Original stopped message')
  expect(screen.getByRole('button', { name: '预览图片 keep.png' })).toBeTruthy()
  fireEvent.change(field, { target: { value: 'Discard this edit' } })
  fireEvent.keyDown(field, { key: 'Escape' })
  expect(screen.getByText('Original stopped message', { selector: 'p' })).toBeTruthy()
  expect(document.activeElement).toBe(screen.getByRole('button', { name: '修改已停止的消息' }))
  expect(send).toHaveBeenCalledTimes(1)

  fireEvent.click(screen.getByRole('button', { name: '修改已停止的消息' }))
  field = screen.getByRole('textbox', { name: '修改已停止的消息' })
  fireEvent.change(field, { target: { value: 'Edited follow-up' } })
  fireEvent.click(screen.getByRole('button', { name: '发送修改' }))
  await waitFor(() => expect(send).toHaveBeenCalledTimes(2))
  const changed = send.mock.calls[1][1]
  expect(changed).toEqual({ ...original, prompt: 'Edited follow-up', clientRequestId: expect.any(String) })
  expect(changed.clientRequestId).not.toBe(original.clientRequestId)
  expect(input).toHaveProperty('value', 'Separate composer draft')
  expect(screen.getByText('Original stopped message', { selector: 'p' })).toBeTruthy()
  expect(screen.getByText('命令已停止')).toBeTruthy()
  expect(screen.getByText('Edited follow-up')).toBeTruthy()
  expect(screen.queryByRole('button', { name: '修改已停止的消息' })).toBeNull()
  expect(steer).not.toHaveBeenCalled()
})

it('keeps inline resend unavailable while delivery is uncertain', () => {
  const workbench = openWorkbench()
  const receipt = sendResult('unconfirmed-stop', seat, 'deliveryUnknown').receipt
  workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, deliveryUnknownPending: true, receipts: [receipt],
    items: [item('Delivery not confirmed', { itemId: 'user:unconfirmed-stop', kind: 'userMessage' })],
  } } })
  render(<App workbench={workbench} />)
  expect(screen.getByRole('button', { name: '核对已取消' })).toBeTruthy()
  expect(screen.queryByRole('button', { name: '修改已停止的消息' })).toBeNull()
})

it.each(['steer_not_supported', 'seat_not_running'] as const)('requires confirmation to send a bound steer after %s', async (code) => {
  const runningSeat = { ...seat, running: true, activeTurnId: 'native-turn', permissionMode: 'auto' as const }
  const steer = vi.fn<WorkbenchApi['steer']>().mockRejectedValue(new ApiError(409, 'Conflict', code))
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId))
  const history = vi.fn<WorkbenchApi['history']>(async () => ({ seat, items: [], receipts: [], watermarkSeq: 0, deliveryUnknownPending: false }))
  const workbench = openWorkbench({ ...bootstrap, seats: [runningSeat] }, { steer, send, history })
  render(<App workbench={workbench} />)
  compose('Fallback prompt')
  const oldId = steer.mock.calls[0][1].clientRequestId
  if (code === 'steer_not_supported') {
    expect(await screen.findByText('当前 Agent 不支持引导，引导待确认')).toBeTruthy()
    expect(send).not.toHaveBeenCalled()
  } else {
    expect(await screen.findByText('原轮已结束，引导待确认')).toBeTruthy()
    expect(send).not.toHaveBeenCalled()
  }
  expect(screen.getAllByText('Fallback prompt')).toHaveLength(1)
  fireEvent.click(screen.getByRole('button', { name: '作为新轮发送' }))
  act(() => workbench.store.setState({ seats: [seat] }))
  await waitFor(() => expect(send).toHaveBeenCalledExactlyOnceWith(seat.id, expect.objectContaining({ clientRequestId: oldId })))
})

it('drains a running seat queue in FIFO order, pauses on a failed send and supports remove and retry', async () => {
  const runningSeat = { ...seat, running: true }
  const send = vi.fn<WorkbenchApi['send']>().mockRejectedValueOnce(new Error('第一条排队消息发送失败'))
    .mockImplementationOnce(async (_, request) => sendResult(request.clientRequestId, { ...runningSeat, lastSeq: 1 }, 'accepted'))
    .mockImplementation(async (_, request) => sendResult(request.clientRequestId))
  const steer = vi.fn<WorkbenchApi['steer']>()
  const preferences = { ...bootstrap.preferences, followUpMode: 'queue' as const }
  const workbench = openWorkbench({ ...bootstrap, seats: [runningSeat], preferences }, { send, steer })
  render(<App workbench={workbench} />)
  compose('First queued')
  compose('Second queued')
  compose('Remove me')
  const queue = within(screen.getByRole('region', { name: '待发送队列' }))
  expect(queue.getByText('待发送队列 (3)')).toBeTruthy()
  fireEvent.click(queue.getByRole('button', { name: '移除排队消息 3' }))
  expect(queue.queryByText('Remove me')).toBeNull()
  expect(send).not.toHaveBeenCalled()
  expect(steer).not.toHaveBeenCalled()
  act(() => workbench.store.setState({ seats: [seat] }))
  expect(await queue.findByRole('alert')).toHaveProperty('textContent', '第一条排队消息发送失败')
  expect(send.mock.calls.map(([, request]) => request.prompt)).toEqual(['First queued'])
  fireEvent.click(queue.getByRole('button', { name: '重发' }))
  await waitFor(() => expect(send).toHaveBeenCalledTimes(2))
  expect(send.mock.calls[1][1]).toEqual(send.mock.calls[0][1])
  const done = sendResult(send.mock.calls[1][1].clientRequestId, { ...seat, lastSeq: 2 })
  act(() => workbench.reconcileSend(done.seat, done.receipt))
  await waitFor(() => expect(send.mock.calls.map(([, request]) => request.prompt)).toEqual(['First queued', 'First queued', 'Second queued']))
})

it('copies an entire final answer as Markdown and resets the success icon', async () => {
  const descriptor = Object.getOwnPropertyDescriptor(navigator, 'clipboard')
  const writeText = vi.fn(async () => {})
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } })
  vi.useFakeTimers()
  try {
    const workbench = openWorkbench()
    const text = '**Whole answer**\n\n- with Markdown'
    workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [item(text)] } } })
    render(<App workbench={workbench} />)
    await act(async () => fireEvent.click(screen.getByRole('button', { name: '复制回复' })))
    expect(writeText).toHaveBeenCalledExactlyOnceWith(text)
    expect(screen.getByRole('button', { name: '已复制回复' })).toBeTruthy()
    act(() => vi.advanceTimersByTime(1_500))
    expect(screen.getByRole('button', { name: '复制回复' })).toBeTruthy()
  } finally {
    vi.useRealTimers()
    if (descriptor) Object.defineProperty(navigator, 'clipboard', descriptor)
    else Reflect.deleteProperty(navigator, 'clipboard')
  }
})

it('keeps interleaved updates in one disclosure and copies only the final answer', async () => {
  const running = { ...seat, running: true, activeTurnId: 'turn' }
  const workbench = openWorkbench({ ...bootstrap, seats: [running, otherSeat] })
  const updates = [
    item('Opening progress', { itemId: 'progress', phase: 'commentary' }),
    item('Read files first', { itemId: 'reason', kind: 'reasoning' }),
    item('Second progress', { itemId: 'older-unmarked' }),
    item('', { itemId: 'tool', kind: 'toolCall', tool: { callId: 'tool', name: 'read_file', inputJson: '{}', outputText: '', isError: false } }),
  ]
  workbench.store.setState({ transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: updates } } })
  render(<App workbench={workbench} />)
  expect(screen.getByRole('button', { name: /正在调用.*read_file.*4 步/ }).getAttribute('aria-expanded')).toBe('false')
  expect(screen.queryByText('Opening progress')).toBeNull()
  expect(screen.queryByRole('button', { name: '复制回复' })).toBeNull()
  act(() => workbench.store.setState({ seats: [seat, otherSeat], transcripts: { [seat.id]: { ...emptyTranscript, ready: true,
    items: [...updates, item('The final answer', { phase: 'final' })],
  } } }))
  const process = screen.getByRole('button', { name: '已思考并执行 4 步' })
  expect(process.getAttribute('aria-expanded')).toBe('false')
  fireEvent.click(process)
  const details = within(screen.getByRole('region', { name: '过程步骤' }))
  expect(details.getByText('Opening progress')).toBeTruthy()
  expect(details.getByText('Second progress')).toBeTruthy()
  expect(details.getByText('思考过程')).toBeTruthy()
  expect(details.getByText('read_file')).toBeTruthy()
  expect(screen.getAllByRole('button', { name: '复制回复' })).toHaveLength(1)
  expect(within(screen.getByText('The final answer').closest('article')!).getByRole('button', { name: '复制回复' })).toBeTruthy()
})

it('preloads Rule and Skill after bootstrap without waiting and reuses the outstanding or cached reads', async () => {
  const rules: EcosystemResponse['rules'] = { ruleSource: 'C:/rules.md', exists: true, content: '# Preloaded', sizeBytes: 11, targets: [], issues: [] }
  const data: EcosystemResponse = { agents: [], mcp: [], rules,
    skills: { skillSource: 'C:/skills', ruleSource: rules.ruleSource, items: [], primaryItems: [], targets: [], issues: [] } }
  let finishRules!: (value: typeof rules) => void
  const loadRules = vi.fn(() => new Promise<typeof rules>((resolve) => { finishRules = resolve }))
  const requests = vi.fn()
  const settingsSection: WorkbenchApi['settingsSection'] = async (section) => {
    requests(section)
    return (section === 'rules' ? { ...data, rules: await loadRules() } : data)[section]
  }
  const workbench = openWorkbench(bootstrap, { settingsSection, fonts: async () => ({ fonts: [] }) })
  expect(await workbench.refresh()).toBe(true)
  expect(requests.mock.calls).toEqual([['rules'], ['skills']])
  render(<App workbench={workbench} />)
  const openRules = async () => {
    fireEvent.click(sidebar().getByRole('button', { name: '设置' }))
    const dialog = within(await screen.findByRole('dialog', { name: '设置' }))
    fireEvent.click(dialog.getByRole('button', { name: 'Rule' }))
    return dialog
  }
  const dialog = await openRules()
  expect(dialog.getByText('正在读取本机配置…')).toBeTruthy()
  expect(loadRules).toHaveBeenCalledTimes(1)
  await act(async () => finishRules(rules))
  expect(dialog.getByRole('textbox', { name: '规则正文' })).toHaveProperty('value', rules.content)
  fireEvent.click(dialog.getByRole('button', { name: '关闭' }))
  expect((await openRules()).getByRole('textbox', { name: '规则正文' })).toHaveProperty('value', rules.content)
  expect(requests.mock.calls).toEqual([['rules'], ['skills']])
})

it('starts a single-seat session from the home composer and hands the first prompt to the send queue', async () => {
  const freshGroup = { ...group, id: 'fresh-group', kind: 'single' as const, title: 'Hello home' }
  const freshSeat = { ...seat, id: 'fresh', groupId: freshGroup.id, title: 'Hello home' }
  let finishCreating!: (result: { group: typeof freshGroup; seat: typeof freshSeat }) => void
  const createGroup = vi.fn<WorkbenchApi['createGroup']>(() => new Promise((resolve) => { finishCreating = resolve }))
  let finishSending!: (result: WorkbenchSendMessageResponse) => void
  const send = vi.fn<WorkbenchApi['send']>(() => new Promise((resolve) => { finishSending = resolve }))
  const workbench = openWorkbench({ ...bootstrap, groups: [], seats: [] }, { createGroup, send })
  render(<App workbench={workbench} />)
  const start = screen.getByRole('button', { name: '开始会话' }) as HTMLButtonElement
  expect(start.disabled).toBe(true)
  fireEvent.change(screen.getByRole('textbox', { name: '新会话首条消息' }), { target: { value: 'Hello home\nwith details' } })
  fireEvent.click(start)
  expect(screen.getByText('Hello home with details')).toBeTruthy()
  expect(screen.getByRole('status').textContent).toBe('正在创建会话…')
  expect(createGroup).toHaveBeenCalledExactlyOnceWith({ workspaceId: workspace.id, kind: 'single', title: 'Hello home',
    provider: target.provider, instanceId: target.instanceId, deferNativeSession: true })
  expect(send).not.toHaveBeenCalled()
  expect(workbench.store.getState().seatId).toBe('')

  await act(async () => finishCreating({ group: freshGroup, seat: freshSeat }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(freshSeat.id, expect.objectContaining({ prompt: 'Hello home\nwith details', permissionMode: 'auto' })))
  expect(workbench.store.getState().seatId).toBe(freshSeat.id)
  expect(screen.queryByRole('textbox', { name: '新会话首条消息' })).toBeNull()
  expect(screen.getAllByText('Hello home with details')).toHaveLength(1)
  expect(screen.queryByText('正在创建会话…')).toBeNull()
  await act(async () => finishSending(sendResult(send.mock.calls[0][1].clientRequestId, freshSeat)))
})

it('restores the exact first draft and focuses it when creating the home session fails', async () => {
  let reject!: (failure: Error) => void
  const createGroup = vi.fn<WorkbenchApi['createGroup']>(() => new Promise((_, fail) => { reject = fail }))
  const send = vi.fn<WorkbenchApi['send']>()
  render(<App workbench={openWorkbench({ ...bootstrap, groups: [], seats: [] }, { createGroup, send })} />)
  const draft = '  Keep my first message  '
  const input = screen.getByRole('textbox', { name: '新会话首条消息' })
  fireEvent.change(input, { target: { value: draft } })
  fireEvent.keyDown(input, { key: 'Enter' })
  expect(screen.getByText('Keep my first message')).toBeTruthy()
  await act(async () => reject(new Error('创建会话失败')))
  const restored = screen.getByRole('textbox', { name: '新会话首条消息' })
  expect(restored).toHaveProperty('value', draft)
  expect(document.activeElement).toBe(restored)
  expect(screen.getByRole('alert').textContent).toBe('创建会话失败')
  expect(send).not.toHaveBeenCalled()
})

it('delivers the first message in the background if the user opens another session during creation', async () => {
  const freshGroup = { ...group, id: 'created-in-background', kind: 'single' as const, title: 'Background prompt' }
  const freshSeat = { ...seat, id: 'new-background-seat', groupId: freshGroup.id, title: freshGroup.title }
  let finish!: (result: { group: typeof freshGroup; seat: typeof freshSeat }) => void
  const createGroup = vi.fn<WorkbenchApi['createGroup']>(() => new Promise((resolve) => { finish = resolve }))
  const send = vi.fn<WorkbenchApi['send']>(async (_, request) => sendResult(request.clientRequestId, freshSeat))
  const workbench = openWorkbench(bootstrap, { createGroup, send })
  workbench.selectSeat('')
  render(<App workbench={workbench} />)
  fireEvent.change(screen.getByRole('textbox', { name: '新会话首条消息' }), { target: { value: freshGroup.title } })
  fireEvent.click(screen.getByRole('button', { name: '开始会话' }))
  fireEvent.click(sidebar().getByRole('button', { name: seat.title }))
  await act(async () => finish({ group: freshGroup, seat: freshSeat }))
  expect(send).toHaveBeenCalledExactlyOnceWith(freshSeat.id, expect.objectContaining({ prompt: freshGroup.title }))
  expect(workbench.store.getState().seatId).toBe(seat.id)
  expect(sidebar().getByRole('button', { name: freshSeat.title })).toBeTruthy()
})

it('lists recent sessions newest first with their project when the recent filter is active', () => {
  const later = { ...otherSeat, updatedAt: '2026-11-27T07:00:00Z' }
  render(<App workbench={openWorkbench({ ...bootstrap, seats: [seat, later] })} />)
  fireEvent.click(sidebar().getByRole('button', { name: '最近' }))
  const rows = sidebar().getAllByRole('button').filter((button) => button.classList.contains('tree-link'))
  expect(rows.map((button) => button.getAttribute('aria-label'))).toEqual(['Second seat', 'First seat'])
  expect(sidebar().getAllByText(workspace.name)).toHaveLength(2)
  expect(sidebar().queryByText(group.title)).toBeNull()
})

it('imports the selected Codex sidebar as projects without creating chats', async () => {
  const other = { ...target, key: 'codex:secondary', instanceId: 'secondary', displayName: 'Other Codex' }
  const imported = { ...workspace, id: 'imported', name: 'Imported project', rootPath: 'D:\\One', rootPaths: ['D:\\One', 'D:\\Two'] }
  const importWorkspacePaths = vi.fn(async () => ({ workspaces: [imported], skipped: 2 }))
  const createGroup = vi.fn()
  const workbench = openWorkbench({ ...bootstrap, targets: [target, other] }, { importWorkspacePaths, createGroup })
  render(<App workbench={workbench} />)
  fireEvent.click(sidebar().getByRole('button', { name: '同步工作区' }))
  const dialog = within(screen.getByRole('dialog', { name: '同步工作区' }))
  fireEvent.change(dialog.getByRole('combobox', { name: '来源 Codex 实例' }), { target: { value: other.instanceId } })
  fireEvent.click(dialog.getByRole('button', { name: '同步' }))
  expect(await dialog.findByText('已同步 1 个项目，跳过 2 个')).toBeTruthy()
  expect(importWorkspacePaths).toHaveBeenCalledWith(other.instanceId)
  expect(createGroup).not.toHaveBeenCalled()
  fireEvent.click(dialog.getByRole('button', { name: '完成' }))
  expect(sidebar().getByText(imported.name)).toBeTruthy()
  expect(workbench.store.getState().seatId).toBe(seat.id)
})

it('edits project folders and exposes pin, archive, and remove through the project menu', async () => {
  const secondPath = 'D:\\Shared'
  const thirdPath = 'D:\\More'
  let project = { ...workspace, rootPaths: [workspace.rootPath, secondPath], pinned: false }
  const updateWorkspace = vi.fn<WorkbenchApi['updateWorkspace']>(async (_, patch) => {
    project = { ...project, ...patch, rootPath: patch.rootPaths?.[0] ?? project.rootPath }
    return project
  })
  const archiveGroup = vi.fn<WorkbenchApi['archiveGroup']>(async (_, archived) => ({ ...group, archived }))
  const workbench = openWorkbench({ ...bootstrap, workspaces: [project] }, {
    updateWorkspace, archiveGroup, bootstrap: async () => ({ ...bootstrap, workspaces: [project] }),
  })
  render(<App workbench={workbench} />)
  const openActions = () => fireEvent.click(sidebar().getByRole('button', { name: '项目操作 ' + project.name }))
  openActions()
  fireEvent.click(screen.getByRole('button', { name: '置顶' }))
  await waitFor(() => expect(workbench.store.getState().workspaces[0].pinned).toBe(true))
  openActions()
  expect(screen.getByRole('button', { name: '取消置顶' })).toBeTruthy()
  expect(screen.queryByRole('button', { name: '分区' })).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: '编辑' }))

  const edit = within(screen.getByRole('dialog', { name: '编辑项目' }))
  fireEvent.change(edit.getByRole('textbox', { name: '项目名称' }), { target: { value: 'New project name' } })
  fireEvent.click(edit.getByRole('button', { name: '手动添加路径' }))
  fireEvent.change(edit.getByRole('textbox', { name: '目录路径' }), { target: { value: secondPath + '\n' + thirdPath } })
  fireEvent.click(edit.getByRole('button', { name: '添加路径' }))
  fireEvent.click(edit.getByRole('button', { name: '设为主要目录 ' + thirdPath }))
  fireEvent.click(edit.getByRole('button', { name: '移除路径 ' + workspace.rootPath }))
  fireEvent.click(edit.getByRole('button', { name: '保存' }))
  await waitFor(() => expect(screen.queryByRole('dialog', { name: '编辑项目' })).toBeNull())
  expect(updateWorkspace).toHaveBeenLastCalledWith(workspace.id, { name: 'New project name', rootPaths: [thirdPath, secondPath] })
  expect(workbench.store.getState().seatId).toBe(seat.id)
  openActions()
  fireEvent.click(screen.getByRole('button', { name: '归档聊天' }))
  fireEvent.click(within(screen.getByRole('dialog', { name: '归档项目聊天' })).getByRole('button', { name: '归档' }))
  await waitFor(() => expect(workbench.store.getState().groups[0].archived).toBe(true))
  expect(archiveGroup).toHaveBeenCalledWith(group.id, true)
  openActions()
  fireEvent.click(screen.getByRole('button', { name: '移除项目' }))
  expect(screen.getByRole('dialog', { name: '移除工作区' })).toBeTruthy()
})

it('shows an update only when available and reports download progress after confirmation', () => {
  window.__WORKBENCH_CONFIG__ = { titleBar: 'custom' }
  const host = new EventTarget()
  const postMessage = vi.fn()
  vi.stubGlobal('chrome', { webview: { postMessage, addEventListener: host.addEventListener.bind(host), removeEventListener: host.removeEventListener.bind(host) } })
  const workbench = createWorkbench(createApi('test'), () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  const receive = (phase: string, fields = {}) => act(() => {
    host.dispatchEvent(new MessageEvent('message', { data: { type: 'appUpdate', phase, ...fields } }))
  })
  render(<App workbench={workbench} />)
  const updateButton = () => screen.getByRole('button', { name: '有新版可更新' })
  expect(postMessage).toHaveBeenCalledWith({ type: 'appUpdate', action: 'check' })
  expect(screen.queryByRole('button', { name: '有新版可更新' })).toBeNull()

  receive('available', { version: '2.2.0' })
  fireEvent.click(updateButton())
  expect(screen.getByRole('dialog', { name: '更新 MieDeck 2.2.0' }).textContent).toContain('更新会自动重启软件并暂时停止您的 Agent')
  fireEvent.click(screen.getByRole('button', { name: '取消' }))
  expect(screen.queryByRole('dialog')).toBeNull()
  expect(postMessage).not.toHaveBeenCalledWith({ type: 'appUpdate', action: 'apply' })

  fireEvent.click(updateButton())
  fireEvent.click(screen.getByRole('button', { name: '确认' }))
  expect(postMessage).toHaveBeenCalledWith({ type: 'appUpdate', action: 'apply' })
  receive('downloading', { version: '2.2.0', progress: 42 })
  expect(screen.getByRole('progressbar', { name: '更新进度' })).toHaveProperty('value', 42)
  expect(screen.queryByRole('button', { name: '取消' })).toBeNull()
  receive('available', { version: '2.2.0', error: '下载超时' })
  expect(screen.getByRole('alert').textContent).toBe('下载超时')
  fireEvent.click(screen.getByRole('button', { name: '确认' }))
  receive('restarting', { version: '2.2.0' })
  expect(screen.getByText('正在重启 MieDeck…')).toBeTruthy()
  expect(screen.getByRole('progressbar', { name: '更新进度' })).toHaveProperty('value', 100)
  receive('unavailable')
  expect(screen.queryByRole('button', { name: '有新版可更新' })).toBeNull()
})

it('draws the window chrome only when the host opts in and relays window actions to it', () => {
  const listeners: ((event: { data: unknown }) => void)[] = []
  const postMessage = vi.fn()
  vi.stubGlobal('chrome', { webview: { postMessage, addEventListener: (_: string, listener: (event: { data: unknown }) => void) => listeners.push(listener),
    removeEventListener: () => {} } })
  window.__WORKBENCH_CONFIG__ = { titleBar: 'custom', appAvatarUrl: '/avatars/app-midnight.png' }
  const { container } = render(<App workbench={openWorkbench()} />)
  expect(container.querySelector('.titlebar .brand-mark img')?.getAttribute('src')).toBe('/avatars/app-midnight.png')
  fireEvent.click(screen.getByRole('button', { name: '最小化' }))
  expect(postMessage).toHaveBeenLastCalledWith({ type: 'window', action: 'minimize' })
  fireEvent.mouseDown(container.querySelector('.titlebar-spacer')!, { button: 0 })
  expect(postMessage).toHaveBeenLastCalledWith({ type: 'window', action: 'drag' })
  fireEvent.mouseDown(screen.getByRole('button', { name: '关闭' }), { button: 0 })
  expect(postMessage).toHaveBeenLastCalledWith({ type: 'window', action: 'drag' })
  expect(postMessage.mock.calls.filter(([message]) => message.action === 'drag')).toHaveLength(1)
  act(() => listeners.forEach((listener) => listener({ data: { type: 'windowState', maximized: true, appAvatarUrl: '/avatars/app-evening.png' } })))
  expect(container.querySelector('.titlebar .brand-mark img')?.getAttribute('src')).toBe('/avatars/app-evening.png')
  fireEvent.click(screen.getByRole('button', { name: '还原' }))
  expect(postMessage).toHaveBeenLastCalledWith({ type: 'window', action: 'maximize' })
  cleanup()
  delete window.__WORKBENCH_CONFIG__
  render(<App workbench={openWorkbench()} />)
  expect(screen.queryByRole('button', { name: '最小化' })).toBeNull()
})
