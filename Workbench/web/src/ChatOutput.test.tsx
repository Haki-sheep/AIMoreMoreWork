// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { App } from './App'
import { ChatOutputContext } from './components/ChatOutput'
import { Markdown } from './components/Markdown'
import { createApi } from './lib/api'
import { createWorkbench } from './store/workbenchStore'
import { emptyTranscript } from './store/transcript'
import { bootstrap, item, seat, workspace } from './test/fixtures'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

it('renders Markdown GIF, video and audio and keeps raw HTML and unsafe URLs inert', async () => {
  const previewOutput = vi.fn(async () => ({ path: 'C:/project/demo.mp4', url: '/outputs/video' }))
  const text = '![动态图](https://example.com/loop.gif)\n\n[演示视频](./demo.mp4)\n\n[录音](https://example.com/voice.mp3)\n\n' +
    '![unsafe](javascript:alert(1))\n\n<img src="https://example.com/hidden.gif" onerror="alert(1)">'
  const view = render(<ChatOutputContext.Provider value={{ seatId: seat.id, api: { ...createApi('test'), previewOutput } }}>
    <Markdown text={text} />
  </ChatOutputContext.Provider>)
  expect(screen.getByRole('img', { name: '动态图' })).toHaveProperty('src', 'https://example.com/loop.gif')
  expect(screen.getByRole('link', { name: '演示视频' }).className).toBe('markdown-file')
  expect(view.container.querySelector('audio')?.getAttribute('src')).toBe('https://example.com/voice.mp3')
  await waitFor(() => expect(view.container.querySelector('video')?.getAttribute('src')).toBe('/outputs/video'))
  expect(view.container.querySelector('video')).toHaveProperty('controls', true)
  expect(previewOutput).toHaveBeenCalledWith(seat.id, { path: './demo.mp4' })
  expect(view.container.querySelectorAll('img')).toHaveLength(1)
})

it('opens contextual menus on blue links and resolves Windows file paths for Explorer', async () => {
  const revealOutput = vi.fn(async () => {})
  const open = vi.spyOn(window, 'open').mockImplementation(() => null)
  const writeText = vi.fn(async () => {})
  const previous = Object.getOwnPropertyDescriptor(navigator, 'clipboard')
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } })
  try {
    render(<ChatOutputContext.Provider value={{ seatId: seat.id, api: { ...createApi('test'), revealOutput } }}>
      <Markdown text="[项目文件](</C:/My Workspace/a.txt:12>) 和 [网页](https://example.com/read)" />
    </ChatOutputContext.Provider>)
    const file = screen.getByRole('link', { name: '项目文件' })
    expect(file.title).toBe('C:/My Workspace/a.txt')
    fireEvent.contextMenu(file, { clientX: 10, clientY: 20 })
    fireEvent.click(within(screen.getByRole('menu')).getByRole('menuitem', { name: '复制文件路径' }))
    expect(writeText).toHaveBeenCalledWith('C:/My Workspace/a.txt')
    fireEvent.click(file)
    expect(revealOutput).toHaveBeenCalledWith(seat.id, { path: 'C:/My Workspace/a.txt' })
    fireEvent.keyDown(screen.getByRole('link', { name: '网页' }), { key: 'F10', shiftKey: true })
    fireEvent.click(within(screen.getByRole('menu')).getByRole('menuitem', { name: '在浏览器中打开' }))
    expect(open).toHaveBeenCalledWith('https://example.com/read', '_blank', 'noopener,noreferrer')
  } finally {
    if (previous) Object.defineProperty(navigator, 'clipboard', previous)
    else Reflect.deleteProperty(navigator, 'clipboard')
  }
})

it('shows a historical Codex-generated image below the final reply with process steps still collapsed', async () => {
  const previewOutput = vi.fn(async () => ({ path: 'C:/codex/generated_images/thread/exec-123.png', url: '/outputs/generated' }))
  const workbench = createWorkbench({ ...createApi('test'), previewOutput }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({
    ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online',
    transcripts: { [seat.id]: { ...emptyTranscript, ready: true, items: [
      item('生成图片', { itemId: 'user', kind: 'userMessage', seq: 1 }),
      item('imageGeneration', { itemId: 'exec-123', kind: 'toolCall', seq: 2, tool: {
        callId: 'exec-123', name: 'imageGeneration', isError: false, inputJson: '', outputText: 'legacy data',
      } }),
      item('图片画好了', { itemId: 'reply', seq: 3, phase: 'final' }),
    ] } },
  })
  render(<App workbench={workbench} />)
  const image = await screen.findByRole('img', { name: '生成的图片' })
  expect(image.getAttribute('src')).toBe('/outputs/generated')
  expect(screen.getByRole('button', { name: /已思考并执行 1 步/ }).getAttribute('aria-expanded')).toBe('false')
  expect(previewOutput).toHaveBeenCalledWith(seat.id, { itemId: 'exec-123' })
})
