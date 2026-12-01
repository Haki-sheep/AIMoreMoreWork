import { useState } from 'react'
import type { FormEvent } from 'react'
import { Folder, FolderPlus, X } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchWorkspace } from '../../../../Source/Workbench/Contracts/workbench.v1'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { Dialog, ErrorLine, IconButton } from './ui'

export function ImportWorkspaces({ workbench, sources, close }: {
  workbench: Workbench; sources: WorkbenchAgentTarget[]; close: () => void
}) {
  const [instanceId, setInstanceId] = useState(sources[0]?.instanceId ?? '')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [result, setResult] = useState('')

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (busy || !instanceId) return
    setBusy(true)
    setError('')
    try {
      const { workspaces, skipped } = await workbench.api.importWorkspacePaths(instanceId)
      workbench.saveWorkspaces(workspaces)
      setResult(`已同步 ${workspaces.length} 个项目，跳过 ${skipped} 个`)
    } catch (failure) { setError(errorText(failure)) }
    finally { setBusy(false) }
  }

  return <Dialog title="同步工作区" close={busy ? undefined : close}>
    <form className="dialog-form" onSubmit={(event) => void submit(event)}>
      {result ? <p role="status">{result}</p> : <fieldset disabled={busy}>
        <label>来源 Codex 实例<select value={instanceId} onChange={(event) => setInstanceId(event.target.value)}>
          {sources.map((source) => <option key={source.instanceId} value={source.instanceId}>{source.displayName}</option>)}
        </select></label>
        <p className="muted">同步项目名称和源文件夹，自动跳过已登记的主要路径</p>
      </fieldset>}
      <ErrorLine>{error}</ErrorLine>
      <div className="dialog-footer">
        {result ? <button type="button" className="primary-button" onClick={close}>完成</button> : <>
          <button type="button" className="secondary-button" disabled={busy} onClick={close}>取消</button>
          <button className="primary-button" disabled={busy || !instanceId}>{busy ? '正在同步…' : '同步'}</button>
        </>}
      </div>
    </form>
  </Dialog>
}

function pathKey(path: string) {
  return path.replaceAll('/', '\\').replace(/\\+$/, '').toUpperCase()
}

function pathName(path: string) {
  return path.split(/[\\/]/).filter(Boolean).at(-1) || path
}

export function EditWorkspace({ workbench, project, close, remove }: {
  workbench: Workbench; project: WorkbenchWorkspace; close: () => void; remove: () => void
}) {
  const [name, setName] = useState(project.name)
  const [paths, setPaths] = useState(project.rootPaths ?? [project.rootPath])
  const [manual, setManual] = useState(false)
  const [input, setInput] = useState('')
  const [busy, setBusy] = useState(false)
  const [picking, setPicking] = useState(false)
  const [error, setError] = useState('')

  function append(values: string[]) {
    setPaths((current) => {
      const known = new Set(current.map(pathKey))
      const added: string[] = []
      for (const path of values) {
        const key = pathKey(path)
        if (known.has(key)) continue
        known.add(key)
        added.push(path)
      }
      return [...current, ...added]
    })
  }

  async function pick() {
    setPicking(true)
    setError('')
    try {
      const picked = await workbench.api.pickFolder()
      if (!picked.supported) setManual(true)
      else if (!picked.cancelled && picked.path) append([picked.path])
    } catch (failure) { setError(errorText(failure)) }
    finally { setPicking(false) }
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (busy || picking || !name.trim() || !paths.length) return
    setBusy(true)
    setError('')
    try {
      const updated = await workbench.api.updateWorkspace(project.id, { name: name.trim(), rootPaths: paths })
      workbench.saveWorkspace(updated, false)
      close()
    } catch (failure) { setError(errorText(failure)) }
    finally { setBusy(false) }
  }

  return <Dialog title="编辑项目" className="workspace-edit-dialog" close={busy || picking ? undefined : close}>
    <form className="dialog-form" onSubmit={(event) => void save(event)}>
      <fieldset disabled={busy || picking}>
        <label>项目名称<input value={name} required onChange={(event) => setName(event.target.value)} /></label>
        <div className="workspace-folders" role="group" aria-label="源文件夹">
          <strong>源文件夹</strong>
          <ul>
            {paths.map((path, index) => <li key={path}>
              <Folder size={17} />
              <span className="workspace-folder-name"><strong className="truncate">{pathName(path)}</strong><small className="truncate" title={path}>{path}</small></span>
              {index === 0 ? <span className="workspace-main-folder">主要</span> :
                <button className="workspace-set-primary" type="button" aria-label={`设为主要目录 ${path}`} onClick={() => setPaths((list) => [path, ...list.filter((item) => item !== path)])}>设为主要</button>}
              <IconButton label={`移除路径 ${path}`} disabled={paths.length === 1} onClick={() => setPaths((list) => list.filter((item) => item !== path))}><X size={14} /></IconButton>
            </li>)}
          </ul>
          <div className="workspace-folder-actions">
            <button type="button" onClick={() => void pick()}><FolderPlus size={16} />{picking ? '正在选择…' : '添加文件夹'}</button>
            <button type="button" aria-expanded={manual} onClick={() => setManual((value) => !value)}>手动添加路径</button>
          </div>
          {manual && <div className="workspace-manual-paths">
            <label>目录路径<textarea rows={2} placeholder="每行一个绝对路径" value={input} onChange={(event) => setInput(event.target.value)} /></label>
            <button type="button" className="secondary-button" disabled={!input.trim()} onClick={() => { append(input.split(/\r?\n/).map((path) => path.trim()).filter(Boolean)); setInput('') }}>添加路径</button>
          </div>}
        </div>
      </fieldset>
      <ErrorLine>{error}</ErrorLine>
      <div className="dialog-footer workspace-edit-actions">
        <button type="button" className="danger-button" disabled={busy || picking} onClick={remove}>移除本地项目</button>
        <button type="button" className="secondary-button" disabled={busy || picking} onClick={close}>取消</button>
        <button className="primary-button" disabled={busy || picking || !name.trim() || !paths.length}>{busy ? '正在保存…' : '保存'}</button>
      </div>
    </form>
  </Dialog>
}
