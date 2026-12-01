import type { WorkbenchAvailability, WorkbenchProviderKind, WorkbenchTargetQuota } from "./workbench.v1";

export interface WorkbenchEcosystemResponse {
  agents: WorkbenchEcosystemAgent[];
  skills: WorkbenchEcosystemSkills;
  mcp: WorkbenchEcosystemMcpServer[];
  rules: WorkbenchEcosystemRules;
}

/** GET /api/v1/settings/ecosystem/{section} returns just the selected section. */
export type WorkbenchEcosystemSection = keyof WorkbenchEcosystemResponse;

export interface WorkbenchEcosystemAgent {
  id: string;
  name: string;
  provider: WorkbenchProviderKind;
  avatarUrl?: string;
  availability: WorkbenchAvailability;
  homePath?: string;
  defaultModel: string;
  quota?: WorkbenchTargetQuota;
  statusDetail: string;
  canOpenDataDirectory: boolean;
  configStatus: WorkbenchConfigStatus;
  configFiles: WorkbenchEcosystemConfigFile[];
}

export type WorkbenchOpenCodeState = "ready" | "notPaired" | "expired" | "offline" | "incompatible" | "unknown";

export interface WorkbenchOpenCodeConnectionStatus {
  server: string;
  serverSource: "env" | "saved" | "cli" | "default" | "manual" | "invalid" | string;
  state: WorkbenchOpenCodeState;
  availability: WorkbenchAvailability;
  statusDetail: string;
  version: string;
  hasCredential: boolean;
  credentialSource: "environment" | "saved" | "none" | "pairing" | string;
  canAutoPair: boolean;
  autoPairDetail: string;
  pairingInProgress: boolean;
  cliPath?: string;
  cliManagesServer: boolean;
  pairedAt?: string;
}

export interface WorkbenchOpenCodeConnectRequest {
  server?: string;
  pairingLink?: string;
}

export type WorkbenchDevinState = "ready" | "envCredential" | "needsLogin" | "loginPending" | "incompatible" | "offline" | "cliMissing";

export interface WorkbenchDevinConnectionStatus {
  cliPath?: string;
  cliSource: "env" | "path" | "desktop" | "uninstall" | "apppath" | "process" | "none" | string;
  desktopPath?: string;
  state: WorkbenchDevinState;
  availability: WorkbenchAvailability;
  statusDetail: string;
  version: string;
  loggedIn: boolean;
  credentialSource: "cli" | "environment" | "none" | string;
  cliDetail: string;
  canLogin: boolean;
  loginInProgress: boolean;
  loginUrl?: string;
  loginCommand: string;
  manualTokenSupported: boolean;
}

export type WorkbenchConfigStatus = "available" | "missing" | "invalid";

export interface WorkbenchEcosystemConfigFile {
  path: string;
  status: WorkbenchConfigStatus;
}

export interface WorkbenchEcosystemSkills {
  skillSource: string;
  ruleSource: string;
  primarySkillSource?: string;
  items: WorkbenchEcosystemSkill[];
  primaryItems: WorkbenchEcosystemSkill[];
  targets: WorkbenchEcosystemSyncTarget[];
  issues: string[];
}

export interface WorkbenchEcosystemSkill {
  name: string;
  description: string;
  path: string;
  excluded: boolean;
}

export interface WorkbenchEcosystemSyncTarget {
  target: string;
  kind: "skill" | "rule";
  path: string;
  available: boolean;
}

export interface WorkbenchEcosystemMcpServer {
  agent: string;
  name: string;
  command?: string;
  url?: string;
  enabled: boolean;
  argsSummary: string;
  env?: Record<string, string>;
}

export interface WorkbenchSkillSyncRequest {
  source?: "primary" | "library";
  scope?: "codex" | "all";
  includeRules?: boolean;
}

export interface WorkbenchSkillSyncResult {
  skillSource: string;
  ruleSource: string;
  scope: "codex" | "all";
  succeeded: boolean;
  includedRules: boolean;
  targets: WorkbenchSkillSyncTargetResult[];
}

export interface WorkbenchSkillSyncTargetResult {
  target: string;
  kind: "skill" | "rule";
  path: string;
  status: "unavailable" | "source" | "duplicate" | "unchanged" | "failed" | "blocked" | "applied";
  backupPath?: string;
  detail?: string;
}

export interface WorkbenchEcosystemOpenDataResult {
  id: string;
  path: string;
}

export interface WorkbenchEcosystemRules {
  ruleSource: string;
  exists: boolean;
  updatedAt?: string;
  sizeBytes: number;
  content: string;
  targets: WorkbenchEcosystemRuleTarget[];
  issues: string[];
}

export interface WorkbenchEcosystemRuleTarget {
  agent: string;
  path: string;
  available: boolean;
  format: "md" | "mdc" | "manual";
  note: string;
  exists: boolean;
  inSync: boolean;
  isSource: boolean;
}

export interface WorkbenchRuleSourceUpdateRequest {
  content: string;
}

export interface WorkbenchRuleSyncRequest {
  agents?: string[];
  dryRun?: boolean;
}

export interface WorkbenchRuleSyncTargetResult {
  agent: string;
  path: string;
  status: "created" | "updated" | "unchanged" | "skipped" | "source";
  detail?: string;
}

export interface WorkbenchRuleSyncResult {
  sourcePath: string;
  dryRun: boolean;
  succeeded: boolean;
  backupPath?: string;
  targets: WorkbenchRuleSyncTargetResult[];
}

export interface WorkbenchRuleOpenRequest {
  kind: "file" | "folder";
}

export interface WorkbenchRuleOpenResult {
  kind: "file" | "folder";
  path: string;
}
