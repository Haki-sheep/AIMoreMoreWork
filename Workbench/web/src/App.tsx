import { lazy, Suspense, useCallback, useEffect, useRef, useState } from 'react'
import { useStore } from 'zustand'
import { useShallow } from 'zustand/react/shallow'
import { ChevronRight, Folder, FolderPlus, PanelRight, PanelLeftOpen, RefreshCw, TerminalSquare, X } from 'lucide-react'
import type { Workbench } from './store/workbenchStore'
import { emptyTranscript } from './store/transcript'
import { Sidebar } from './components/Sidebar'
import type { SidebarModal } from './components/Sidebar'
import { Chat } from './components/Chat'
import { AgentMark, BrandMark, IconButton, seatTarget } from './components/ui'
import { useWorkbenchFonts } from './lib/font'
import { transitionTheme, useWorkbenchTheme } from './lib/theme'
import { shortcutActions, shortcutFromEvent, shortcutTitle } from './lib/shortcuts'
import { SeatActions } from './components/SeatActions'
import { desktopWidth, PaneResize, paneStyle, paneWidths, threePaneWidth } from './components/PaneResize'
import { PreferencesCheck } from './components/PreferencesCheck'
import { HomeComposer } from './components/HomeComposer'
import { startWindowDrag, TitleBar } from './components/TitleBar'
import { usesCustomTitleBar } from './lib/hostWindow'
import type { SettingsPage } from './components/SettingsView'

const Inspector = lazy(() => import('./components/Inspector'))
const TerminalDrawer = lazy(() => import('./components/TerminalDrawer'))
const SettingsView = lazy(() => import('./components/SettingsView'))
const connectionLabels = { online: '网关已连接', connecting: '正在连接', reconnecting: '正在重连', offline: '网关未连接' }
type PaneVisibility = { sidebar: boolean; inspector: boolean }

export function App({ workbench }: { workbench: Workbench }) {
  const [viewport, setViewport] = useState(() => window.innerWidth)
  const [panes, setPanes] = useState<PaneVisibility>(() => ({ sidebar: viewport >= desktopWidth, inspector: viewport >= 1446 }))
  const [searchRequest, requestSearch] = useState(0)
  const [terminalOpen, setTerminalOpen] = useState(false)
  const [visitedTerminalWorkspaces, setVisitedTerminalWorkspaces] = useState<string[]>([])
  const [modal, setModal] = useState<SidebarModal | null>(null)
  const [pickingFolder, setPickingFolder] = useState(false)
  const [settingsOpen, setSettingsOpen] = useState(false)
  const [settingsPage, setSettingsPage] = useState<SettingsPage>('general')
  const [customChrome] = useState(usesCustomTitleBar)
  const folderLock = useRef(false)
  const preferenceChecking = useStore(workbench.store, (state) => !!state.preferencesCheck)
  const { workspaces, groups, seats, targets, workspaceId, seatId, bootstrapReady, bootstrapError, notice, connection, transcript, themePreference, preferences } = useStore(workbench.store,
    useShallow(({ workspaces, groups, seats, targets, workspaceId, seatId, bootstrapReady, bootstrapError, notice, connection, transcripts, theme, preferences }) => ({
      workspaces, groups, seats, targets, workspaceId, seatId, bootstrapReady, bootstrapError, notice, connection, transcript: transcripts[seatId] ?? emptyTranscript,
      themePreference: theme, preferences,
    })))
  const theme = useWorkbenchTheme(themePreference)
  useWorkbenchFonts(preferences, bootstrapReady)
  const workspace = workspaces.find((entry) => entry.id === workspaceId)
  const seat = seats.find((entry) => entry.id === seatId)
  const group = seat && groups.find((entry) => entry.id === seat.groupId)
  const target = seat ? seatTarget(seat, targets) : undefined
  const seatTitle = seat?.title
  const { sidebar: sidebarOpen, inspector: gitOpen } = panes
  const { shortcuts } = preferences
  const desktop = viewport >= desktopWidth
  const widths = paneWidths(viewport, preferences.sidebarWidth, preferences.inspectorWidth, sidebarOpen, gitOpen)
  const online = connection === 'online' && bootstrapReady && !bootstrapError
  const showConnectionIssue = !online
  const overlayInspector = gitOpen && !desktop
  const closeInspector = useCallback(() => {
    setPanes((current) => ({ ...current, inspector: false }))
    document.getElementById('workbench-inspector-toggle')?.focus({ preventScroll: true })
  }, [])

  useEffect(() => {
    const resize = () => {
      const width = window.innerWidth
      setViewport(width)
      if (width < threePaneWidth) setPanes((current) => current.sidebar && current.inspector ? { ...current, inspector: false } : current)
    }
    window.addEventListener('resize', resize)
    return () => window.removeEventListener('resize', resize)
  }, [])

  const showPane = useCallback((pane: keyof PaneVisibility, visible?: boolean) => {
    setPanes((current) => {
      const open = visible ?? !current[pane]
      if (open && window.innerWidth < threePaneWidth) return { sidebar: pane === 'sidebar', inspector: pane === 'inspector' }
      return { ...current, [pane]: open }
    })
  }, [])

  useEffect(() => {
    if (searchRequest) document.getElementById('workbench-search')?.focus()
  }, [searchRequest])

  useEffect(() => {
    if (!overlayInspector) return
    function escape(event: KeyboardEvent) {
      if (event.key === 'Escape' && !event.defaultPrevented && !document.querySelector('dialog[open]')) {
        event.preventDefault()
        closeInspector()
      }
    }
    window.addEventListener('keydown', escape)
    return () => window.removeEventListener('keydown', escape)
  }, [overlayInspector, closeInspector])

  useEffect(() => {
    workbench.start()
    return () => workbench.stop()
  }, [workbench])

  useEffect(() => {
    if (terminalOpen) setVisitedTerminalWorkspaces((ids) => ids.includes(workspaceId) ? ids : [...ids, workspaceId])
  }, [terminalOpen, workspaceId])

  function toggleTerminal() {
    setTerminalOpen((open) => !open)
  }

  const renameSeat = useCallback(() => {
    if (seat) setModal({ type: 'rename', entry: { kind: 'seat', id: seat.id, title: seat.title } })
  }, [seat])

  useEffect(() => {
    function onShortcut(event: KeyboardEvent) {
      if (event.defaultPrevented || event.repeat || event.isComposing) return
      if (!event.ctrlKey && !event.altKey && !event.metaKey && event.target instanceof Element &&
        event.target.closest('input, textarea, [contenteditable]:not([contenteditable="false"])')) return
      const binding = shortcutFromEvent(event)
      const action = binding && shortcutActions.find((key) => shortcuts[key] === binding)
      if (!action) return
      event.preventDefault()
      switch (action) {
        case 'toggleSidebar': showPane('sidebar'); break
        case 'toggleInspector': showPane('inspector'); break
        case 'toggleTerminal': toggleTerminal(); break
        case 'newSession':
          if (workspace && targets.length && !modal) { setSettingsOpen(false); setModal({ type: 'session' }) }
          break
        case 'focusSearch':
          if (!modal) { setSettingsOpen(false); showPane('sidebar', true); requestSearch((value) => value + 1) }
          break
        case 'openSettings': if (!modal) { setSettingsPage('general'); setSettingsOpen((open) => !open) } break
        case 'renameSeat':
          if (!modal && seat) { setSettingsOpen(false); renameSeat() }
          break
      }
    }
    window.addEventListener('keydown', onShortcut)
    return () => window.removeEventListener('keydown', onShortcut)
  }, [shortcuts, showPane, workspace, targets.length, modal, seat, renameSeat])

  async function addWorkspace() {
    if (folderLock.current) return
    folderLock.current = true
    setPickingFolder(true)
    try {
      const picked = await workbench.api.pickFolder()
      if (!picked.supported) setModal({ type: 'workspace' })
      else if (!picked.cancelled && picked.path) {
        const added = await workbench.api.addWorkspace(picked.path)
        workbench.saveWorkspace(added)
      }
    } catch (error) {
      workbench.reportError(error)
    } finally {
      setPickingFolder(false)
      folderLock.current = false
    }
  }

  return <div className={`workbench-frame ${customChrome ? 'custom-chrome' : ''}`}>
    {customChrome && <TitleBar toggleSidebar={() => showPane('sidebar')} sidebarTitle={shortcutTitle('切换左侧栏', shortcuts.toggleSidebar)} />}
    <div className="workbench-shell">
    <Sidebar workbench={workbench} visible={sidebarOpen} width={widths.sidebar} hide={() => showPane('sidebar', false)} modal={modal} setModal={setModal} shortcuts={shortcuts}
      theme={theme} toggleTheme={(event) => transitionTheme(event.currentTarget, () => workbench.setPreferences({ theme: theme === 'dark' ? 'light' : 'dark' }))} openSettings={(page) => { setSettingsPage(page ?? 'general'); setSettingsOpen(true) }} addWorkspace={() => void addWorkspace()}
      pickingFolder={pickingFolder} />
    {sidebarOpen && desktop && <PaneResize pane="sidebarWidth" width={widths.sidebar} maxWidth={widths.sidebarMax} disabled={preferenceChecking} save={(sidebarWidth) => workbench.setPreferences({ sidebarWidth })} />}
    <main className="workspace-main">
      <header className="workspace-header" onMouseDown={customChrome ? startWindowDrag : undefined}>
        {!sidebarOpen && <IconButton label="展开侧边栏" title={shortcutTitle('展开左侧栏', shortcuts.toggleSidebar)} onClick={() => showPane('sidebar', true)}><PanelLeftOpen size={17} /></IconButton>}
        <div className="workspace-heading">
          <div className="workspace-crumbs">
            {workspace && <><Folder size={15} /><span className="workspace-crumb truncate" title={workspace.rootPath}>{workspace.name}</span><ChevronRight size={13} /></>}
            {seat && <AgentMark target={target} provider={seat.provider} />}
            <h1 className="truncate" title={seatTitle}>{seatTitle || '工作台'}</h1>
          </div>
        </div>
        <div className="workspace-tools">
          <span className={`connection-pill ${connection === 'online' && !online ? 'connecting' : connection}`} title={bootstrapError || undefined}><i />
            <span>{connection === 'online' && !online ? bootstrapError ? '数据同步失败' : '正在同步' : connectionLabels[connection]}</span>
          </span>
          <span className="header-divider" />
          {seat && group && <SeatActions key={seat.id} formation={group.kind === 'formation'} renameShortcut={shortcuts.renameSeat}
            rename={renameSeat}
            archive={() => void workbench.archiveGroup(group.id, true)}
            remove={() => setModal({ type: 'delete', entry: { kind: 'seat', id: seat.id, title: seat.title } })} />}
          <IconButton label="终端" title={shortcutTitle('终端', shortcuts.toggleTerminal)} aria-pressed={terminalOpen} onClick={toggleTerminal}><TerminalSquare size={19} /></IconButton>
          <IconButton id="workbench-inspector-toggle" label="Git Diff" title={shortcutTitle('检视面板', shortcuts.toggleInspector)} aria-pressed={gitOpen} onClick={() => showPane('inspector')}><PanelRight size={18} /></IconButton>
        </div>
      </header>
      {showConnectionIssue && <div className="connection-banner" role="status">
        <span>{bootstrapError || (connection === 'reconnecting' ? '连接中断，正在自动重连' : connection === 'online' ? '正在同步工作区与本机 Agent…' : '正在连接本机 Workbench 网关…')}</span>
        <button type="button" className="text-button" onClick={() => workbench.start()}><RefreshCw size={14} />立即重连</button>
      </div>}
      {notice && <div className="notice-banner" role="alert"><span>{notice}</span>
        <IconButton label="关闭提示" onClick={() => workbench.store.setState({ notice: '' })}><X size={16} /></IconButton>
      </div>}
      <PreferencesCheck workbench={workbench} />
      <div className="workspace-body">
        <div className="conversation-column">
          {seat ? <Chat key={seat.id} workbench={workbench} seat={seat} title={seatTitle || seat.title} target={target} transcript={transcript} online={online}
            collapseSteps={preferences.collapseStepsByDefault} typewriter={preferences.typewriterStreaming} defaultPermissionMode={preferences.defaultPermissionMode} /> :
            bootstrapReady && workspace && targets.length ? <HomeComposer key={workspace.id} workbench={workbench} workspace={workspace} workspaces={workspaces} targets={targets}
              permissionMode={preferences.defaultPermissionMode} online={online} more={() => setModal({ type: 'session' })} /> :
            <div className="home-empty">
              <div className="empty-icon"><BrandMark /></div>
              <h2>{workspace ? '开始一段新会话' : 'MieDeck 工作台'}</h2>
              <p>{workspace ? bootstrapReady ? '未发现可用的本机 Agent，请先启动或登录 Agent' : '等待本机网关连接后载入工作区' : bootstrapReady ? '添加本机目录以建立工作区' : '等待本机网关连接后载入工作区'}</p>
              {bootstrapReady && !workspace && <button className="primary-button" disabled={pickingFolder} onClick={() => void addWorkspace()}><FolderPlus size={16} />添加工作区</button>}
            </div>}
          {visitedTerminalWorkspaces.filter((id) => id === workspaceId || workspaces.some((entry) => entry.id === id)).map((id) => {
            const visible = terminalOpen && workspaceId === id
            return <Suspense key={id} fallback={visible && <div className="drawer-loading">正在加载终端…</div>}>
              <TerminalDrawer workbench={workbench} workspaceId={id} visible={visible} online={online} theme={theme}
                monoFontFamily={preferences.monoFontFamily} fontSize={preferences.fontSize} close={() => setTerminalOpen(false)} />
            </Suspense>
          })}
        </div>
        {overlayInspector && <button className="inspector-scrim" type="button" aria-label="收起检视浮层" onClick={closeInspector} />}
        {gitOpen && desktop && <PaneResize pane="inspectorWidth" width={widths.inspector} maxWidth={widths.inspectorMax} disabled={preferenceChecking} save={(inspectorWidth) => workbench.setPreferences({ inspectorWidth })} />}
        <Suspense fallback={gitOpen && <aside id="workbench-inspector" className="git-panel panel-empty" style={paneStyle('inspectorWidth', widths.inspector)}>正在加载检视面板…</aside>}>
          <Inspector workbench={workbench} workspace={workspace} seat={seat} target={target} visible={gitOpen} online={online} width={widths.inspector} close={closeInspector}
            revision={Math.max(0, ...transcript.receipts.filter((receipt) => receipt.state === 'completed').map((receipt) => receipt.seq))} />
        </Suspense>
      </div>
    </main>
    {settingsOpen && <Suspense fallback={null}><SettingsView workbench={workbench} theme={theme} initialPage={settingsPage} close={() => setSettingsOpen(false)} /></Suspense>}
    </div>
  </div>
}
