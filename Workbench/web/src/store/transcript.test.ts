import { describe, expect, it } from 'vitest'
import { event, item, seat } from '../test/fixtures'
import { emptyTranscript, mergeEvent, mergeSnapshot } from './transcript'

describe('Workbench seat events', () => {
  it('applies deltas, complete items, tool results, approvals and turn receipts', () => {
    const approval = { approvalId: 'approval-1', title: 'Write file', description: 'Confirm change', kind: 'tool', commandText: '', pathText: '', resolved: false }
    const state = [
      event(1, 'turn.started', {}, ''),
      event(2, 'item.upsert', { ...item('question', { kind: 'userMessage' }) }, 'question'),
      event(3, 'text.delta', { delta: 'first' }),
      event(4, 'text.delta', { delta: ' draft' }),
      event(5, 'reasoning.delta', { delta: 'checking' }, 'reasoning'),
      event(6, 'tool.update', { ...item('', { kind: 'toolCall', status: 'running', tool: { callId: 'tool', name: 'read', inputJson: '{}', outputText: '', isError: false } }) }, 'tool'),
      event(7, 'tool.update', { tool: { outputText: 'failed to read', isError: true } }, 'tool'),
      event(8, 'approval.requested', approval, 'approval-1'),
      event(9, 'approval.resolved', { ...approval, resolved: true, decision: 'approve' }, 'approval-1'),
      event(10, 'item.upsert', { ...item('final answer') }),
      event(11, 'turn.completed', { clientRequestId: 'request', state: 'completed' }, ''),
    ].reduce(mergeEvent, emptyTranscript)

    expect(state.lastSeq).toBe(11)
    expect(state.running).toBe(false)
    expect(state.items.map(({ kind, text, status }) => [kind, text, status])).toEqual([
      ['userMessage', 'question', 'completed'],
      ['assistantMessage', 'final answer', 'completed'],
      ['reasoning', 'checking', 'completed'],
      ['toolCall', '', 'failed'],
      ['approval', 'Confirm change', 'completed'],
    ])
    expect(state.items[3].tool).toMatchObject({ name: 'read', inputJson: '{}', outputText: 'failed to read', isError: true })
    expect(state.items[4].approval).toMatchObject({ approvalId: 'approval-1', resolved: true, decision: 'approve' })
    expect(state.receipts[0]).toMatchObject({ clientRequestId: 'request', state: 'completed' })
  })

  it('replays events newer than a reconnect snapshot watermark once and ignores stale snapshots', () => {
    const initial = mergeEvent(emptyTranscript, event(1, 'text.delta', { delta: 'old' }))
    const newer = mergeEvent(initial, event(4, 'text.delta', { delta: ' four' }))
    const snapshot = { seat: { ...seat, lastSeq: 3, running: true }, items: [item('one two three', { seq: 3 })], receipts: [], watermarkSeq: 3, deliveryUnknownPending: false }
    const repaired = mergeSnapshot(newer, snapshot)
    const duplicate = mergeEvent(repaired, event(4, 'text.delta', { delta: ' four' }))
    const stale = mergeSnapshot(duplicate, snapshot)
    expect(stale).toBe(repaired)
    expect(stale.items[0].text).toBe('one two three four')
    expect(stale.lastSeq).toBe(4)
    expect(stale.pending).toEqual({})
  })

  it('appends raw tool fragments once and replaces them with authoritative output', () => {
    const tool = { callId: 'tool', name: 'run', inputJson: '{}', outputText: 'A', isError: false }
    const first = mergeEvent(emptyTranscript, event(1, 'tool.update', { tool }, 'tool'))
    const second = mergeEvent(first, event(2, 'tool.update', { outputDelta: 'B', outputText: 'B' }, 'tool'))
    expect(second.items[0].tool?.outputText).toBe('AB')

    const fourth = event(4, 'tool.update', { tool: { name: 'running command' }, outputDelta: 'D' }, 'tool')
    const buffered = mergeEvent(second, fourth)
    const repaired = mergeSnapshot(buffered, {
      seat: { ...seat, lastSeq: 3 }, watermarkSeq: 3, receipts: [], deliveryUnknownPending: false,
      items: [item('', { itemId: 'tool', kind: 'toolCall', seq: 3, tool: { ...tool, outputText: 'ABC' } })],
    })
    expect(repaired.items[0].tool).toMatchObject({ name: 'running command', outputText: 'ABCD' })
    expect(mergeEvent(repaired, fourth)).toBe(repaired)

    const full = mergeEvent(repaired, event(5, 'tool.update', {
      tool: { ...tool, outputText: 'final output' }, outputDelta: 'D',
    }, 'tool'))
    expect(full.items[0].tool?.outputText).toBe('final output')
  })

  it('retains only the most recent 256 Ki code units of tool output', () => {
    const limit = 256 * 1024
    const initial = mergeEvent(emptyTranscript, event(1, 'tool.update', { outputDelta: 'X'.repeat(limit + 1) }, 'tool'))
    const next = mergeEvent(initial, event(2, 'tool.update', { outputDelta: 'END' }, 'tool'))
    expect(next.items[0].tool).toEqual({ callId: 'tool', name: '', inputJson: '', isError: false, outputText: `${'X'.repeat(limit - 3)}END` })
  })
})
