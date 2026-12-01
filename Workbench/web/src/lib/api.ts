import { WORKBENCH_TOKEN_HEADER } from '../types/workbench'
import type {
  WorkbenchAgentTarget, WorkbenchAnswerUserInputRequest, WorkbenchApprovalDecision, WorkbenchBootstrapResponse, WorkbenchCommandReceipt,
  WorkbenchCreateGroupRequest, WorkbenchCreateGroupResponse, WorkbenchExternalSession,
  WorkbenchGitDiffResult, WorkbenchGitSnapshot, WorkbenchHistoryResponse, WorkbenchSeatSession,
  WorkbenchContextUsage,
  WorkbenchSendMessageRequest, WorkbenchSendMessageResponse, WorkbenchTerminalInfo,
  WorkbenchThreadGroup, WorkbenchWorkspace, WorkbenchFolderPickResult, WorkbenchWorkspaceUpdate, WorkbenchWorkspaceImportResult,
  WorkbenchCreateFormationRequest, WorkbenchCreateFormationResponse, WorkbenchFormationActionRequest,
  WorkbenchFormationSummary, WorkbenchFormationsResponse,
  WorkbenchImageAttachment, WorkbenchUploadAttachmentRequest, WorkbenchSeatSubagentsResponse, WorkbenchPreferences,
  WorkbenchEcosystemResponse, WorkbenchEcosystemSection, WorkbenchEcosystemOpenDataResult, WorkbenchSkillSyncRequest, WorkbenchSkillSyncResult,
  WorkbenchOpenCodeConnectionStatus, WorkbenchOpenCodeConnectRequest, WorkbenchDevinConnectionStatus,
  WorkbenchEcosystemRules, WorkbenchRuleOpenRequest, WorkbenchRuleOpenResult, WorkbenchRuleSyncRequest, WorkbenchRuleSyncResult,
  WorkbenchSubagentContextResponse, WorkbenchSteerRequest, WorkbenchSteerResponse, WorkbenchSystemFontsResponse,
  WorkbenchOutputReference, WorkbenchOutputPreview,
} from '../types/workbench'

declare global {
  interface Window {
    __WORKBENCH_CONFIG__?: { token?: string; theme?: WorkbenchBootstrapResponse['theme']; titleBar?: 'custom'; appAvatarUrl?: string }
  }
}

const tokenKey = 'workbench.token'

export function readToken() {
  const url = new URL(window.location.href)
  const queryToken = url.searchParams.get('token')
  const injectedToken = window.__WORKBENCH_CONFIG__?.token
  const cachedToken = window.sessionStorage.getItem(tokenKey)
  const token = injectedToken || queryToken || cachedToken || ''
  if ((!injectedToken && queryToken) || (injectedToken && !cachedToken)) window.sessionStorage.setItem(tokenKey, token)
  if (url.searchParams.has('token')) {
    url.searchParams.delete('token')
    window.history.replaceState(window.history.state, '', url)
  }
  return token
}

export function createAuthenticationBootstrap(exchangeCode: WorkbenchApi['exchangeCode']) {
  let code: string | null | undefined
  let exchange: Promise<void> | undefined

  return function prepare() {
    if (code === undefined) {
      const url = new URL(window.location.href)
      code = url.searchParams.get('code')
      if (code !== null) {
        url.searchParams.delete('code')
        url.searchParams.delete('token')
        window.history.replaceState(window.history.state, '', url)
      }
    }
    if (code === null) return
    exchange ??= exchangeCode(code).then((result) => {
      if (typeof result?.token !== 'string' || !result.token.trim()) throw new Error('网关未返回工作台令牌')
      window.sessionStorage.setItem(tokenKey, result.token)
      code = null
    }).finally(() => { exchange = undefined })
    return exchange
  }
}

export class ApiError extends Error {
  constructor(public readonly status: number, message: string, public readonly code?: string) {
    super(message)
  }
}

export function errorText(error: unknown) {
  return error instanceof Error ? error.message : String(error)
}

export function webSocketUrl(token: string) {
  const url = new URL('/ws/v1', window.location.href)
  url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:'
  if (token) url.searchParams.set('token', token)
  return url.toString()
}

export function createApi(token: string | (() => string)) {
  async function request<T>(path: string, method = 'GET', body?: object, authenticated = true): Promise<T> {
    const headers = new Headers({ Accept: 'application/json' })
    if (authenticated) {
      const sessionToken = typeof token === 'function' ? token() : token
      if (sessionToken) headers.set(WORKBENCH_TOKEN_HEADER, sessionToken)
    }
    if (body) headers.set('Content-Type', 'application/json')
    const response = await fetch(`/api/v1${path}`, {
      method, headers, body: body ? JSON.stringify(body) : undefined, cache: 'no-store',
    })
    if (!response.ok) {
      const detail = response.headers.get('content-type')?.includes('json')
        ? await response.json().catch(() => undefined) as { message?: string; error?: string; code?: string } | undefined
        : undefined
      throw new ApiError(response.status, detail?.message || detail?.error || `HTTP ${response.status} · ${path.split('?')[0]}`, detail?.code)
    }
    if (response.status === 204) return undefined as T
    if (!response.headers.get('content-type')?.includes('json')) {
      throw new ApiError(response.status, '网关未返回 JSON，请检查回环服务或开发代理地址')
    }
    return response.json() as Promise<T>
  }

  const id = encodeURIComponent
  const workspace = (value: string) => `/workspaces/${id(value)}`
  const group = (value: string) => `/groups/${id(value)}`
  const seat = (value: string) => `/seats/${id(value)}`
  const query = (data: Record<string, string>) => new URLSearchParams(data).toString()

  return {
    exchangeCode: (code: string) => request<{ token: string }>('/auth/exchange', 'POST', { code }, false),
    bootstrap: () => request<WorkbenchBootstrapResponse>('/bootstrap'),
    saveTheme: (theme: NonNullable<WorkbenchBootstrapResponse['theme']>) =>
      request<{ theme: typeof theme }>('/preferences/theme', 'PUT', { theme }),
    preferences: () => request<WorkbenchPreferences>('/preferences'),
    savePreferences: (preferences: Partial<WorkbenchPreferences>) => request<WorkbenchPreferences>('/preferences', 'PUT', preferences),
    ecosystem: () => request<WorkbenchEcosystemResponse>('/settings/ecosystem'),
    openCodeConnection: () => request<WorkbenchOpenCodeConnectionStatus>('/settings/opencode'),
    connectOpenCode: (body: WorkbenchOpenCodeConnectRequest = {}) =>
      request<WorkbenchOpenCodeConnectionStatus>('/settings/opencode/connect', 'POST', body),
    devinConnection: () => request<WorkbenchDevinConnectionStatus>('/settings/devin'),
    loginDevin: () => request<WorkbenchDevinConnectionStatus>('/settings/devin/login', 'POST', {}),
    cancelDevinLogin: () => request<WorkbenchDevinConnectionStatus>('/settings/devin/login/cancel', 'POST', {}),
    refreshDevinConnection: () => request<WorkbenchDevinConnectionStatus>('/settings/devin/refresh', 'POST', {}),
    settingsSection: <K extends WorkbenchEcosystemSection>(section: K) => request<WorkbenchEcosystemResponse[K]>(`/settings/ecosystem/${section}`),
    fonts: () => request<WorkbenchSystemFontsResponse>('/settings/fonts'),
    saveRuleSource: (content: string) => request<WorkbenchEcosystemRules>('/settings/rules/source', 'PUT', { content }),
    syncRules: (body: WorkbenchRuleSyncRequest) => request<WorkbenchRuleSyncResult>('/settings/rules/sync', 'POST', body),
    openRule: (kind: WorkbenchRuleOpenRequest['kind']) => request<WorkbenchRuleOpenResult>('/settings/rules/open', 'POST', { kind }),
    openAgentData: (agentId: string) => request<WorkbenchEcosystemOpenDataResult>(`/settings/agents/${id(agentId)}/open-data`, 'POST'),
    syncSkills: (settings: WorkbenchSkillSyncRequest) => request<WorkbenchSkillSyncResult>('/settings/skills/sync', 'POST', settings),
    formations: () => request<WorkbenchFormationsResponse>('/formations'),
    createFormation: (body: WorkbenchCreateFormationRequest) => request<WorkbenchCreateFormationResponse>('/formations', 'POST', body),
    attachFormation: (runId: string, workspaceId: string) =>
      request<WorkbenchCreateFormationResponse>(`/formations/${id(runId)}/attach`, 'POST', { workspaceId }),
    formationAction: (runId: string, action: WorkbenchFormationActionRequest['action']) =>
      request<WorkbenchFormationSummary>(`/formations/${id(runId)}/action`, 'POST', { action }),
    targets: () => request<WorkbenchAgentTarget[]>('/targets'),
    addWorkspace: (rootPath: string, name?: string) => request<WorkbenchWorkspace>('/workspaces', 'POST', { rootPath, name }),
    importWorkspacePaths: (instanceId: string) => request<WorkbenchWorkspaceImportResult>('/workspaces/import', 'POST', { instanceId }),
    updateWorkspace: (value: string, patch: WorkbenchWorkspaceUpdate) => request<WorkbenchWorkspace>(workspace(value), 'PATCH', patch),
    pickFolder: () => request<WorkbenchFolderPickResult>('/workspaces/pick-folder', 'POST'),
    removeWorkspace: (value: string) => request<void>(workspace(value), 'DELETE'),
    createGroup: (body: WorkbenchCreateGroupRequest) => request<WorkbenchCreateGroupResponse>('/groups', 'POST', body),
    renameGroup: (value: string, title: string) => request<WorkbenchThreadGroup>(group(value), 'PATCH', { title }),
    archiveGroup: (value: string, archived: boolean) => request<WorkbenchThreadGroup>(group(value), 'PATCH', { archived }),
    deleteGroup: (value: string) => request<void>(group(value), 'DELETE'),
    renameSeat: (value: string, title: string) => request<WorkbenchSeatSession>(seat(value), 'PATCH', { title }),
    deleteSeat: (value: string) => request<void>(seat(value), 'DELETE'),
    history: (value: string) => request<WorkbenchHistoryResponse>(`${seat(value)}/history`),
    contextUsage: (value: string) => request<{ usage?: WorkbenchContextUsage | null }>(`${seat(value)}/context-usage`),
    uploadAttachment: (value: string, body: WorkbenchUploadAttachmentRequest) =>
      request<WorkbenchImageAttachment>(`${seat(value)}/attachments`, 'POST', body),
    previewOutput: (value: string, reference: WorkbenchOutputReference) =>
      request<WorkbenchOutputPreview>(`${seat(value)}/outputs/preview`, 'POST', reference),
    revealOutput: (value: string, reference: WorkbenchOutputReference) =>
      request<void>(`${seat(value)}/outputs/reveal`, 'POST', reference),
    subagents: (value: string) => request<WorkbenchSeatSubagentsResponse>(`${seat(value)}/subagents`),
    subagentContext: (value: string, subagentId: string) => request<WorkbenchSubagentContextResponse>(`${seat(value)}/subagents/${id(subagentId)}`),
    send: (value: string, body: WorkbenchSendMessageRequest) => request<WorkbenchSendMessageResponse>(`${seat(value)}/messages`, 'POST', body),
    steer: (value: string, body: WorkbenchSteerRequest & { expectedTurnId: string }) => request<WorkbenchSteerResponse>(`${seat(value)}/steer`, 'POST', body),
    cancel: (value: string, clientRequestId?: string) => request<void>(`${seat(value)}/cancel`, 'POST', { clientRequestId }),
    resolveReceipt: (value: string, clientRequestId: string, state: 'completed' | 'failed' | 'cancelled', originSeatId?: string, errorMessage?: string) =>
      request<WorkbenchCommandReceipt>(`${seat(value)}/receipts/${id(clientRequestId)}/resolve`, 'POST', { state, originSeatId, errorMessage }),
    decide: (value: string, approvalId: string, decision: WorkbenchApprovalDecision) =>
      request<void>(`${seat(value)}/approvals/${id(approvalId)}`, 'POST', { decision }),
    answerUserInput: (value: string, itemId: string, body: WorkbenchAnswerUserInputRequest) =>
      request<void>(`${seat(value)}/user-inputs/${id(itemId)}`, 'POST', body),
    launch: (target: WorkbenchAgentTarget) => request<void>('/targets/launch', 'POST', { provider: target.provider, instanceId: target.instanceId }),
    externalSessions: (target: WorkbenchAgentTarget, cwd: string) =>
      request<WorkbenchExternalSession[]>(`/external-sessions?${query({ provider: target.provider, instanceId: target.instanceId, cwd })}`),
    gitStatus: (value: string) => request<WorkbenchGitSnapshot>(`${workspace(value)}/git/status`),
    gitDiff: (value: string, path: string, staged: boolean) =>
      request<WorkbenchGitDiffResult>(`${workspace(value)}/git/diff?${query({ path, staged: String(staged) })}`),
    terminals: (workspaceId: string) => request<WorkbenchTerminalInfo[]>(`/terminals?${query({ workspaceId })}`),
    createTerminal: (workspaceId: string, columns: number, rows: number) =>
      request<WorkbenchTerminalInfo>('/terminals', 'POST', { workspaceId, columns, rows }),
    closeTerminal: (terminalId: string) => request<void>(`/terminals/${id(terminalId)}`, 'DELETE'),
  }
}

export type WorkbenchApi = ReturnType<typeof createApi>
