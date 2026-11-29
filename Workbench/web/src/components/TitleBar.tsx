import type { MouseEvent } from 'react'
import { Copy, Minus, PanelLeft, Square, X } from 'lucide-react'
import { sendWindowAction, useHostMaximized } from '../lib/hostWindow'
import { BrandMark } from './ui'

const interactive = 'button, select, input, textarea, a, [role="tab"], [role="separator"]'

/** 主键按在非交互区域时交给宿主开始拖动窗口 宿主据两次间隔判定双击最大化 */
export function startWindowDrag(event: MouseEvent<HTMLElement>) {
  if (event.button !== 0 || !(event.target instanceof Element) || event.target.closest(interactive)) return
  event.preventDefault()
  sendWindowAction('drag')
}

export function TitleBar({ toggleSidebar, sidebarTitle }: { toggleSidebar: () => void; sidebarTitle: string }) {
  const maximized = useHostMaximized(true)
  return <div className="titlebar" onMouseDown={startWindowDrag}>
    <div className="titlebar-brand">
      <BrandMark />
      <strong>MieDeck</strong><span>工作台</span>
    </div>
    <button type="button" className="icon-button titlebar-toggle" aria-label="切换侧边栏" title={sidebarTitle} onClick={toggleSidebar}><PanelLeft size={15} /></button>
    <div className="titlebar-spacer" />
    <div className="window-controls">
      <button type="button" aria-label="最小化" title="最小化" onClick={() => sendWindowAction('minimize')}><Minus size={15} /></button>
      <button type="button" aria-label={maximized ? '还原' : '最大化'} title={maximized ? '还原' : '最大化'} onClick={() => sendWindowAction('maximize')}>
        {maximized ? <Copy size={12} style={{ transform: 'scaleX(-1)' }} /> : <Square size={12} />}
      </button>
      <button type="button" className="window-close" aria-label="关闭" title="关闭" onClick={() => sendWindowAction('close')}><X size={16} /></button>
    </div>
  </div>
}
