import { useLayoutEffect, useState } from 'react'
import { flushSync } from 'react-dom'

export type WorkbenchTheme = 'dark' | 'light'

type WebViewWindow = Window & {
  chrome?: { webview?: { postMessage?: (message: { type: 'theme'; theme: WorkbenchTheme }) => void } }
}

/**
 * 以触发元素中心为圆心做主题圆形扩散切换
 * 不支持 View Transitions 或偏好减少动效时直接切换
 */
export function transitionTheme(origin: Element, apply: () => void) {
  if (typeof document.startViewTransition !== 'function' || window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) {
    apply()
    return
  }
  const rect = origin.getBoundingClientRect()
  const x = rect.left + rect.width / 2
  const y = rect.top + rect.height / 2
  const radius = Math.hypot(Math.max(x, window.innerWidth - x), Math.max(y, window.innerHeight - y))
  const root = document.documentElement.style
  root.setProperty('--theme-x', `${x}px`)
  root.setProperty('--theme-y', `${y}px`)
  root.setProperty('--theme-r', `${radius}px`)
  document.startViewTransition(() => flushSync(apply))
}

export function useWorkbenchTheme(preference?: WorkbenchTheme) {
  const [initial] = useState<WorkbenchTheme>(() => {
    const injected = window.__WORKBENCH_CONFIG__?.theme
    if (injected === 'dark' || injected === 'light') return injected
    return window.localStorage.getItem('workbench.theme') === 'light' ? 'light' : 'dark'
  })
  const theme = preference ?? initial

  useLayoutEffect(() => {
    const root = document.documentElement
    root.classList.add('theme-transition-disabled')
    root.dataset.theme = theme
    window.localStorage.setItem('workbench.theme', theme)
    const chrome = (window as WebViewWindow).chrome
    chrome?.webview?.postMessage?.({ type: 'theme', theme })
    let second = 0
    const first = requestAnimationFrame(() => { second = requestAnimationFrame(() => root.classList.remove('theme-transition-disabled')) })
    return () => {
      cancelAnimationFrame(first)
      cancelAnimationFrame(second)
      root.classList.remove('theme-transition-disabled')
    }
  }, [theme])

  return theme
}
