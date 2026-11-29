import { useEffect, useState } from 'react'
import { useStore } from 'zustand'
import { RotateCcw } from 'lucide-react'
import { defaultShortcuts } from '../lib/preferences'
import { shortcutActions, shortcutFromEvent, shortcutLabels } from '../lib/shortcuts'
import type { ShortcutAction } from '../lib/shortcuts'
import type { Workbench } from '../store/workbenchStore'
import { ErrorLine } from './ui'

export function ShortcutSettings({ workbench }: { workbench: Workbench }) {
  const shortcuts = useStore(workbench.store, (state) => state.preferences.shortcuts)
  const checking = useStore(workbench.store, (state) => !!state.preferencesCheck)
  const [recording, setRecording] = useState<ShortcutAction>()
  const [conflict, setConflict] = useState('')

  function save(action: ShortcutAction, binding: string) {
    setRecording(undefined)
    const other = binding && shortcutActions.find((key) => key !== action && shortcuts[key] === binding)
    setConflict(other ? `${binding} 已用于「${shortcutLabels[other]}」` : '')
    if (!other && shortcuts[action] !== binding) workbench.setPreferences({ shortcuts: { [action]: binding } })
  }

  useEffect(() => {
    if (!recording || checking) return
    const action = recording
    function capture(event: KeyboardEvent) {
      event.preventDefault()
      event.stopImmediatePropagation()
      if (event.repeat || event.isComposing) return
      if (event.key === 'Escape') { setRecording(undefined); return }
      const binding = shortcutFromEvent(event)
      if (binding) save(action, binding)
    }
    window.addEventListener('keydown', capture, true)
    return () => window.removeEventListener('keydown', capture, true)
  }, [recording, checking, shortcuts, workbench])

  return <fieldset className="settings-card shortcuts-card" disabled={checking}>
    <ErrorLine>{conflict}</ErrorLine>
    {shortcutActions.map((action) => <div key={action} className="settings-row">
      <span><strong>{shortcutLabels[action]}</strong><small>{shortcuts[action] || '已禁用'}</small></span>
      <div className="settings-actions">
        <button type="button" className="secondary-button" aria-pressed={recording === action}
          aria-label={`录制${shortcutLabels[action]}`} onClick={() => { setConflict(''); setRecording(action) }}>
          {recording === action ? '按下新快捷键，Esc 取消' : '录制'}
        </button>
        <button type="button" className="secondary-button" aria-label={`禁用${shortcutLabels[action]}`}
          disabled={!shortcuts[action]} onClick={() => save(action, '')}>禁用</button>
        <button type="button" className="secondary-button" aria-label={`恢复默认${shortcutLabels[action]}`}
          disabled={shortcuts[action] === defaultShortcuts[action]} onClick={() => save(action, defaultShortcuts[action])}>恢复默认</button>
      </div>
    </div>)}
    <div className="settings-row"><button type="button" className="secondary-button" onClick={() => {
      setConflict(''); setRecording(undefined); workbench.setPreferences({ shortcuts: defaultShortcuts })
    }}><RotateCcw size={14} />恢复全部默认</button></div>
  </fieldset>
}
