import { useState } from 'react'
import { Download } from 'lucide-react'
import { applyHostUpdate, useHostUpdate } from '../lib/hostWindow'
import { Dialog, ErrorLine, IconButton } from './ui'

export function AppUpdate() {
  const update = useHostUpdate()
  const [confirming, setConfirming] = useState(false)
  if (update.phase === 'unavailable') return null

  const busy = update.phase !== 'available'
  const progress = update.phase === 'downloading' ? update.progress : 100
  const close = () => setConfirming(false)

  return <>
    <IconButton className="app-update-entry" label="有新版可更新" title={`更新至 ${update.version}`} disabled={busy} onClick={() => setConfirming(true)}>
      <Download size={16} />
    </IconButton>
    {(confirming || busy) && <Dialog title={`更新 MieDeck ${update.version}`} close={busy ? undefined : close}>
      <div className="dialog-form">
        {busy ? <div className="app-update-progress">
          <div role="status"><span>{update.phase === 'restarting' ? '正在重启 MieDeck…' : '正在下载更新…'}</span><span>{progress}%</span></div>
          <progress aria-label="更新进度" value={progress} max={100} />
        </div> : <>
          <p>更新会自动重启软件并暂时停止您的 Agent</p>
          <ErrorLine>{update.error}</ErrorLine>
          <div className="dialog-footer">
            <button type="button" className="secondary-button" onClick={close}>取消</button>
            <button type="button" className="primary-button" onClick={applyHostUpdate}>确认</button>
          </div>
        </>}
      </div>
    </Dialog>}
  </>
}
