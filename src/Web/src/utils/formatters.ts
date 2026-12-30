import type {
  AgentTaskStatus,
  AuthRequestMetadata,
  RunStatus,
  TaskDetails,
} from '@/types/controlPlane'

export function formatTimeShort(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return iso
  return date.toLocaleTimeString('ru-RU', {
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
  })
}

export function formatDateTimeCompact(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return iso
  return date.toLocaleString('ru-RU', {
    day: '2-digit',
    month: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
  })
}

export function formatTaskStatusLabel(status: AgentTaskStatus): string {
  switch (status) {
    case 'pending':
      return 'в очереди'
    case 'running':
      return 'активна'
    case 'waitingForUser':
      return 'ждёт ответа'
    case 'completed':
      return 'завершена'
    case 'failed':
      return 'ошибка'
    case 'cancelled':
      return 'остановлена'
  }
}

export function formatRunStatusLabel(status: RunStatus): string {
  switch (status) {
    case 'starting':
      return 'запуск пода'
    case 'verifyingProxy':
      return 'проверка прокси'
    case 'preparingWorkspace':
      return 'подготовка репо'
    case 'running':
      return 'выполняется'
    case 'waitingForAuth':
      return 'ждёт авторизации'
    case 'cancelling':
      return 'останавливается'
    case 'completed':
      return 'завершён'
    case 'failed':
      return 'ошибка'
    case 'cancelled':
      return 'остановлен'
    case 'timedOut':
      return 'тайм-аут'
    default:
      return String(status)
  }
}

export function parseMetadataJson<T extends object>(
  metadataJson: string | null,
): T | null {
  if (!metadataJson) return null
  try {
    const parsed: unknown = JSON.parse(metadataJson)
    if (parsed && typeof parsed === 'object') {
      return parsed as T
    }
    return null
  } catch {
    return null
  }
}

export function parseAuthRequestMetadata(
  metadataJson: string | null,
): AuthRequestMetadata | null {
  const parsed = parseMetadataJson<Partial<AuthRequestMetadata>>(metadataJson)
  if (!parsed || typeof parsed.requestId !== 'string' || !parsed.requestId) {
    return null
  }
  return {
    requestId: parsed.requestId,
    instructions: typeof parsed.instructions === 'string' ? parsed.instructions : null,
    expiresAt: typeof parsed.expiresAt === 'string' ? parsed.expiresAt : null,
  }
}

export function formatTaskJsonSnapshot(details: TaskDetails): string {
  return JSON.stringify(details, null, 2)
}

export function shortId(id: string): string {
  return id.slice(0, 8)
}
