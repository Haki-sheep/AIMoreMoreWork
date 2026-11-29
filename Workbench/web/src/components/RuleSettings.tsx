import { useState } from 'react'
import { Copy, Eye, FileText, FolderOpen, Save, RefreshCw } from 'lucide-react'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import type { Workbench } from '../store/workbenchStore'
import type { WorkbenchEcosystemRules, WorkbenchEcosystemRuleTarget, WorkbenchRuleOpenRequest, WorkbenchRuleSyncResult } from '../types/workbench'
import { ErrorLine } from './ui'

const resultLabels = { created: '已创建', updated: '已更新', unchanged: '无需更改', skipped: '已跳过', source: '规则源' }
const previewLabels = { ...resultLabels, created: '将创建', updated: '将更新', skipped: '将跳过' }
const ruleDate = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'medium', timeStyle: 'short' })

function syncable({ available, format, isSource }: WorkbenchEcosystemRuleTarget) {
  return available && format !== 'manual' && !isSource
}

function targetStatus(target: WorkbenchEcosystemRuleTarget) {
  if (target.isSource) return { label: '规则源', tone: 'neutral' }
  if (target.format === 'manual') return { label: '手动导入', tone: 'neutral' }
  if (!target.available) return { label: '不可用', tone: 'warn' }
  if (!target.exists) return { label: '未创建', tone: 'warn' }
  return target.inSync ? { label: '已同步', tone: 'ok' } : { label: '待更新', tone: 'warn' }
}

export function RuleSettings({ workbench, rules, update }: { workbench: Workbench; rules: WorkbenchEcosystemRules; update: (rules: WorkbenchEcosystemRules) => void }) {
  const [draft, setDraft] = useState<string | null>(null)
  const [excluded, setExcluded] = useState<string[]>([])
  const [busy, setBusy] = useState(false)
  const [failure, setFailure] = useState('')
  const [feedback, setFeedback] = useState('')
  const [result, setResult] = useState<WorkbenchRuleSyncResult>()
  const content = draft ?? rules.content
  const dirty = content !== rules.content
  const agents = [...new Set(rules.targets.filter((target) => syncable(target) && !excluded.includes(target.agent)).map((target) => target.agent))]
  const canSync = rules.exists && !!rules.content.trim() && !dirty && agents.length > 0

  async function perform(action: () => Promise<void>) {
    if (busy) return
    setBusy(true)
    setFailure('')
    setFeedback('')
    try { await action() }
    catch (error) { setFailure(errorText(error)) }
    finally { setBusy(false) }
  }

  function open(kind: WorkbenchRuleOpenRequest['kind']) {
    return perform(async () => {
      const opened = await workbench.api.openRule(kind)
      setFeedback(`已打开 ${opened.path}`)
    })
  }

  function save() {
    return perform(async () => {
      const saved = await workbench.api.saveRuleSource(content)
      update(saved)
      setDraft(null)
      setResult(undefined)
      setFeedback('规则已保存')
    })
  }

  function sync(dryRun: boolean) {
    return perform(async () => {
      setResult(undefined)
      const response = await workbench.api.syncRules({ agents, dryRun })
      setResult(response)
      if (!response.succeeded) throw new Error(dryRun ? '规则预览未完成' : '规则同步未完成')
      if (!dryRun) {
        workbench.settings.rules.invalidate()
        update(await workbench.settings.rules.load())
      }
    })
  }

  return <>
    <ErrorLine>{failure}</ErrorLine>
    {feedback && <p className="settings-result-path rule-feedback" role="status">{feedback}</p>}
    <section className="settings-card settings-pad" aria-label="源规则">
      <h3>源规则</h3>
      <dl className="settings-paths">
        <div><dt>规则路径</dt><dd><code>{rules.ruleSource}</code></dd></div>
        <div><dt>文件状态</dt><dd>{rules.exists ? '已存在' : '不存在'}</dd></div>
        <div><dt>大小</dt><dd>{rules.sizeBytes.toLocaleString('zh-CN')} B</dd></div>
        {rules.updatedAt && <div><dt>更新时间</dt><dd><time dateTime={rules.updatedAt} title={rules.updatedAt}>{ruleDate.format(new Date(rules.updatedAt))}</time></dd></div>}
      </dl>
      <div className="settings-actions">
        <button type="button" className="secondary-button" disabled={busy || !rules.exists} onClick={() => void open('file')}><FileText size={14} />打开文件</button>
        <button type="button" className="secondary-button" disabled={busy} onClick={() => void open('folder')}><FolderOpen size={14} />打开所在目录</button>
        <button type="button" className="secondary-button" disabled={busy || !rules.content} onClick={() => void perform(async () => {
          await copyText(rules.content)
          setFeedback('已复制源规则')
        })}><Copy size={14} />复制源规则</button>
      </div>
    </section>
    {!!rules.issues.length && <section className="settings-card settings-pad rule-issues" aria-label="规则提醒">
      <h3>规则提醒</h3><ul>{rules.issues.map((issue, index) => <li key={`${index}:${issue}`}>{issue}</li>)}</ul>
    </section>}
    <section className="settings-card settings-pad" aria-label="编辑规则">
      <label className="rule-editor"><strong>规则正文</strong>
        <textarea value={content} onChange={(event) => setDraft(event.target.value)} disabled={busy} spellCheck={false} />
      </label>
      {dirty && <p className="rule-issues" role="status">有未保存的更改，保存或撤销后可同步</p>}
      <div className="settings-actions">
        <button type="button" className="primary-button" disabled={busy || !dirty || !content.trim()} onClick={() => void save()}><Save size={14} />保存规则</button>
        <button type="button" className="secondary-button" disabled={busy || !dirty} onClick={() => setDraft(null)}>撤销更改</button>
      </div>
    </section>
    <section className="settings-card settings-pad" aria-label="全局规则目标">
      <h3>全局规则目标</h3>
      <ul className="settings-list rule-targets">
        {rules.targets.map((target) => {
          const status = targetStatus(target)
          return <li key={`${target.agent}:${target.path}`}>
            <div className="rule-target-heading">
              {syncable(target) ? <label><input type="checkbox" aria-label={`同步 ${target.agent}`} disabled={busy}
                checked={!excluded.includes(target.agent)} onChange={(event) => {
                  const checked = event.target.checked
                  setExcluded((current) => checked ? current.filter((name) => name !== target.agent) : [...current, target.agent])
                }} /><strong>{target.agent}</strong></label> : <strong>{target.agent}</strong>}
              <span className={`rule-badge rule-${status.tone}`}>{status.label}</span><code className="rule-badge">{target.format}</code>
            </div>
            {target.path && <code>{target.path}</code>}
            {target.note && <small>{target.note}</small>}
          </li>
        })}
      </ul>
      {!rules.targets.length && <p className="muted">未发现规则同步目标</p>}
      <div className="settings-actions">
        <button type="button" className="secondary-button" disabled={busy || !canSync} onClick={() => void sync(true)}><Eye size={14} />预览变更</button>
        <button type="button" className="primary-button" disabled={busy || !canSync} onClick={() => void sync(false)}><RefreshCw size={14} />同步所选规则</button>
      </div>
    </section>
    {result && <section className="settings-card settings-pad" aria-label={result.dryRun ? '预览结果' : '同步结果'}>
      <h3>{result.dryRun ? '预览结果' : '同步结果'}</h3>
      {result.backupPath && <p className="settings-result-path">备份 {result.backupPath}</p>}
      <ul className="settings-list">
        {result.targets.map((target) => <li key={`${target.agent}:${target.path}`}>
          <div className="rule-target-heading"><strong>{target.agent}</strong><span className="rule-badge">
            {(result.dryRun ? previewLabels : resultLabels)[target.status]}</span></div>
          {target.path && <code>{target.path}</code>}{target.detail && <small>{target.detail}</small>}
        </li>)}
      </ul>
    </section>}
  </>
}
