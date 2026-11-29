import { useLayoutEffect, useRef, useState } from 'react'
import { ArrowUp, Folder, LoaderCircle, SlidersHorizontal } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchPermissionMode, WorkbenchWorkspace } from '../../../../Source/Workbench/Contracts/workbench.v1'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { agentStatusLabels } from './AgentStatusRow'
import { AgentMark, BrandMark, ErrorLine } from './ui'

const suggestions = ['梳理这个项目的结构与入口', '检查最近的改动有没有问题', '帮我定位并修复一个 Bug']
const titleLength = 24

function sessionTitle(prompt: string) {
  const line = prompt.split('\n', 1)[0].trim()
  return line.length > titleLength ? `${line.slice(0, titleLength)}…` : line
}

export function HomeComposer({ workbench, workspace, workspaces, targets, permissionMode, online, more }: {
  workbench: Workbench; workspace: WorkbenchWorkspace; workspaces: WorkbenchWorkspace[]; targets: WorkbenchAgentTarget[]
  permissionMode: WorkbenchPermissionMode; online: boolean; more: () => void
}) {
  const [targetKey, setTargetKey] = useState(() => targets.find((entry) => entry.availability === 'ready')?.key ?? targets[0]?.key ?? '')
  const [prompt, setPrompt] = useState('')
  const [pending, setPending] = useState('')
  const [error, setError] = useState('')
  const input = useRef<HTMLTextAreaElement>(null)
  const mounted = useRef(false)
  const creating = useRef(false)
  const target = targets.find((entry) => entry.key === targetKey)
  const ready = target?.availability === 'ready'
  const canSend = online && ready && !!prompt.trim()

  useLayoutEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  useLayoutEffect(() => {
    const field = input.current
    if (!field) return
    field.style.height = 'auto'
    field.style.height = `${Math.min(field.scrollHeight, 220)}px`
  }, [prompt, pending])

  useLayoutEffect(() => {
    if (error) input.current?.focus()
  }, [error])

  async function submit() {
    if (!canSend || !target || creating.current) return
    const text = prompt.trim()
    const clientRequestId = crypto.randomUUID()
    creating.current = true
    setPending(text)
    setPrompt('')
    setError('')
    try {
      const result = await workbench.api.createGroup({ workspaceId: workspace.id, kind: 'single', title: sessionTitle(text),
        provider: target.provider, instanceId: target.instanceId, deferNativeSession: true })
      const current = workbench.store.getState()
      workbench.saveSession(result.group, result.seat, mounted.current && !current.seatId && current.workspaceId === workspace.id)
      workbench.editDraft(result.seat.id, (draft) => ({ ...draft, prompt: text }))
      workbench.outgoing.submit(result.seat.id, { clientRequestId, prompt: text,
        ...(target.capabilities.supportsPermissionMode ? { permissionMode } : {}) }, target.capabilities.supportsSteer === true)
    } catch (failure) {
      if (mounted.current) {
        setPrompt(prompt)
        setError(errorText(failure))
      } else workbench.reportError(failure)
    } finally {
      creating.current = false
      if (mounted.current) setPending('')
    }
  }

  if (pending) return <div className="chat-main">
    <div className="timeline"><div className="timeline-content">
      <article className="message-user"><div className="user-bubble"><p>{pending}</p></div></article>
      <p className="composer-sending" role="status"><LoaderCircle className="spin" size={14} />正在创建会话…</p>
    </div></div>
  </div>

  return <div className="home-start">
    <div className="home-hero">
      <div className="empty-icon"><BrandMark /></div>
      <h2>今天想让 Agent 做点什么</h2>
      <p>输入任务直接开始，或在下方切换 Agent 与项目</p>
    </div>
    <form className="composer home-composer" aria-label="开始新会话" onSubmit={(event) => { event.preventDefault(); void submit() }}>
      <textarea ref={input} rows={2} value={prompt} aria-label="新会话首条消息"
        placeholder={online ? `向 ${target?.displayName ?? 'Agent'} 描述任务…` : '等待网关连接…'}
        onChange={(event) => setPrompt(event.target.value)}
        onKeyDown={(event) => {
          if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing && event.keyCode !== 229) {
            event.preventDefault()
            void submit()
          }
        }} />
      <div className="composer-controls">
        <div className="composer-options">
          <label className="home-chip"><AgentMark target={target} />
            <select aria-label="新会话 Agent" value={targetKey} onChange={(event) => setTargetKey(event.target.value)}>
              {targets.map((entry) => <option key={entry.key} value={entry.key}>
                {entry.displayName}{entry.availability === 'ready' ? '' : `（${agentStatusLabels[entry.availability]}）`}
              </option>)}
            </select>
          </label>
          <label className="home-chip"><Folder size={14} />
            <select aria-label="新会话项目" value={workspace.id} onChange={(event) => workbench.selectWorkspace(event.target.value)}>
              {workspaces.map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}
            </select>
          </label>
          <button type="button" className="home-chip home-more" title="挂载已有会话或自定义标题" onClick={more}>
            <SlidersHorizontal size={13} />更多选项
          </button>
        </div>
        <button type="submit" className="icon-button send-button" aria-label="开始会话" title="开始会话" disabled={!canSend}><ArrowUp size={18} /></button>
      </div>
    </form>
    <ErrorLine>{error || (target && !ready ? target.statusDetail || `${target.displayName} 当前无法连接` : '')}</ErrorLine>
    <div className="home-suggestions" aria-label="建议任务">
      {suggestions.map((text) => <button type="button" key={text} onClick={() => {
        setPrompt(text)
        input.current?.focus()
      }}>{text}</button>)}
    </div>
  </div>
}
