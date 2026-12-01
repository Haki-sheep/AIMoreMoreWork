import { useEffect, useRef, useState } from 'react'
import type { FormEvent, MouseEvent, ReactNode } from 'react'
import { useStore } from 'zustand'
import { useShallow } from 'zustand/react/shallow'
import {
  Archive, ChevronDown, Folder, FolderInput, FolderOpen, FolderPlus, MessagesSquare,
  Moon, Network, PanelLeftClose, Pause, Pencil, Pin, Play, Plus, Radio, RefreshCw, Search, Settings, Sparkles, Sun, Trash2,
} from 'lucide-react'
import type {
  WorkbenchAgentTarget, WorkbenchExternalSession, WorkbenchSeatSession, WorkbenchThreadGroup, WorkbenchWorkspace,
} from '../../../../Source/Workbench/Contracts/workbench.v1'
import { formationMemberForSeat } from '../store/workbenchStore'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import type { WorkbenchTheme } from '../lib/theme'
import { relativeTime } from '../lib/time'
import { shortcutTitle } from '../lib/shortcuts'
import { AgentStatusRow, agentStatusLabels } from './AgentStatusRow'
import { AppUpdate } from './AppUpdate'
import { WorkspaceActions } from './WorkspaceActions'
import { EditWorkspace, ImportWorkspaces } from './WorkspaceDialogs'
import { FormationDialog } from './FormationDialog'
import { formationRoles } from './FormationSeats'
import { AgentMark, BrandMark, Dialog, ErrorLine, IconButton, seatTarget } from './ui'
import { paneStyle } from './PaneResize'
import type { SettingsPage } from './SettingsView'

const filters = { all: '全部', recent: '最近', running: '运行中', attention: '待处理' } as const
const recentLimit = 30
type Filter = keyof typeof filters

type EditTarget = { kind: 'workspace' | 'group' | 'seat'; id: string; title: string }
type Modal = { type: 'workspace' } | { type: 'session'; workspaceId?: string } | { type: 'formation' }
  | { type: 'workspace-import' } | { type: 'workspace-edit' | 'workspace-archive'; workspaceId: string }
  | { type: 'rename' | 'delete'; entry: EditTarget }

export function Sidebar({ workbench, visible, width, hide, modal, setModal, theme, toggleTheme, openSettings, addWorkspace, pickingFolder, shortcuts }: {
  workbench: Workbench; visible: boolean; width: number; hide: () => void
  modal: Modal | null; setModal: (value: Modal | null) => void
  theme: WorkbenchTheme; toggleTheme: (event: MouseEvent<HTMLButtonElement>) => void; openSettings: (page?: SettingsPage) => void; addWorkspace: () => void; pickingFolder: boolean
  shortcuts: Record<string, string>
}) {
  const state = useStore(workbench.store, useShallow(({ workspaces, workspaceId, seatId, seats, groups, targets, bootstrapReady,
    transcripts, formations, archivingGroupIds }) => ({ workspaces, workspaceId, seatId, seats, groups, targets,
    bootstrapReady, transcripts, formations, archivingGroupIds })))
  const { workspaces, workspaceId, seatId, seats, groups, targets, bootstrapReady, formations, archivingGroupIds } = state
  const preferenceChecking = useStore(workbench.store, (state) => !!state.preferencesCheck)
  const [launching, setLaunching] = useState<string[]>([])
  const [refreshing, setRefreshing] = useState(false)
  const [agentTrayOpen, setAgentTrayOpen] = useState(false)
  const [query, setQuery] = useState('')
  const [filter, setFilter] = useState<Filter>('all')
  const [pendingAction, setPendingAction] = useState('')
  const bottom = useRef<HTMLDivElement>(null)
  const workspace = workspaces.find((entry) => entry.id === workspaceId)
  const sessionWorkspace = modal?.type === 'session' && modal.workspaceId
    ? workspaces.find((entry) => entry.id === modal.workspaceId) : workspace
  const editedWorkspace = modal?.type === 'workspace-edit' || modal?.type === 'workspace-archive'
    ? workspaces.find((entry) => entry.id === modal.workspaceId) : undefined
  const sources = targets.filter((entry) => entry.provider === 'codex')
  const close = () => setModal(null)
  const readyCount = targets.filter((entry) => entry.availability === 'ready').length
  const search = query.trim().toLocaleLowerCase()
  const matches = (value: string) => value.toLocaleLowerCase().includes(search)
  const membersByGroup = new Map<string, WorkbenchSeatSession[]>()
  for (const seat of seats) {
    const members = membersByGroup.get(seat.groupId)
    if (members) members.push(seat)
    else membersByGroup.set(seat.groupId, [seat])
  }

  useEffect(() => {
    if (!agentTrayOpen) return
    function dismiss(event: PointerEvent) {
      if (event.target instanceof Node && !bottom.current?.contains(event.target)) setAgentTrayOpen(false)
    }
    function escape(event: KeyboardEvent) {
      if (event.key !== 'Escape' || event.defaultPrevented) return
      event.preventDefault()
      setAgentTrayOpen(false)
    }
    document.addEventListener('pointerdown', dismiss)
    document.addEventListener('keydown', escape)
    return () => {
      document.removeEventListener('pointerdown', dismiss)
      document.removeEventListener('keydown', escape)
    }
  }, [agentTrayOpen])

  function seatAttention(seat: WorkbenchSeatSession) {
    const transcript = state.transcripts[seat.id]
    return !!(transcript?.items.some((item) => item.status === 'pending' && (item.kind === 'userInput' || item.kind === 'approval' && !item.approval?.resolved))
      || transcript?.receipts.some((receipt) => receipt.state === 'deliveryUnknown'))
  }

  function visibleMembers(group: WorkbenchThreadGroup, projectName: string) {
    const matchesParent = matches(projectName) || matches(group.title)
    return (membersByGroup.get(group.id) ?? []).filter((seat) => !seat.archived && (matchesParent || matches(seat.title)) &&
      (filter === 'all' || (filter === 'running' ? seat.running || formationMemberForSeat(state, seat)?.running : seatAttention(seat))))
  }

  async function mutate(key: string, operation: () => Promise<unknown>) {
    if (pendingAction) return
    setPendingAction(key)
    try {
      await operation()
      await workbench.refresh()
    } catch (error) {
      workbench.reportError(error)
    } finally {
      setPendingAction('')
    }
  }

  function groupArchive(group: WorkbenchThreadGroup, archived: boolean) {
    void workbench.archiveGroup(group.id, archived)
  }

  function seatRow(seat: WorkbenchSeatSession, group: WorkbenchThreadGroup, subtitle?: string) {
    const member = formationMemberForSeat(state, seat)
    const running = seat.running || member?.running
    const attention = seatAttention(seat)
    return <div className={`tree-row seat-row ${seat.id === seatId ? 'selected' : ''}`} key={seat.id}>
      <button className="tree-link" type="button" aria-label={seat.title} aria-current={seat.id === seatId ? 'page' : undefined}
        onClick={() => workbench.selectSeat(seat.id)}>
        <AgentMark target={seatTarget(seat, targets)} provider={seat.provider} />
        <span className="tree-label">
          <span className="truncate" title={seat.title}>{seat.title}</span>
          {member && <span className="member-role">{formationRoles[member.role]}</span>}
          {subtitle && <span className="member-role truncate">{subtitle}</span>}
        </span>
        {attention ? <span className="state-dot attention" title="待处理" /> : running && <span className="activity-dot" title="运行中" />}
      </button>
      <time className="row-time" dateTime={seat.updatedAt} aria-hidden="true">{relativeTime(seat.updatedAt)}</time>
      <div className="tree-actions">
        <IconButton label={`重命名 ${seat.title}`} onClick={() => setModal({ type: 'rename', entry: { kind: 'seat', id: seat.id, title: seat.title } })}><Pencil size={13} /></IconButton>
        {!seat.nativeFormationSeat && member?.dispatchMode !== 'native' && <IconButton label={`归档 ${seat.title}`}
          disabled={running || !!pendingAction || archivingGroupIds.includes(group.id)}
          onClick={() => group.kind === 'single' && membersByGroup.get(group.id)?.length === 1
            ? groupArchive(group, true) : void mutate(seat.id, () => workbench.archiveSeat(seat.id, true))}><Archive size={14} /></IconButton>}
      </div>
    </div>
  }

  function groupRow(group: WorkbenchThreadGroup, members: WorkbenchSeatSession[]) {
    if (group.kind === 'single' && members.length === 1) return seatRow(members[0], group)
    const run = formations?.runs.find((entry) => entry.runId === group.formationRunId)
    return <div className="tree-branch" key={group.id}>
      <details className="tree-group" open>
        <summary className="tree-row group-heading"><ChevronDown className="group-chevron" size={13} /><Network size={15} />
          <span className="truncate" title={group.title}>{group.title}</span>
          {run?.state === 'paused' && <Pause size={12} aria-label="已暂停" />}
          {run?.status === 'blocked' && <span className="state-dot attention" title="待处理" />}
          {!!run?.runningCount && <span className="activity-dot" title={`${run.runningCount} 位成员运行中`} />}
          <span className="count">{members.length}</span>
        </summary>
        <div className="group-members">{members.map((member) => seatRow(member, group))}</div>
      </details>
      <div className="tree-actions branch-actions">
        {run && run.state !== 'completed' && <IconButton label={`${run.state === 'paused' ? '恢复' : '暂停'} ${group.title}`}
          disabled={!!pendingAction} onClick={() => void mutate(group.id, () => workbench.api.formationAction(run.runId, run.state === 'paused' ? 'resume' : 'pause'))}>
          {run.state === 'paused' ? <Play size={13} /> : <Pause size={13} />}
        </IconButton>}
        <IconButton label={`重命名 ${group.title}`} onClick={() => setModal({ type: 'rename', entry: { kind: 'group', id: group.id, title: group.title } })}><Pencil size={13} /></IconButton>
        <IconButton label={`归档 ${group.title}`} disabled={archivingGroupIds.includes(group.id)} onClick={() => groupArchive(group, true)}><Archive size={14} /></IconButton>
      </div>
    </div>
  }

  async function launch(target: WorkbenchAgentTarget) {
    setLaunching((list) => [...list, target.key])
    try {
      await workbench.api.launch(target)
    } catch (error) {
      workbench.reportError(error)
    } finally {
      await refreshTargets()
      setLaunching((list) => list.filter((key) => key !== target.key))
    }
  }

  async function refreshTargets() {
    setRefreshing(true)
    try {
      workbench.store.setState({ targets: await workbench.api.targets() })
    } catch (error) {
      workbench.reportError(error)
    } finally {
      setRefreshing(false)
    }
  }

  const projects = [...workspaces].sort((left, right) => Number(!!right.pinned) - Number(!!left.pinned)).map((project) => ({
    project, rows: groups.filter((group) => !group.archived && group.workspaceId === project.id)
      .map((group) => ({ group, members: visibleMembers(group, project.name) }))
      .filter(({ group, members }) => members.length || (filter === 'all' && !membersByGroup.has(group.id) && matches(group.title))),
  })).filter(({ project, rows }) => rows.length || (filter === 'all' && matches(project.name)))
  const recent = filter !== 'recent' ? [] : seats.flatMap((seat) => {
    const group = groups.find((entry) => entry.id === seat.groupId && !entry.archived)
    const project = workspaces.find((entry) => entry.id === seat.workspaceId)
    return group && project && !seat.archived && (matches(seat.title) || matches(group.title) || matches(project.name)) ? [{ seat, group, project: project.name }] : []
  }).sort((left, right) => Date.parse(right.seat.updatedAt) - Date.parse(left.seat.updatedAt)).slice(0, recentLimit)
  return <>
    <aside id="workbench-sidebar" className="sidebar" style={paneStyle('sidebarWidth', width)} aria-label="工作区与会话" hidden={!visible}>
      <div className="brand">
        <BrandMark />
        <div className="brand-name"><strong>MieDeck</strong><span>工作台</span></div>
        <IconButton label="收起侧边栏" title={shortcutTitle('隐藏左侧栏', shortcuts.toggleSidebar)} onClick={hide}><PanelLeftClose size={16} /></IconButton>
      </div>
      <div className="workspace-controls">
        <nav className="sidebar-nav" aria-label="快捷入口">
          <button type="button" className="nav-row" title={shortcutTitle('新建会话', shortcuts.newSession)} disabled={!workspace || !targets.length} onClick={() => setModal({ type: 'session' })}><Plus size={16} /><span>新建会话</span>{shortcuts.newSession && <kbd aria-hidden="true">{shortcuts.newSession}</kbd>}</button>
          <button type="button" className="nav-row" disabled={!bootstrapReady} onClick={() => setModal({ type: 'formation' })}><Network size={15} /><span>拉编队</span></button>
          <button type="button" className="nav-row" onClick={() => openSettings('skills')}><Sparkles size={15} /><span>Skill 与规则</span></button>
          <button type="button" className="nav-row" onClick={() => openSettings('archive')}><Archive size={15} /><span>已归档的聊天</span></button>
        </nav>
        <label className="sidebar-search"><Search size={14} /><input id="workbench-search" type="search" aria-label="搜索项目与会话" title={shortcutTitle('搜索项目与会话', shortcuts.focusSearch)} value={query} placeholder="搜索项目与会话" onChange={(event) => setQuery(event.target.value)} /></label>
        <div className="sidebar-filters" aria-label="会话筛选">
          {(Object.keys(filters) as Filter[]).map((value) => <button type="button" key={value} aria-pressed={filter === value} onClick={() => setFilter(value)}>{filters[value]}</button>)}
        </div>
      </div>

      <section className="session-section" aria-label="会话树">
        <div className="section-heading"><span>{filter === 'recent' ? '最近会话' : '项目'}</span>
          <div className="workspace-toolbar">
            {filter !== 'recent' && <IconButton label="同步工作区" disabled={!bootstrapReady || !sources.length} onClick={() => setModal({ type: 'workspace-import' })}><FolderInput size={15} /></IconButton>}
            <IconButton className="project-add" label="添加工作区" disabled={!bootstrapReady || pickingFolder} onClick={addWorkspace}><FolderPlus size={15} /></IconButton>
          </div>
        </div>
        <div className="session-scroll">
          {filter === 'recent' ? <div className="recent-list" aria-label="最近会话">
            {!recent.length && <p className="rail-empty">{search ? '没有匹配的会话' : '暂无会话'}</p>}
            {recent.map(({ seat, group, project }) => seatRow(seat, group, project))}
          </div> : <>
          {!projects.length && <p className="rail-empty">{search || filter !== 'all' ? '没有匹配的会话' : '添加工作区后开始会话'}</p>}
          {projects.map(({ project, rows }) => <div className="tree-branch project-branch" key={project.id}>
            <details className="project-tree" open>
              <summary className={`tree-row project-heading ${project.id === workspaceId ? 'project-current' : ''}`} title={project.rootPath}>
                <ChevronDown className="group-chevron" size={13} /><Folder size={16} /><span className="truncate">{project.name}</span>
                {project.pinned && <Pin className="workspace-pinned" size={11} aria-label="已置顶" />}
              </summary>
              <div className="project-sessions">
                {rows.map(({ group, members }) => groupRow(group, members))}
                {!rows.length && <button type="button" className="project-empty" disabled={!targets.length} onClick={() => setModal({ type: 'session', workspaceId: project.id })}>在此项目开始会话</button>}
              </div>
            </details>
            <div className="tree-actions branch-actions">
              <WorkspaceActions name={project.name} pinned={!!project.pinned} hasChats={groups.some((group) => group.workspaceId === project.id && !group.archived)}
                pin={() => void mutate(project.id, async () => workbench.saveWorkspace(await workbench.api.updateWorkspace(project.id, { pinned: !project.pinned }), false))}
                edit={() => setModal({ type: 'workspace-edit', workspaceId: project.id })}
                archive={() => setModal({ type: 'workspace-archive', workspaceId: project.id })}
                remove={() => setModal({ type: 'delete', entry: { kind: 'workspace', id: project.id, title: project.name } })} />
              <IconButton label={`在 ${project.name} 新建会话`} disabled={!targets.length} onClick={() => setModal({ type: 'session', workspaceId: project.id })}><Plus size={15} /></IconButton>
              <IconButton label={`移除工作区 ${project.name}`} onClick={() => setModal({ type: 'delete', entry: { kind: 'workspace', id: project.id, title: project.name } })}><Trash2 size={13} /></IconButton>
            </div>
          </div>)}
          </>}
        </div>
      </section>

      <div className="sidebar-bottom" ref={bottom}>
        <button type="button" className="agent-tray" aria-label="本机 Agent" aria-expanded={agentTrayOpen} aria-controls="workbench-agent-list" onClick={() => setAgentTrayOpen((open) => !open)}>
          <Radio size={15} /><span>本机 Agent</span><span className="agent-summary-dots" aria-hidden="true">
            {targets.slice(0, 7).map((target) => <i key={target.key} className={`state-dot target-${target.availability}`} />)}
          </span><span className="count">{readyCount}/{targets.length}</span><ChevronDown size={13} className="group-chevron" />
        </button>
        <IconButton className="settings-entry" label="设置" title={shortcutTitle('打开设置', shortcuts.openSettings)} onClick={() => openSettings()}><Settings size={16} /></IconButton>
        <IconButton className="theme-toggle" label={theme === 'dark' ? '切换至浅色主题' : '切换至深色主题'} disabled={preferenceChecking} onClick={toggleTheme}>{theme === 'dark' ? <Sun size={16} /> : <Moon size={15} />}</IconButton>
        <AppUpdate />
        <div id="workbench-agent-list" className="agent-scroll" role="region" aria-label="本机 Agent 列表" hidden={!agentTrayOpen}>
          <div className="agent-refresh"><IconButton label="刷新本机 Agent" disabled={!bootstrapReady || refreshing} onClick={() => void refreshTargets()}><RefreshCw size={13} className={refreshing ? 'spin' : ''} /></IconButton></div>
          {!targets.length && <p className="rail-empty">{bootstrapReady ? '未发现本机 Agent' : '等待发现 Agent'}</p>}
          {targets.map((target) => <AgentStatusRow key={target.key} target={target} launching={launching.includes(target.key)} openDesktop={() => void launch(target)} />)}
        </div>
      </div>
    </aside>
    {modal?.type === 'workspace' && <WorkspaceDialog workbench={workbench} close={close} />}
    {modal?.type === 'session' && sessionWorkspace && <NewSession workbench={workbench} workspace={sessionWorkspace} targets={targets} close={close} />}
    {modal?.type === 'formation' && <FormationDialog workbench={workbench} workspaceId={workspaceId} workspaces={workspaces} targets={targets} close={close} />}
    {modal?.type === 'workspace-import' && <ImportWorkspaces workbench={workbench} sources={sources} close={close} />}
    {modal?.type === 'workspace-edit' && editedWorkspace && <EditWorkspace workbench={workbench} project={editedWorkspace} close={close}
      remove={() => setModal({ type: 'delete', entry: { kind: 'workspace', id: editedWorkspace.id, title: editedWorkspace.name } })} />}
    {modal?.type === 'workspace-archive' && editedWorkspace && <MutationDialog title="归档项目聊天" close={close} submitLabel="归档" action={async () => {
      const chats = workbench.store.getState().groups.filter((group) => group.workspaceId === editedWorkspace.id && !group.archived)
      let archived = 0
      for (const chat of chats) {
        await workbench.archiveGroup(chat.id, true)
        const current = workbench.store.getState()
        if (current.groups.some((group) => group.id === chat.id && group.archived) && !current.archivingGroupIds.includes(chat.id)) archived++
      }
      if (archived !== chats.length) throw new Error(`已归档 ${archived} 个，${chats.length - archived} 个未完成`)
    }}><p>归档「{editedWorkspace.name}」中的所有聊天，可以在「已归档的聊天」中查看和恢复</p></MutationDialog>}
    {modal && 'entry' in modal && <EditDialog workbench={workbench} modal={modal} close={close} />}
  </>
}

function WorkspaceDialog({ workbench, close }: { workbench: Workbench; close: () => void }) {
  const [path, setPath] = useState('')
  const [picking, setPicking] = useState(false)
  const [error, setError] = useState('')
  async function browse() {
    setPicking(true)
    setError('')
    try {
      const result = await workbench.api.pickFolder()
      if (!result.supported) setError('当前窗口未提供原生选择器，请输入目录路径')
      else if (!result.cancelled && result.path) setPath(result.path)
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setPicking(false)
    }
  }

  return <MutationDialog title="添加工作区" close={close} disabled={picking} action={async (form) => {
    const rootPath = String(form.get('path')).trim()
    if (!rootPath) throw new Error('请输入工作区目录')
    const name = String(form.get('name')).trim() || undefined
    const added = await workbench.api.addWorkspace(rootPath, name)
    workbench.saveWorkspace(added)
  }}>
    <div className="folder-field">
      <label>工作区目录<input name="path" placeholder="C:\\Projects\\MyProject" value={path} onChange={(event) => setPath(event.target.value)} required autoFocus /></label>
      <IconButton label="浏览文件夹" onClick={() => void browse()} disabled={picking}><FolderOpen size={16} /></IconButton>
    </div>
    <ErrorLine>{error}</ErrorLine>
    <label>显示名称 <span className="muted">可选</span><input name="name" placeholder="默认使用目录名" /></label>
  </MutationDialog>
}

function MutationDialog({ title, close, action, children, danger = false, disabled = false, submitLabel }: {
  title: string; children: ReactNode; close: () => void; action: (form: FormData) => Promise<void>
  danger?: boolean; disabled?: boolean; submitLabel?: string
}) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (busy || disabled) return
    const data = new FormData(event.currentTarget)
    setBusy(true)
    setError('')
    try {
      await action(data)
      close()
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setBusy(false)
    }
  }

  return <Dialog title={title} close={busy ? () => {} : close}>
    <form className="dialog-form" onSubmit={(event) => void submit(event)}>
      <fieldset disabled={busy}>{children}</fieldset>
      <ErrorLine>{error}</ErrorLine>
      <div className="dialog-footer">
        <button type="button" className="secondary-button" onClick={close} disabled={busy}>取消</button>
        <button className={danger ? 'danger-button' : 'primary-button'} disabled={busy || disabled}>{busy ? '处理中…' : submitLabel || '确定'}</button>
      </div>
    </form>
  </Dialog>
}

function NewSession({ workbench, workspace, targets, close }: {
  workbench: Workbench; workspace: WorkbenchWorkspace; targets: WorkbenchAgentTarget[]; close: () => void
}) {
  const paths = workspace.rootPaths ?? [workspace.rootPath]
  const [rootPath, setRootPath] = useState(workspace.rootPath)
  const [targetKey, setTargetKey] = useState(targets.find((entry) => entry.availability === 'ready')?.key ?? targets[0]?.key ?? '')
  const [attach, setAttach] = useState(false)
  const [externalId, setExternalId] = useState('')
  const [sessions, setSessions] = useState<WorkbenchExternalSession[]>([])
  const [sessionError, setSessionError] = useState('')
  const [loadingSessions, setLoadingSessions] = useState(false)
  const target = targets.find((entry) => entry.key === targetKey)

  useEffect(() => {
    if (!attach || !target) return
    let live = true
    setSessions([])
    setExternalId('')
    setSessionError('')
    setLoadingSessions(true)
    workbench.api.externalSessions(target, rootPath)
      .then((entries) => { if (live) setSessions(entries) })
      .catch((error: unknown) => { if (live) setSessionError(errorText(error)) })
      .finally(() => { if (live) setLoadingSessions(false) })
    return () => { live = false }
  }, [attach, target?.key, workbench, rootPath])

  return <MutationDialog title="新建会话" close={close}
    submitLabel={attach ? '挂载会话' : '创建会话'} disabled={!target || target.availability !== 'ready' || (attach && (!externalId || loadingSessions))}
    action={async (form) => {
      if (!target) return
      const title = String(form.get('title')).trim() || undefined
      const result = await workbench.api.createGroup({ workspaceId: workspace.id, kind: 'single', title,
        provider: target.provider, instanceId: target.instanceId, ...(paths.length > 1 && { rootPath }),
        ...(attach ? { externalSessionId: externalId } : { deferNativeSession: true }) })
      workbench.saveSession(result.group, result.seat)
      if (!attach) {
        workbench.editDraft(result.seat.id, (draft) => ({ ...draft, prompt: result.seat.title }))
        workbench.outgoing.submit(result.seat.id, { clientRequestId: crypto.randomUUID(), prompt: result.seat.title,
          ...(result.seat.permissionMode ? { permissionMode: result.seat.permissionMode } : {}) }, target.capabilities.supportsSteer === true)
      }
    }}>
    {paths.length > 1 ? <label>工作目录<select value={rootPath} onChange={(event) => { setRootPath(event.target.value); setExternalId(''); setSessions([]) }}>
      {paths.map((path) => <option key={path} value={path}>{path}</option>)}
    </select></label> : <div className="dialog-context"><Folder size={15} /><span className="truncate" title={workspace.rootPath}>{workspace.rootPath}</span></div>}
    <label><span className="avatar-field"><AgentMark target={target} />Agent</span><select value={targetKey} onChange={(event) => { setTargetKey(event.target.value); setExternalId(''); setSessions([]); setAttach(false) }}>
      {targets.map((entry) => <option value={entry.key} key={entry.key}>{entry.displayName}{entry.availability === 'ready' ? '' : `（${agentStatusLabels[entry.availability]}）`}</option>)}
    </select></label>
    {target && target.availability !== 'ready' && <p className="muted">{target.statusDetail || '此 Agent 当前无法连接'}</p>}
    <div className="segmented" aria-label="会话来源">
      <button type="button" aria-pressed={!attach} onClick={() => setAttach(false)}>新建</button>
      <button type="button" aria-pressed={attach} disabled={!target || target.availability !== 'ready'} onClick={() => setAttach(true)}>挂载已有会话</button>
    </div>
    {attach && <>
      <label>外部会话<select value={externalId} onChange={(event) => setExternalId(event.target.value)} required>
        <option value="">{loadingSessions ? '正在读取会话…' : sessions.length ? '选择已有会话' : '没有可挂载的会话'}</option>
        {sessions.map((session) => <option key={session.externalSessionId} value={session.externalSessionId}>
          {session.title || session.externalSessionId}{session.running ? ' · 运行中' : ''}
        </option>)}
      </select></label>
      <ErrorLine>{sessionError}</ErrorLine>
    </>}
    <label>会话标题 <span className="muted">可选</span><input name="title" placeholder="输入自定义标题" /></label>
  </MutationDialog>
}

function EditDialog({ workbench, modal, close }: {
  workbench: Workbench; modal: Extract<Modal, { entry: EditTarget }>; close: () => void
}) {
  const { type, entry } = modal
  const workspace = entry.kind === 'workspace'
  const formation = entry.kind === 'group' && workbench.store.getState().groups.some(group => group.id === entry.id && group.formationRunId)
  if (type === 'rename') return <MutationDialog title="重命名会话" close={close} action={async (form) => {
    const title = String(form.get('title')).trim()
    if (!title) throw new Error('请输入会话标题')
    if (entry.kind !== 'workspace') await workbench.renameEntry({ id: entry.id, kind: entry.kind }, title)
  }} submitLabel="保存"><label>会话标题<input name="title" defaultValue={entry.title} required autoFocus /></label></MutationDialog>

  return <MutationDialog title={workspace ? '移除工作区' : '永久删除会话'} close={close} danger submitLabel={workspace ? '移除' : '永久删除'} action={async () => {
    await workbench.deleteEntry(entry)
  }}>
    <p className="dialog-context">{workspace ? <Folder size={16} /> : <MessagesSquare size={16} />}<strong>{entry.title}</strong></p>
    <p className="muted">{workspace ? '将移除工作区、关闭其中的终端并清除工作台会话记录' : formation
      ? '将永久删除编队、关联的原生会话和工作台记录，包括关联的子会话。此操作无法撤销。'
      : '将同时永久删除原生会话和工作台记录。Codex 会一并删除关联的子会话，此操作无法撤销。'}</p>
  </MutationDialog>
}

export type SidebarModal = Modal
