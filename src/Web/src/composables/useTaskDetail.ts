import {
  computed,
  onBeforeUnmount,
  readonly,
  shallowRef,
  watch,
  type Ref,
} from 'vue'
import { getTaskDetails } from '@/api/controlPlaneApi'
import {
  getActiveRun,
  getLatestRun,
  isTerminalTaskStatus,
  type TaskDetails,
  type TaskMessageItem,
} from '@/types/controlPlane'
import {
  parseAuthRequestMetadata,
  parseUserInputMetadata,
} from '@/utils/formatters'

export type ActiveViewTab = 'chat' | 'log'

const ACTIVE_POLL_INTERVAL_MS = 2000
const TERMINAL_POLL_INTERVAL_MS = 10000
const CHAT_MESSAGE_LIMIT = 200
const LOG_MESSAGE_LIMIT = 1000

export function useTaskDetail(
  taskId: Readonly<Ref<string | null>>,
  viewTab: Readonly<Ref<ActiveViewTab>>,
) {
  const chatDetails = shallowRef<TaskDetails | null>(null)
  const logDetails = shallowRef<TaskDetails | null>(null)
  const loading = shallowRef(false)
  const loadingLogs = shallowRef(false)
  const error = shallowRef<string | null>(null)
  const logError = shallowRef<string | null>(null)

  let chatAbortController: AbortController | null = null
  let logAbortController: AbortController | null = null
  let pollTimer: ReturnType<typeof setTimeout> | undefined
  let lastLogFingerprint = ''
  let disposed = false

  function computeSnapshotFingerprint(details: TaskDetails): string {
    const lastRun = getLatestRun(details.runs)
    const lastMsg = details.messages[details.messages.length - 1]
    return `${details.updatedAt}|${details.status}|${details.runs.length}|${lastRun?.id ?? ''}|${lastRun?.status ?? ''}|${lastRun?.lastSequence ?? 0}|${details.messages.length}|${lastMsg?.id ?? ''}`
  }

  const activeRun = computed(() =>
    chatDetails.value ? getActiveRun(chatDetails.value.runs) : null,
  )

  const latestRun = computed(() =>
    chatDetails.value ? getLatestRun(chatDetails.value.runs) : null,
  )

  const isSessionActive = computed(() => activeRun.value !== null)

  const latestAuthRequest = computed(() => {
    const details = chatDetails.value
    const run = activeRun.value
    if (!details || !run || run.status !== 'waitingForAuth') return null

    let candidate: TaskMessageItem | null = null
    for (let i = details.messages.length - 1; i >= 0; i--) {
      const msg = details.messages[i]
      if (msg && msg.kind === 'authRequest' && msg.runId === run.id) {
        candidate = msg
        break
      }
    }
    if (!candidate) return null
    const meta = parseAuthRequestMetadata(candidate.metadataJson)
    if (!meta) return null

    return {
      messageId: candidate.id,
      authUrl: candidate.content,
      requestId: meta.requestId,
      instructions: meta.instructions ?? null,
      expiresAt: meta.expiresAt ?? null,
      createdAt: candidate.createdAt,
    }
  })

  const latestUserInputRequest = computed(() => {
    const details = chatDetails.value
    const run = activeRun.value
    if (!details || !run || run.status !== 'waitingForInput') return null

    let candidate: TaskMessageItem | null = null
    for (let i = details.messages.length - 1; i >= 0; i--) {
      const msg = details.messages[i]
      if (msg && msg.kind === 'userInputRequest' && msg.runId === run.id) {
        candidate = msg
        break
      }
    }
    if (!candidate) return null
    const meta = parseUserInputMetadata(candidate.metadataJson)
    if (!meta) return null

    return {
      messageId: candidate.id,
      question: candidate.content,
      requestId: meta.requestId,
      options: meta.options ?? null,
      createdAt: candidate.createdAt,
    }
  })

  function clearPollTimer() {
    if (pollTimer !== undefined) {
      clearTimeout(pollTimer)
      pollTimer = undefined
    }
  }

  function scheduleNextPoll(currentTaskId: string) {
    clearPollTimer()
    if (disposed || taskId.value !== currentTaskId) return

    const details = chatDetails.value
    const active = details
      ? !isTerminalTaskStatus(details.status) || getActiveRun(details.runs) !== null
      : true
    const delay = active ? ACTIVE_POLL_INTERVAL_MS : TERMINAL_POLL_INTERVAL_MS

    pollTimer = setTimeout(() => {
      if (taskId.value !== currentTaskId || disposed) return
      void fetchChat(currentTaskId, { silent: true })
      if (viewTab.value === 'log') {
        void fetchLogs(currentTaskId, { silent: true })
      }
    }, delay)
  }

  async function fetchChat(
    targetTaskId: string,
    options: { silent?: boolean; messageLimit?: number } = {},
  ): Promise<void> {
    chatAbortController?.abort()
    const controller = new AbortController()
    chatAbortController = controller

    if (!options.silent) {
      loading.value = true
    }

    const requestedLimit = options.messageLimit ?? CHAT_MESSAGE_LIMIT

    try {
      const result = await getTaskDetails(targetTaskId, {
        includeLogs: false,
        messageLimit: requestedLimit,
        signal: controller.signal,
      })
      if (controller.signal.aborted || disposed || taskId.value !== targetTaskId) {
        return
      }
      chatDetails.value = result
      error.value = null

      // If run is waiting for auth/input and the request fell out of the 200-message window, retry once with 1000.
      const run = getActiveRun(result.runs)
      const needsInteractiveLookup =
        requestedLimit < LOG_MESSAGE_LIMIT &&
        run !== null &&
        ((run.status === 'waitingForAuth' && !result.messages.some((m) => m.kind === 'authRequest' && m.runId === run.id)) ||
          (run.status === 'waitingForInput' && !result.messages.some((m) => m.kind === 'userInputRequest' && m.runId === run.id)))

      if (needsInteractiveLookup) {
        void fetchChat(targetTaskId, { silent: true, messageLimit: LOG_MESSAGE_LIMIT })
        return
      }
    } catch (cause) {
      if (controller.signal.aborted || disposed || taskId.value !== targetTaskId) {
        return
      }
      error.value =
        cause instanceof Error ? cause.message : 'Не удалось загрузить детали задачи.'
    } finally {
      if (chatAbortController === controller) {
        loading.value = false
        scheduleNextPoll(targetTaskId)
      }
    }
  }

  async function fetchLogs(
    targetTaskId: string,
    options: { silent?: boolean } = {},
  ): Promise<void> {
    logAbortController?.abort()
    const controller = new AbortController()
    logAbortController = controller

    if (!options.silent) {
      loadingLogs.value = true
    }

    try {
      const result = await getTaskDetails(targetTaskId, {
        includeLogs: true,
        messageLimit: LOG_MESSAGE_LIMIT,
        signal: controller.signal,
      })
      if (controller.signal.aborted || disposed || taskId.value !== targetTaskId) {
        return
      }
      logError.value = null
      const fingerprint = computeSnapshotFingerprint(result)
      if (fingerprint !== lastLogFingerprint) {
        lastLogFingerprint = fingerprint
        logDetails.value = result
      }
    } catch (cause) {
      if (controller.signal.aborted || disposed || taskId.value !== targetTaskId) {
        return
      }
      logError.value =
        cause instanceof Error ? cause.message : 'Не удалось загрузить JSON-лог.'
    } finally {
      if (logAbortController === controller) {
        loadingLogs.value = false
      }
    }
  }

  async function refreshNow(): Promise<void> {
    const id = taskId.value
    if (!id) return
    await fetchChat(id, { silent: true })
    if (viewTab.value === 'log') {
      await fetchLogs(id, { silent: true })
    }
  }

  watch(
    taskId,
    (nextId) => {
      clearPollTimer()
      chatAbortController?.abort()
      logAbortController?.abort()
      chatDetails.value = null
      logDetails.value = null
      lastLogFingerprint = ''
      error.value = null
      logError.value = null

      if (!nextId) {
        loading.value = false
        loadingLogs.value = false
        return
      }

      void fetchChat(nextId)
      if (viewTab.value === 'log') {
        void fetchLogs(nextId)
      }
    },
    { immediate: true },
  )

  watch(viewTab, (nextTab) => {
    const id = taskId.value
    if (!id || nextTab !== 'log') return
    void fetchLogs(id)
  })

  onBeforeUnmount(() => {
    disposed = true
    clearPollTimer()
    chatAbortController?.abort()
    logAbortController?.abort()
  })

  return {
    chatDetails: readonly(chatDetails),
    logDetails: readonly(logDetails),
    activeRun,
    latestRun,
    isSessionActive,
    latestAuthRequest,
    latestUserInputRequest,
    loading: readonly(loading),
    loadingLogs: readonly(loadingLogs),
    error: readonly(error),
    logError: readonly(logError),
    refreshNow,
  }
}
