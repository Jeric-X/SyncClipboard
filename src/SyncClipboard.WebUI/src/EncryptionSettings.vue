<script setup lang="ts">
import { computed, nextTick, reactive, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import type { Message } from './preferences'
import { request, requestError, useSession } from './session'

type Mode = { enabled: boolean; awaitingInitialization: boolean; issue: 'pending' | 'invalid' | null }
const endpoint = 'account/encryption'
const { t } = useI18n()
const { account, busy, endSession, pageSignal, submit, toast } = useSession()
const signal = pageSignal()
const mode = ref<Mode>()
const status = computed(() => {
  if (mode.value?.issue === 'pending') return 'encryptionPending'
  if (mode.value?.issue === 'invalid') return 'encryptionInvalid'
  if (mode.value?.awaitingInitialization) return 'encryptionWaiting'
  return mode.value?.enabled ? 'encryptionOn' : 'encryptionOff'
})
const resetHint = computed(() => (mode.value?.enabled ? 'encryptionResetOn' : 'encryptionResetOff'))
const actions = reactive({
  enableEncryption: { hint: 'encryptionEnableHint', confirm: 'confirmEnable' },
  disableEncryption: { hint: 'encryptionDisableHint', confirm: 'confirmDisable' },
  resetEncryption: { hint: 'encryptionResetHint', confirm: 'confirmReset' },
  resetConfig: { hint: resetHint, confirm: 'confirmReset' },
} as const)
type Action = keyof typeof actions
const availableActions = computed<Action[]>(() => {
  if (!mode.value) return []
  if (mode.value.issue) return ['resetConfig']
  if (!mode.value.enabled) return ['enableEncryption']
  return mode.value.awaitingInitialization ? ['disableEncryption'] : ['resetEncryption', 'disableEncryption']
})
const loading = ref(false)
const error = ref<Message>()
const result = ref<Message>()
const dialog = ref<HTMLDialogElement>()
const action = ref<Action>()
const password = ref('')
const validation = ref<Message>()
let poll: ReturnType<typeof setTimeout> | undefined

function validMode(value: unknown): value is Mode {
  const current = value as Partial<Mode> | null
  if (typeof current?.enabled !== 'boolean' || typeof current.awaitingInitialization !== 'boolean')
    return false
  switch (current.issue) {
    case null:
      return !current.awaitingInitialization || current.enabled
    case 'pending':
      return !current.awaitingInitialization
    case 'invalid':
      return current.enabled && !current.awaitingInitialization
    default:
      return false
  }
}

function trackSetup() {
  clearTimeout(poll)
  if (mode.value?.awaitingInitialization && !signal.aborted) poll = setTimeout(refresh, 10000)
}

async function refresh(manual = false) {
  if (signal.aborted || loading.value || action.value) return
  clearTimeout(poll)
  loading.value = true
  if (manual) result.value = undefined
  error.value = undefined
  try {
    const response = await request(signal, endpoint)
    if (signal.aborted) return
    if (response.status === 401) return endSession('expired')
    if (response.ok && validMode(response.data)) {
      mode.value = response.data
      if (manual) toast.value = { message: 'encryptionRefreshed', role: 'status' }
      trackSetup()
    } else {
      mode.value = undefined
      error.value = 'encryptionUnavailable'
    }
  } catch (cause) {
    if (signal.aborted) return
    mode.value = undefined
    error.value = requestError(cause)
  } finally {
    if (!signal.aborted) loading.value = false
  }
}

async function open(kind: Action) {
  if (signal.aborted || loading.value || busy.value || !mode.value) return
  clearTimeout(poll)
  result.value = undefined
  action.value = kind
  await nextTick()
  if (!signal.aborted) dialog.value?.showModal()
}

function close() {
  dialog.value?.close()
  action.value = undefined
  password.value = ''
  validation.value = undefined
}

function cancel() {
  if (busy.value) return
  close()
  trackSetup()
}

function save(kind: Action) {
  if (kind !== action.value || !mode.value || !password.value || signal.aborted) return
  if (!availableActions.value.includes(kind)) return
  const reset = kind === 'resetEncryption' || kind === 'resetConfig'
  const enabled = reset ? mode.value.enabled : kind === 'enableEncryption'
  const change = {
    currentPassword: password.value,
    enabled: reset ? undefined : enabled,
  }
  void submit('changeEncryption', async () => {
    password.value = ''
    validation.value = undefined
    try {
      const response = await request(signal, reset ? endpoint + '/reset' : endpoint, 'POST', change)
      if (signal.aborted) return
      if (response.status === 401) return endSession('expired')
      if (response.status === 429 || response.data?.code === 'incorrect_current_password') {
        validation.value = response.status === 429 ? 'tooManyAttempts' : 'wrongPassword'
        return
      }
      if (
        response.ok &&
        validMode(response.data) &&
        response.data.issue === null &&
        response.data.enabled === enabled &&
        response.data.awaitingInitialization === enabled
      ) {
        close()
        mode.value = response.data
        if (reset) {
          toast.value = {
            message: kind === 'resetConfig' ? 'encryptionConfigResetDone' : 'encryptionResetDone',
            role: 'status',
          }
        }
        trackSetup()
        return
      }
      result.value =
        response.status === 409 && response.data?.code === 'encryption_changed'
          ? 'encryptionUnchanged'
          : 'encryptionUnconfirmed'
    } catch (cause) {
      if (signal.aborted) return
      result.value = requestError(cause) === 'timeout' ? 'encryptionTimeout' : 'encryptionUnconfirmed'
    }
    // A lost response may hide a committed reset. Only repeat the read.
    close()
    mode.value = undefined
    await refresh()
  })
}

signal.addEventListener(
  'abort',
  () => {
    clearTimeout(poll)
    close()
  },
  { once: true },
)
void refresh()
</script>

<template>
  <section class="encryption" aria-labelledby="encryption-title">
    <div class="heading">
      <svg aria-hidden="true"><use href="#lock" /></svg>
      <h2 id="encryption-title">{{ t('encryption') }}</h2>
      <span v-if="mode" role="status" :class="status">{{ t(status) }}</span>
      <button
        type="button"
        class="refresh"
        :aria-label="t('refreshUsers')"
        :title="t('refreshUsers')"
        :aria-busy="loading"
        :disabled="busy || loading"
        @click="refresh(true)"
      >
        <svg v-if="!loading" aria-hidden="true" viewBox="0 0 24 24">
          <path d="M20 11a8 8 0 1 0-1.5 6M20 4v7h-7" />
        </svg>
      </button>
    </div>
    <p v-if="result" role="alert">{{ t(result) }}</p>
    <p v-if="error" role="alert">{{ t(error) }}</p>
    <template v-if="mode">
      <template v-if="mode.issue">
        <p>{{ t(mode.issue === 'pending' ? 'encryptionPendingHint' : 'encryptionInvalidHint') }}</p>
        <p>{{ t(resetHint) }}</p>
      </template>
      <template v-else-if="mode.awaitingInitialization">
        <p>{{ t('encryptionSetup') }}</p>
        <ol>
          <li>{{ t('encryptionFirstDevice') }}</li>
          <li>{{ t('encryptionOtherDevices') }}</li>
        </ol>
      </template>
      <p v-else>{{ t(mode.enabled ? 'encryptionOnHint' : 'encryptionOffHint') }}</p>
      <div class="actions">
        <button
          v-for="kind in availableActions"
          :key="kind"
          type="button"
          :class="{ action: kind === 'enableEncryption' }"
          :disabled="busy || loading"
          @click="open(kind)"
        >
          {{ t(kind) }}
        </button>
      </div>
    </template>
    <dialog
      ref="dialog"
      aria-labelledby="encryption-operation"
      aria-describedby="encryption-warning"
      @cancel.prevent="cancel"
    >
      <form v-if="action" method="post" @submit.prevent="save(action)">
        <h2 id="encryption-operation">{{ t(action) }}</h2>
        <bdi>{{ account?.userName }}</bdi>
        <p id="encryption-warning">{{ t('encryptionDelete') }}</p>
        <p>{{ t('encryptionLocalCopies') }}</p>
        <p>{{ t(actions[action].hint) }}</p>
        <fieldset :disabled="busy">
          <input type="hidden" autocomplete="username" :value="account?.userName" />
          <label>
            {{ t('confirmLoginPassword') }}
            <input
              v-model="password"
              type="password"
              autocomplete="current-password"
              autofocus
              required
              @input="validation = undefined"
            />
          </label>
          <p v-if="validation" role="alert">{{ t(validation) }}</p>
          <div class="actions">
            <button type="button" @click="cancel">{{ t('cancel') }}</button>
            <button type="submit" class="action" :aria-busy="busy" :disabled="!password || busy">
              {{ t(actions[action].confirm) }}
            </button>
          </div>
        </fieldset>
      </form>
    </dialog>
  </section>
</template>

<style scoped>
.encryption {
  margin-top: 16px;
  padding: 14px 20px 18px;
  border: 1px solid var(--line);
  border-radius: 18px;
}
.heading,
.actions {
  display: flex;
  align-items: center;
  gap: 10px;
}
.heading > svg {
  color: var(--blue);
}
h2 {
  margin: 0;
  font-size: 17px;
  line-height: 1.3;
}
.heading span {
  font-size: 13px;
  font-weight: 600;
  padding: 4px 10px;
  background: var(--panel);
  color: var(--secondary);
  border-radius: 24px;
  flex: none;
}
.heading .encryptionOn {
  color: light-dark(#166044, #79e3bd);
  background: light-dark(#e6f6ed, #173c32);
}
.heading .encryptionWaiting,
.heading .encryptionPending,
.heading .encryptionInvalid {
  color: light-dark(#854701, #ffd38b);
  background: light-dark(#fff2d7, #4a371b);
}
.actions {
  flex-wrap: wrap;
  margin-top: 16px;
}
button {
  min-height: 40px;
  padding: 8px 16px;
  font-size: 14px;
  font-weight: 600;
}
button:not(.action) {
  color: var(--muted);
  background: var(--panel);
}
button.refresh {
  margin-left: auto;
  background: transparent;
  width: 40px;
  flex: none;
}
.refresh:hover {
  background: var(--panel);
}
.encryption .action {
  margin: 0;
  width: auto;
}
ol {
  color: var(--secondary);
  font-size: 14px;
  margin: 8px 0 0;
  padding-left: 20px;
}
li + li {
  margin-top: 6px;
}
[role='alert'],
#encryption-warning {
  color: var(--error);
}
dialog {
  background: var(--surface);
  color: var(--text);
  border: none;
  padding: 24px;
  width: min(480px, 100% - 32px);
  border-radius: 22px;
  max-height: calc(100dvh - 32px);
}
dialog::backdrop {
  background: rgb(0 0 0 / 38%);
}
form {
  margin: 0;
}
dialog h2 {
  font-size: 22px;
}
bdi {
  display: block;
  margin-top: 6px;
  font-weight: 600;
  overflow-wrap: anywhere;
}
dialog .actions {
  justify-content: flex-end;
}
dialog .action {
  background: #ba2525;
}
fieldset {
  margin-top: 20px;
}
label {
  font-size: 14px;
  font-weight: 600;
}
input {
  display: block;
  margin-top: 8px;
  background: var(--panel);
  padding: 14px;
  border-radius: 12px;
  width: 100%;
  font-size: 16px;
  font-weight: 400;
}
@media (max-width: 420px) {
  .heading {
    display: grid;
    grid-template-columns: 1fr auto;
    gap: 4px;
  }
  .heading span {
    justify-self: start;
  }
  .heading .refresh {
    grid-column: 2;
    grid-row: 1;
  }
  .heading > svg {
    display: none;
  }
  .encryption {
    padding-inline: 14px;
  }
  .actions button {
    flex: 1 1 auto;
  }
}
</style>
