<script setup lang="ts">
import { computed, shallowRef, useTemplateRef } from 'vue'
import ChatHeader from '@/components/ChatHeader.vue'
import ChatMessagesView from '@/components/ChatMessagesView.vue'
import ChatSidebar from '@/components/ChatSidebar.vue'
import JsonLogView from '@/components/JsonLogView.vue'
import NewChatModal from '@/components/NewChatModal.vue'
import ToastNotification from '@/components/ToastNotification.vue'
import { useProxyProfiles } from '@/composables/useProxyProfiles'
import { useTaskActions } from '@/composables/useTaskActions'
import { useTaskDetail, type ActiveViewTab } from '@/composables/useTaskDetail'
import { useTasksList } from '@/composables/useTasksList'
import { useToast } from '@/composables/useToast'
import type { CreateTaskPayload } from '@/types/controlPlane'

const viewTab = shallowRef<ActiveViewTab>('chat')
const modalOpen = shallowRef(false)
const modalTaskId = shallowRef<string | null>(null)
const modalServerError = shallowRef<string | null>(null)
const chatViewRef = useTemplateRef('chatView')

const toast = useToast()
const tasksList = useTasksList()
const taskDetail = useTaskDetail(tasksList.activeTaskId, viewTab)
const taskActions = useTaskActions()
const proxyProfiles = useProxyProfiles()

const modalActiveRun = computed(() =>
  modalTaskId.value !== null && tasksList.activeTaskId.value === modalTaskId.value
    ? taskDetail.activeRun.value
    : null,
)

const modalAuthRequest = computed(() =>
  modalTaskId.value !== null && tasksList.activeTaskId.value === modalTaskId.value
    ? taskDetail.latestAuthRequest.value
    : null,
)

function handleOpenNewChat() {
  modalTaskId.value = null
  modalServerError.value = null
  modalOpen.value = true
  void proxyProfiles.refresh()
}

function handleCloseModal() {
  modalOpen.value = false
  modalTaskId.value = null
  modalServerError.value = null
}

function handleSelectTask(taskId: string) {
  tasksList.selectTask(taskId)
}

async function handleCreateTask(payload: CreateTaskPayload) {
  modalServerError.value = null
  const { task, error } = await taskActions.create(payload)
  if (error || !task) {
    modalServerError.value = error ?? 'Не удалось создать задачу.'
    return
  }

  tasksList.selectTask(task.id)
  viewTab.value = 'chat'
  modalTaskId.value = task.id
  void tasksList.refresh({ silent: true })
  toast.show(`Чат «${task.title}» создан`, 'success')
}

async function handleSendMessage(content: string) {
  const id = tasksList.activeTaskId.value
  if (!id) return

  const { result, error } = await taskActions.sendMessage(id, content)
  if (error || !result) {
    toast.show(error ?? 'Не удалось отправить сообщение.', 'error')
    return
  }

  if (result.deliveredLive) {
    toast.show('Доставлено в активный под', 'success')
  } else if (result.requeuedForNewPod) {
    toast.show('Отправлено, запускается новый под на том же PVC', 'info')
  }

  chatViewRef.value?.clearDraft()
  await taskDetail.refreshNow()
  void tasksList.refresh({ silent: true })
}

async function handleSubmitAuthCode(payload: {
  taskId?: string
  requestId: string
  code: string
}) {
  const targetTaskId = payload.taskId ?? tasksList.activeTaskId.value
  if (!targetTaskId) return

  const { outcome, error } = await taskActions.sendAuthCode(
    targetTaskId,
    payload.requestId,
    payload.code,
  )

  if (outcome === 'ok') {
    toast.show('Код авторизации отправлен', 'success')
    if (modalOpen.value && modalTaskId.value === targetTaskId) {
      handleCloseModal()
    }
    await taskDetail.refreshNow()
    return
  }

  toast.show(error ?? 'Не удалось отправить код авторизации.', outcome === 'stale' ? 'info' : 'error')
  if (outcome === 'stale') {
    await taskDetail.refreshNow()
  }
}

async function handleSubmitUserInput(payload: {
  requestId: string
  answer: string
}) {
  const id = tasksList.activeTaskId.value
  if (!id) return

  const { outcome, error } = await taskActions.sendUserInput(
    id,
    payload.requestId,
    payload.answer,
  )

  if (outcome === 'ok') {
    toast.show('Ответ отправлен', 'success')
    chatViewRef.value?.clearUserAnswer()
    await taskDetail.refreshNow()
    return
  }

  toast.show(error ?? 'Не удалось отправить ответ.', outcome === 'stale' ? 'info' : 'error')
  if (outcome === 'stale') {
    await taskDetail.refreshNow()
  }
}

async function handleStopPod() {
  const id = tasksList.activeTaskId.value
  if (!id) return

  const { outcome, error } = await taskActions.stopPod(id)
  if (outcome === 'ok') {
    toast.show('Остановка сессии запрошена (PVC сохранится)', 'info')
  } else {
    toast.show(error ?? 'Не удалось остановить сессию.', outcome === 'stale' ? 'info' : 'error')
  }

  await taskDetail.refreshNow()
  void tasksList.refresh({ silent: true })
}

function handleCopied(ok: boolean) {
  toast.show(ok ? 'Скопировано в буфер обмена' : 'Не удалось скопировать', ok ? 'success' : 'error')
}
</script>

<template>
  <div class="h-full overflow-hidden flex flex-col md:flex-row">
    <ChatSidebar
      :tasks="tasksList.tasks.value"
      :active-task-id="tasksList.activeTaskId.value"
      :loading="tasksList.loading.value"
      :initialized="tasksList.initialized.value"
      :error="tasksList.error.value"
      @select="handleSelectTask"
      @new-chat="handleOpenNewChat"
      @retry="tasksList.refresh()"
    />

    <main
      class="flex-1 flex flex-col min-w-0 bg-[radial-gradient(ellipse_at_top_right,_var(--tw-gradient-stops))] from-indigo-950/20 via-slate-950 to-slate-950"
    >
      <ChatHeader
        :details="taskDetail.chatDetails.value"
        :active-run="taskDetail.activeRun.value"
        :latest-run="taskDetail.latestRun.value"
        :view-tab="viewTab"
        :stopping-pod="taskActions.stoppingPod.value"
        @change-tab="viewTab = $event"
        @stop-pod="handleStopPod"
      />

      <!-- Empty state -->
      <div
        v-if="!tasksList.activeTaskId.value"
        class="flex-1 flex flex-col items-center justify-center p-8 text-center gap-4"
      >
        <div
          class="w-12 h-12 rounded-2xl bg-slate-900 border border-slate-800 flex items-center justify-center text-slate-500"
        >
          <svg
            class="w-6 h-6"
            fill="none"
            stroke="currentColor"
            stroke-width="1.5"
            viewBox="0 0 24 24"
          >
            <path
              stroke-linecap="round"
              stroke-linejoin="round"
              d="M8 10h.01M12 10h.01M16 10h.01M9 16H5a2 2 0 01-2-2V6a2 2 0 012-2h14a2 2 0 012 2v8a2 2 0 01-2 2h-5l-5 5v-5z"
            />
          </svg>
        </div>
        <div class="space-y-1">
          <h2 class="text-sm font-semibold text-slate-200">
            Нет активного чата
          </h2>
          <p class="text-xs text-slate-500 max-w-xs">
            Создайте новую задачу для агента или выберите чат в списке слева.
          </p>
        </div>
        <button
          type="button"
          class="px-4 py-2 rounded-xl bg-gradient-to-r from-indigo-600 to-violet-600 hover:from-indigo-500 hover:to-violet-500 text-xs font-medium text-white shadow-md shadow-indigo-600/25 transition-all active:scale-95 cursor-pointer"
          @click="handleOpenNewChat"
        >
          + Новый чат
        </button>
      </div>

      <!-- Loading state -->
      <div
        v-else-if="taskDetail.loading.value && !taskDetail.chatDetails.value"
        class="flex-1 flex items-center justify-center text-xs text-slate-500 font-mono"
      >
        Загрузка чата…
      </div>

      <!-- Chat view -->
      <ChatMessagesView
        v-else-if="viewTab === 'chat' && taskDetail.chatDetails.value"
        ref="chatView"
        :task-id="tasksList.activeTaskId.value"
        :messages="taskDetail.chatDetails.value.messages"
        :is-session-active="taskDetail.isSessionActive.value"
        :sending-message="taskActions.sendingMessage.value"
        :submitting-auth="taskActions.submittingAuth.value"
        :submitting-input="taskActions.submittingInput.value"
        :auth-request="taskDetail.latestAuthRequest.value"
        :user-input-request="taskDetail.latestUserInputRequest.value"
        :error="taskDetail.error.value"
        @send-message="handleSendMessage"
        @submit-auth-code="handleSubmitAuthCode($event)"
        @submit-user-input="handleSubmitUserInput($event)"
        @copied="handleCopied"
      />

      <!-- JSON log view -->
      <JsonLogView
        v-else-if="viewTab === 'log'"
        :details="taskDetail.logDetails.value"
        :loading="taskDetail.loadingLogs.value"
        :error="taskDetail.logError.value"
        @copied="handleCopied"
      />
    </main>

    <NewChatModal
      :open="modalOpen"
      :creating="taskActions.creating.value"
      :submitting-auth="taskActions.submittingAuth.value"
      :proxy-profiles="proxyProfiles.enabledProfiles.value"
      :profiles-loading="proxyProfiles.loading.value"
      :profiles-error="proxyProfiles.error.value"
      :created-task-id="modalTaskId"
      :active-run="modalActiveRun"
      :auth-request="modalAuthRequest"
      :server-error="modalServerError"
      @close="handleCloseModal"
      @create-task="handleCreateTask"
      @submit-auth-code="handleSubmitAuthCode($event)"
      @copied="handleCopied"
    />

    <ToastNotification
      :message="toast.message.value"
      :tone="toast.tone.value"
    />
  </div>
</template>
