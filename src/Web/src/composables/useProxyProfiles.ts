import { computed, onBeforeUnmount, readonly, shallowRef } from 'vue'
import { listProxyProfiles } from '@/api/controlPlaneApi'
import type { ProxyProfileItem } from '@/types/controlPlane'

export function useProxyProfiles() {
  const allProfiles = shallowRef<readonly ProxyProfileItem[]>([])
  const loading = shallowRef(false)
  const error = shallowRef<string | null>(null)
  let abortController: AbortController | null = null

  const enabledProfiles = computed(() =>
    allProfiles.value.filter((p) => p.isEnabled),
  )

  async function refresh(): Promise<void> {
    abortController?.abort()
    const controller = new AbortController()
    abortController = controller

    loading.value = true
    error.value = null
    try {
      const items = await listProxyProfiles(controller.signal)
      if (!controller.signal.aborted) {
        allProfiles.value = items
      }
    } catch (cause) {
      if (controller.signal.aborted) return
      error.value =
        cause instanceof Error ? cause.message : 'Не удалось загрузить профили прокси.'
    } finally {
      if (abortController === controller) {
        loading.value = false
      }
    }
  }

  onBeforeUnmount(() => {
    abortController?.abort()
  })

  return {
    enabledProfiles,
    loading: readonly(loading),
    error: readonly(error),
    refresh,
  }
}
