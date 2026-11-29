import type {
  WorkbenchAgentTarget, WorkbenchBootstrapResponse, WorkbenchEventEnvelope, WorkbenchEventType,
  WorkbenchSeatSession, WorkbenchThreadGroup, WorkbenchTranscriptItem, WorkbenchWorkspace,
} from '../../../../Source/Workbench/Contracts/workbench.v1'
import { defaultPreferences } from '../lib/preferences'

export const timestamp = '2026-11-27T06:00:00Z'

export const workspace: WorkbenchWorkspace = {
  id: 'workspace', name: 'Project Fox', rootPath: 'C:\\Projects\\Fox', isGitRepository: true,
  createdAt: timestamp, updatedAt: timestamp,
}

export const group: WorkbenchThreadGroup = {
  id: 'team', workspaceId: workspace.id, kind: 'formation', title: 'Review team', archived: false,
  createdAt: timestamp, updatedAt: timestamp,
}

export const seat: WorkbenchSeatSession = {
  id: 'one', groupId: group.id, workspaceId: workspace.id, title: 'First seat', provider: 'codex',
  instanceId: 'local-codex', model: 'model-a', thinking: 'high', owner: 'workbench', running: false,
  lastSeq: 0, createdAt: timestamp, updatedAt: timestamp,
}

export const otherSeat: WorkbenchSeatSession = { ...seat, id: 'two', title: 'Second seat' }

export const target: WorkbenchAgentTarget = {
  key: 'codex:local-codex', provider: 'codex', instanceId: seat.instanceId, displayName: 'Local Codex',
  badge: 'CX', colorHex: '#84cfbc', availability: 'ready', statusDetail: 'Available', defaultModel: 'model-a',
  modelList: ['model-a', 'model-b'], thinkingList: ['low', 'high'], capabilities: {
    streamMode: 'delta', supportsTools: true, supportsApprovals: true, supportsCancel: true, supportsModelSelection: true,
    supportsThinking: true, supportsExternalHistory: true, historyScope: 'workspace', supportsLaunchDesktop: true, supportsImages: true, supportsPermissionMode: true,
    supportsSteer: true,
  },
}

export const bootstrap: WorkbenchBootstrapResponse = {
  protocolVersion: '1', workspaces: [workspace], groups: [group], seats: [seat, otherSeat], targets: [target],
  preferences: { ...defaultPreferences, shortcuts: { ...defaultPreferences.shortcuts } },
}

export function event(seq: number, eventType: WorkbenchEventType, payload: Record<string, unknown>, itemId = 'answer', seatId = seat.id): WorkbenchEventEnvelope {
  return { version: '1', seatId, seq, eventType, payload, itemId, turnId: 'turn', timestamp }
}

export function item(text: string, override?: Partial<WorkbenchTranscriptItem>): WorkbenchTranscriptItem {
  return { text, itemId: 'answer', seatId: seat.id, turnId: 'turn', kind: 'assistantMessage', status: 'completed', seq: 1,
    updatedAt: timestamp, ...override }
}
