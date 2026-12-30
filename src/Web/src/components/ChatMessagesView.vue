<script setup lang="ts">
import {
  computed,
  nextTick,
  shallowRef,
  useTemplateRef,
  watch,
} from 'vue'
import type { TaskMessageItem } from '@/types/controlPlane'
import { copyToClipboard } from '@/utils/clipboard'
import { formatTimeShort } from '@/utils/formatters'
import { sanitizeHttpUrl } from '@/utils/validation'

export interface ActiveAuthRequest {
  messageId: string
  authUrl: string
  requestId: string
  instructions: string | null
  expiresAt: string | null
  createdAt: string
}

export interface ActiveUserInputRequest {
  messageId: string
  question: string
  requestId: string
  options: string[] | null
  createdAt: string
}

const {
  taskId,
  messages,
  isSessionActive,
  sendingMessage,
  submittingAuth,
  submittingInput,
  authRequest,
  userInputRequest,
  error,
} = defineProps<{
  taskId: string
  messages: readonly TaskMessageItem[]
  isSessionActive: boolean
  sendingMessage: boolean
  submittingAuth: boolean
  submittingInput: boolean
  authRequest: ActiveAuthRequest | null
  userInputRequest: ActiveUserInputRequest | null
  error: string | null
}>()

const emit = defineEmits<{
  sendMessage: [content: string]
  submitAuthCode: [payload: { requestId: string; code: string }]
  submitUserInput: [payload: { requestId: string; answer: string }]
  copied: [ok: boolean]
}>()

const draft = shallowRef('')
const authCode = shallowRef('')
const userAnswer = shallowRef('')
const messagesBoxRef = useTemplateRef<HTMLDivElement>('messagesBox')
const forceScrollNext = shallowRef(true)

const visibleMessages = computed(() =>
  messages.filter((m) => m.kind !== 'log'),
)

const safeAuthUrl = computed(() =>
  authRequest ? sanitizeHttpUrl(authRequest.authUrl) : null,
)

const lastVisibleMessageId = computed(
  () => visibleMessages.value[visibleMessages.value.length - 1]?.id ?? null,
)

const placeholderText = computed(() =>
  isSessionActive
    ? 'Написать сообщение агенту…'
    : 'Написать сообщение (запустит новый под на том же PVC)…',
)

const canSend = computed(() => draft.value.trim().length > 0 && !sendingMessage)

function isNearBottom(el: HTMLElement): boolean {
  const threshold = 96
  return el.scrollHeight - el.scrollTop - el.clientHeight <= threshold
}

async function scrollToBottomIfNeeded(shouldForce = false) {
  await nextTick()
  const el = messagesBoxRef.value
  if (!el) return
  if (shouldForce || forceScrollNext.value || isNearBottom(el)) {
    el.scrollTop = el.scrollHeight
    forceScrollNext.value = false
  }
}

watch(
  () => taskId,
  () => {
    forceScrollNext.value = true
    authCode.value = ''
    userAnswer.value = ''
    void scrollToBottomIfNeeded(true)
  },
)

watch(
  lastVisibleMessageId,
  () => {
    void scrollToBottomIfNeeded()
  },
  { immediate: true },
)

watch(
  () => authRequest?.requestId,
  () => {
    authCode.value = ''
    void scrollToBottomIfNeeded()
  },
)

watch(
  () => userInputRequest?.requestId,
  () => {
    userAnswer.value = ''
    void scrollToBottomIfNeeded()
  },
)

function handleSubmitMessage() {
  const content = draft.value.trim()
  if (!content || sendingMessage) return
  forceScrollNext.value = true
  emit('sendMessage', content)
}

async function handleCopyAuthUrl() {
  if (!authRequest) return
  const ok = await copyToClipboard(authRequest.authUrl)
  emit('copied', ok)
}

function handleSubmitAuth() {
  if (!authRequest) return
  const code = authCode.value.trim()
  if (!code || submittingAuth) return
  emit('submitAuthCode', { requestId: authRequest.requestId, code })
}

function handleSubmitInput(explicitAnswer?: string) {
  if (!userInputRequest) return
  const answer = (explicitAnswer ?? userAnswer.value).trim()
  if (!answer || submittingInput) return
  emit('submitUserInput', { requestId: userInputRequest.requestId, answer })
}

defineExpose({
  clearDraft: () => { draft.value = '' },
  clearUserAnswer: () => { userAnswer.value = '' },
})
</script>

<template>
  <div class="flex-1 flex flex-col min-h-0">
    <div
      ref="messagesBox"
      class="flex-1 overflow-y-auto p-5 space-y-4"
    >
      <div
        v-if="error"
        class="px-4 py-2.5 rounded-xl bg-rose-500/10 border border-rose-500/30 text-xs text-rose-200"
      >
        {{ error }}
      </div>

      <p
        v-if="visibleMessages.length === 0 && !error"
        class="text-xs text-slate-500 text-center py-8"
      >
        Сообщений пока нет.
      </p>

      <template v-for="msg in visibleMessages" :key="msg.id">
        <!-- User / Agent bubbles -->
        <div
          v-if="msg.kind === 'userMessage' || msg.kind === 'agentMessage'"
          class="flex"
          :class="msg.kind === 'userMessage' ? 'justify-end' : 'justify-start'"
        >
          <div
            class="max-w-[85%] sm:max-w-[70%] rounded-2xl px-4 py-3 text-sm shadow-sm"
            :class="
              msg.kind === 'userMessage'
                ? 'bg-gradient-to-br from-indigo-600 to-violet-600 text-white rounded-br-sm shadow-indigo-950/40'
                : 'bg-slate-900/90 border border-slate-800/90 text-slate-200 rounded-bl-sm'
            "
          >
            <div class="whitespace-pre-wrap leading-relaxed break-words">
              {{ msg.content }}
            </div>
            <div
              class="text-[10px] mt-1.5 font-mono"
              :class="msg.kind === 'userMessage' ? 'text-indigo-200/80' : 'text-slate-500'"
            >
              {{ msg.kind === 'userMessage' ? 'Вы' : 'Агент' }} •
              {{ formatTimeShort(msg.createdAt) }}
            </div>
          </div>
        </div>

        <!-- Status / System events -->
        <div
          v-else-if="msg.kind === 'statusChange' || msg.kind === 'systemEvent'"
          class="flex justify-center"
        >
          <div
            class="px-3 py-1 rounded-full bg-slate-900/70 border border-slate-800/80 text-[11px] font-mono text-slate-400 max-w-full break-words text-center"
          >
            {{ msg.content }}
            <span class="text-slate-600 ml-1.5">{{ formatTimeShort(msg.createdAt) }}</span>
          </div>
        </div>

        <!-- Historical AuthRequest / UserInputRequest markers -->
        <div
          v-else-if="msg.kind === 'authRequest'"
          class="flex justify-start"
        >
          <div
            class="max-w-[85%] sm:max-w-[70%] px-3.5 py-2 rounded-xl bg-amber-500/10 border border-amber-500/25 text-xs text-amber-200/90 font-mono break-all"
          >
            Запрос авторизации Antigravity • {{ formatTimeShort(msg.createdAt) }}
          </div>
        </div>

        <div
          v-else-if="msg.kind === 'userInputRequest'"
          class="flex justify-start"
        >
          <div
            class="max-w-[85%] sm:max-w-[70%] px-3.5 py-2 rounded-xl bg-sky-500/10 border border-sky-500/25 text-xs text-sky-200/90"
          >
            Вопрос агента: {{ msg.content }}
            <span class="text-[10px] font-mono text-sky-300/60 ml-1.5">
              {{ formatTimeShort(msg.createdAt) }}
            </span>
          </div>
        </div>
      </template>

      <!-- Active AuthRequest card -->
      <div
        v-if="authRequest"
        class="p-4 rounded-2xl bg-amber-500/10 border border-amber-500/35 space-y-3 max-w-xl"
      >
        <div class="flex items-center justify-between gap-2">
          <span class="text-xs font-semibold text-amber-200">
            Требуется авторизация Antigravity
          </span>
          <span class="text-[10px] font-mono text-amber-300/70">
            {{ formatTimeShort(authRequest.createdAt) }}
          </span>
        </div>

        <p v-if="authRequest.instructions" class="text-xs text-slate-300 leading-relaxed">
          {{ authRequest.instructions }}
        </p>

        <div class="flex items-center gap-2">
          <input
            type="text"
            readonly
            :value="authRequest.authUrl"
            class="flex-1 px-3 py-2 rounded-lg bg-slate-950/90 border border-slate-700/80 font-mono text-[11px] text-indigo-300 focus:outline-none"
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

        <form class="flex items-center gap-2" @submit.prevent="handleSubmitAuth">
          <input
            v-model="authCode"
            type="text"
            placeholder="Вставьте код авторизации…"
            class="flex-1 px-3 py-2 rounded-xl bg-slate-950/90 border border-slate-700/80 font-mono text-xs text-white placeholder-slate-500 focus:outline-none focus:border-emerald-500 focus:ring-2 focus:ring-emerald-500/20"
          />
          <button
            type="submit"
            :disabled="!authCode.trim() || submittingAuth"
            class="px-4 py-2 rounded-xl bg-gradient-to-r from-emerald-600 to-teal-600 hover:from-emerald-500 hover:to-teal-500 disabled:opacity-50 text-xs font-medium text-white shrink-0 transition-all cursor-pointer disabled:cursor-not-allowed"
          >
            {{ submittingAuth ? 'Отправка…' : 'Подтвердить' }}
          </button>
        </form>
      </div>

      <!-- Active UserInputRequest card -->
      <div
        v-if="userInputRequest"
        class="p-4 rounded-2xl bg-sky-500/10 border border-sky-500/35 space-y-3 max-w-xl"
      >
        <div class="flex items-center justify-between gap-2">
          <span class="text-xs font-semibold text-sky-200">
            Агент ждёт ваш ответ
          </span>
          <span class="text-[10px] font-mono text-sky-300/70">
            {{ formatTimeShort(userInputRequest.createdAt) }}
          </span>
        </div>

        <p class="text-sm text-slate-200 whitespace-pre-wrap leading-relaxed">
          {{ userInputRequest.question }}
        </p>

        <div
          v-if="userInputRequest.options && userInputRequest.options.length > 0"
          class="flex flex-wrap gap-2"
        >
          <button
            v-for="(option, index) in userInputRequest.options"
            :key="`${index}-${option}`"
            type="button"
            :disabled="submittingInput"
            class="px-3 py-1.5 rounded-lg bg-slate-800 hover:bg-slate-700 border border-sky-500/30 text-xs text-slate-100 transition-all cursor-pointer disabled:opacity-50"
            @click="handleSubmitInput(option)"
          >
            {{ option }}
          </button>
        </div>

        <form class="flex items-center gap-2" @submit.prevent="handleSubmitInput()">
          <input
            v-model="userAnswer"
            type="text"
            placeholder="Введите ответ…"
            class="flex-1 px-3 py-2 rounded-xl bg-slate-950/90 border border-slate-700/80 text-xs text-white placeholder-slate-500 focus:outline-none focus:border-sky-500 focus:ring-2 focus:ring-sky-500/20"
          />
          <button
            type="submit"
            :disabled="!userAnswer.trim() || submittingInput"
            class="px-4 py-2 rounded-xl bg-sky-600 hover:bg-sky-500 disabled:opacity-50 text-xs font-medium text-white shrink-0 transition-all cursor-pointer disabled:cursor-not-allowed"
          >
            {{ submittingInput ? 'Отправка…' : 'Ответить' }}
          </button>
        </form>
      </div>
    </div>

    <!-- Input bar -->
    <form
      class="p-4 border-t border-slate-800/80 bg-slate-900/40 backdrop-blur-md flex items-center gap-2.5 shrink-0"
      @submit.prevent="handleSubmitMessage"
    >
      <input
        v-model="draft"
        type="text"
        :placeholder="placeholderText"
        class="flex-1 px-4 py-2.5 rounded-xl bg-slate-950/90 border border-slate-700/80 text-sm text-white placeholder-slate-500 focus:outline-none focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 transition-all shadow-inner"
      />
      <button
        type="submit"
        :disabled="!canSend"
        class="px-5 py-2.5 rounded-xl text-sm font-medium shrink-0 transition-all"
        :class="
          canSend
            ? 'bg-gradient-to-r from-indigo-600 to-violet-600 hover:from-indigo-500 hover:to-violet-500 text-white shadow-lg shadow-indigo-600/20 active:scale-95 cursor-pointer'
            : 'bg-slate-800/80 text-slate-500 cursor-not-allowed border border-slate-700/50'
        "
      >
        {{ sendingMessage ? '…' : 'Отправить' }}
      </button>
    </form>
  </div>
</template>
