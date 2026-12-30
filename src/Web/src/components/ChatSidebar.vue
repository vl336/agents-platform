<script setup lang="ts">
import type { AgentTaskStatus, TaskListItem } from '@/types/controlPlane'
import {
  formatDateTimeCompact,
  formatTaskStatusLabel,
} from '@/utils/formatters'

const { tasks, activeTaskId, loading, initialized, error } = defineProps<{
  tasks: readonly TaskListItem[]
  activeTaskId: string | null
  loading: boolean
  initialized: boolean
  error: string | null
}>()

const emit = defineEmits<{
  select: [taskId: string]
  newChat: []
  retry: []
}>()

function statusDotClass(status: AgentTaskStatus): string {
  switch (status) {
    case 'running':
      return 'bg-emerald-400 shadow-[0_0_8px_rgba(52,211,153,0.6)]'
    case 'waitingForUser':
      return 'bg-amber-400 shadow-[0_0_8px_rgba(251,191,36,0.6)]'
    case 'pending':
      return 'bg-indigo-400 shadow-[0_0_8px_rgba(129,140,248,0.5)]'
    case 'failed':
      return 'bg-rose-400'
    default:
      return 'bg-slate-600'
  }
}

function itemButtonClass(taskId: string): string {
  return taskId === activeTaskId
    ? 'bg-gradient-to-r from-indigo-600/20 to-violet-600/10 border-indigo-500/35 text-white shadow-sm'
    : 'hover:bg-slate-800/60 border-transparent text-slate-300'
}
</script>

<template>
  <aside
    class="w-full md:w-80 bg-slate-900/80 backdrop-blur-xl border-b md:border-b-0 md:border-r border-slate-800/80 flex flex-col shrink-0 max-h-64 md:max-h-full shadow-2xl shadow-black/20"
  >
    <div class="p-4 border-b border-slate-800/80 flex items-center justify-between gap-3">
      <div class="flex items-center gap-2.5 min-w-0">
        <div
          class="w-8 h-8 rounded-xl bg-gradient-to-br from-indigo-500 via-indigo-600 to-violet-600 flex items-center justify-center shrink-0 shadow-lg shadow-indigo-500/25 ring-1 ring-white/15"
        >
          <svg
            class="w-4 h-4 text-white"
            fill="none"
            stroke="currentColor"
            stroke-width="2"
            viewBox="0 0 24 24"
          >
            <path
              stroke-linecap="round"
              stroke-linejoin="round"
              d="M8 10h.01M12 10h.01M16 10h.01M9 16H5a2 2 0 01-2-2V6a2 2 0 012-2h14a2 2 0 012 2v8a2 2 0 01-2 2h-5l-5 5v-5z"
            />
          </svg>
        </div>
        <div class="min-w-0">
          <span class="block text-sm font-semibold tracking-tight text-white truncate">
            Агентские чаты
          </span>
          <span class="block text-[10px] text-slate-400 font-mono">
            Control Plane
          </span>
        </div>
      </div>

      <button
        type="button"
        class="px-3 py-1.5 rounded-xl bg-gradient-to-r from-indigo-600 to-violet-600 hover:from-indigo-500 hover:to-violet-500 text-xs font-medium text-white shrink-0 shadow-md shadow-indigo-600/25 transition-all active:scale-95 ring-1 ring-white/10 cursor-pointer"
        @click="emit('newChat')"
      >
        + Чат
      </button>
    </div>

    <div class="flex-1 overflow-y-auto p-2.5 space-y-1.5">
      <div
        v-if="error"
        class="p-3 rounded-xl bg-rose-500/10 border border-rose-500/30 text-xs text-rose-200 space-y-2"
      >
        <p>{{ error }}</p>
        <button
          type="button"
          class="px-2.5 py-1 rounded-lg bg-rose-500/20 hover:bg-rose-500/30 text-rose-100 text-[11px] font-medium cursor-pointer"
          @click="emit('retry')"
        >
          Повторить
        </button>
      </div>

      <p
        v-else-if="loading && !initialized"
        class="px-3 py-4 text-xs text-slate-500 text-center"
      >
        Загрузка чатов…
      </p>

      <p
        v-else-if="initialized && tasks.length === 0"
        class="px-3 py-6 text-xs text-slate-500 text-center"
      >
        Чатов пока нет. Нажмите «+ Чат», чтобы запустить задачу.
      </p>

      <template v-else>
        <button
          v-for="task in tasks"
          :key="task.id"
          type="button"
          class="w-full text-left px-3 py-2.5 rounded-xl transition-all duration-150 flex items-start gap-2.5 border cursor-pointer"
          :class="itemButtonClass(task.id)"
          @click="emit('select', task.id)"
        >
          <span
            class="w-2 h-2 rounded-full mt-1.5 shrink-0"
            :class="statusDotClass(task.status)"
          />
          <div class="min-w-0 flex-1">
            <div class="text-xs font-medium truncate">
              {{ task.title }}
            </div>
            <div class="text-[10px] font-mono text-slate-500 mt-0.5 truncate">
              {{ formatTaskStatusLabel(task.status) }} • {{ task.harnessType }} •
              {{ formatDateTimeCompact(task.updatedAt) }}
            </div>
          </div>
        </button>
      </template>
    </div>
  </aside>
</template>
