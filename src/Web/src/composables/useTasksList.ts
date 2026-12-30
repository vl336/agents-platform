import { computed, onBeforeUnmount, onMounted, readonly, shallowRef } from 'vue'
import { listTasks } from '@/api/controlPlaneApi'
import type { TaskListItem } from '@/types/controlPlane'

const LIST_POLL_INTERVAL_MS = 5000

export function useTasksList() {
  const tasks = shallowRef<readonly TaskListItem[]>([])
  const activeTaskId = shallowRef<string | null>(null)
  const loading = shallowRef(false)
  const initialized = shallowRef(false)
  const error = shallowRef<string | null>(null)

  let abortController: AbortController | null = null
  let pollTimer: ReturnType<typeof setTimeout> | undefined
  let disposed = false

  const activeTaskSummary = computed(() => {
    if (!activeTaskId.value) return null
    return tasks.value.find((item) => item.id === activeTaskId.value) ?? null
  })

  function clearPollTimer() {
    if (pollTimer !== undefined) {
      clearTimeout(pollTimer)
      pollTimer = undefined
    }
  }

  function scheduleNextPoll() {
    clearPollTimer()
    if (disposed) return
    pollTimer = setTimeout(() => {
      void refresh({ silent: true })
    }, LIST_POLL_INTERVAL_MS)
  }

  async function refresh(options: { silent?: boolean } = {}): Promise<void> {
    abortController?.abort()
    const controller = new AbortController()
    abortController = controller

    if (!options.silent) {
      loading.value = true
    }

    try {
      const items = await listTasks(controller.signal, 50)
      if (controller.signal.aborted || disposed) return

      tasks.value = items
      error.value = null
      initialized.value = true

      if (items.length === 0) {
        activeTaskId.value = null
      } else if (
        !activeTaskId.value ||
        !items.some((item) => item.id === activeTaskId.value)
      ) {
        activeTaskId.value = items[0]?.id ?? null
      }
    } catch (cause) {
      if (controller.signal.aborted || disposed) return
      error.value =
        cause instanceof Error ? cause.message : 'Не удалось загрузить список задач.'
      initialized.value = true
    } finally {
      if (abortController === controller) {
        loading.value = false
        scheduleNextPoll()
      }
    }
  }

  function selectTask(taskId: string) {
    activeTaskId.value = taskId
  }

  onMounted(() => {
    void refresh()
  })

  onBeforeUnmount(() => {
    disposed = true
    clearPollTimer()
    abortController?.abort()
  })

  return {
    tasks: readonly(tasks),
    activeTaskId: readonly(activeTaskId),
    activeTaskSummary,
    loading: readonly(loading),
    initialized: readonly(initialized),
    error: readonly(error),
    selectTask,
    refresh,
  }
}
