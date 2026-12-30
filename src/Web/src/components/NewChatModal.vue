<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import type {
  CreateTaskPayload,
  HarnessType,
  ProxyProfileItem,
  TaskRunItem,
} from '@/types/controlPlane'
import { isTerminalRunStatus } from '@/types/controlPlane'
import { copyToClipboard } from '@/utils/clipboard'
import {
  sanitizeHttpUrl,
  validateBranchName,
  validateRepositoryUrl,
} from '@/utils/validation'
import type { ActiveAuthRequest } from './ChatMessagesView.vue'

const {
  open,
  creating,
  submittingAuth,
  proxyProfiles,
  profilesLoading,
  profilesError,
  createdTaskId,
  activeRun,
  authRequest,
  serverError,
} = defineProps<{
  open: boolean
  creating: boolean
  submittingAuth: boolean
  proxyProfiles: readonly ProxyProfileItem[]
  profilesLoading: boolean
  profilesError: string | null
  createdTaskId: string | null
  activeRun: TaskRunItem | null
  authRequest: ActiveAuthRequest | null
  serverError: string | null
}>()

const emit = defineEmits<{
  close: []
  createTask: [payload: CreateTaskPayload]
  submitAuthCode: [payload: { taskId: string; requestId: string; code: string }]
  copied: [ok: boolean]
}>()

const title = shallowRef('')
const prompt = shallowRef('')
const repositoryUrl = shallowRef('')
const branchName = shallowRef('')
const proxyProfile = shallowRef('')
const harnessType = shallowRef<HarnessType>('agy')
const authCode = shallowRef('')
const formError = shallowRef<string | null>(null)

const isAuthStep = computed(() => createdTaskId !== null)

const safeAuthUrl = computed(() =>
  authRequest ? sanitizeHttpUrl(authRequest.authUrl) : null,
)

const displayedError = computed(() => formError.value ?? serverError)

// Reset fields each time modal opens (no localStorage).
watch(
  () => open,
  (isOpen) => {
    if (!isOpen) return
    title.value = ''
    prompt.value = ''
    repositoryUrl.value = ''
    branchName.value = ''
    harnessType.value = 'agy'
    authCode.value = ''
    formError.value = null
    proxyProfile.value = proxyProfiles[0]?.name ?? ''
  },
)

watch(
  () => proxyProfiles,
  (profiles) => {
    if (!proxyProfile.value && profiles[0]) {
      proxyProfile.value = profiles[0].name
    }
  },
)

// Auto-close step 2 when the created run moves past auth (e.g. mock or cached session in PVC).
watch(
  () => activeRun?.status,
  (status) => {
    if (!open || !createdTaskId || !status) return
    if (status === 'running' || isTerminalRunStatus(status)) {
      emit('close')
    }
  },
)

function handleCreate() {
  formError.value = null

  const trimmedTitle = title.value.trim()
  const trimmedPrompt = prompt.value.trim()
  const trimmedRepo = repositoryUrl.value.trim()
  const trimmedBranch = branchName.value.trim()

  if (!trimmedTitle) {
    formError.value = 'Укажите название чата.'
    return
  }
  if (trimmedTitle.length > 200) {
    formError.value = 'Название не должно превышать 200 символов.'
    return
  }
  if (!trimmedPrompt) {
    formError.value = 'Укажите вступительный промпт.'
    return
  }

  const repoError = validateRepositoryUrl(trimmedRepo)
  if (repoError) {
    formError.value = repoError
    return
  }

  const branchError = validateBranchName(trimmedBranch)
  if (branchError) {
    formError.value = branchError
    return
  }

  emit('createTask', {
    title: trimmedTitle,
    prompt: trimmedPrompt,
    repositoryUrl: trimmedRepo,
    branchName: trimmedBranch,
    proxyProfile: proxyProfile.value || undefined,
    harnessType: harnessType.value,
  })
}

async function handleCopyAuthUrl() {
  if (!authRequest) return
  const ok = await copyToClipboard(authRequest.authUrl)
  emit('copied', ok)
}

function handleSubmitAuth() {
  if (!createdTaskId || !authRequest) return
  const code = authCode.value.trim()
  if (!code) {
    formError.value = 'Вставьте код авторизации от Antigravity.'
    return
  }
  formError.value = null
  emit('submitAuthCode', {
    taskId: createdTaskId,
    requestId: authRequest.requestId,
    code,
  })
}
</script>

<template>
  <Teleport to="body">
    <div
      v-if="open"
      class="fixed inset-0 bg-slate-950/75 backdrop-blur-md z-50 flex items-center justify-center p-4"
      role="dialog"
      aria-modal="true"
      aria-label="Новый чат"
    >
      <div
        class="bg-slate-900/95 border border-slate-700/80 rounded-2xl w-full max-w-lg shadow-2xl shadow-black/50 overflow-hidden ring-1 ring-white/5"
      >
        <div
          class="px-5 py-4 border-b border-slate-800/80 flex items-center justify-between bg-slate-900/60"
        >
          <h2 class="text-sm font-semibold text-white tracking-tight">
            {{ isAuthStep ? 'Авторизация Antigravity' : 'Новый чат' }}
          </h2>
          <button
            type="button"
            class="p-1 rounded-lg text-slate-400 hover:text-white hover:bg-slate-800 transition-colors cursor-pointer"
            @click="emit('close')"
          >
            <svg
              class="w-5 h-5"
              fill="none"
              stroke="currentColor"
              stroke-width="2"
              viewBox="0 0 24 24"
            >
              <path
                stroke-linecap="round"
                stroke-linejoin="round"
                d="M6 18L18 6M6 6l12 12"
              />
            </svg>
          </button>
        </div>

        <!-- Step 1: Task creation form -->
        <form
          v-if="!isAuthStep"
          class="p-5 space-y-3.5 text-sm"
          @submit.prevent="handleCreate"
        >
          <div>
            <label class="block text-xs font-medium text-slate-300 mb-1.5">
              Название чата
            </label>
            <input
              v-model="title"
              type="text"
              placeholder="Например: Фикс retry в Drive MCP"
              class="w-full px-3.5 py-2.5 rounded-xl bg-slate-950/90 border border-slate-700/80 text-white placeholder-slate-500 focus:outline-none focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 transition-all"
            />
          </div>

          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div>
              <label class="block text-xs font-medium text-slate-300 mb-1.5">
                Repository URL
              </label>
              <input
                v-model="repositoryUrl"
                type="text"
                placeholder="https://github.com/org/repo.git"
                class="w-full px-3.5 py-2 rounded-xl bg-slate-950/90 border border-slate-700/80 font-mono text-xs text-white placeholder-slate-500 focus:outline-none focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 transition-all"
              />
            </div>

            <div>
              <label class="block text-xs font-medium text-slate-300 mb-1.5">
                Ветка
              </label>
              <input
                v-model="branchName"
                type="text"
                placeholder="ershov/my-branch"
                class="w-full px-3.5 py-2 rounded-xl bg-slate-950/90 border border-slate-700/80 font-mono text-xs text-white placeholder-slate-500 focus:outline-none focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 transition-all"
              />
            </div>
          </div>

          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div>
              <label class="block text-xs font-medium text-slate-300 mb-1.5">
                Harness
              </label>
              <select
                v-model="harnessType"
                class="w-full px-3.5 py-2 rounded-xl bg-slate-950/90 border border-slate-700/80 text-xs text-white focus:outline-none focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20"
              >
                <option value="agy">agy</option>
                <option value="mock">mock</option>
              </select>
            </div>

            <div>
              <label class="block text-xs font-medium text-slate-300 mb-1.5">
                Профиль прокси
              </label>
              <select
                v-model="proxyProfile"
                :disabled="profilesLoading"
                class="w-full px-3.5 py-2 rounded-xl bg-slate-950/90 border border-slate-700/80 text-xs text-white focus:outline-none focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 disabled:opacity-50"
              >
                <option v-if="proxyProfiles.length === 0" value="">
                  {{ profilesLoading ? 'Загрузка…' : 'default (сервер)' }}
                </option>
                <option
                  v-for="profile in proxyProfiles"
                  :key="profile.name"
                  :value="profile.name"
                >
                  {{ profile.name }}
                </option>
              </select>
              <p v-if="profilesError" class="text-[11px] text-amber-300 mt-1">
                Не удалось загрузить профили: {{ profilesError }}
              </p>
            </div>
          </div>

          <div>
            <label class="block text-xs font-medium text-slate-300 mb-1.5">
              Вступительный промпт
            </label>
            <textarea
              v-model="prompt"
              rows="4"
              placeholder="Опишите задачу для агента…"
              class="w-full px-3.5 py-2.5 rounded-xl bg-slate-950/90 border border-slate-700/80 text-white placeholder-slate-500 focus:outline-none focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 transition-all resize-none"
            />
          </div>

          <p
            v-if="displayedError"
            role="alert"
            class="px-3 py-2 rounded-xl bg-rose-500/10 border border-rose-500/30 text-xs text-rose-200"
          >
            {{ displayedError }}
          </p>

          <div class="pt-2 flex justify-end gap-2">
            <button
              type="button"
              class="px-3.5 py-2 rounded-xl bg-slate-800 hover:bg-slate-700 text-xs font-medium text-slate-300 transition-all cursor-pointer"
              @click="emit('close')"
            >
              Отмена
            </button>
            <button
              type="submit"
              :disabled="creating"
              class="px-4 py-2 rounded-xl bg-gradient-to-r from-indigo-600 to-violet-600 hover:from-indigo-500 hover:to-violet-500 disabled:opacity-50 text-xs font-medium text-white shadow-md shadow-indigo-600/20 transition-all active:scale-95 cursor-pointer disabled:cursor-not-allowed"
            >
              {{ creating ? 'Создание…' : 'Создать чат' }}
            </button>
          </div>
        </form>

        <!-- Step 2: Waiting for AuthRequest / entering OAuth code -->
        <div v-else class="p-5 space-y-4 text-sm">
          <template v-if="authRequest">
            <div class="p-3.5 rounded-xl bg-slate-950/90 border border-slate-800 space-y-2.5">
              <p class="text-xs text-slate-300 leading-relaxed">
                1. Откройте ссылку для авторизации в Antigravity и подтвердите вход:
              </p>
              <div class="flex items-center gap-2">
                <input
                  type="text"
                  readonly
                  :value="authRequest.authUrl"
                  class="flex-1 px-3 py-2 rounded-lg bg-slate-900 border border-slate-700/80 font-mono text-[11px] text-indigo-300 focus:outline-none"
                />
                <button
                  type="button"
                  class="px-3 py-2 rounded-lg bg-slate-800 hover:bg-slate-700 border border-slate-700 text-xs text-slate-200 shrink-0 transition-all active:scale-95 cursor-pointer"
                  @click="handleCopyAuthUrl"
                >
                  Коп.
                </button>
                <a
                  v-if="safeAuthUrl"
                  :href="safeAuthUrl"
                  target="_blank"
                  rel="noopener noreferrer"
                  class="px-3 py-2 rounded-lg bg-indigo-600/80 hover:bg-indigo-500 text-xs text-white shrink-0 transition-all"
                >
                  Открыть
                </a>
              </div>
              <p v-if="!safeAuthUrl" class="text-[11px] text-rose-300">
                Внимание: ссылка авторизации имеет небезопасную схему и отключена.
              </p>
            </div>

            <form class="space-y-4" @submit.prevent="handleSubmitAuth">
              <div>
                <label class="block text-xs font-medium text-slate-300 mb-1.5">
                  2. Вставьте код авторизации от Antigravity
                </label>
                <input
                  v-model="authCode"
                  type="text"
                  placeholder="4/0AanRRv…"
                  class="w-full px-3.5 py-2.5 rounded-xl bg-slate-950/90 border border-slate-700/80 font-mono text-xs text-white placeholder-slate-500 focus:outline-none focus:border-emerald-500 focus:ring-2 focus:ring-emerald-500/20 transition-all"
                />
              </div>

              <p
                v-if="displayedError"
                role="alert"
                class="px-3 py-2 rounded-xl bg-rose-500/10 border border-rose-500/30 text-xs text-rose-200"
              >
                {{ displayedError }}
              </p>

              <div class="pt-1 flex justify-between gap-2">
                <button
                  type="button"
                  class="px-3.5 py-2 rounded-xl bg-slate-800 hover:bg-slate-700 text-xs font-medium text-slate-300 transition-all cursor-pointer"
                  @click="emit('close')"
                >
                  Перейти в чат
                </button>
                <button
                  type="submit"
                  :disabled="!authCode.trim() || submittingAuth"
                  class="px-4 py-2 rounded-xl bg-gradient-to-r from-emerald-600 to-teal-600 hover:from-emerald-500 hover:to-teal-500 disabled:opacity-50 text-xs font-medium text-white shadow-md shadow-emerald-600/20 transition-all active:scale-95 cursor-pointer disabled:cursor-not-allowed"
                >
                  {{ submittingAuth ? 'Отправка…' : 'Подтвердить код' }}
                </button>
              </div>
            </form>
          </template>

          <template v-else>
            <div class="p-4 rounded-xl bg-slate-950/90 border border-slate-800 space-y-2">
              <p class="text-xs text-slate-200 font-medium">
                Чат создан. Ожидаем запуск пода и ссылку авторизации…
              </p>
              <p class="text-[11px] text-slate-400 leading-relaxed">
                Если авторизация не требуется (например, для mock или уже сохранённой сессии в PVC), окно закроется автоматически при старте работы.
              </p>
            </div>

            <div class="flex justify-end">
              <button
                type="button"
                class="px-4 py-2 rounded-xl bg-slate-800 hover:bg-slate-700 text-xs font-medium text-slate-200 transition-all cursor-pointer"
                @click="emit('close')"
              >
                Перейти в чат
              </button>
            </div>
          </template>
        </div>
      </div>
    </div>
  </Teleport>
</template>
