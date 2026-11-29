import type { WorkbenchPreferences } from '../types/workbench'

export const paneLimits = {
  sidebarWidth: { min: 200, max: 420, initial: 260, label: '侧栏宽度', css: '--sidebar-width' },
  inspectorWidth: { min: 240, max: 560, initial: 320, label: '检视栏宽度', css: '--inspector-width' },
} as const

export const fontSizeLimits = {
  min: 12, max: 20, initial: 14,
} as const

export const defaultShortcuts = {
  toggleSidebar: 'Ctrl+B', toggleInspector: 'Ctrl+L', toggleTerminal: 'Ctrl+`',
  newSession: 'Ctrl+N', focusSearch: 'Ctrl+K', openSettings: 'Ctrl+,', renameSeat: 'F2',
} as const

export const defaultPreferences: WorkbenchPreferences = {
  theme: 'dark', defaultPermissionMode: 'auto', collapseStepsByDefault: true, typewriterStreaming: true,
  sidebarWidth: paneLimits.sidebarWidth.initial, inspectorWidth: paneLimits.inspectorWidth.initial,
  followUpMode: 'steer', fontFamily: '', monoFontFamily: '', fontSize: fontSizeLimits.initial, shortcuts: defaultShortcuts,
}

export function mergePreferencePatch(base: WorkbenchPreferences, patch?: Partial<WorkbenchPreferences>): WorkbenchPreferences
export function mergePreferencePatch(base: Partial<WorkbenchPreferences>, patch?: Partial<WorkbenchPreferences>): Partial<WorkbenchPreferences>
export function mergePreferencePatch(base: Partial<WorkbenchPreferences>, patch?: Partial<WorkbenchPreferences>) {
  return patch?.shortcuts ? { ...base, ...patch, shortcuts: { ...base.shortcuts, ...patch.shortcuts } } : { ...base, ...patch }
}
