import { useCallback, useEffect, useRef, useState } from 'react'
import { CircleCheck, File, FileCode2, GitBranch, GitCommitHorizontal, RefreshCw, X } from 'lucide-react'
import type { WorkbenchGitDiffResult, WorkbenchGitFileStatus, WorkbenchGitSnapshot } from '../../../../Source/Workbench/Contracts/workbench.v1'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { ErrorLine, IconButton } from './ui'

interface FileEntry {
  file: WorkbenchGitFileStatus
  staged: boolean
  status: string
}

export function parseDiff(text: string) {
  let left: number | undefined
  let right: number | undefined
  return text.replace(/\r\n/g, '\n').replace(/\n$/, '').split('\n').map((line) => {
    const hunk = /^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@/.exec(line)
    if (hunk) {
      left = Number(hunk[1])
      right = Number(hunk[2])
      return { kind: 'hunk', line }
    }
    if (line.startsWith('diff --git') || line.startsWith('diff --no-index')) {
      left = undefined
      right = undefined
    }
    if (left !== undefined && right !== undefined) {
      if (line.startsWith('+')) return { kind: 'added', line, right: right++ }
      if (line.startsWith('-')) return { kind: 'removed', line, left: left++ }
      if (line.startsWith(' ')) return { kind: 'context', line, left: left++, right: right++ }
    }
    return { kind: 'meta', line }
  })
}

function FileSection({ title, entries, active, choose }: {
  title: string; entries: FileEntry[]; active: FileEntry | null; choose: (entry: FileEntry) => void
}) {
  if (!entries.length) return null
  return <details className="git-section" open>
    <summary>{title}<span className="count">{entries.length}</span></summary>
    {entries.map((entry) => {
      const { file } = entry
      const name = file.path.split(/[\\/]/).at(-1)
      const selected = active?.file.path === file.path && active.staged === entry.staged
      return <button type="button" className={`git-file ${selected ? 'selected' : ''}`} key={file.path} title={file.path}
        aria-pressed={selected} onClick={() => choose(entry)}>
        {file.isBinary ? <File size={15} /> : <FileCode2 size={15} />}
        <span className="truncate">{name}</span>
        {file.additions > 0 && <span className="additions">+{file.additions}</span>}
        {file.deletions > 0 && <span className="deletions">−{file.deletions}</span>}
        <span className="git-file-status">{entry.status}</span>
      </button>
    })}
  </details>
}

export default function GitPanel({ workbench, workspaceId, active, revision }: {
  workbench: Workbench; workspaceId: string; active: boolean; revision: number
}) {
  const [lastSnapshot, setSnapshot] = useState<WorkbenchGitSnapshot>()
  const snapshot = lastSnapshot?.workspaceId === workspaceId ? lastSnapshot : undefined
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const [picked, setPicked] = useState<{ project: string; entry: FileEntry }>()
  const selection = picked?.project === workspaceId ? picked.entry : null
  const [diff, setDiff] = useState<WorkbenchGitDiffResult>()
  const [diffError, setDiffError] = useState('')
  const statusVersion = useRef(0)
  const diffVersion = useRef(0)

  const load = useCallback(async () => {
    if (!workspaceId || !active) return
    const version = ++statusVersion.current
    setLoading(true)
    setError('')
    try {
      const result = await workbench.api.gitStatus(workspaceId)
      if (version === statusVersion.current) setSnapshot(result)
    } catch (failure) {
      if (version === statusVersion.current) setError(errorText(failure))
    } finally {
      if (version === statusVersion.current) setLoading(false)
    }
  }, [workspaceId, workbench, active])

  const requestDiff = useCallback(async (entry: FileEntry) => {
    const version = ++diffVersion.current
    setDiff(undefined)
    setDiffError('')
    try {
      const result = await workbench.api.gitDiff(workspaceId, entry.file.path, entry.staged)
      if (version === diffVersion.current) setDiff(result)
    } catch (failure) {
      if (version === diffVersion.current) setDiffError(errorText(failure))
    }
  }, [workspaceId, workbench])

  useEffect(() => {
    void load()
    return () => { statusVersion.current++ }
  }, [load, revision])

  useEffect(() => {
    if (active && selection) void requestDiff(selection)
    return () => { diffVersion.current++ }
  }, [active, selection, requestDiff, revision])

  const files = snapshot?.fileList ?? []
  const changed = (value: string) => !!value.trim() && value !== '.'
  const staged = files.filter((file) => !file.isUntracked && changed(file.indexStatus)).map((file) => ({ file, staged: true, status: file.indexStatus }))
  const unstaged = files.filter((file) => !file.isUntracked && changed(file.worktreeStatus)).map((file) => ({ file, staged: false, status: file.worktreeStatus }))
  const untracked = files.filter((file) => file.isUntracked).map((file) => ({ file, staged: false, status: '?' }))
  const stats = files.reduce((sum, file) => ({ additions: sum.additions + file.additions, deletions: sum.deletions + file.deletions }), { additions: 0, deletions: 0 })
  const choose = (entry: FileEntry) => setPicked({ project: workspaceId, entry })

  return <section className="inspector-card" aria-label="Git Diff">
    <header className="inspector-section-header"><h3>更改</h3>
      <IconButton label="刷新 Git 状态" disabled={loading || !workspaceId || !active} onClick={() => { void load(); if (selection) void requestDiff(selection) }}><RefreshCw size={14} className={loading ? 'spin' : ''} /></IconButton>
    </header>
    {snapshot?.isGitRepository && <div className="git-ref">
      <span title={snapshot.branch}><GitBranch size={14} /><strong className="truncate">{snapshot.branch}</strong></span>
      {snapshot.headSha && <span title={snapshot.headSha} className="mono"><GitCommitHorizontal size={15} />{snapshot.headSha.slice(0, 8)}</span>}
    </div>}
    <ErrorLine>{error}</ErrorLine>
    {!workspaceId && <p className="panel-empty">选择工作区以查看 Git 变更</p>}
    {loading && !snapshot && !error && <p className="panel-empty">正在读取 Git 状态…</p>}
    {snapshot && !snapshot.isGitRepository && <p className="panel-empty">当前目录未初始化 Git</p>}
    {snapshot?.isGitRepository && <>
      {snapshot.isEmptyRepo && <p className="panel-empty">此仓库尚无提交</p>}
      {!files.length && !snapshot.isEmptyRepo && <div className="panel-empty clean-git"><CircleCheck size={17} />工作区无改动</div>}
      {!!files.length && <><div className="git-total"><span>未提交的变更</span><span className="additions">+{stats.additions}</span><span className="deletions">−{stats.deletions}</span></div>
        <div className="git-files">
          <FileSection title="已暂存" entries={staged} active={selection} choose={choose} />
          <FileSection title="未暂存" entries={unstaged} active={selection} choose={choose} />
          <FileSection title="未跟踪" entries={untracked} active={selection} choose={choose} />
        </div></>}
    </>}
    {selection && <section className="diff-view" aria-label="文件差异">
      <header><span className="truncate" title={selection.file.path}>{selection.file.path}</span><IconButton label="关闭文件差异" onClick={() => setPicked(undefined)}><X size={14} /></IconButton></header>
      <ErrorLine>{diffError}</ErrorLine>
      {!diff && !diffError && <p className="panel-empty">正在读取差异…</p>}
      {diff?.isBinary ? <p className="panel-empty">二进制文件，无法显示文本差异</p> : diff && !diff.diffText ? <p className="panel-empty">无文本差异</p> : diff &&
        <div className="diff-scroll" tabIndex={0}>
          <table className="diff-table" aria-label="统一差异">
            <tbody>{parseDiff(diff.diffText).map(({ kind, line, left, right }, index) => <tr className={kind} key={index}>
              <td className="line-number">{left}</td><td className="line-number">{right}</td><td className="line-source">{line || ' '}</td>
            </tr>)}</tbody>
          </table>
        </div>}
    </section>}
  </section>
}
