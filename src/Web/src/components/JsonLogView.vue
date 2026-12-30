<script setup lang="ts">
import { computed } from 'vue'
import type { TaskDetails } from '@/types/controlPlane'
import { copyToClipboard } from '@/utils/clipboard'
import { formatTaskJsonSnapshot } from '@/utils/formatters'

const { details, loading, error } = defineProps<{
  details: TaskDetails | null
  loading: boolean
  error: string | null
}>()

const emit = defineEmits<{
  copied: [ok: boolean]
}>()

const formattedJson = computed(() =>
  details ? formatTaskJsonSnapshot(details) : '',
)

async function handleCopy() {
  if (!formattedJson.value) return
  const ok = await copyToClipboard(formattedJson.value)
  emit('copied', ok)
}
</script>

<template>
  <div class="flex-1 flex flex-col min-h-0 bg-slate-950/90">
    <div
      class="px-5 py-2.5 border-b border-slate-800/80 bg-slate-900/40 flex items-center justify-between text-xs text-slate-400"
    >
      <span class="font-mono flex items-center gap-2">
        <span class="w-1.5 h-1.5 rounded-full bg-emerald-400" />
        raw_session_log.json
        <span v-if="loading" class="text-[10px] text-slate-500">(обновление…)</span>
      </span>
      <button
        type="button"
        :disabled="!formattedJson"
        class="px-3 py-1 rounded-lg bg-slate-800 hover:bg-slate-700 disabled:opacity-40 text-slate-200 border border-slate-700/70 transition-all active:scale-95 cursor-pointer disabled:cursor-not-allowed"
        @click="handleCopy"
      >
        Копировать JSON
      </button>
    </div>

    <div
      v-if="error"
      role="alert"
      class="mx-5 mt-3 px-3.5 py-2 rounded-xl bg-rose-500/10 border border-rose-500/30 text-xs text-rose-200"
    >
      {{ error }}
    </div>

    <pre
      v-if="formattedJson"
      class="flex-1 overflow-auto p-5 font-mono text-xs text-emerald-300/95 leading-relaxed whitespace-pre-wrap"
    >{{ formattedJson }}</pre>
    <p v-else class="p-5 text-xs text-slate-500 font-mono">
      {{ loading ? 'Загрузка JSON-лога…' : 'Нет данных для отображения.' }}
    </p>
  </div>
</template>
