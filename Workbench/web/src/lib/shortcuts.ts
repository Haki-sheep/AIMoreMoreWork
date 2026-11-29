import { defaultShortcuts } from './preferences'

export type ShortcutAction = keyof typeof defaultShortcuts
export const shortcutLabels: Record<ShortcutAction, string> = {
  toggleSidebar: '切换左侧栏', toggleInspector: '切换右侧检视栏', toggleTerminal: '切换底部终端',
  newSession: '新建会话', focusSearch: '搜索项目与会话', openSettings: '打开设置', renameSeat: '重命名当前会话',
}
export const shortcutActions = Object.keys(defaultShortcuts) as ShortcutAction[]
const namedKeys = new Set([
  'Enter', 'Tab', 'Backspace', 'Escape', 'Space', 'Delete', 'Insert', 'Home', 'End', 'PageUp', 'PageDown',
  'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Pause', 'PrintScreen', 'ContextMenu', 'CapsLock', 'NumLock', 'ScrollLock',
])

export function shortcutFromEvent(event: KeyboardEvent) {
  const pressed = event.key === ' ' ? 'Space' : event.key
  const key = /^[!-~]$/.test(pressed) ? pressed.toUpperCase() : pressed
  if (!namedKeys.has(key) && !/^(F([1-9]|1[0-9]|2[0-4])|[!-~])$/.test(key)) return undefined
  return [event.ctrlKey && 'Ctrl', event.altKey && 'Alt', event.shiftKey && 'Shift', event.metaKey && 'Meta', key].filter(Boolean).join('+')
}

export function shortcutTitle(label: string, binding?: string) {
  return binding ? `${label} (${binding})` : label
}
