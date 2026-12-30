import type {
  CreateTaskPayload,
  CreateTaskResponse,
  ProxyProfileItem,
  SendUserMessageResult,
  TaskDetails,
  TaskListItem,
} from '@/types/controlPlane'

export class ApiError extends Error {
  readonly status: number

  constructor(status: number, message: string) {
    super(message)
    this.name = 'ApiError'
    this.status = status
  }
}

async function parseErrorMessage(response: Response): Promise<string> {
  const fallback = `HTTP ${response.status} ${response.statusText}`.trim()
  try {
    const body = (await response.json()) as { error?: unknown; title?: unknown }
    if (typeof body.error === 'string' && body.error.trim().length > 0) {
      return body.error
    }
    if (typeof body.title === 'string' && body.title.trim().length > 0) {
      return body.title
    }
    return fallback
  } catch {
    return fallback
  }
}

async function requestJson<T>(
  path: string,
  init?: RequestInit,
): Promise<T> {
  const response = await fetch(path, {
    ...init,
    headers: {
      Accept: 'application/json',
      ...(init?.body ? { 'Content-Type': 'application/json' } : {}),
      ...init?.headers,
    },
  })

  if (!response.ok) {
    throw new ApiError(response.status, await parseErrorMessage(response))
  }

  return (await response.json()) as T
}

async function requestNoContent(
  path: string,
  init?: RequestInit,
): Promise<void> {
  const response = await fetch(path, {
    ...init,
    headers: {
      Accept: 'application/json',
      ...(init?.body ? { 'Content-Type': 'application/json' } : {}),
      ...init?.headers,
    },
  })

  if (!response.ok) {
    throw new ApiError(response.status, await parseErrorMessage(response))
  }
}

export function listTasks(
  signal?: AbortSignal,
  take = 50,
): Promise<TaskListItem[]> {
  return requestJson<TaskListItem[]>(`/api/tasks?take=${take}`, { signal })
}

export function getTaskDetails(
  taskId: string,
  options: {
    includeLogs: boolean
    messageLimit: number
    runLimit?: number
    signal?: AbortSignal
  },
): Promise<TaskDetails> {
  const params = new URLSearchParams({
    includeLogs: String(options.includeLogs),
    messageLimit: String(options.messageLimit),
    runLimit: String(options.runLimit ?? 50),
  })
  return requestJson<TaskDetails>(`/api/tasks/${taskId}?${params.toString()}`, {
    signal: options.signal,
  })
}

export function createTask(
  payload: CreateTaskPayload,
): Promise<CreateTaskResponse> {
  return requestJson<CreateTaskResponse>('/api/tasks', {
    method: 'POST',
    body: JSON.stringify(payload),
  })
}

export function sendTaskMessage(
  taskId: string,
  content: string,
): Promise<SendUserMessageResult> {
  return requestJson<SendUserMessageResult>(`/api/tasks/${taskId}/messages`, {
    method: 'POST',
    body: JSON.stringify({ content }),
  })
}

export function submitAuthCode(
  taskId: string,
  requestId: string,
  code: string,
): Promise<void> {
  return requestNoContent(`/api/tasks/${taskId}/auth-code`, {
    method: 'POST',
    body: JSON.stringify({ requestId, code }),
  })
}

export function submitUserInput(
  taskId: string,
  requestId: string,
  answer: string,
): Promise<void> {
  return requestNoContent(`/api/tasks/${taskId}/user-input`, {
    method: 'POST',
    body: JSON.stringify({ requestId, answer }),
  })
}

export function stopTaskPod(taskId: string): Promise<void> {
  return requestNoContent(`/api/tasks/${taskId}/pod`, {
    method: 'DELETE',
  })
}

export function listProxyProfiles(
  signal?: AbortSignal,
): Promise<ProxyProfileItem[]> {
  return requestJson<ProxyProfileItem[]>('/api/proxy-profiles', { signal })
}
