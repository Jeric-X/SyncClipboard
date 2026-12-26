<script setup lang="ts">
import { nextTick, ref, shallowRef } from 'vue'
import { useI18n } from 'vue-i18n'
import { useRouter } from 'vue-router'
import StorageView from './StorageView.vue'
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
const { pageSignal, endSession, busy, activeAction, submit, notice } = useSession()
const signal = pageSignal()
const users = shallowRef<AdminUser[]>()
const loading = ref(false)
const loadError = ref<Message>()
const result = ref<Message>()
let poll: ReturnType<typeof setTimeout> | undefined
const expanded = ref<string>()

const actions = {
  resetUser: 'reset-password',
  disableUser: 'disable',
  enableUser: 'enable',
  deleteUser: '',
}
type Operation = { kind: 'createUser' } | { kind: keyof typeof actions; target: AdminUser }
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
  if (!list.some(user => user.userId === expanded.value && user.state !== 'deleting'))
    expanded.value = undefined
  if (list.some(user => user.state === 'deleting' && !user.deletionFailed)) {
    poll = setTimeout(refresh, 3000)
  }
}

async function refresh() {
  if (signal.aborted || loading.value) return
  clearTimeout(poll)
  loading.value = true
  loadError.value = undefined
  try {
    const { status, data } = await listUsers(signal)
    if (signal.aborted || lostAccess(status)) return
    users.value = data
    if (!data) loadError.value = 'listFailed'
    else trackDeletion(data)
  } catch (error) {
    if (signal.aborted) return
    users.value = undefined
    loadError.value = requestError(error)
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
  const path = 'admin/users'
  if (action.kind === 'createUser') return request(signal, path, 'POST', { userName: draft.value })
  const target = path + '/' + encodeURIComponent(action.target.userId)
  const suffix = actions[action.kind]
  return request(
    signal,
    suffix ? target + '/' + suffix : target,
    suffix ? 'POST' : 'DELETE',
    undefined,
    action.target.revision,
  )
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
      <button :disabled="busy || loading" :aria-busy="loading && !!users" @click="refresh">
        {{ t('refreshUsers') }}
      </button>
      <button class="action" :disabled="busy || loading || !users" @click="open({ kind: 'createUser' })">
        {{ t('createUser') }}
      </button>
    </div>
    <p v-if="notice" role="alert" class="status">{{ t(notice) }}</p>
    <p v-if="result" role="alert" class="status">{{ t(result) }}</p>
    <p v-if="loadError" role="alert" class="status">{{ t(loadError) }}</p>
    <p v-else-if="loading && !users" class="loading" role="status">{{ t('loadingUsers') }}</p>
    <ul v-if="users">
      <li v-for="user in users" :key="user.userId">
        <div>
          <bdi class="name">{{ user.userName }}</bdi>
          <small class="identifier">{{ user.userId }}</small>
          <small v-if="user.isOwner">{{ t('owner') }}</small>
          <small v-else-if="user.deletionFailed" class="danger">{{ t('cleanupFailed') }}</small>
          <small v-else-if="user.state === 'deleting'" class="loading">{{ t('deleting') }}</small>
          <small v-else-if="user.state === 'disabled' || !user.passwordChangeRequired">{{
            t(user.state)
          }}</small>
          <small v-if="user.passwordChangeRequired && user.state !== 'deleting'">{{
            t('pendingPassword')
          }}</small>
        </div>
        <button
          v-if="user.state !== 'deleting'"
          class="quota"
          :aria-expanded="expanded === user.userId"
          :disabled="busy || loading"
          @click="expanded = expanded === user.userId ? undefined : user.userId"
        >
          {{ t('accountQuota') }}
          <svg aria-hidden="true" viewBox="0 0 24 24"><path d="m6 9 6 6 6-6" /></svg>
        </button>
        <fieldset
          v-if="!user.isOwner"
          :disabled="busy || loading"
          :aria-label="user.userName + ' · ' + user.userId"
        >
          <template v-if="user.state === 'enabled'">
            <button @click="open({ kind: 'resetUser', target: user })">{{ t('resetUser') }}</button>
            <button class="danger" @click="open({ kind: 'disableUser', target: user })">
              {{ t('disableUser') }}
            </button>
          </template>
          <button v-if="user.state === 'disabled'" @click="open({ kind: 'enableUser', target: user })">
            {{ t('enableUser') }}
          </button>
          <button
            v-if="user.state === 'disabled' || user.deletionFailed"
            class="danger"
            @click="open({ kind: 'deleteUser', target: user })"
          >
            {{ t(user.deletionFailed ? 'retryCleanup' : 'deleteUser') }}
          </button>
        </fieldset>
        <StorageView
          v-if="expanded === user.userId && user.state !== 'deleting'"
          :key="user.revision"
          :target="user"
          @forbidden="lostAccess(403)"
        />
      </li>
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
              :aria-label="t('userName')"
              :placeholder="t('userName')"
              autofocus
              autocomplete="off"
              autocapitalize="none"
              spellcheck="false"
              @input="validation = undefined"
            />
            <p v-if="validation" role="alert" class="status">{{ t(validation, { limit: 64 }) }}</p>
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
li,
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
li button:not(.action):hover {
  background: var(--surface);
}
.toolbar .action {
  padding-inline: 12px;
  margin: 0;
  width: auto;
}
ul {
  list-style: none;
  padding: 0 20px;
  border-radius: 18px;
  background: var(--panel);
  margin: 24px 0 0;
}
li {
  padding: 16px 0;
}
li + li {
  border-top: 1px solid var(--line);
}
li > .storage {
  width: 100%;
  background: var(--surface);
  padding: 0 16px 16px;
  border-radius: 14px;
}
.quota {
  color: var(--blue);
  gap: 4px;
}
.quota svg {
  width: 16px;
  height: 16px;
}
.quota[aria-expanded='true'] svg {
  transform: rotate(180deg);
}
li > div {
  flex: 1 1 140px;
  min-width: 0;
}
.name {
  font-weight: 650;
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
small:not(.identifier) + small::before {
  content: ' · ';
}
.danger {
  color: var(--error);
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
fieldset p {
  width: 100%;
}
</style>
