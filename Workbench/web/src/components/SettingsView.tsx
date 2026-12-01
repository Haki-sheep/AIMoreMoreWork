import { useEffect, useState } from 'react'
import { useStore } from 'zustand'
import { useShallow } from 'zustand/react/shallow'
import { Archive, Bot, Cable, FileText, FolderOpen, Keyboard, Network, RotateCcw, Search, Settings2, Sparkles, Trash2 } from 'lucide-react'
import type { WorkbenchPreferences, WorkbenchEcosystemSection, WorkbenchEcosystemResponse as EcosystemResponse, WorkbenchSkillSyncRequest as SkillSyncRequest, WorkbenchSkillSyncResult as SkillSyncResult } from '../types/workbench'
import { errorText } from '../lib/api'
import { recommendedMonoFonts, recommendedSansFonts } from '../lib/font'
import { transitionTheme } from '../lib/theme'
import { fontSizeLimits, paneLimits } from '../lib/preferences'
import { relativeTime } from '../lib/time'
import type { Workbench } from '../store/workbenchStore'
import { AgentMark, Dialog, ErrorLine } from './ui'
import { agentStatusLabels, QuotaDetails, QuotaRing } from './AgentStatusRow'
import { permissionLabels } from './PermissionPicker'
import { PreferencesCheck } from './PreferencesCheck'
import { ShortcutSettings } from './ShortcutSettings'
import { RuleSettings } from './RuleSettings'

const pages = {
  general: { title: '常规', icon: Settings2 },
  shortcuts: { title: '快捷键', icon: Keyboard },
  archive: { title: '已归档的聊天', icon: Archive },
  agents: { title: 'Agent', icon: Bot },
  rules: { title: 'Rule', icon: FileText },
  skills: { title: 'Skill', icon: Sparkles },
  mcp: { title: 'MCP', icon: Cable },
}
export type SettingsPage = keyof typeof pages
type Page = SettingsPage

const fontSizes = Array.from({ length: fontSizeLimits.max - fontSizeLimits.min + 1 }, (_, index) => fontSizeLimits.min + index)

function FontOptions({ current, recommended, installed }: { current: string; recommended: readonly string[]; installed: string[] }) {
  const recommendedList = installed.length
    ? recommended.filter((name) => installed.some((entry) => entry.toLocaleLowerCase() === name.toLocaleLowerCase()))
    : [...recommended]
  const recommendedSet = new Set(recommendedList.map((name) => name.toLocaleLowerCase()))
  const otherInstalled = installed.filter((name) => !recommendedSet.has(name.toLocaleLowerCase()))
  const allKnown = new Set([...recommendedList, ...otherInstalled].map((name) => name.toLocaleLowerCase()))
  const hasCustom = !!current && !allKnown.has(current.toLocaleLowerCase())
  const optionValue = (name: string) => name.toLocaleLowerCase() === current.toLocaleLowerCase() ? current : name
  return <>
    <option value="">跟随系统默认</option>
    {hasCustom && <option value={current}>{current}（当前已保存）</option>}
    {!!recommendedList.length && <optgroup label="推荐字体">{recommendedList.map((name) => <option key={name} value={optionValue(name)}>{name}</option>)}</optgroup>}
    {!!otherInstalled.length && <optgroup label="本机已安装字体">{otherInstalled.map((name) => <option key={name} value={optionValue(name)}>{name}</option>)}</optgroup>}
  </>
}

function General({ workbench, theme }: { workbench: Workbench; theme: WorkbenchPreferences['theme'] }) {
  const preferences = useStore(workbench.store, (state) => state.preferences)
  const checking = useStore(workbench.store, (state) => !!state.preferencesCheck)
  const [installedFonts, setInstalledFonts] = useState<string[]>([])
  const fontFamily = preferences.fontFamily ?? ''
  const monoFontFamily = preferences.monoFontFamily ?? ''
  const fontSize = preferences.fontSize ?? fontSizeLimits.initial
  const isDefaultFont = !fontFamily && !monoFontFamily && fontSize === fontSizeLimits.initial

  useEffect(() => {
    const loadFonts = workbench.api.fonts
    if (!loadFonts) return
    let active = true
    void loadFonts().then((result) => {
      if (active && Array.isArray(result?.fonts)) setInstalledFonts(result.fonts)
    }, () => {})
    return () => { active = false }
  }, [workbench])

  return <>
    <fieldset className="settings-card" disabled={checking}>
      <label className="settings-row"><span><strong>外观主题</strong><small>应用到工作台和窗口标题栏</small></span>
        <select value={theme} onChange={(event) => {
          const next = event.target.value as WorkbenchPreferences['theme']
          transitionTheme(event.currentTarget, () => workbench.setPreferences({ theme: next }))
        }}>
          <option value="dark">深色</option><option value="light">浅色</option>
        </select>
      </label>
      <label className="settings-row"><span><strong>默认访问权限</strong><small>新会话继承此设置</small></span>
        <select value={preferences.defaultPermissionMode} onChange={(event) => workbench.setPreferences({ defaultPermissionMode: event.target.value as WorkbenchPreferences['defaultPermissionMode'] })}>
          {Object.entries(permissionLabels).map(([mode, label]) => <option key={mode} value={mode}>{label}</option>)}
        </select>
      </label>
      <label className="settings-row"><span><strong>默认折叠过程步骤</strong><small>回答结束时收起思考与工具调用</small></span>
        <input className="settings-switch" type="checkbox" role="switch" aria-label="默认折叠过程步骤" checked={preferences.collapseStepsByDefault}
          onChange={(event) => workbench.setPreferences({ collapseStepsByDefault: event.target.checked })} />
      </label>
      <label className="settings-row"><span><strong>打字机流式输出</strong><small>逐步显示正在生成的回答</small></span>
        <input className="settings-switch" type="checkbox" role="switch" aria-label="打字机流式输出" checked={preferences.typewriterStreaming}
          onChange={(event) => workbench.setPreferences({ typewriterStreaming: event.target.checked })} />
      </label>
      <label className="settings-row"><span><strong>后续消息模式</strong><small>决定运行中发送的消息何时交付</small></span>
        <select aria-label="后续消息模式" value={preferences.followUpMode}
          onChange={(event) => workbench.setPreferences({ followUpMode: event.target.value as WorkbenchPreferences['followUpMode'] })}>
          <option value="steer">引导</option><option value="queue">排队</option>
        </select>
      </label>
      <div className="settings-row"><span><strong>面板宽度</strong><small>侧栏 {preferences.sidebarWidth}px · 检视栏 {preferences.inspectorWidth}px</small></span>
        <button className="secondary-button" type="button" onClick={() => workbench.setPreferences({
          sidebarWidth: paneLimits.sidebarWidth.initial, inspectorWidth: paneLimits.inspectorWidth.initial,
        })}><RotateCcw size={14} />重置宽度</button>
      </div>
    </fieldset>
    <fieldset className="settings-card settings-font-card" disabled={checking} aria-label="字体与排版">
      <h3>字体与排版</h3>
      <label className="settings-row"><span><strong>界面字体</strong><small>用于侧栏、对话正文与输入框（支持本机已安装字体）</small></span>
        <select aria-label="界面字体" value={fontFamily}
          onChange={(event) => workbench.setPreferences({ fontFamily: event.target.value })}>
          <FontOptions current={fontFamily} recommended={recommendedSansFonts} installed={installedFonts} />
        </select>
      </label>
      <label className="settings-row"><span><strong>代码与终端字体</strong><small>用于代码块、Diff 与内置终端的等宽字体</small></span>
        <select aria-label="代码与终端字体" value={monoFontFamily}
          onChange={(event) => workbench.setPreferences({ monoFontFamily: event.target.value })}>
          <FontOptions current={monoFontFamily} recommended={recommendedMonoFonts} installed={installedFonts} />
        </select>
      </label>
      <label className="settings-row"><span><strong>正文字号</strong><small>调整聊天正文、输入框与代码的阅读大小</small></span>
        <select aria-label="正文字号" value={String(fontSize)}
          onChange={(event) => workbench.setPreferences({ fontSize: Number(event.target.value) })}>
          {fontSizes.map((size) => <option key={size} value={String(size)}>{size === fontSizeLimits.initial ? `${size}px（默认）` : `${size}px`}</option>)}
        </select>
      </label>
      <div className="settings-row"><span><strong>字体恢复默认</strong><small>{isDefaultFont ? '当前使用系统默认字体与 14px 字号' : `${fontFamily || '系统默认'} · ${monoFontFamily || '默认等宽'} · ${fontSize}px`}</small></span>
        <button className="secondary-button" type="button" disabled={isDefaultFont} onClick={() => workbench.setPreferences({
          fontFamily: '', monoFontFamily: '', fontSize: fontSizeLimits.initial,
        })}><RotateCcw size={14} />恢复默认字体</button>
      </div>
      <div className="settings-font-preview" aria-label="字体实时预览">
        <p>实时预览：MieDeck 工作台让多 Agent 协作更顺手 0123456789</p>
        <code>const fontPreview = &#123; sans: &quot;{fontFamily || 'System Default'}&quot;, size: {fontSize} &#125;</code>
      </div>
    </fieldset>
  </>
}

function Filter({ label, query, change }: { label: string; query: string; change: (value: string) => void }) {
  return <label className="settings-search"><Search size={15} /><input aria-label={label} type="search" value={query}
    placeholder={label} onChange={(event) => change(event.target.value)} /></label>
}

function Archived({ workbench }: { workbench: Workbench }) {
  const { groups, seats, workspaces, targets, archivingGroupIds } = useStore(workbench.store, useShallow((state) => ({
    groups: state.groups, seats: state.seats, workspaces: state.workspaces, targets: state.targets, archivingGroupIds: state.archivingGroupIds,
  })))
  const [query, setQuery] = useState('')
  const [confirm, setConfirm] = useState('')
  const [deleting, setDeleting] = useState(false)
  const [error, setError] = useState('')
  const search = query.trim().toLocaleLowerCase()
  const entries = groups.flatMap((group) => {
    const members = seats.filter((seat) => seat.groupId === group.id)
    const workspace = workspaces.find((entry) => entry.id === group.workspaceId)?.name
    if (!group.archived) return members.filter((seat) => seat.archived).map((seat) => ({
      group, members: [seat], title: seat.title, workspace, id: seat.id, updatedAt: seat.updatedAt, individual: true,
    }))
    const title = group.kind === 'single' && members.length === 1 ? members[0].title : group.title
    return [{ group, members, title, workspace, id: group.id, updatedAt: group.updatedAt, individual: false }]
  }).filter(({ title, members, workspace }) => [title, workspace, ...members.map((member) => member.title)].some((value) => value?.toLocaleLowerCase().includes(search)))
    .sort((left, right) => right.updatedAt.localeCompare(left.updatedAt))

  async function restoreSeat(id: string) {
    setDeleting(true)
    setError('')
    try { await workbench.archiveSeat(id, false) }
    catch (error) { setError(errorText(error)) }
    finally { setDeleting(false) }
  }

  async function remove(id: string) {
    setDeleting(true)
    setError('')
    try {
      await workbench.deleteEntry({ kind: 'group', id })
      setConfirm('')
    } catch (error) {
      setError(errorText(error))
    } finally {
      setDeleting(false)
    }
  }

  return <>
    <Filter label="搜索已归档的聊天" query={query} change={setQuery} />
    <ErrorLine>{error}</ErrorLine>
    {entries.length ? <div className="settings-card">{entries.map(({ group, members, title, workspace, id, updatedAt, individual }) => {
      const seat = members[0]
      const target = seat && targets.find((target) => target.provider === seat.provider && target.instanceId === seat.instanceId)
      const archiving = archivingGroupIds.includes(group.id)
      return <div className="settings-archive-entry" key={id}>
        <div className="settings-row">
          <span className="settings-archive-name">{!individual && group.kind === 'formation' ? <Network size={19} /> : <AgentMark target={target} provider={seat?.provider} />}
            <span><strong>{title}</strong><small>{workspace || '未知工作区'} · <time dateTime={updatedAt} title={updatedAt}>{relativeTime(updatedAt)}</time></small></span>
          </span>
          <div className="settings-actions">
            <button className="secondary-button" type="button" disabled={archiving || deleting} aria-label={`恢复 ${title}`}
              onClick={() => individual ? void restoreSeat(id) : void workbench.archiveGroup(group.id, false)}>恢复</button>
            {!individual && <button className="text-button settings-remove" type="button" disabled={archiving || deleting} aria-label={`永久删除 ${title}`}
              onClick={() => { setError(''); setConfirm(group.id) }}><Trash2 size={14} />永久删除</button>}
          </div>
        </div>
        {!individual && confirm === group.id && <div className="settings-confirm" role="group" aria-label={`确认永久删除 ${title}`}>
          <span>{group.formationRunId ? '永久删除此编队、关联的原生会话及子会话' : '永久删除原生会话及其工作台记录，Codex 会一并删除关联的子会话'}「{title}」？此操作无法撤销。</span>
          <button type="button" className="secondary-button" disabled={deleting} onClick={() => setConfirm('')}>取消</button>
          <button type="button" className="danger-button" disabled={deleting} onClick={() => void remove(group.id)}>{deleting ? '删除中…' : '确认永久删除'}</button>
        </div>}
      </div>
    })}</div> : <p className="settings-empty">{search ? '没有匹配的归档聊天' : '暂无归档聊天'}</p>}
  </>
}

function Agents({ workbench, agents }: { workbench: Workbench; agents: EcosystemResponse['agents'] }) {
  const [opening, setOpening] = useState('')
  const [result, setResult] = useState('')
  const [error, setError] = useState('')
  async function open(id: string) {
    setOpening(id)
    setResult('')
    setError('')
    try {
      const data = await workbench.api.openAgentData(id)
      setResult(data.path)
    } catch (error) {
      setError(errorText(error))
    } finally {
      setOpening('')
    }
  }
  return <>
    <ErrorLine>{error}</ErrorLine>{result && <p className="settings-result-path" role="status">已打开 {result}</p>}
    {!agents.length && <p className="settings-empty">暂无 Agent 配置</p>}
    {agents.map((agent) => <article className="settings-card settings-agent" key={agent.id}>
      <header>
        <AgentMark provider={agent.provider} name={agent.name} avatarUrl={agent.avatarUrl ?? undefined} />
        <div><h3>{agent.name}</h3><small><i className={`state-dot target-${agent.availability}`} />{agentStatusLabels[agent.availability]}</small></div>
        {agent.quota?.planName && <span className="quota-plan">{agent.quota.planName}</span>}
        {typeof agent.quota?.primaryPercent === 'number' && <QuotaRing percent={agent.quota.primaryPercent} />}
        <button type="button" className="secondary-button" disabled={!agent.canOpenDataDirectory || !!opening} onClick={() => void open(agent.id)}>
          <FolderOpen size={15} />{opening === agent.id ? '正在打开…' : '打开数据目录'}
        </button>
      </header>
      <dl className="settings-paths">
        <div><dt>主目录</dt><dd>{agent.homePath || '未配置'}</dd></div>
        <div><dt>默认模型</dt><dd>{agent.defaultModel || '由 Agent 决定'}</dd></div>
      </dl>
      {agent.statusDetail && <p className="muted">{agent.statusDetail}</p>}
      {agent.quota && <details className="settings-details"><summary>额度明细</summary><QuotaDetails quota={agent.quota} /></details>}
    </article>)}
  </>
}

function Skills({ workbench, skills, reload }: { workbench: Workbench; skills: EcosystemResponse['skills']; reload: () => void }) {
  const [source, setSource] = useState<NonNullable<SkillSyncRequest['source']>>('primary')
  const [scope, setScope] = useState<NonNullable<SkillSyncRequest['scope']>>('all')
  const [syncing, setSyncing] = useState(false)
  const [includeRules, setIncludeRules] = useState(false)
  const [result, setResult] = useState<SkillSyncResult>()
  const [error, setError] = useState('')
  const items = source === 'primary' ? skills.primaryItems : skills.items
  async function sync() {
    setSyncing(true)
    setResult(undefined)
    setError('')
    try {
      const synced = await workbench.api.syncSkills({ source, scope, includeRules })
      setResult(synced)
      if (synced.includedRules) workbench.settings.rules.invalidate()
      reload()
    } catch (error) {
      setError(errorText(error))
    } finally {
      setSyncing(false)
    }
  }
  return <>
    <div className="settings-card settings-pad">
      <dl className="settings-paths">
        {skills.primarySkillSource && <div><dt>主实例</dt><dd>{skills.primarySkillSource}</dd></div>}
        <div><dt>Skill 库</dt><dd>{skills.skillSource}</dd></div>
        <div><dt>全局规则</dt><dd>{skills.ruleSource}</dd></div>
      </dl>
      <div className="settings-sync-options">
        <label>同步来源<select value={source} disabled={syncing} onChange={(event) => setSource(event.target.value as typeof source)}>
          <option value="primary">主实例</option><option value="library">Skill 库</option>
        </select></label>
        <label>同步范围<select value={scope} disabled={syncing} onChange={(event) => setScope(event.target.value as typeof scope)}>
          <option value="all">所有 Agent</option><option value="codex">仅 Codex</option>
        </select></label>
        <button type="button" className="primary-button" disabled={syncing} onClick={() => void sync()}>
          <Sparkles size={15} />{syncing ? '同步中…' : scope === 'all' ? '一键同步所有 Agent Skill' : '同步 Codex Skill'}
        </button>
      </div>
      <label className="settings-rules"><input type="checkbox" checked={includeRules} disabled={syncing}
        onChange={(event) => setIncludeRules(event.target.checked)} />同时同步全局规则（可能替换现有规则，自动备份）</label>
    </div>
    <ErrorLine>{error}</ErrorLine>
    {result && <section className="settings-card settings-pad" aria-label="同步结果">
      <h3>{result.succeeded ? '同步完成' : '部分目标同步失败'}</h3>
      <p>{result.includedRules ? '已包含全局规则' : '仅同步 Skill'}</p>
      <ul className="settings-list">{result.targets.map((target) => <li key={`${target.target}:${target.kind}:${target.path}`}>
        <strong>{target.target} · {target.status}</strong><small>{target.kind} · {target.path}</small>
        {target.detail && <small>{target.detail}</small>}{target.backupPath && <small>备份 {target.backupPath}</small>}
      </li>)}</ul>
    </section>}
    {!!skills.issues.length && <ul className="settings-list settings-card settings-pad">{skills.issues.map((issue) => <li key={issue}>{issue}</li>)}</ul>}
    <section className="settings-card settings-pad"><h3>已发现 Skill <small>{items.length}</small></h3>
      {items.length ? <ul className="settings-list">{items.map((item) => <li key={item.path}><strong>{item.name}{item.excluded && ' · 已排除'}</strong>
        {item.description && <small>{item.description}</small>}<small>{item.path}</small></li>)}</ul> : <p className="muted">该来源暂无 Skill</p>}
    </section>
    <section className="settings-card settings-pad"><h3>同步目标</h3>
      <ul className="settings-list">{skills.targets.map((target) => <li key={`${target.target}:${target.kind}:${target.path}`}>
        <strong>{target.target} · {target.kind}</strong><small>{target.path}{target.available ? '' : ' · 不可用'}</small>
      </li>)}</ul>
    </section>
  </>
}

function Mcp({ servers }: { servers: EcosystemResponse['mcp'] }) {
  const [query, setQuery] = useState('')
  const search = query.trim().toLocaleLowerCase()
  const grouped = new Map<string, EcosystemResponse['mcp']>()
  for (const server of servers) {
    const keys = Object.keys(server.env ?? {})
    if (![server.agent, server.name, server.command, server.url, ...keys].some((value) => value?.toLocaleLowerCase().includes(search))) continue
    const group = grouped.get(server.agent)
    if (group) group.push(server)
    else grouped.set(server.agent, [server])
  }
  return <>
    <Filter label="搜索 MCP 服务" query={query} change={setQuery} />
    {!grouped.size && <p className="settings-empty">{search ? '没有匹配的 MCP 服务' : '暂无 MCP 服务配置'}</p>}
    {[...grouped].map(([agent, entries]) => <section className="settings-card settings-pad" key={agent}>
      <h3>{agent}</h3>
      <ul className="settings-list">{entries.map((server, index) => <li key={`${server.name}:${index}`}>
        <strong>{server.name} <small>{server.enabled ? '已启用' : '已停用'}</small></strong>
        {(server.command || server.url) && <code>{server.command || server.url}</code>}
        <small>{server.argsSummary}</small>
        {!!Object.keys(server.env ?? {}).length && <details className="settings-details"><summary>环境变量</summary>
          <ul>{Object.keys(server.env ?? {}).map((name) => <li key={name}><code>{name}=••••</code></li>)}</ul>
        </details>}
      </li>)}</ul>
    </section>)}
  </>
}

export default function SettingsView({ workbench, theme, close, initialPage = 'general' }: { workbench: Workbench; theme: WorkbenchPreferences['theme']; close: () => void; initialPage?: Page }) {
  const [page, setPage] = useState<Page>(initialPage)
  const [failure, setFailure] = useState<{ section: WorkbenchEcosystemSection; message: string }>()
  const [, refreshView] = useState(0)
  const [revision, setRevision] = useState(0)
  const notice = useStore(workbench.store, (state) => state.notice)
  const section = page === 'agents' || page === 'rules' || page === 'skills' || page === 'mcp' ? page : undefined
  const settings = workbench.settings
  const loadError = failure?.section === section ? failure?.message : undefined
  const agents = page === 'agents' ? settings.agents.peek() : undefined
  const rules = page === 'rules' ? settings.rules.peek() : undefined
  const skills = page === 'skills' ? settings.skills.peek() : undefined
  const mcp = page === 'mcp' ? settings.mcp.peek() : undefined
  useEffect(() => {
    if (!section) return
    let active = true
    void settings[section].load().then(() => {
      if (active) { refreshView((value) => value + 1); setFailure(undefined) }
    }, (error: unknown) => {
      if (active) setFailure({ section, message: errorText(error) })
    })
    return () => { active = false }
  }, [settings, revision, section])

  function reload(section: WorkbenchEcosystemSection) {
    settings[section].invalidate()
    setFailure(undefined)
    setRevision((value) => value + 1)
  }

  return <Dialog title="设置" className="settings-dialog" close={close}>
    <div className="settings-layout">
      <nav className="settings-nav" aria-label="设置分类">
        {(Object.keys(pages) as Page[]).map((key) => {
          const { icon: Icon, title } = pages[key]
          return <button type="button" key={key} aria-current={page === key ? 'page' : undefined} onClick={() => setPage(key)}>
            <Icon size={17} /><span>{title}</span>
          </button>
        })}
      </nav>
      <section key={page} className="settings-panel" aria-label={pages[page].title}>
        <h2>{pages[page].title}</h2>
        <ErrorLine>{notice}</ErrorLine>
        <PreferencesCheck workbench={workbench} />
        {page === 'general' && <General workbench={workbench} theme={theme} />}
        {page === 'shortcuts' && <ShortcutSettings workbench={workbench} />}
        {page === 'archive' && <Archived workbench={workbench} />}
        {section && loadError && <div className="settings-load-error"><ErrorLine>{loadError}</ErrorLine><button type="button" className="secondary-button" onClick={() => reload(section)}>重试</button></div>}
        {section && !agents && !rules && !skills && !mcp && !loadError && <p className="settings-empty" role="status">正在读取本机配置…</p>}
        {agents && <Agents workbench={workbench} agents={agents} />}
        {rules && <RuleSettings workbench={workbench} rules={rules}
          update={(rules) => {
            if (settings.rules.peek()?.exists !== rules.exists) settings.skills.invalidate()
            settings.rules.update(rules)
            refreshView((value) => value + 1)
          }} />}
        {skills && <Skills workbench={workbench} skills={skills} reload={() => reload('skills')} />}
        {mcp && <Mcp servers={mcp} />}
      </section>
    </div>
  </Dialog>
}
