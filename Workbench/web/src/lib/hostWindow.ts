import { useEffect, useState } from 'react'
import type { WorkbenchUpdateRequest, WorkbenchUpdateState } from '../../../../Source/Workbench/Contracts/workbench.v1'

export type HostWindowAction = 'drag' | 'minimize' | 'maximize' | 'close'

type HostMessage = { type: 'windowState'; maximized: boolean; appAvatarUrl?: string }
type HostWebView = {
  postMessage: (message: { type: 'window'; action: HostWindowAction } | WorkbenchUpdateRequest) => void
  addEventListener: (type: 'message', listener: (event: { data: unknown }) => void) => void
  removeEventListener: (type: 'message', listener: (event: { data: unknown }) => void) => void
}

function hostWebView() {
  return (window as Window & { chrome?: { webview?: HostWebView } }).chrome?.webview
}

/** 宿主注入 titleBar custom 时由前端绘制标题栏与窗口按钮 */
export function usesCustomTitleBar() {
  return window.__WORKBENCH_CONFIG__?.titleBar === 'custom' && !!hostWebView()
}

export function sendWindowAction(action: HostWindowAction) {
  hostWebView()?.postMessage({ type: 'window', action })
}

export function useHostUpdate() {
  const [state, setState] = useState<WorkbenchUpdateState>({ type: 'appUpdate', phase: 'unavailable' })
  useEffect(() => {
    if (!usesCustomTitleBar()) return
    const webview = hostWebView()
    if (!webview) return
    function receive(event: { data: unknown }) {
      const message = event.data as WorkbenchUpdateState | null
      if (message?.type === 'appUpdate') setState(message)
    }
    const check = () => webview.postMessage({ type: 'appUpdate', action: 'check' })
    webview.addEventListener('message', receive)
    check()
    const interval = window.setInterval(check, 60 * 60 * 1000)
    return () => {
      window.clearInterval(interval)
      webview.removeEventListener('message', receive)
    }
  }, [])
  return state
}

export function applyHostUpdate() {
  hostWebView()?.postMessage({ type: 'appUpdate', action: 'apply' })
}

export function useHostAppAvatar() {
  const [url, setUrl] = useState(() => window.__WORKBENCH_CONFIG__?.appAvatarUrl ?? '/avatars/app.png')
  useEffect(() => {
    if (!usesCustomTitleBar()) return
    const webview = hostWebView()
    function receive(event: { data: unknown }) {
      const message = event.data as HostMessage | null
      if (message?.type === 'windowState' && typeof message.appAvatarUrl === 'string') setUrl(message.appAvatarUrl)
    }
    webview?.addEventListener('message', receive)
    return () => webview?.removeEventListener('message', receive)
  }, [])
  return url
}

export function useHostMaximized(enabled: boolean) {
  const [maximized, setMaximized] = useState(false)
  useEffect(() => {
    const webview = hostWebView()
    if (!enabled || !webview) return
    function receive(event: { data: unknown }) {
      const message = event.data as HostMessage | null
      if (message?.type === 'windowState') setMaximized(message.maximized)
    }
    webview.addEventListener('message', receive)
    return () => webview.removeEventListener('message', receive)
  }, [enabled])
  return maximized
}
