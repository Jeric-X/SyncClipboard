<script setup lang="ts">
import { SwitchRoot, SwitchThumb } from 'reka-ui'
import { computed, ref, shallowRef, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import FormFeedback from './FormFeedback.vue'
import QuantityInput from './QuantityInput.vue'
import SaveActions from './SaveActions.vue'
import type { Message } from './preferences'
import { request, requestError, useSession } from './session'

interface HistorySettings {
  maxSavedHistoryCount: number
  historyRetentionMinutes: number
  protectTaggedRecords: boolean
  protectTitledRecords: boolean
}

function isUInt(n: unknown) {
  return typeof n === 'number' && Number.isInteger(n) && n >= 0 && n <= 0xffffffff
}

function isHistorySettings(value: unknown): value is HistorySettings {
  const settings = value as Partial<HistorySettings> | null
  return (
    !!settings &&
    isUInt(settings.maxSavedHistoryCount) &&
    isUInt(settings.historyRetentionMinutes) &&
    typeof settings.protectTaggedRecords === 'boolean' &&
    typeof settings.protectTitledRecords === 'boolean'
  )
}

const { t } = useI18n()
const { busy, savingHistory, historyDirty, saveUnconfirmed, submit, activeAction, pageSignal, endSession } =
  useSession()
const historyPath = 'account/history-settings'
const historySettings = shallowRef<HistorySettings>()
const historyError = ref<Message>()
const day = 1440
const units = computed(() => [
  { value: 1, label: t('minutes') },
  { value: 60, label: t('hours') },
  { value: day, label: t('days') },
])

function edit(settings: HistorySettings) {
  const minutes = settings.historyRetentionMinutes
  const unit = minutes % day === 0 ? day : minutes % 60 === 0 ? 60 : 1
  return {
    count: String(settings.maxSavedHistoryCount),
    duration: String(minutes / unit),
    unit,
    tagged: settings.protectTaggedRecords,
    titled: settings.protectTitledRecords,
  }
}

const draft = ref<ReturnType<typeof edit>>()

function parseDigits(text: string) {
  return /^\d+$/.test(text) ? Number(text) : NaN
}

const changes = computed(() => {
  const form = draft.value
  if (!form) return
  return {
    maxSavedHistoryCount: parseDigits(form.count),
    historyRetentionMinutes: parseDigits(form.duration) * form.unit,
    protectTaggedRecords: form.tagged,
    protectTitledRecords: form.titled,
  }
})

const invalidCount = computed(() => {
  const count = changes.value?.maxSavedHistoryCount
  return count !== undefined && !isUInt(count)
})
const invalidDuration = computed(() => {
  const minutes = changes.value?.historyRetentionMinutes
  return minutes !== undefined && !isUInt(minutes)
})

watch(changes, () => {
  historyError.value = undefined
})

watch([changes, historySettings, saveUnconfirmed], ([next, original]) => {
  if (!original || !next) return
  historyDirty.value =
    saveUnconfirmed.value ||
    invalidCount.value ||
    invalidDuration.value ||
    next.maxSavedHistoryCount !== original.maxSavedHistoryCount ||
    next.historyRetentionMinutes !== original.historyRetentionMinutes ||
    next.protectTaggedRecords !== original.protectTaggedRecords ||
    next.protectTitledRecords !== original.protectTitledRecords
})

function undo() {
  if (saveUnconfirmed.value) void submit('reloadHistory', loadHistory, historyError)
  else if (historySettings.value) draft.value = edit(historySettings.value)
}

async function loadHistory() {
  // Keep sign-out available while reading the policy. Leaving the page cancels the read.
  const signal = pageSignal()
  if (signal.aborted) return
  historyError.value = undefined
  try {
    const response = await request(signal, historyPath)
    if (signal.aborted) return
    if (response.status === 401) await endSession('expired')
    else if (response.ok && isHistorySettings(response.data)) {
      historySettings.value = response.data
      draft.value = edit(response.data)
      saveUnconfirmed.value = false
    } else historyError.value = 'historyLoadFailed'
  } catch (error) {
    if (!signal.aborted) historyError.value = requestError(error)
  }
}

function save() {
  const settings = changes.value
  if (!historyDirty.value || invalidCount.value || invalidDuration.value || !settings) return
  void submit(
    'saveHistory',
    async signal => {
      const response = await request(signal, historyPath, 'PUT', settings).catch(error => {
        // The server may have committed the write before we lost its response.
        if (!signal.aborted) saveUnconfirmed.value = true
        throw error
      })
      if (signal.aborted) return
      if (response.status === 204) {
        saveUnconfirmed.value = false
        historySettings.value = settings
      } else if (response.status === 401) {
        await endSession('expired')
      } else {
        if (response.status >= 500) saveUnconfirmed.value = true
        historyError.value = response.status === 400 ? 'historyRejected' : 'historySaveFailed'
      }
    },
    historyError,
  )
}

void loadHistory()
</script>

<template>
  <section>
    <h1>{{ t('history') }}</h1>
    <p>{{ t('historyHint') }}</p>
    <form v-if="draft" method="post" @submit.prevent="save">
      <fieldset :disabled="busy">
        <legend>{{ t('retention') }}</legend>
        <div class="group">
          <label class="row limit">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <path d="m2 7 10-5 10 5-10 5ZM2 12l10 5 10-5M2 17l10 5 10-5" />
            </svg>
            <FormFeedback :heading="t('count')" :reserve="['countHint', 'invalidCount']">
              <span id="count-hint" v-if="invalidCount" role="alert">{{ t('invalidCount') }}</span>
              <span id="count-hint" v-else>{{ t('countHint') }}</span>
            </FormFeedback>
            <QuantityInput
              v-model="draft.count"
              :aria-label="t('count')"
              aria-describedby="count-hint"
              :aria-invalid="invalidCount"
            />
          </label>
          <div class="row limit">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <path d="M3 4v5h5M3.7 8.5A9 9 0 1 1 3 14M12 7v5l3.5 2" />
            </svg>
            <FormFeedback
              :heading="t('duration')"
              label-for="duration"
              :reserve="['durationHint', 'invalidDuration']"
            >
              <span id="duration-hint" v-if="invalidDuration" role="alert">{{ t('invalidDuration') }}</span>
              <span id="duration-hint" v-else>{{ t('durationHint') }}</span>
            </FormFeedback>
            <QuantityInput
              id="duration"
              v-model="draft.duration"
              v-model:unit="draft.unit"
              :units="units"
              :disabled="busy"
              :unit-label="t('unit')"
              aria-describedby="duration-hint"
              :aria-invalid="invalidDuration"
            />
          </div>
        </div>
      </fieldset>
      <fieldset :disabled="busy">
        <legend>{{ t('protection') }}</legend>
        <div class="group">
          <label class="row">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <path d="M3 5v7l9 9q1 1 2 0l7-7q1-1 0-2l-9-9H5a2 2 0 0 0-2 2Z" />
              <circle cx="8" cy="8" r="1.3" />
            </svg>
            <span>{{ t('tagged') }}</span>
            <SwitchRoot v-model="draft.tagged" class="switch" :aria-label="t('tagged')" :disabled="busy">
              <SwitchThumb />
            </SwitchRoot>
          </label>
          <label class="row">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 8V4h16v4M12 4v16m-4 0h8" /></svg>
            <span>{{ t('titled') }}</span>
            <SwitchRoot v-model="draft.titled" class="switch" :aria-label="t('titled')" :disabled="busy">
              <SwitchThumb />
            </SwitchRoot>
          </label>
        </div>
      </fieldset>
      <p class="hint">
        <svg viewBox="0 0 24 24" aria-hidden="true">
          <circle cx="12" cy="12" r="9" />
          <path d="M12 11v5m0-9v.3" />
        </svg>
        <FormFeedback
          :reserve="[
            'protectionHint',
            'historyRejected',
            'historyLoadFailed',
            ['historySaveFailed', 'unconfirmedHint'],
            ['unavailable', 'unconfirmedHint'],
            ['timeout', 'unconfirmedHint'],
          ]"
        >
          <span v-if="historyError" role="alert">{{ t(historyError) }}</span>
          <span v-if="saveUnconfirmed && !busy && historyError !== 'historyLoadFailed'" role="status">
            {{ t('unconfirmedHint') }}
          </span>
          <span v-else-if="!historyError">{{ t('protectionHint') }}</span>
        </FormFeedback>
      </p>
      <SaveActions
        :label="t('saveHistory')"
        :saving="savingHistory"
        :disabled="busy || !historyDirty || invalidCount || invalidDuration"
      >
        <button
          :class="{ reserved: !historyDirty }"
          type="button"
          :disabled="busy"
          :aria-busy="activeAction === 'reloadHistory'"
          @click="undo"
        >
          {{ t(historyError === 'historyLoadFailed' ? 'retry' : 'undo') }}
        </button>
      </SaveActions>
    </form>
    <template v-else-if="historyError">
      <p class="status" role="alert">{{ t(historyError) }}</p>
      <button class="action retry" :disabled="busy" @click="loadHistory">{{ t('retry') }}</button>
    </template>
    <p v-else class="loading" role="status">{{ t('loadingHistory') }}</p>
  </section>
</template>

<style scoped>
fieldset + fieldset {
  margin-top: 24px;
}
.group {
  border-radius: 18px;
  background: var(--panel);
  padding: 0 20px;
}
.row,
.hint {
  display: flex;
  align-items: center;
  gap: 12px;
}
.row {
  min-height: 68px;
  padding: 16px 0;
  font-weight: 600;
  cursor: pointer;
}
.row + .row {
  border-top: 1px solid var(--line);
}
.row svg {
  color: var(--blue);
}
.row > span {
  flex: auto;
}
.row .feedback {
  width: auto;
  min-width: 0;
  margin-top: 0;
  font-size: 13px;
}
div.limit {
  cursor: default;
}
.limit .quantity {
  flex: none;
  width: 232px;
}
.switch {
  flex: none;
  width: 48px;
  height: 28px;
  background: light-dark(#818895, #626671);
  justify-content: flex-start;
  padding: 3px;
}
.switch[data-state='checked'] {
  background: var(--blue);
  justify-content: flex-end;
}
.switch span {
  width: 22px;
  height: 22px;
  border-radius: 50%;
  background: white;
}
.hint {
  align-items: flex-start;
  margin-top: 12px;
  gap: 7px;
  font-size: 13px;
}
.hint .feedback {
  margin: 0;
  font-size: inherit;
}
.hint svg {
  width: 16px;
  height: 19px;
}
.retry {
  margin-top: 22px;
}
@media (max-width: 720px) {
  .group {
    padding: 0 14px;
  }
  .row {
    --heading-size: 15px;
    font-size: 15px;
    gap: 9px;
  }
}
@media (max-width: 560px) {
  .limit {
    flex-wrap: wrap;
  }
  .limit > .feedback {
    flex: 1;
  }
  .limit .quantity {
    width: 100%;
  }
}
@media (max-width: 365px) {
  .row svg {
    display: none;
  }
}
</style>
