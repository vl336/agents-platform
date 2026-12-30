<script setup lang="ts">
import { computed } from 'vue'
import type { ActiveViewTab } from '@/composables/useTaskDetail'
import type { TaskDetails, TaskRunItem } from '@/types/controlPlane'
import {
  formatRunStatusLabel,
  formatTaskStatusLabel,
  shortId,
} from '@/utils/formatters'

const {
  details,
  activeRun,
  latestRun,
  viewTab,
  stoppingPod,
} = defineProps<{
  details: TaskDetails | null
  activeRun: TaskRunItem | null
  latestRun: TaskRunItem | null
  viewTab: ActiveViewTab
  stoppingPod: boolean
}>()

const emit = defineEmits<{
  changeTab: [tab: ActiveViewTab]
  stopPod: []
}>()

const isCancelling = computed(() => activeRun?.status === 'cancelling')

const isPendingOnly = computed(
  () => activeRun === null && details?.status === 'pending',
)

const showStopButton = computed(
  () => activeRun !== null || isPendingOnly.value,
)

const dotToneClass = computed(() => {
  if (!details) return 'bg-slate-600'
  if (activeRun?.status === 'waitingForAuth' || activeRun?.status === 'waitingForInput') {
    return 'bg-amber-400'
  }
  if (activeRun) return 'bg-emerald-400'
  if (details.status === 'pending') return 'bg-indigo-400'
  if (details.status === 'failed') return 'bg-rose-400'
  return 'bg-slate-600'
})

const showPing = computed(() => activeRun !== null && activeRun.status !== 'cancelling')

const metaLine = computed(() => {
  if (!details) return ''
  const pod = activeRun?.podName ?? latestRun?.podName ?? 'под не запущен'
  const statusLabel = activeRun
    ? formatRunStatusLabel(activeRun.status)
    : formatTaskStatusLabel(details.status)
  return `${shortId(details.id)} • ${pod} • ${details.branchName} • ${statusLabel}`
})

const chatTabClass = computed(() =>
  viewTab === 'chat'
    ? 'bg-slate-800 text-white font-medium shadow-sm'
    : 'text-slate-400 hover:text-slate-200',
)

const logTabClass = computed(() =>
  viewTab === 'log'
    ? 'bg-slate-800 text-emerald-300 font-medium shadow-sm'
    : 'text-slate-400 hover:text-slate-200',
)

const stopButtonLabel = computed(() => {
  if (stoppingPod || isCancelling.value) return 'Останавливается…'
  if (isPendingOnly.value) return 'Отменить задачу'
  return 'Выключить сессию'
})
</script>

<template>
  <header
    class="h-16 px-5 border-b border-slate-800/80 bg-slate-900/50 backdrop-blur-md flex items-center justify-between gap-3 shrink-0"
  >
    <div class="min-w-0 flex items-center gap-3">
      <div class="relative flex items-center justify-center shrink-0">
        <span
          v-if="showPing"
          class="absolute w-2.5 h-2.5 rounded-full opacity-75 animate-ping"
          :class="dotToneClass"
        />
        <span
          class="relative w-2.5 h-2.5 rounded-full ring-2 ring-slate-900"
          :class="dotToneClass"
        />
      </div>

      <div class="min-w-0">
        <h1 class="text-sm font-semibold tracking-tight text-white truncate">
          {{ details ? details.title : 'Выберите чат' }}
        </h1>
        <p
          v-if="metaLine"
          class="text-[11px] text-slate-400 font-mono truncate mt-0.5"
        >
          {{ metaLine }}
        </p>
      </div>
    </div>

    <div v-if="details" class="flex items-center gap-2.5 shrink-0">
      <div
        class="flex rounded-xl bg-slate-950/80 p-1 border border-slate-800/90 text-xs shadow-inner"
      >
        <button
          type="button"
          class="px-3 py-1 rounded-lg transition-all cursor-pointer"
          :class="chatTabClass"
          @click="emit('changeTab', 'chat')"
        >
          Чат
        </button>
        <button
          type="button"
          class="px-3 py-1 rounded-lg font-mono transition-all cursor-pointer"
          :class="logTabClass"
          @click="emit('changeTab', 'log')"
        >
          JSON
        </button>
      </div>

      <button
        v-if="showStopButton"
        type="button"
        :disabled="stoppingPod || isCancelling"
        class="px-3.5 py-1.5 rounded-xl border text-xs font-medium transition-all"
        :class="
          stoppingPod || isCancelling
            ? 'bg-slate-800/70 text-slate-400 border-slate-700/60 cursor-not-allowed'
            : 'bg-rose-500/10 hover:bg-rose-500/20 text-rose-300 border-rose-500/30 active:scale-95 cursor-pointer'
        "
        @click="emit('stopPod')"
      >
        {{ stopButtonLabel }}
      </button>
    </div>
  </header>
</template>
