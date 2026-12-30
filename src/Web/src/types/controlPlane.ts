export type AgentTaskStatus =
  | 'pending'
  | 'running'
  | 'waitingForUser'
  | 'completed'
  | 'failed'
  | 'cancelled'

export type RunStatus =
  | 'starting'
  | 'verifyingProxy'
  | 'preparingWorkspace'
  | 'running'
  | 'waitingForAuth'
  | 'waitingForInput'
  | 'cancelling'
  | 'completed'
  | 'failed'
  | 'cancelled'
  | 'timedOut'

export type RunOutcome =
  | 'completed'
  | 'failed'
  | 'cancelled'
  | 'timedOut'
  | 'proxyCheckFailed'

export type HarnessType = 'mock' | 'agy'

export type TaskMessageKind =
  | 'userMessage'
  | 'agentMessage'
  | 'log'
  | 'statusChange'
  | 'authRequest'
  | 'userInputRequest'
  | 'systemEvent'

export interface TaskListItem {
  id: string
  title: string
  status: AgentTaskStatus
  repositoryUrl: string
  branchName: string
  proxyProfile: string
  harnessType: HarnessType
  pvcName: string | null
  createdAt: string
  updatedAt: string
}

export interface TaskRunItem {
  id: string
  podName: string | null
  pvcName: string | null
  proxyProfile: string
  harnessType: HarnessType
  status: RunStatus
  outcome: RunOutcome | null
  lastSequence: number
  summary: string | null
  errorCode: string | null
  errorMessage: string | null
  startedAt: string
  completedAt: string | null
  lastHeartbeatAt: string | null
}

export interface TaskMessageItem {
  id: string
  runId: string | null
  kind: TaskMessageKind
  sequence: number | null
  content: string
  metadataJson: string | null
  createdAt: string
}

export interface TaskDetails {
  id: string
  title: string
  prompt: string
  status: AgentTaskStatus
  repositoryUrl: string
  branchName: string
  proxyProfile: string
  harnessType: HarnessType
  pvcName: string | null
  createdAt: string
  updatedAt: string
  runs: readonly TaskRunItem[]
  messages: readonly TaskMessageItem[]
}

export interface CreateTaskPayload {
  title: string
  prompt: string
  repositoryUrl: string
  branchName: string
  proxyProfile?: string
  harnessType: HarnessType
  options?: Record<string, string>
}

export interface CreateTaskResponse {
  id: string
  title: string
  status: AgentTaskStatus
  repositoryUrl: string
  branchName: string
  proxyProfile: string
  harnessType: HarnessType
  pvcName: string | null
  createdAt: string
}

export interface SendUserMessageResult {
  messageId: string
  deliveredLive: boolean
  requeuedForNewPod: boolean
  activeRunId: string | null
}

export interface ProxyProfileItem {
  name: string
  proxyPort: number
  expectedExitIp: string | null
  expectedExitCidr: string | null
  isEnabled: boolean
  description: string | null
  createdAt: string
  updatedAt: string
}

export interface AuthRequestMetadata {
  requestId: string
  instructions?: string | null
  expiresAt?: string | null
}

export interface UserInputRequestMetadata {
  requestId: string
  options?: string[] | null
}

export interface LogMetadata {
  level?: string
  source?: string
}

const TERMINAL_RUN_STATUSES = new Set<RunStatus>([
  'completed',
  'failed',
  'cancelled',
  'timedOut',
])

const TERMINAL_TASK_STATUSES = new Set<AgentTaskStatus>([
  'completed',
  'failed',
  'cancelled',
])

export function isTerminalRunStatus(status: RunStatus): boolean {
  return TERMINAL_RUN_STATUSES.has(status)
}

export function isTerminalTaskStatus(status: AgentTaskStatus): boolean {
  return TERMINAL_TASK_STATUSES.has(status)
}

export function getActiveRun(runs: readonly TaskRunItem[]): TaskRunItem | null {
  for (let i = runs.length - 1; i >= 0; i--) {
    const run = runs[i]
    if (run && !isTerminalRunStatus(run.status)) {
      return run
    }
  }
  return null
}

export function getLatestRun(runs: readonly TaskRunItem[]): TaskRunItem | null {
  return runs.length > 0 ? (runs[runs.length - 1] ?? null) : null
}
