// @vitest-environment jsdom

import { afterEach, expect, it, vi } from 'vitest'
import { createWorkbench } from '../store/workbenchStore'
import { bootstrap } from '../test/fixtures'
import { createApi, readToken, webSocketUrl } from './api'

afterEach(() => {
  window.history.replaceState(null, '', '/')
  window.sessionStorage.clear()
  delete window.__WORKBENCH_CONFIG__
  vi.unstubAllGlobals()
})

it('sends font and Rule operations to the settings endpoints with their wire payloads', async () => {
  const fetchMock = vi.fn<typeof fetch>().mockImplementation(async () => Response.json({}))
  vi.stubGlobal('fetch', fetchMock)
  const api = createApi('test')
  await api.fonts()
  await api.saveRuleSource('# Shared rules')
  await api.syncRules({ agents: ['Cursor'], dryRun: true })
  await api.openRule('folder')
  expect(fetchMock.mock.calls.map(([url, init]) => [url, init?.method, init?.body && JSON.parse(String(init.body))])).toEqual([
    ['/api/v1/settings/fonts', 'GET', undefined],
    ['/api/v1/settings/rules/source', 'PUT', { content: '# Shared rules' }],
    ['/api/v1/settings/rules/sync', 'POST', { agents: ['Cursor'], dryRun: true }],
    ['/api/v1/settings/rules/open', 'POST', { kind: 'folder' }],
  ])
})

it('exchanges a browser launch code once before connecting HTTP and WebSocket', async () => {
  window.history.replaceState(null, '', '/?code=one-time&token=obsolete&panel=git#changes')
  window.sessionStorage.setItem('workbench.token', 'stale-session')
  let finishExchange!: (response: Response) => void
  const exchange = new Promise<Response>((resolve) => { finishExchange = resolve })
  const fetchMock = vi.fn<typeof fetch>().mockReturnValueOnce(exchange).mockResolvedValueOnce(Response.json(bootstrap))
  const openSocket = vi.fn()
  vi.stubGlobal('fetch', fetchMock)
  vi.stubGlobal('WebSocket', class {
    close() {}
    constructor(url: string) { openSocket(url) }
  })

  const workbench = createWorkbench()
  try {
    workbench.start()
    workbench.stop()
    workbench.start()
    expect(window.location.search).toBe('?panel=git')
    expect(window.location.hash).toBe('#changes')
    expect(fetchMock).toHaveBeenCalledTimes(1)
    const [url, request] = fetchMock.mock.calls[0]
    expect(url).toBe('/api/v1/auth/exchange')
    expect(request?.method).toBe('POST')
    expect(request?.body).toBe(JSON.stringify({ code: 'one-time' }))
    expect(new Headers(request?.headers).has('X-Workbench-Token')).toBe(false)
    expect(openSocket).not.toHaveBeenCalled()

    finishExchange(Response.json({ token: 'fresh-token' }))
    await vi.waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))
    expect(window.sessionStorage.getItem('workbench.token')).toBe('fresh-token')
    expect(fetchMock).toHaveBeenCalledTimes(2)
    expect(fetchMock.mock.calls[1][0]).toBe('/api/v1/bootstrap')
    expect(new Headers(fetchMock.mock.calls[1][1]?.headers).get('X-Workbench-Token')).toBe('fresh-token')
    expect(openSocket).toHaveBeenCalledExactlyOnceWith(webSocketUrl('fresh-token'))
  } finally {
    workbench.stop()
  }
})

it('surfaces a rejected code and leaves the connection closed', async () => {
  window.history.replaceState(null, '', '/?code=expired')
  const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(Response.json({ message: '工作台兑换码无效或已过期' }, { status: 401 }))
  const openSocket = vi.fn()
  vi.stubGlobal('fetch', fetchMock)
  vi.stubGlobal('WebSocket', openSocket)

  const workbench = createWorkbench()
  try {
    workbench.start()
    await vi.waitFor(() => expect(workbench.store.getState().bootstrapError).toBe('工作台兑换码无效或已过期'))
    expect(workbench.store.getState().connection).toBe('offline')
    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(openSocket).not.toHaveBeenCalled()
    expect(window.location.search).toBe('')
  } finally {
    workbench.stop()
  }
})

it('prioritizes WebView2 injection and retains compatibility with token URLs', () => {
  window.history.replaceState(null, '', '/?token=legacy')
  window.__WORKBENCH_CONFIG__ = { token: 'webview-token' }
  expect(readToken()).toBe('webview-token')
  expect(window.location.search).toBe('')

  delete window.__WORKBENCH_CONFIG__
  window.history.replaceState(null, '', '/?token=browser-token')
  expect(readToken()).toBe('browser-token')
  expect(window.location.search).toBe('')
  expect(readToken()).toBe('browser-token')
})

it('writes the theme using an authenticated PUT to the preferences endpoint', async () => {
  const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(Response.json({ theme: 'light' }))
  vi.stubGlobal('fetch', fetchMock)
  await expect(createApi('test-token').saveTheme('light')).resolves.toEqual({ theme: 'light' })
  const [url, request] = fetchMock.mock.calls[0]
  expect(url).toBe('/api/v1/preferences/theme')
  expect(request?.method).toBe('PUT')
  expect(request?.body).toBe(JSON.stringify({ theme: 'light' }))
  expect(new Headers(request?.headers).get('X-Workbench-Token')).toBe('test-token')
})

it('preserves the error code from the steer response and encodes a subagent ID as one segment', async () => {
  const fetchMock = vi.fn<typeof fetch>()
    .mockResolvedValueOnce(Response.json({ code: 'seat_not_running', message: '轮次已经结束' }, { status: 409 }))
    .mockResolvedValueOnce(Response.json({ items: [], sourceLabel: '编队' }))
  vi.stubGlobal('fetch', fetchMock)
  const api = createApi('test')
  await expect(api.steer('seat one', { clientRequestId: 'key', expectedTurnId: 'native-turn', prompt: 'hello' })).rejects.toMatchObject({
    status: 409, code: 'seat_not_running', message: '轮次已经结束',
  })
  await api.subagentContext('seat one', 'native:child/1')
  expect(fetchMock.mock.calls.map(([url]) => url)).toEqual([
    '/api/v1/seats/seat%20one/steer', '/api/v1/seats/seat%20one/subagents/native%3Achild%2F1',
  ])
  expect(JSON.parse(String(fetchMock.mock.calls[0][1]?.body))).toMatchObject({ expectedTurnId: 'native-turn' })
})
