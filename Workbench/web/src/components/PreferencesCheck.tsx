import { useStore } from 'zustand'
import type { Workbench } from '../store/workbenchStore'

export function PreferencesCheck({ workbench }: { workbench: Workbench }) {
  const check = useStore(workbench.store, (state) => state.preferencesCheck)
  if (!check) return null
  return <div className="preferences-check" role={check.checking ? 'status' : 'alert'}>
    <span>设置待核对 · {check.checking ? '正在读取服务端设置…' : check.detail}</span>
    {!check.checking && <button type="button" className="secondary-button" onClick={() => void workbench.checkPreferences()}>重新核对</button>}
  </div>
}
