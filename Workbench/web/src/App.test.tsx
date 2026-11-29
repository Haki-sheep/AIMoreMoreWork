// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { App } from './App'
import { createApi } from './lib/api'
import { createWorkbench } from './store/workbenchStore'
import { emptyTranscript, mergeEvent, mergeSnapshot } from './store/transcript'
import { bootstrap, event, item, seat, target, timestamp, workspace } from './test/fixtures'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

it('shows a reconnect action while the local gateway is unavailable', () => {
  const workbench = createWorkbench(createApi('test'), () => 'ws://127.0.0.1')
  const start = vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({ connection: 'reconnecting', bootstrapError: 'HTTP 502 · /bootstrap' })
  render(<App workbench={workbench} />)
  expect(screen.getByText('等待本机网关连接后载入工作区')).toBeTruthy()
  expect(screen.getByRole('status').textContent).toContain('HTTP 502')
  fireEvent.click(screen.getByRole('button', { name: '立即重连' }))
  expect(start).toHaveBeenCalledTimes(2)
})

it('renders grouped seats, structured messages, model controls, Git and approvals', async () => {
  const decide = vi.fn(async () => {})
  const gitStatus = vi.fn(async () => ({
    workspaceId: workspace.id, rootPath: workspace.rootPath, isGitRepository: true, branch: 'main', headSha: 'abcdef0123',
    isEmptyRepo: false, fileList: [{ path: 'src/file.ts', indexStatus: 'M', worktreeStatus: ' ', isUntracked: false, isBinary: false, additions: 1, deletions: 1 }],
  }))
  const gitDiff = vi.fn(async () => ({ path: 'src/file.ts', staged: true, isBinary: false, isUntracked: false, diffText: '@@ -2 +2 @@\n-old\n+new\n' }))
  const workbench = createWorkbench({ ...createApi('test'), decide, gitStatus, gitDiff }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({
    ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online',
    transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [
      item('Working note', { kind: 'reasoning', itemId: 'reasoning' }),
      item('', { kind: 'toolCall', itemId: 'tool', status: 'failed', tool: { callId: 'tool', name: 'Disk check', inputJson: '{}', outputText: 'Error', isError: true } }),
      item('', { kind: 'approval', itemId: 'ask', status: 'pending', approval: { approvalId: 'ask', kind: 'tool', title: 'Allow command', description: '', commandText: 'git status', pathText: '', resolved: false } }),
      item('**Bold reply**\n\n```ts\nconst safe = "<tag>"\n```\n\n[x](javascript:alert(1))\n\n<img src=x onerror=alert(1)>', { phase: 'final' }),
    ] } },
  })
  const view = render(<App workbench={workbench} />)
  const group = screen.getByText('Review team').closest('details')
  expect(group?.open).toBe(true)
  expect(screen.getByRole('button', { name: 'Second seat' })).toBeTruthy()
  expect(screen.queryByText('Delta 实时流')).toBeNull()
  expect(screen.getByRole('combobox', { name: '模型' })).toHaveProperty('value', 'model-a')
  expect(screen.getByRole('combobox', { name: '思考档位' })).toHaveProperty('value', 'high')
  expect(screen.getByText('Bold reply').tagName).toBe('STRONG')
  expect(within(view.container).getByText('ts')).toBeTruthy()
  expect(screen.getByRole('button', { name: '复制' })).toBeTruthy()
  expect(view.container.querySelector('[href^="javascript:"]')).toBeNull()
  expect(view.container.querySelector('.markdown img')).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: '已思考并执行 2 步' }))
  expect(screen.getByText('思考过程')).toBeTruthy()
  expect(screen.getByText('Disk check')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: '批准' }))
  expect(decide).toHaveBeenCalledWith(seat.id, 'ask', 'approve')
  fireEvent.click(screen.getByRole('button', { name: 'Git Diff' }))
  const file = await screen.findByRole('button', { name: /file\.ts/ })
  fireEvent.click(file)
  const diff = await screen.findByRole('table', { name: '统一差异' })
  expect(within(diff).getByText('-old').closest('tr')?.className).toBe('removed')
  expect(within(diff).getByText('+new').closest('tr')?.className).toBe('added')
  expect(gitStatus).toHaveBeenCalledWith(workspace.id)
  expect(gitDiff).toHaveBeenCalledWith(workspace.id, 'src/file.ts', true)
})

it('reuses the client request ID when retrying the same draft', async () => {
  const send = vi.fn<ReturnType<typeof createApi>['send']>()
    .mockRejectedValueOnce(new Error('连接中断'))
    .mockResolvedValueOnce({ seat: { ...seat, running: true }, receipt: {
      clientRequestId: 'server-receipt', seatId: seat.id, state: 'accepted', errorMessage: '', seq: 1, updatedAt: timestamp,
    } })
  const workbench = createWorkbench({ ...createApi('test'), send }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({ ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online' })
  render(<App workbench={workbench} />)
  const input = screen.getByRole('textbox', { name: '消息内容' })
  fireEvent.change(input, { target: { value: 'Check the project' } })
  fireEvent.keyDown(input, { key: 'Enter', shiftKey: true })
  expect(send).toHaveBeenCalledTimes(0)
  fireEvent.keyDown(input, { key: 'Enter' })
  expect(await screen.findByRole('alert')).toHaveProperty('textContent', '连接中断')
  fireEvent.keyDown(input, { key: 'Enter' })
  expect(await screen.findByRole('button', { name: '停止' })).toBeTruthy()
  expect(send.mock.calls[0][1].clientRequestId).toBeTruthy()
  expect(send.mock.calls[0]).toEqual(send.mock.calls[1])
  expect(input).toHaveProperty('value', '')
})

it('keeps pre-turn failures under their originating messages after a newer receipt arrives', () => {
  const workbench = createWorkbench(createApi('test'), () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  const transcript = mergeSnapshot(emptyTranscript, {
    seat, watermarkSeq: 6, deliveryUnknownPending: true, items: [
      item('Open native session', { kind: 'userMessage', itemId: 'user:first', turnId: '' }),
      item('Confirm delivery', { kind: 'userMessage', itemId: 'imported-user', turnId: 'req:second' }),
      item('A later command', { kind: 'userMessage', itemId: 'user:last', turnId: 'last-native-turn' }),
    ], receipts: [
      { clientRequestId: 'first', seatId: seat.id, state: 'failed', errorMessage: '原生会话创建失败', seq: 2, updatedAt: timestamp },
      { clientRequestId: 'second', seatId: seat.id, turnId: 'req:second', state: 'deliveryUnknown', errorMessage: '原生端未确认送达', seq: 4, updatedAt: timestamp },
      { clientRequestId: 'last', seatId: seat.id, turnId: 'last-native-turn', state: 'completed', errorMessage: '', seq: 6, updatedAt: timestamp },
    ],
  })
  const updated = mergeEvent(transcript, event(7, 'receipt.updated', {
    clientRequestId: 'no-item', seatId: seat.id, state: 'failed', errorMessage: '没有可配对的失败回执', updatedAt: timestamp,
  }, ''))
  workbench.store.setState({ ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online',
    transcripts: { [seat.id]: updated } })
  const view = render(<App workbench={workbench} />)
  const first = screen.getByText('Open native session').closest('.timeline-entry') as HTMLElement
  expect(within(first).getByRole('status').textContent).toContain('命令失败')
  expect(within(first).getByText('原生会话创建失败')).toBeTruthy()
  const second = screen.getByText('Confirm delivery').closest('.timeline-entry') as HTMLElement
  expect(within(second).getByRole('status').textContent).toContain('送达状态待确认')
  expect(within(second).getByText('原生端未确认送达')).toBeTruthy()
  expect(screen.getByText('命令已完成')).toBeTruthy()
  expect(screen.getByText('没有可配对的失败回执').closest('.timeline')).toBeTruthy()
  expect(view.container.querySelectorAll('.composer-region .receipt')).toHaveLength(0)
})

it.each([false, true])('guides approvals to the desktop when required (capability supports approvals: %s)', (supportsApprovals) => {
  const desktopTarget = { ...target, capabilities: { ...target.capabilities, streamMode: 'snapshot' as const, supportsApprovals } }
  const decide = vi.fn(async () => {})
  const workbench = createWorkbench({ ...createApi('test'), decide }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  const approval = { approvalId: 'desktop', title: '工具审批', kind: 'tool', description: supportsApprovals ? '前往桌面处理' : '',
    commandText: '', pathText: '', resolved: false }
  workbench.store.setState({ ...bootstrap, targets: [desktopTarget], workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online',
    transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [item('', { kind: 'approval', status: 'pending', approval })] } } })
  render(<App workbench={workbench} />)
  const header = screen.getByRole('banner')
  expect(within(header).getByText(workspace.name)).toHaveProperty('title', workspace.rootPath)
  expect(within(header).getByRole('heading', { name: seat.title })).toBeTruthy()
  expect(header.querySelector('.workspace-heading')?.childElementCount).toBe(1)
  expect(header.querySelector('.stream-tag, .workspace-context')).toBeNull()
  expect(screen.queryByText(/工具审批请在 .* 桌面端确认/)).toBeNull()
  expect(screen.getByText('桌面审批').closest('.approval-readonly')).toBeTruthy()
  expect(screen.queryByRole('button', { name: '批准' })).toBeNull()
  expect(screen.queryByRole('button', { name: '拒绝' })).toBeNull()
  expect(decide).not.toHaveBeenCalled()
})

it('lets the user explicitly resolve a deliveryUnknown receipt from the chat UI', async () => {
  const resolveReceipt = vi.fn<ReturnType<typeof createApi>['resolveReceipt']>().mockResolvedValueOnce({
    clientRequestId: 'stuck-req', seatId: seat.id, state: 'failed', errorMessage: '人工核对未送达', seq: 5, updatedAt: timestamp,
  })
  const workbench = createWorkbench({ ...createApi('test'), resolveReceipt }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({
    ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online',
    drafts: { [seat.id]: { prompt: 'retry', error: '外部会话存在未确认终态的请求 stuck-req' } },
    transcripts: { [seat.id]: {
      ...emptyTranscript, ready: true,
      items: [item('原请求', { kind: 'userMessage', itemId: 'user:stuck-req', turnId: 'req:stuck-req' })],
      receipts: [{ clientRequestId: 'stuck-req', seatId: seat.id, turnId: 'req:stuck-req', state: 'deliveryUnknown', errorMessage: '原轮次结果待确认', seq: 2, updatedAt: timestamp }],
    } },
  })
  render(<App workbench={workbench} />)
  expect(screen.getByRole('button', { name: '核对已完成' })).toBeTruthy()
  expect(screen.getByRole('button', { name: '核对已取消' })).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: '核对失败' }))
  expect(resolveReceipt).toHaveBeenCalledWith(seat.id, 'stuck-req', 'failed', seat.id)
  await vi.waitFor(() => expect(screen.getByText('命令失败')).toBeTruthy())
  expect(screen.queryByRole('button', { name: '核对失败' })).toBeNull()
  expect(workbench.store.getState().drafts[seat.id]?.error).toBe('')
})

it('renders distinct same-id deliveryUnknown cards by origin seat and passes originSeatId on resolve', async () => {
  const resolveReceipt = vi.fn<ReturnType<typeof createApi>['resolveReceipt']>().mockResolvedValueOnce({
    clientRequestId: 'shared-req', seatId: 'origin-b', state: 'failed', errorMessage: '核对 B', seq: 0, updatedAt: timestamp,
  })
  const workbench = createWorkbench({ ...createApi('test'), resolveReceipt }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({
    ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online',
    transcripts: { [seat.id]: {
      ...emptyTranscript, ready: true, items: [],
      receipts: [
        { clientRequestId: 'shared-req', seatId: 'origin-a', state: 'deliveryUnknown', errorMessage: '原席 A 未知', seq: 0, updatedAt: timestamp },
        { clientRequestId: 'shared-req', seatId: 'origin-b', state: 'deliveryUnknown', errorMessage: '原席 B 未知', seq: 0, updatedAt: timestamp },
      ],
    } },
  })
  render(<App workbench={workbench} />)
  expect(screen.getByText('来源席 origin-a')).toBeTruthy()
  expect(screen.getByText('来源席 origin-b')).toBeTruthy()
  const buttons = screen.getAllByRole('button', { name: '核对失败' })
  expect(buttons).toHaveLength(2)
  fireEvent.click(buttons[1])
  expect(resolveReceipt).toHaveBeenCalledWith(seat.id, 'shared-req', 'failed', 'origin-b')
  await vi.waitFor(() => expect(screen.getAllByRole('button', { name: '核对失败' })).toHaveLength(1))
  expect(screen.getByText('来源席 origin-a')).toBeTruthy()
})
