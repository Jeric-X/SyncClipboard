<script setup lang="ts">
import { SwitchRoot, SwitchThumb } from 'reka-ui'
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import Picker from './Picker.vue'
import { useSession, type HistorySettings } from './session'

const { t } = useI18n()
const {
  busy,
  savingHistory,
  notice,
  historyDirty,
  historySettings,
  historyError,
  saveUnconfirmed,
  submit,
  activeAction,
  loadHistory,
  saveHistory,
} = useSession()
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
  return count !== undefined && (!Number.isInteger(count) || count > 0xffffffff)
})
const invalidDuration = computed(() => {
  const minutes = changes.value?.historyRetentionMinutes
  return minutes !== undefined && (!Number.isInteger(minutes) || minutes > 0xffffffff)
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

watch(historySettings, (current, previous) => {
  if (current && (!previous || activeAction.value === 'reloadHistory')) draft.value = edit(current)
})

function save() {
  if (historyDirty.value && !invalidCount.value && !invalidDuration.value && changes.value) {
    void saveHistory(changes.value)
  }
}

void loadHistory()
</script>

<template>
  <section>
    <h1>{{ t('history') }}</h1>
    <p>{{ t('historyHint') }}</p>
    <p v-if="notice" class="status" role="alert">{{ t(notice) }}</p>
    <form v-if="draft" method="post" @submit.prevent="save">
      <fieldset :disabled="busy">
        <legend>{{ t('retention') }}</legend>
        <div class="group">
          <label class="row">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <path d="m2 7 10-5 10 5-10 5ZM2 12l10 5 10-5M2 17l10 5 10-5" />
            </svg>
            <span>
              {{ t('count') }}
              <small id="count-hint">{{ t('countHint') }}</small>
            </span>
            <input
              v-model="draft.count"
              inputmode="numeric"
              :aria-label="t('count')"
              aria-describedby="count-hint"
              :aria-invalid="invalidCount"
            />
          </label>
          <p v-if="invalidCount" role="alert" class="status">{{ t('invalidCount') }}</p>
          <div class="row duration">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <path d="M3 4v5h5M3.7 8.5A9 9 0 1 1 3 14M12 7v5l3.5 2" />
            </svg>
            <span>
              <label for="duration">{{ t('duration') }}</label>
              <small id="duration-hint">{{ t('durationHint') }}</small>
            </span>
            <div class="quantity">
              <input
                id="duration"
                v-model="draft.duration"
                inputmode="numeric"
                aria-describedby="duration-hint"
                :aria-invalid="invalidDuration"
              />
              <Picker v-model="draft.unit" :label="t('unit')" :options="units" :disabled="busy" />
            </div>
          </div>
          <p v-if="invalidDuration" role="alert" class="status">{{ t('invalidDuration') }}</p>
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
        {{ t('protectionHint') }}
      </p>
      <p v-if="historyError" role="alert" class="status">{{ t(historyError) }}</p>
      <p v-if="saveUnconfirmed && !busy && historyError !== 'historyLoadFailed'" role="status">
        {{ t('unconfirmedHint') }}
      </p>
      <div class="actions">
        <button
          v-if="historyDirty"
          type="button"
          :disabled="busy"
          :aria-busy="activeAction === 'reloadHistory'"
          @click="undo"
        >
          {{ t(historyError === 'historyLoadFailed' ? 'retry' : 'undo') }}
        </button>
        <button
          class="action"
          :aria-busy="savingHistory"
          :disabled="busy || !historyDirty || invalidCount || invalidDuration"
        >
          {{ t('saveHistory') }}
        </button>
      </div>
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
.actions,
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
small {
  display: block;
  font-weight: 400;
  margin-top: 3px;
  font-size: 13px;
}
input {
  flex: none;
  width: 134px;
  height: 40px;
  padding: 0 10px;
  text-align: right;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 11px;
  font-weight: 400;
  font-variant-numeric: tabular-nums;
}
input[aria-invalid='true'] {
  border-color: var(--error);
}
.group .status {
  margin: 0;
  padding-bottom: 16px;
}
.duration {
  cursor: default;
}
.quantity {
  display: flex;
  flex: none;
  gap: 8px;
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
.hint svg {
  width: 16px;
  height: 19px;
}
.actions,
.retry {
  margin-top: 22px;
}
.actions {
  justify-content: flex-end;
  color: var(--muted);
  gap: 20px;
}
.actions .action {
  margin: 0;
}
.actions .action:disabled {
  background: color-mix(in srgb, var(--blue) 12%, transparent);
  color: var(--muted);
  opacity: 1;
  cursor: not-allowed;
}
@media (max-width: 720px) {
  .group {
    padding: 0 14px;
  }
  .row {
    font-size: 15px;
    gap: 9px;
  }
  input {
    width: 116px;
    font-size: 16px;
    padding: 0 6px;
  }
  .actions {
    gap: 12px;
  }
  .actions .action {
    flex: 1;
    padding: 0 12px;
  }
  .actions button {
    min-height: 44px;
  }
}
@media (max-width: 520px) {
  .duration {
    flex-wrap: wrap;
  }
  .duration > span {
    flex: 1;
  }
  .quantity {
    width: 100%;
  }
  .quantity input {
    flex: 1;
  }
}
@media (max-width: 365px) {
  .row svg {
    display: none;
  }
  .actions {
    font-size: 14px;
  }
}
</style>
