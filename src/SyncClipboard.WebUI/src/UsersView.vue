<script setup lang="ts">
import { nextTick, ref, shallowRef } from 'vue'
import { useI18n } from 'vue-i18n'
import FormFeedback from './FormFeedback.vue'
import { useRouter } from 'vue-router'
import UserRow from './UserRow.vue'
import type { Message } from './preferences'
import {
  isAdminUser,
  listUsers,
  request,
  requestError,
  useSession,
  validNewUserName,
  type AdminUser,
} from './session'

const { t } = useI18n()
const router = useRouter()
const { pageSignal, endSession, busy, activeAction, submit, notice, toast } = useSession()
const signal = pageSignal()
const users = shallowRef<AdminUser[]>()
const loading = ref(false)
const loadError = ref<Message>()
const result = ref<Message>()
let listStale = false
let poll: ReturnType<typeof setTimeout> | undefined

type Operation =
  | { kind: 'createUser' }
  | { kind: 'resetUser' | 'disableUser' | 'enableUser' | 'deleteUser'; target: AdminUser }
const dialog = ref<HTMLDialogElement>()
const operation = shallowRef<Operation>()
const draft = ref('')
const validation = ref<Message>()
const temporary = shallowRef<{ user: AdminUser; password: string }>()

function dismiss() {
  dialog.value?.close()
  operation.value = undefined
  temporary.value = undefined
  draft.value = ''
  validation.value = undefined
}

signal.addEventListener('abort', () => {
  clearTimeout(poll)
  dismiss()
  users.value = undefined
})

function lostAccess(status: number) {
  if (status !== 401 && status !== 403) return false
  dismiss()
  users.value = undefined
  if (status === 401) void endSession('expired')
  else void router.replace({ name: 'history' })
  return true
}

function trackDeletion(list: AdminUser[]) {
  if (list.some(user => user.state === 'deleting' && !user.deletionFailed)) {
    poll = setTimeout(refresh, 3000)
  }
}

function listUnavailable(message: Message) {
  if (!users.value) {
    loadError.value = message
    return
  }
  // Keep the last good rows and any open quota draft during a transient outage.
  if (!listStale) toast.value = { message: 'listStale', role: 'alert' }
  listStale = true
  trackDeletion(users.value)
}

async function refresh() {
  if (signal.aborted || loading.value) return
  clearTimeout(poll)
  loading.value = true
  loadError.value = undefined
  try {
    const { status, data } = await listUsers(signal)
    if (signal.aborted || lostAccess(status)) return
    if (status >= 500) return listUnavailable('listFailed')
    listStale = false
    if (toast.value?.message === 'listStale') toast.value = undefined
    users.value = data
    if (!data) loadError.value = 'listFailed'
    else trackDeletion(data)
  } catch (error) {
    if (signal.aborted) return
    listUnavailable(requestError(error))
  } finally {
    if (!signal.aborted) loading.value = false
  }
}

async function open(action: Operation) {
  if (signal.aborted || loading.value || busy.value) return
  clearTimeout(poll)
  result.value = undefined
  operation.value = action
  await nextTick()
  if (!signal.aborted) dialog.value?.showModal()
}

function cancel() {
  if (busy.value) return
  dismiss()
  if (users.value?.some(user => user.state === 'deleting' && !user.deletionFailed)) void refresh()
}

function write(action: Operation) {
  if (action.kind === 'createUser') return request(signal, 'users', 'POST', { userName: draft.value })
  const { userId, revision } = action.target
  const path = 'users/' + encodeURIComponent(userId)
  if (action.kind === 'resetUser')
    return request(signal, path + '/reset-password', 'POST', undefined, revision)
  if (action.kind === 'deleteUser') return request(signal, path, 'DELETE', undefined, revision)
  const state = action.kind === 'disableUser' ? 'disabled' : 'enabled'
  return request(signal, path, 'PATCH', { state }, revision)
}

function confirm(action: Operation) {
  if (signal.aborted || busy.value) return
  if (action.kind === 'createUser') {
    if (Array.from(draft.value).length > 64) validation.value = 'nameLimit'
    else if (!validNewUserName(draft.value)) validation.value = 'invalidUserName'
    if (validation.value) return
  }
  void submit('manageUser', async () => {
    try {
      const { status, data } = await write(action)
      if (signal.aborted || lostAccess(status)) return
      if (action.kind === 'createUser' && (status === 400 || status === 409)) {
        validation.value = status === 409 ? 'userTaken' : 'rejectedUserName'
        return
      }
      if ([404, 409, 412, 428].includes(status)) result.value = 'userChanged'
      else if (status >= 500) result.value = 'userUnknown'
      else if (status >= 400) result.value = 'userFailed'
      else if (action.kind === 'createUser' || action.kind === 'resetUser') {
        if (isAdminUser(data?.user) && typeof data.temporaryPassword === 'string' && data.temporaryPassword) {
          operation.value = undefined
          temporary.value = { user: data.user, password: data.temporaryPassword }
          await nextTick()
          if (signal.aborted) return
          dialog.value?.querySelector('button')?.focus()
        } else result.value = 'userUnknown'
      } else if (status !== 204 && !(action.kind === 'deleteUser' && status === 202))
        result.value = 'userUnknown'
    } catch (error) {
      if (signal.aborted) return
      result.value = requestError(error) === 'timeout' ? 'userTimeout' : 'userUnknown'
    }
    // A lost response may hide a committed operation. Only repeat the read.
    if (!temporary.value) dismiss()
    void refresh()
  })
}

void refresh()
</script>

<template>
  <section>
    <div class="toolbar">
      <h1>{{ t('users') }}</h1>
      <button class="action" :disabled="busy || loading || !users" @click="open({ kind: 'createUser' })">
        {{ t('createUser') }}
      </button>
    </div>
    <p v-if="notice" role="alert" class="status">{{ t(notice) }}</p>
    <p v-if="result" role="alert" class="status">{{ t(result) }}</p>
    <p v-if="loadError" role="alert" class="status">{{ t(loadError) }}</p>
    <p v-else-if="loading && !users" class="loading" role="status">{{ t('loadingUsers') }}</p>
    <ul v-if="users">
      <UserRow
        v-for="user in users"
        :key="user.userId + ':' + user.revision"
        :user="user"
        :disabled="busy || loading"
        @manage="open({ kind: $event, target: user })"
        @forbidden="lostAccess(403)"
      />
    </ul>
    <dialog
      ref="dialog"
      aria-labelledby="user-action"
      aria-describedby="user-detail"
      @cancel.prevent="cancel"
    >
      <template v-if="temporary">
        <h2 id="user-action">{{ t('temporaryPassword') }}</h2>
        <bdi>{{ temporary.user.userName }}</bdi>
        <small class="identifier">{{ temporary.user.userId }}</small>
        <code>{{ temporary.password }}</code>
        <p id="user-detail">{{ t('temporaryHint') }}</p>
        <button class="action" @click="cancel">{{ t('close') }}</button>
      </template>
      <form v-else-if="operation" method="post" novalidate @submit.prevent="confirm(operation)">
        <h2 id="user-action">{{ t(operation.kind) }}</h2>
        <template v-if="operation.kind !== 'createUser'">
          <bdi>{{ operation.target.userName }}</bdi>
          <small class="identifier">{{ operation.target.userId }}</small>
        </template>
        <p id="user-detail">{{ t(`${operation.kind}Hint`) }}</p>
        <fieldset :disabled="busy">
          <template v-if="operation.kind === 'createUser'">
            <input
              v-model="draft"
              :aria-invalid="!!validation"
              aria-describedby="create-feedback"
              :aria-label="t('userName')"
              :placeholder="t('userName')"
              autofocus
              autocomplete="off"
              autocapitalize="none"
              spellcheck="false"
              @input="validation = undefined"
            />
            <FormFeedback
              id="create-feedback"
              :reserve="['nameLimit', 'invalidUserName', 'userTaken', 'rejectedUserName']"
            >
              <span v-if="validation" role="alert">{{ t(validation, { limit: 64 }) }}</span>
            </FormFeedback>
          </template>
          <button type="button" :autofocus="operation.kind !== 'createUser'" @click="cancel">
            {{ t('cancel') }}
          </button>
          <button
            class="action"
            :aria-busy="activeAction === 'manageUser'"
            :class="{ destructive: operation.kind !== 'createUser' && operation.kind !== 'enableUser' }"
          >
            {{ t(operation.kind) }}
          </button>
        </fieldset>
      </form>
    </dialog>
  </section>
</template>

<style scoped>
.toolbar,
fieldset {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}
h1 {
  flex: auto;
}
button:where(:not(.action)) {
  padding: 8px 12px;
  font-weight: 600;
  color: var(--muted);
}
.toolbar .action {
  padding-inline: 12px;
  margin: 0;
  width: auto;
}
ul {
  list-style: none;
  padding: 0 clamp(12px, 3vw, 20px);
  border-radius: 18px;
  background: var(--panel);
  margin: 24px 0 0;
}
bdi {
  display: block;
  white-space: break-spaces;
  overflow-wrap: anywhere;
}
.identifier {
  display: block;
  overflow-wrap: anywhere;
  margin: 2px 0;
}
.destructive {
  background: #ba2525;
}
dialog {
  color: var(--text);
  background: var(--surface);
  border: 0;
  border-radius: 22px;
  padding: 24px;
  width: min(440px, 100% - 32px);
  max-height: calc(100dvh - 32px);
}
dialog::backdrop {
  background: rgb(0 0 0 / 38%);
}
form {
  margin: 0;
}
h2 {
  margin: 0 0 12px;
  font-size: 22px;
}
dialog fieldset {
  justify-content: flex-end;
  margin-top: 20px;
}
dialog .action {
  width: auto;
  margin: 0;
}
dialog > .action {
  margin: 20px 0 0 auto;
}
input,
code {
  display: block;
  padding: 14px;
  width: 100%;
  border-radius: 12px;
  background: var(--panel);
}
code {
  margin-top: 12px;
  user-select: all;
  overflow-wrap: anywhere;
}
fieldset .feedback {
  margin: 0;
}
</style>
