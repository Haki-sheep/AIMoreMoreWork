import { useId, useRef, useState, type FormEvent } from 'react'
import { CircleHelp } from 'lucide-react'
import type { WorkbenchAnswerUserInputRequest, WorkbenchTranscriptItem, WorkbenchUserInput, WorkbenchUserInputQuestion } from '../types/workbench'
import { ApiError, errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import { ErrorLine } from './ui'

type Draft = { selection?: number | 'custom'; text: string }
const emptyDraft: Draft = { text: '' }

function answerFor(question: WorkbenchUserInputQuestion, draft: Draft) {
  if (!question.options.length || draft.selection === 'custom') return draft.text
  return draft.selection === undefined ? '' : question.options[draft.selection].label
}

export function UserInputCard({ input, item, workbench, online }: {
  input: WorkbenchUserInput; item: WorkbenchTranscriptItem; workbench?: Workbench; online: boolean
}) {
  const id = useId()
  const [drafts, setDrafts] = useState(() => new Map<string, Draft>())
  const [submission, setSubmission] = useState<'sending' | 'submitted' | 'closed'>()
  const [error, setError] = useState('')
  const sending = useRef(false)
  const pending = item.status === 'pending' && submission !== 'submitted' && submission !== 'closed'
  const disabled = !workbench || !online || submission === 'sending'
  const answers = input.questions.map((question) => [question.id, answerFor(question, drafts.get(question.id) ?? emptyDraft)] as const)
  const answeredAll = answers.every(([, answer]) => answer.trim().length > 0)
  const status = item.status === 'completed' || submission === 'submitted' ? '已提交' : pending ? '等待回答' : '提问已结束'

  function change(question: WorkbenchUserInputQuestion, patch: Partial<Draft>) {
    setDrafts((current) => new Map(current).set(question.id, { ...(current.get(question.id) ?? emptyDraft), ...patch }))
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (answeredAll) void send({ answers: Object.fromEntries(answers) })
  }

  async function send(body: WorkbenchAnswerUserInputRequest) {
    if (!workbench || !pending || disabled || sending.current) return
    sending.current = true
    setSubmission('sending')
    setError('')
    try {
      await workbench.api.answerUserInput(item.seatId, item.itemId, body)
      setDrafts(new Map())
      setSubmission('dismiss' in body ? 'closed' : 'submitted')
    } catch (failure) {
      if (failure instanceof ApiError && failure.code === 'user_input_closed') {
        setDrafts(new Map())
        setSubmission('closed')
      } else setSubmission(undefined)
      setError(errorText(failure))
    } finally { sending.current = false }
  }

  return <article className="approval-card user-input-card" aria-label="Agent 提问">
    <div className="approval-title"><CircleHelp size={17} /><strong>Agent 提问</strong><span>{status}</span></div>
    <form onSubmit={(event) => void submit(event)}>
      {input.questions.map((question, index) => {
        const draft = drafts.get(question.id) ?? emptyDraft
        const fieldName = `${id}-${index}`
        return <fieldset key={question.id} disabled={disabled}>
          <legend>{question.header && <strong>{question.header} · </strong>}{question.question}</legend>
          {pending && <>
            {question.options.map((option, optionIndex) => <label key={optionIndex}>
              <input type="radio" name={fieldName} checked={draft.selection === optionIndex}
                onChange={() => change(question, { selection: optionIndex })} /> {option.label}
              {option.description && <small> · {option.description}</small>}
            </label>)}
            {!!question.options.length && question.isOther && <label>
              <input type="radio" name={fieldName} checked={draft.selection === 'custom'}
                onChange={() => change(question, { selection: 'custom' })} /> 其他（自定义）
            </label>}
            {(!question.options.length || draft.selection === 'custom') && <input type={question.isSecret ? 'password' : 'text'}
              aria-label={question.question} value={draft.text} maxLength={8192} autoComplete="off"
              onChange={(event) => change(question, { text: event.target.value })} />}
          </>}
        </fieldset>
      })}
      {pending && workbench && <div className="settings-actions">
        <button type="submit" className="primary-button" disabled={disabled || !answeredAll}>
          {submission === 'sending' ? '提交中…' : '提交答案'}
        </button>
        {input.followUp && <button type="button" className="secondary-button" disabled={disabled}
          onClick={() => void send({ dismiss: true })}>跳过提问</button>}
      </div>}
      <ErrorLine>{error}</ErrorLine>
    </form>
  </article>
}
