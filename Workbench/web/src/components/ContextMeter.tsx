import { useEffect, useState } from 'react'
import { useStore } from 'zustand'
import { ChevronDown } from 'lucide-react'
import type { WorkbenchContextUsage, WorkbenchSeatSession } from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'

const tokens = new Intl.NumberFormat('en', { notation: 'compact', maximumFractionDigits: 1 })
const labels: Record<string, string> = {
  'Messages': '消息', 'MCP tools': 'MCP 工具', 'System tools': '系统工具', 'System prompt': '系统提示',
  'Skills': '技能', 'Memory files': '记忆文件', 'Autocompact buffer': '自动压缩预留', 'Free space': '剩余空间',
}

type Row = NonNullable<WorkbenchContextUsage['details']>[number]

/** 占用分类的色块序号 与堆叠条一一对应 剩余空间不着色 */
function swatchTone(rows: Row[], row: Row) {
  return row.name === 'Free space' ? undefined : rows.filter((entry) => entry.name !== 'Free space').indexOf(row) % 6
}

function Rows({ rows, capacity, percentages, swatches = false }: { rows: Row[]; capacity?: number | null; percentages: boolean; swatches?: boolean }) {
  return <dl>{rows.map((row, index) => <div key={index}>
    <dt title={row.name}>{swatches && <i className="context-swatch" data-tone={swatchTone(rows, row)} aria-hidden="true" />}{labels[row.name] ?? row.name}</dt><dd title={`${row.tokens.toLocaleString()} tokens`}>
      {tokens.format(row.tokens)}{percentages && !!capacity && <small>{(row.tokens * 100 / capacity).toFixed(1)}%</small>}
    </dd>
  </div>)}</dl>
}

export function ContextMeter({ workbench, seat, active }: { workbench: Workbench; seat?: WorkbenchSeatSession; active: boolean }) {
  const [open, setOpen] = useState(false)
  const id = seat?.id
  const latest = useStore(workbench.store, state => id ? state.transcripts[id]?.contextUsage : undefined)
  const endSeq = useStore(workbench.store, state => id ? state.transcripts[id]?.turnEndedSeq : undefined)
  const [report, setReport] = useState<{ usage?: WorkbenchContextUsage | null; error?: string }>()
  const query = active && open && !!seat?.externalSessionId && !seat.running && (seat.provider === 'claude' || seat.provider === 'dsh')
  useEffect(() => {
    let live = true
    setReport(undefined)
    if (query && id) void workbench.api.contextUsage(id).then(value => {
      if (live) setReport(value)
    }, error => { if (live) setReport({ error: errorText(error) }) })
    return () => { live = false }
  }, [query, id, endSeq, workbench])
  const sample = query ? report?.usage : undefined
  const used = sample?.usedTokens ?? latest?.usedTokens
  const capacity = sample?.windowTokens ?? latest?.windowTokens
  const percent = sample?.usedPercentage ?? latest?.usedPercentage
  const groups = new Map<string, Row[]>()
  const nativeGroups = new Set(sample?.details?.map(row => row.group))
  const details = [...sample?.details ?? [], ...latest?.details?.filter(row => !nativeGroups.has(row.group)) ?? []]
  for (const row of details) {
    const rows = groups.get(row.group)
    if (rows) rows.push(row)
    else groups.set(row.group, [row])
  }
  const composition = groups.get('占用分类')
  const free = composition?.find(row => row.name === 'Free space')?.tokens ??
    (used != null && capacity != null ? Math.max(0, capacity - used) : null)
  const level = percent == null ? '' : percent >= 90 ? 'context-danger' : percent >= 70 ? 'context-warn' : ''
  const stacked = composition?.filter((row) => row.name !== 'Free space')
  return <section className={`context-meter ${level}`} aria-label="上下文">
    <button type="button" className="context-toggle" aria-label="上下文明细" aria-expanded={open} onClick={() => setOpen(!open)}>
      <strong>上下文</strong><span>{percent != null ? `${Math.round(percent)}%` : used != null ? '已用' : '暂无数据'}</span><ChevronDown size={13} />
    </button>
    {percent != null && <progress aria-label="上下文占用" value={Math.min(percent, 100)} max={100} />}
    {used != null && <small title={`${used.toLocaleString()} ${capacity != null ? `/ ${capacity.toLocaleString()} ` : ''}tokens`}>
      {tokens.format(used)}{capacity != null && ` / ${tokens.format(capacity)}`} tokens
    </small>}
    {open && <div className="context-details">
      {!!stacked?.length && !!capacity && <div className="context-stack" aria-hidden="true">
        {stacked.map((row, index) => <i key={index} data-tone={index % 6} style={{ width: `${Math.min(100, row.tokens * 100 / capacity)}%` }} />)}
      </div>}
      {free != null && !composition?.some(row => row.name === 'Free space') &&
        <Rows rows={[{ group: '', name: '剩余空间', tokens: free }]} capacity={capacity} percentages />}
      {[...groups].map(([group, rows]) => group.startsWith('占用分类') || group === '最近一次请求' || group === '本轮用量'
        ? <section key={group}><strong>{group}</strong><Rows rows={rows} capacity={capacity} percentages={group === '占用分类'} swatches={group === '占用分类'} /></section>
        : <details key={group}><summary>{group} · {rows.length}</summary><Rows rows={rows} percentages={false} /></details>)}
      {query && !report && <small>正在读取明细…</small>}
      {query && report?.error && <small role="status">{report.error}</small>}
      {groups.size === 0 && (!query || report && !report.error) && <small>当前会话暂无分类数据</small>}
    </div>}
  </section>
}
