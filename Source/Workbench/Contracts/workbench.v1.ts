export const WORKBENCH_PROTOCOL_VERSION = "1" as const;
export const WORKBENCH_TOKEN_HEADER = "X-Workbench-Token" as const;

export type WorkbenchUpdateRequest = { type: "appUpdate"; action: "check" | "apply" };
export type WorkbenchUpdateState = { type: "appUpdate" } & (
  | { phase: "unavailable" }
  | { phase: "available"; version: string; error?: string }
  | { phase: "downloading"; version: string; progress: number }
  | { phase: "restarting"; version: string }
);

export type WorkbenchProviderKind =
  | "codex"
  | "antigravity"
  | "dsh"
  | "claude"
  | "cursor";

export type WorkbenchStreamMode = "delta" | "snapshot" | "final";

export type WorkbenchGroupKind = "single" | "formation";

export type WorkbenchSeatOwner = "workbench" | "external" | "relay" | "formation";

export type WorkbenchAvailability = "ready" | "offline" | "needsLogin" | "unavailable";

export type WorkbenchCommandState =
  | "queued"
  | "accepted"
  | "active"
  | "completed"
  | "failed"
  | "cancelled"
  | "deliveryUnknown";

export type WorkbenchItemKind =
  | "userMessage"
  | "assistantMessage"
  | "reasoning"
  | "toolCall"
  | "approval"
  | "userInput"
  | "systemNotice";

export type WorkbenchItemStatus =
  | "streaming"
  | "running"
  | "pending"
  | "completed"
  | "failed"
  | "cancelled";

export type WorkbenchApprovalDecision = "approve" | "reject";

export type WorkbenchActivitySource = "workbench" | "relay" | "formation";

export type WorkbenchActivityState = "running" | "attention" | "queued";

export type WorkbenchSubagentSource = "native" | "relay" | "formation";
export type WorkbenchSubagentCardState = "running" | "completed" | "failed" | "attention" | "idle";

export type WorkbenchEventType =
  | "snapshot"
  | "text.delta"
  | "reasoning.delta"
  | "item.upsert"
  | "tool.update"
  | "plan.updated"
  | "context.updated"
  | "approval.requested"
  | "approval.resolved"
  | "turn.started"
  | "turn.completed"
  | "turn.failed"
  | "turn.cancelled"
  | "seat.updated"
  | "receipt.updated"
  | "error";

export interface WorkbenchWorkspace {
  id: string;
  name: string;
  rootPath: string;
  rootPaths?: string[] | null;
  pinned?: boolean;
  importedPathsOnly?: boolean;
  sourceInstanceId?: string | null;
  sourceProjectId?: string | null;
  isGitRepository: boolean;
  defaultBranch?: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface WorkbenchWorkspaceUpdate {
  name?: string;
  rootPaths?: string[];
  pinned?: boolean;
}

export interface WorkbenchWorkspaceImportResult {
  workspaces: WorkbenchWorkspace[];
  skipped: number;
}

export interface WorkbenchThreadGroup {
  id: string;
  workspaceId: string;
  kind: WorkbenchGroupKind;
  title: string;
  formationRunId?: string | null;
  archived: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface WorkbenchSeatSession {
  id: string;
  groupId: string;
  workspaceId: string;
  provider: WorkbenchProviderKind;
  instanceId: string;
  externalSessionId?: string | null;
  title: string;
  model: string;
  thinking: string;
  owner: WorkbenchSeatOwner;
  formationMemberId?: string | null;
  permissionMode?: WorkbenchPermissionMode;
  running: boolean;
  activeTurnId?: string | null;
  workingDirectory?: string | null;
  archived?: boolean;
  nativeFormationSeat?: boolean;
  lastSeq: number;
  createdAt: string;
  updatedAt: string;
}

export type * from "./workbench.ecosystem";

export type WorkbenchPermissionMode = "ask" | "auto" | "full";

export type WorkbenchFollowUpMode = "steer" | "queue";

export interface WorkbenchProviderCapabilities {
  streamMode: WorkbenchStreamMode;
  supportsTools: boolean;
  supportsApprovals: boolean;
  supportsCancel: boolean;
  supportsModelSelection: boolean;
  supportsThinking: boolean;
  supportsExternalHistory: boolean;
  historyScope: string;
  supportsLaunchDesktop: boolean;
  supportsImages: boolean;
  supportsPermissionMode: boolean;
  supportsSteer: boolean;
  permissionModeDescriptions?: Partial<Record<WorkbenchPermissionMode, string>>;
}

export interface WorkbenchQuotaWindow {
  label: string;
  group?: string;
  remainingPercent: number;
  resetAt?: string;
  resetText?: string;
}

export interface WorkbenchTargetQuota {
  planName: string;
  primaryPercent?: number;
  windows: WorkbenchQuotaWindow[];
  detail?: string;
  updatedAt?: string;
}

export interface WorkbenchAgentTarget {
  key: string;
  quota?: WorkbenchTargetQuota;
  provider: WorkbenchProviderKind;
  instanceId: string;
  displayName: string;
  badge: string;
  colorHex: string;
  availability: WorkbenchAvailability;
  statusDetail: string;
  defaultModel: string;
  modelList: string[];
  thinkingList: string[];
  capabilities: WorkbenchProviderCapabilities;
  avatarUrl?: string;
  defaultThinking?: string;
  modelThinkingDict?: Record<string, string[]>;
}

export interface WorkbenchExternalSession {
  externalSessionId: string;
  title: string;
  cwd: string;
  running: boolean;
  updatedAt: string;
}

export interface WorkbenchToolDetail {
  callId: string;
  name: string;
  inputJson: string;
  outputText: string;
  isError: boolean;
}

export interface WorkbenchApprovalDetail {
  approvalId: string;
  kind: string;
  title: string;
  description: string;
  commandText: string;
  pathText: string;
  resolved: boolean;
  decision?: WorkbenchApprovalDecision | null;
}

export interface WorkbenchImageAttachment {
  attachmentId: string;
  fileName: string;
  mimeType: string;
  sizeBytes: number;
  url: string;
}

export interface WorkbenchUploadAttachmentRequest {
  fileName: string;
  mimeType: string;
  dataBase64: string;
}

export interface WorkbenchTranscriptItem {
  itemId: string;
  seatId: string;
  turnId: string;
  kind: WorkbenchItemKind;
  status: WorkbenchItemStatus;
  text: string;
  tool?: WorkbenchToolDetail | null;
  approval?: WorkbenchApprovalDetail | null;
  seq: number;
  updatedAt: string;
  attachments?: WorkbenchImageAttachment[];
  phase?: "commentary" | "final";
  userInput?: WorkbenchUserInput;
}

export type WorkbenchOutputReference = { path: string } | { itemId: string };

export interface WorkbenchOutputPreview {
  path: string;
  url: string;
}

export interface WorkbenchUserInputQuestion {
  id: string;
  header: string;
  question: string;
  options: { label: string; description: string }[];
  isOther: boolean;
  isSecret: boolean;
}

export interface WorkbenchUserInput {
  questions: WorkbenchUserInputQuestion[];
  /** A non-native question whose answer starts the next turn in this seat. */
  followUp: boolean;
}

/** POST /api/v1/seats/{seatId}/user-inputs/{itemId} answers a pending card or dismisses a follow-up card. */
export type WorkbenchAnswerUserInputRequest = { answers: Record<string, string> } | { dismiss: true };

export interface WorkbenchCommandReceipt {
  clientRequestId: string;
  seatId: string;
  turnId?: string | null;
  state: WorkbenchCommandState;
  errorMessage: string;
  seq: number;
  updatedAt: string;
}

export interface WorkbenchEventEnvelope {
  version: string;
  seatId: string;
  seq: number;
  turnId: string;
  itemId: string;
  eventType: WorkbenchEventType;
  payload: Record<string, unknown>;
  timestamp: string;
}

export interface WorkbenchGitFileStatus {
  path: string;
  indexStatus: string;
  worktreeStatus: string;
  isUntracked: boolean;
  isBinary: boolean;
  additions: number;
  deletions: number;
}

export interface WorkbenchGitSnapshot {
  workspaceId: string;
  rootPath: string;
  isGitRepository: boolean;
  branch: string;
  headSha: string;
  isEmptyRepo: boolean;
  fileList: WorkbenchGitFileStatus[];
}

export interface WorkbenchGitDiffResult {
  path: string;
  staged: boolean;
  isBinary: boolean;
  isUntracked: boolean;
  diffText: string;
}

export interface WorkbenchTerminalInfo {
  terminalId: string;
  workspaceId: string;
  cwd: string;
  columns: number;
  rows: number;
  running: boolean;
  exitCode?: number | null;
}

export interface WorkbenchFolderPickResult {
  supported: boolean;
  cancelled: boolean;
  path?: string | null;
}

export interface WorkbenchSubagentActivityItem {
  id: string;
  source: WorkbenchActivitySource;
  state: WorkbenchActivityState;
  title: string;
  agentName: string;
  provider?: WorkbenchProviderKind | null;
  instanceId: string;
  seatId?: string | null;
  workspaceId?: string | null;
  stage: string;
  detail: string;
  startedAt: string;
  updatedAt: string;
}

export interface WorkbenchSeatSubagentCard {
  id: string;
  source: WorkbenchSubagentSource;
  state: WorkbenchSubagentCardState;
  title: string;
  agentName: string;
  provider?: WorkbenchProviderKind;
  avatarUrl?: string;
  stage: string;
  detail: string;
  outputPreview?: string;
  childSessionId?: string;
  progressNow?: string;
  seatId?: string;
  startedAt: string;
  updatedAt: string;
}

export interface WorkbenchSeatSubagentsResponse {
  seatId: string;
  runningCount: number;
  totalCount: number;
  cards: WorkbenchSeatSubagentCard[];
  updatedAt: string;
}

export interface WorkbenchSubagentContextResponse {
  card: WorkbenchSeatSubagentCard;
  items: WorkbenchTranscriptItem[];
  summary?: string;
  sourceLabel: string;
  updatedAt: string;
}

export interface WorkbenchActivitySnapshot {
  runningSeatCount: number;
  runningSubagentCount: number;
  attentionCount: number;
  activeFormationCount: number;
  items: WorkbenchSubagentActivityItem[];
  updatedAt: string;
}

export type WorkbenchFormationRole = "coordinator" | "executor" | "reviewer" | "outsider" | "learner";
export type WorkbenchFormationDispatchMode = "session" | "native" | "coordinator";

export interface WorkbenchFormationMemberSummary {
  id: string;
  role: WorkbenchFormationRole;
  displayName: string;
  instanceId: string;
  provider?: WorkbenchProviderKind;
  model: string;
  effort: string;
  sessionId?: string;
  dispatchMode: WorkbenchFormationDispatchMode;
  running?: boolean;
  lastAttemptId?: string | null;
}

export interface WorkbenchFormationSummary {
  runId: string;
  theme: string;
  state: "active" | "paused" | "completed";
  status: "inProgress" | "blocked" | "archived";
  setupOnly: boolean;
  archived: boolean;
  maxParallel: number;
  memberCount: number;
  runningCount: number;
  groupId?: string;
  createdAt: string;
  members: WorkbenchFormationMemberSummary[];
  requirement?: string;
}

export interface WorkbenchFormationTemplateSummary {
  id: string;
  name: string;
  version: number;
  maxParallel: number;
  memberCount: number;
}

export interface WorkbenchFormationPresetSummary {
  id: string;
  name: string;
  description: string;
  roles: WorkbenchFormationRole[];
}

export interface WorkbenchFormationsResponse {
  runs: WorkbenchFormationSummary[];
  templates: WorkbenchFormationTemplateSummary[];
  presets: WorkbenchFormationPresetSummary[];
}

export interface WorkbenchFormationMemberRequest {
  role: WorkbenchFormationRole;
  displayName?: string;
  instanceId?: string;
  model?: string;
  effort?: string;
  sessionId?: string;
  dispatchMode?: WorkbenchFormationDispatchMode;
  followCoordinator?: boolean;
  subagentMax?: number;
}

export interface WorkbenchCreateFormationRequest {
  workspaceId: string;
  theme?: string;
  requirement?: string;
  context?: string;
  preset?: string;
  templateId?: string;
  coordinatorInstanceId?: string;
  model?: string;
  effort?: string;
  maxParallel?: number;
  members?: WorkbenchFormationMemberRequest[];
}

export interface WorkbenchCreateFormationResponse {
  formation: WorkbenchFormationSummary;
  group: WorkbenchThreadGroup;
  seats: WorkbenchSeatSession[];
  startupError?: string | null;
}

export interface WorkbenchAttachFormationRequest {
  workspaceId: string;
}

export interface WorkbenchFormationActionRequest {
  action: "pause" | "resume" | "archive" | "unarchive";
}

export interface WorkbenchPreferences {
  theme: "dark" | "light";
  defaultPermissionMode: WorkbenchPermissionMode;
  collapseStepsByDefault: boolean;
  typewriterStreaming: boolean;
  sidebarWidth: number;
  inspectorWidth: number;
  followUpMode: WorkbenchFollowUpMode;
  fontFamily: string;
  monoFontFamily: string;
  fontSize: number;
  shortcuts: Record<string, string>;
}

export type WorkbenchUpdatePreferencesRequest = Partial<WorkbenchPreferences>;

export interface WorkbenchSystemFontsResponse {
  fonts: string[];
}

export interface WorkbenchBootstrapResponse {
  theme?: "dark" | "light";
  protocolVersion: string;
  workspaces: WorkbenchWorkspace[];
  groups: WorkbenchThreadGroup[];
  seats: WorkbenchSeatSession[];
  targets: WorkbenchAgentTarget[];
  preferences: WorkbenchPreferences;
}

export interface WorkbenchCreateGroupRequest {
  workspaceId: string;
  rootPath?: string;
  kind?: WorkbenchGroupKind;
  title?: string;
  provider: WorkbenchProviderKind;
  instanceId: string;
  externalSessionId?: string | null;
  model?: string;
  thinking?: string;
  /** Creates the Workbench seat immediately and opens the native session on its first send. Applies to new sessions. */
  deferNativeSession?: boolean;
}

export interface WorkbenchCreateGroupResponse {
  group: WorkbenchThreadGroup;
  seat: WorkbenchSeatSession;
}

export interface WorkbenchHistoryResponse {
  seat: WorkbenchSeatSession;
  items: WorkbenchTranscriptItem[];
  receipts: WorkbenchCommandReceipt[];
  watermarkSeq: number;
  deliveryUnknownPending: boolean;
  plan?: WorkbenchPlan;
  contextUsage?: WorkbenchContextUsage | null;
}

export interface WorkbenchContextUsage {
  details?: { group: string; name: string; tokens: number }[] | null;
  usedTokens?: number | null;
  windowTokens?: number | null;
  usedPercentage?: number | null;
}

export type WorkbenchPlanStepStatus = "pending" | "in_progress" | "completed";

export interface WorkbenchPlanStep {
  id: string;
  text: string;
  status: WorkbenchPlanStepStatus;
}

/** Full replacement payload for plan.updated. Empty steps clear the latest plan for the seat. */
export interface WorkbenchPlan {
  turnId: string;
  steps: WorkbenchPlanStep[];
}

export interface WorkbenchSendMessageRequest {
  clientRequestId: string;
  prompt?: string;
  model?: string;
  thinking?: string;
  attachmentIds?: string[];
  permissionMode?: WorkbenchPermissionMode;
}

export interface WorkbenchSendMessageResponse {
  receipt: WorkbenchCommandReceipt;
  seat: WorkbenchSeatSession;
}

export interface WorkbenchSteerRequest {
  clientRequestId: string;
  expectedTurnId?: string;
  prompt?: string;
  attachmentIds?: string[];
}

export type WorkbenchSteerResponse = WorkbenchSendMessageResponse;

export type WorkbenchClientWsMessage =
  | { type: "subscribe"; seatId: string; afterSeq: number }
  | { type: "unsubscribe"; seatId: string }
  | { type: "terminal.attach"; terminalId: string }
  | { type: "terminal.input"; terminalId: string; data: string }
  | { type: "terminal.resize"; terminalId: string; columns: number; rows: number }
  | { type: "terminal.detach"; terminalId: string }
  | { type: "ping"; ts: number };

export type WorkbenchServerWsMessage =
  | { type: "seat.event"; event: WorkbenchEventEnvelope }
  | ({ type: "seat.snapshot" } & WorkbenchHistoryResponse)
  | { type: "terminal.output"; terminalId: string; data: string }
  | { type: "terminal.exit"; terminalId: string; exitCode: number }
  | { type: "targets.updated"; targets: WorkbenchAgentTarget[] }
  | { type: "pong"; ts: number }
  | { type: "error"; code: string; message: string };
