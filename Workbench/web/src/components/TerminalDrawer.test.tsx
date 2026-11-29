// @vitest-environment jsdom

import { cleanup, render, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { createApi } from '../lib/api'
import { createWorkbench } from '../store/workbenchStore'
import { workspace } from '../test/fixtures'
import TerminalDrawer from './TerminalDrawer'

const fit = vi.hoisted(() => vi.fn())
vi.mock('@xterm/addon-fit', () => ({ FitAddon: class { fit = fit } }))
vi.mock('@xterm/xterm', () => ({
  Terminal: vi.fn(class {
    constructor(public options: { fontFamily: string; fontSize: number }) {}
    loadAddon() {}
    open(host: HTMLElement) { Object.defineProperties(host, { clientWidth: { value: 300 }, clientHeight: { value: 200 } }) }
    onResize() { return { dispose() {} } }
    onData() { return { dispose() {} } }
    dispose() {}
  }),
}))

afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.clearAllMocks() })

it('updates the open xterm instance and refits for both live font changes', async () => {
  vi.stubGlobal('ResizeObserver', class { observe() {} disconnect() {} })
  const { Terminal } = await import('@xterm/xterm')
  const workbench = createWorkbench({ ...createApi('test'), terminals: async () => [{ terminalId: 't', workspaceId: workspace.id,
    cwd: workspace.rootPath, columns: 100, rows: 24, running: true }] })
  const props = { workbench, workspaceId: workspace.id, visible: true, online: true, theme: 'dark' as const, close: vi.fn() }
  const view = render(<TerminalDrawer {...props} monoFontFamily="" fontSize={14} />)
  await waitFor(() => expect(fit).toHaveBeenCalledTimes(1))
  const terminal = vi.mocked(Terminal).mock.instances[0]
  expect(terminal.options).toMatchObject({ fontFamily: 'Cascadia Mono, Consolas, monospace', fontSize: 13 })
  view.rerender(<TerminalDrawer {...props} monoFontFamily="JetBrains Mono" fontSize={14} />)
  await waitFor(() => expect(fit).toHaveBeenCalledTimes(2))
  expect(terminal.options.fontFamily).toBe('"JetBrains Mono", Cascadia Mono, Consolas, monospace')
  view.rerender(<TerminalDrawer {...props} monoFontFamily="JetBrains Mono" fontSize={20} />)
  await waitFor(() => expect(fit).toHaveBeenCalledTimes(3))
  expect(terminal.options.fontSize).toBe(18)
  expect(Terminal).toHaveBeenCalledTimes(1)
})
