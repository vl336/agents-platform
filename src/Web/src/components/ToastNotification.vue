<script setup lang="ts">
import { computed } from 'vue'
import type { ToastTone } from '@/composables/useToast'

const { message, tone = 'info' } = defineProps<{
  message: string | null
  tone?: ToastTone
}>()

const toneClass = computed(() => {
  switch (tone) {
    case 'success':
      return 'border-emerald-500/40 text-emerald-100 bg-slate-900/95'
    case 'error':
      return 'border-rose-500/40 text-rose-100 bg-slate-900/95'
    default:
      return 'border-slate-700/80 text-slate-100 bg-slate-800/95'
  }
})
</script>

<template>
  <Transition name="toast-fade">
    <div
      v-if="message"
      role="status"
      class="fixed bottom-5 right-5 z-50 px-4 py-2.5 rounded-xl backdrop-blur-md border text-xs font-medium shadow-2xl shadow-black/40 max-w-sm"
      :class="toneClass"
    >
      {{ message }}
    </div>
  </Transition>
</template>

<style scoped>
.toast-fade-enter-active,
.toast-fade-leave-active {
  transition: opacity 0.2s ease, transform 0.2s ease;
}

.toast-fade-enter-from,
.toast-fade-leave-to {
  opacity: 0;
  transform: translateY(8px);
}
</style>
