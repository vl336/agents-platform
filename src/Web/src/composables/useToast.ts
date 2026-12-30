import { onBeforeUnmount, readonly, shallowRef } from 'vue'

export type ToastTone = 'info' | 'success' | 'error'

export function useToast(durationMs = 2800) {
  const message = shallowRef<string | null>(null)
  const tone = shallowRef<ToastTone>('info')
  let timer: ReturnType<typeof setTimeout> | undefined

  function clearTimer() {
    if (timer !== undefined) {
      clearTimeout(timer)
      timer = undefined
    }
  }

  function show(text: string, nextTone: ToastTone = 'info') {
    message.value = text
    tone.value = nextTone
    clearTimer()
    timer = setTimeout(() => {
      message.value = null
      timer = undefined
    }, durationMs)
  }

  function hide() {
    clearTimer()
    message.value = null
  }

  onBeforeUnmount(clearTimer)

  return {
    message: readonly(message),
    tone: readonly(tone),
    show,
    hide,
  }
}
