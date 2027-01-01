import { readonly, shallowRef } from 'vue'
import {
  ApiError,
  cancelTask,
  createTask,
  sendTaskMessage,
  submitAuthCode,
} from '@/api/controlPlaneApi'
import type {
  CreateTaskPayload,
  CreateTaskResponse,
  SendUserMessageResult,
} from '@/types/controlPlane'

export type SubmitOutcome = 'ok' | 'stale' | 'error'

export function useTaskActions() {
  const creating = shallowRef(false)
  const sendingMessage = shallowRef(false)
  const submittingAuth = shallowRef(false)
  const stoppingPod = shallowRef(false)

  async function create(
    payload: CreateTaskPayload,
  ): Promise<{ task: CreateTaskResponse | null; error: string | null }> {
    creating.value = true
    try {
      const task = await createTask(payload)
      return { task, error: null }
    } catch (cause) {
      return {
        task: null,
        error:
          cause instanceof Error ? cause.message : 'Не удалось создать задачу.',
      }
    } finally {
      creating.value = false
    }
  }

  async function sendMessage(
    taskId: string,
    content: string,
  ): Promise<{ result: SendUserMessageResult | null; error: string | null }> {
    sendingMessage.value = true
    try {
      const result = await sendTaskMessage(taskId, content)
      return { result, error: null }
    } catch (cause) {
      return {
        result: null,
        error:
          cause instanceof Error ? cause.message : 'Не удалось отправить сообщение.',
      }
    } finally {
      sendingMessage.value = false
    }
  }

  async function sendAuthCode(
    taskId: string,
    requestId: string,
    code: string,
  ): Promise<{ outcome: SubmitOutcome; error: string | null }> {
    submittingAuth.value = true
    try {
      await submitAuthCode(taskId, requestId, code)
      return { outcome: 'ok', error: null }
    } catch (cause) {
      if (cause instanceof ApiError && cause.status === 409) {
        return {
          outcome: 'stale',
          error: 'Запрос авторизации уже неактуален, состояние обновлено.',
        }
      }
      return {
        outcome: 'error',
        error:
          cause instanceof Error ? cause.message : 'Не удалось отправить код авторизации.',
      }
    } finally {
      submittingAuth.value = false
    }
  }

  async function stopPod(
    taskId: string,
  ): Promise<{ outcome: SubmitOutcome; error: string | null }> {
    stoppingPod.value = true
    try {
      await cancelTask(taskId)
      return { outcome: 'ok', error: null }
    } catch (cause) {
      if (cause instanceof ApiError && cause.status === 409) {
        return {
          outcome: 'stale',
          error: 'Задача не найдена или уже завершена, состояние обновлено.',
        }
      }
      return {
        outcome: 'error',
        error:
          cause instanceof Error ? cause.message : 'Не удалось остановить сессию.',
      }
    } finally {
      stoppingPod.value = false
    }
  }

  return {
    creating: readonly(creating),
    sendingMessage: readonly(sendingMessage),
    submittingAuth: readonly(submittingAuth),
    stoppingPod: readonly(stoppingPod),
    create,
    sendMessage,
    sendAuthCode,
    stopPod,
  }
}
