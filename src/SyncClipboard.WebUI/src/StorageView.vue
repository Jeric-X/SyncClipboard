<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, shallowRef } from 'vue'
import { useI18n } from 'vue-i18n'
import FormFeedback from './FormFeedback.vue'
import { useRoute } from 'vue-router'
import SaveActions from './SaveActions.vue'
import type { Message } from './preferences'
import { request, requestError, useSession, type AdminUser } from './session'

interface Usage {
  usedBytes: number
  activeHistoryCount: number
  measuredAt: string
  state: 'ready'
}
interface Limits {
  storageBytes: number
  historyCount: number
}
interface Instance {
  usage: Usage
  instanceBytes: number
  defaults: Limits
}
interface Personal {
  usage: Usage
  effectiveLimits: Limits
  overrides?: { storageBytes: number | null; historyCount: number | null }
}

const { t, locale } = useI18n()
const { pageSignal, submit, busy, endSession } = useSession()
const { target } = defineProps<{ target?: AdminUser }>()
const emit = defineEmits<{ forbidden: [] }>()
// Refreshing the list can remove a row or replace its account revision.
const panel = new AbortController()
const { signal } = panel
const page = pageSignal()
if (page.aborted) panel.abort()
else page.addEventListener('abort', () => panel.abort(), { signal })
onBeforeUnmount(() => panel.abort())
const server = useRoute().meta.owner === true && !target
const path = target ? 'admin/storage/users/' + encodeURIComponent(target.userId) : 'account/storage'
const instance = shallowRef<Instance>()
const personal = shallowRef<Personal>()
const loading = ref(false)
const editor = ref<HTMLDialogElement>()
const error = ref<Message>()
const pending = ref<'POST' | 'PUT'>()
const disabled = computed(() => busy.value || loading.value)
const canEdit = computed(() => !disabled.value && !!personal.value?.overrides)
const canRecalculate = computed(
  () => !disabled.value && error.value !== 'storageForbidden' && error.value !== 'storageMissing',
)

function check(status: number) {
  if (status === 200) return
  if (status === 401) void endSession('expired')
  if (status === 403 || status === 401) {
    if (status === 403 && target) emit('forbidden')
    instance.value = personal.value = undefined
    draft.value = undefined
    error.value = 'storageForbidden'
  } else if (status === 404 || status === 409) {
    personal.value = draft.value = undefined
    error.value = 'storageMissing'
  } else if (status === 412) error.value = 'storageChanged'
  else error.value = status === 503 ? 'storageUnavailable' : 'storageFailure'
  throw new Error('Storage request failed')
}

function reportFailure(reason: unknown) {
  if (signal.aborted || error.value) return
  error.value = requestError(reason) === 'timeout' ? 'storageTimeout' : 'storageFailure'
}

function validUsage(usage?: Usage) {
  return (
    usage?.state === 'ready' &&
    Number.isInteger(usage.usedBytes) &&
    usage.usedBytes >= 0 &&
    Number.isInteger(usage.activeHistoryCount) &&
    usage.activeHistoryCount >= 0 &&
    Number.isFinite(Date.parse(usage.measuredAt))
  )
}

function validLimits(limits?: Limits) {
  return limits && validBytes(limits.storageBytes) && validCount(limits.historyCount)
}

async function readServer() {
  const response = await request(signal, 'admin/storage')
  if (signal.aborted) return
  check(response.status)
  const data: Instance = response.data
  if (!validUsage(data?.usage) || !validBytes(data.instanceBytes) || !validLimits(data.defaults))
    return check(500)
  return data
}

async function refresh() {
  if (server) {
    const settings = await readServer()
    if (!settings || signal.aborted) return
    instance.value = settings
    editServer(settings)
    return
  }

  const response = await request(signal, path)
  if (signal.aborted) return
  check(response.status)
  const data: Personal = response.data
  if (!validUsage(data?.usage) || !validLimits(data.effectiveLimits)) return check(500)
  const overrides = data.overrides
  if (
    target &&
    (!overrides ||
      (overrides.storageBytes !== null && !validBytes(overrides.storageBytes)) ||
      (overrides.historyCount !== null && !validCount(overrides.historyCount)))
  )
    return check(500)
  personal.value = data
  editor.value?.close()
  draft.value = undefined
}

async function openEditor() {
  const settings = await readServer()
  if (!settings || signal.aborted) return
  await refresh()
  if (signal.aborted) return
  editAccount(settings.defaults)
  await nextTick()
  if (!signal.aborted) editor.value?.showModal()
}

async function load(read: () => Promise<void>) {
  if (signal.aborted || loading.value) return
  loading.value = true
  error.value = undefined
  try {
    await read()
  } catch (reason) {
    reportFailure(reason)
  } finally {
    if (!signal.aborted) loading.value = false
  }
}

function write(method: 'POST' | 'PUT', url: string, body: object, revision?: string) {
  return submit(
    'storage',
    async () => {
      pending.value = method
      try {
        const response = await request(signal, url, method, body, revision)
        if (signal.aborted) return
        check(response.status)
        await refresh()
      } catch (reason) {
        reportFailure(reason)
      } finally {
        if (!signal.aborted) pending.value = undefined
      }
    },
    error,
  )
}

const units = { GiB: 2 ** 30, MiB: 2 ** 20, KiB: 1024, B: 1 }
type Unit = keyof typeof units
const unitNames = Object.keys(units) as Unit[]

function format(n: number) {
  return n.toLocaleString(locale.value, { maximumFractionDigits: 2 })
}
function bytes(n: number) {
  const unit = unitNames.find(key => n >= units[key]) ?? 'B'
  return format(n / units[unit]) + ' ' + unit
}
function limit(n: number, capacity = true) {
  return n === 0 ? t('unlimited') : capacity ? bytes(n) : format(n)
}

function meter(
  label: Message,
  used: number,
  max: number | undefined,
  capacity: boolean,
  override?: number | null,
) {
  const amount = capacity ? bytes(used) : format(used)
  const text = max === undefined ? amount : amount + ' / ' + limit(max, capacity)
  return { label, used, max: max ?? 0, text, override }
}

const summary = computed(() => {
  const settings = instance.value
  const user = personal.value
  if (settings)
    return {
      title: t('serverUsage'),
      usage: settings.usage,
      meters: [
        meter('storageUsed', settings.usage.usedBytes, settings.instanceBytes, true),
        meter('activeRecords', settings.usage.activeHistoryCount, undefined, false),
      ],
    }
  if (user)
    return {
      title: t('accountUsage'),
      usage: user.usage,
      meters: [
        meter(
          'storageUsed',
          user.usage.usedBytes,
          user.effectiveLimits.storageBytes,
          true,
          user.overrides?.storageBytes,
        ),
        meter(
          'activeRecords',
          user.usage.activeHistoryCount,
          user.effectiveLimits.historyCount,
          false,
          user.overrides?.historyCount,
        ),
      ],
    }
})

function validBytes(n: number) {
  return Number.isSafeInteger(n) && n >= 0
}
function validCount(n: number) {
  return Number.isInteger(n) && n >= 0 && n <= 2147483647
}

function field(label: Message, value: number | null, used?: number, fallback?: number) {
  const capacity = label !== 'historyLimit'
  const unit = capacity && value ? (unitNames.find(key => value % units[key] === 0) ?? 'B') : 'GiB'
  return {
    label,
    capacity,
    unit,
    input: value === null ? '' : String(capacity ? value / units[unit] : value),
    used,
    original: value,
    current: value ?? fallback!,
    fallback,
  }
}
type Field = ReturnType<typeof field>
const draft = ref<Field[]>()

function editServer(settings: Instance) {
  draft.value = [
    field('instanceLimit', settings.instanceBytes, settings.usage.usedBytes),
    field('storageLimit', settings.defaults.storageBytes),
    field('historyLimit', settings.defaults.historyCount),
  ]
}

function editAccount(defaults: Limits) {
  const { overrides, usage } = personal.value ?? {}
  if (!overrides || !usage) return
  draft.value = [
    field('storageLimit', overrides.storageBytes, usage.usedBytes, defaults.storageBytes),
    field('historyLimit', overrides.historyCount, usage.activeHistoryCount, defaults.historyCount),
  ]
}

function cancel() {
  if (disabled.value) return
  error.value = undefined
  if (instance.value) editServer(instance.value)
  else {
    editor.value?.close()
    draft.value = undefined
  }
}

function parse(f: Field) {
  if (f.input === '' && f.fallback !== undefined) return null
  return /^\d+$/.test(f.input) ? Number(f.input) * (f.capacity ? units[f.unit] : 1) : NaN
}

function fieldError(f: Field, value = parse(f)): Message | undefined {
  if (value === null) return
  if (Number.isNaN(value)) return 'invalidLimit'
  if (f.capacity && !validBytes(value)) return 'capacityTooLarge'
  if (!f.capacity && !validCount(value)) return 'countTooLarge'
}

const changes = computed(() => {
  const form = draft.value
  if (!form) return
  let reduced = false
  let blocked = false
  const values: (number | null)[] = []
  for (const f of form) {
    const value = parse(f)
    const error = fieldError(f, value)
    if (error) return { error }
    values.push(value)
    const next = value ?? f.fallback!
    if (next > 0 && (f.current === 0 || next < f.current)) {
      reduced = true
      if (f.used !== undefined && f.used >= next) blocked = true
    }
  }
  const [storageBytes, historyCount] = values.slice(-2)
  const limits = { storageBytes, historyCount }
  return {
    reduced,
    blocked,
    modified: form.some((f, i) => f.original !== values[i]),
    body: server ? { instanceBytes: values[0], defaults: limits } : limits,
  }
})

function save() {
  if (changes.value?.modified)
    void write('PUT', server ? 'admin/storage/limits' : path, changes.value.body, target?.revision)
}

function recalculate() {
  if (canRecalculate.value) void write('POST', path + '/recalculate', {})
}

defineExpose({
  canEdit,
  canRecalculate,
  recalculate,
  edit() {
    if (canEdit.value) void submit('storage', () => load(openEditor), error)
  },
})

void load(refresh)
</script>

<template>
  <section class="storage" :class="{ compact: target, empty: target && !summary }">
    <h1 v-if="!target">{{ t(server ? 'adminStorage' : 'storage') }}</h1>
    <p v-if="error && !draft" class="status failure" role="alert">
      {{ t(target && error === 'storageUnavailable' ? 'usageFailed' : error) }}
    </p>
    <div
      v-if="target && !summary"
      class="panel placeholder"
      :class="{ reserved: error }"
      role="status"
      :aria-label="t(pending === 'POST' ? 'recalculatingUsage' : 'loadingUsage')"
    >
      <div v-for="label in ['fileUsage', 'recordUsage'] as const" :key="label" aria-hidden="true">
        <div class="line">{{ t(label) }}</div>
        <div class="unlimited" />
      </div>
    </div>
    <p v-else-if="loading && !summary" class="loading" role="status">{{ t('loadingSettings') }}</p>
    <article v-if="summary">
      <h2 v-if="!target">{{ summary.title }}</h2>
      <div class="panel" :aria-busy="pending === 'POST' || loading">
        <div v-for="m in summary.meters" :key="m.label">
          <div class="line">
            <span
              :title="
                m.override !== undefined
                  ? t(m.override === null ? 'inheritedLimit' : 'customLimit')
                  : undefined
              "
            >
              {{ t(target ? (m.label === 'storageUsed' ? 'fileUsage' : 'recordUsage') : m.label) }}
            </span>
            <strong>{{ m.text }}</strong>
          </div>
          <progress
            v-if="m.max"
            :aria-label="t(m.label)"
            :max="m.max"
            :value="Math.min(m.used, m.max)"
            :class="{ full: m.used >= m.max }"
          />
          <div v-else-if="target" class="unlimited" />
          <p v-if="m.max && m.used >= m.max" class="status">
            {{ t(m.used === m.max ? 'limitReached' : 'limitExceeded') }}
          </p>
        </div>
      </div>
      <p v-if="!target">
        {{ t('usageTime', { time: new Date(summary.usage.measuredAt).toLocaleString(locale) }) }}
      </p>
      <p v-if="!target && summary.meters.some(m => m.max && m.used >= m.max)">{{ t('growthHint') }}</p>
      <component
        :is="target ? 'dialog' : 'div'"
        v-if="draft"
        ref="editor"
        :aria-labelledby="target ? 'quota-title' : undefined"
        @cancel.prevent="cancel"
      >
        <template v-if="target">
          <h2 id="quota-title">{{ t('editOverrides') }}</h2>
          <bdi>{{ target.userName }}</bdi>
          <small>{{ target.userId }}</small>
        </template>
        <form @input="error = undefined" @submit.prevent="save">
          <fieldset :disabled="disabled">
            <legend v-if="server">{{ t('serverLimits') }}</legend>
            <p>{{ t(server ? 'serverLimitHint' : 'inheritHint') }}</p>
            <template v-for="f in draft" :key="f.label">
              <template v-if="server && f.label === 'storageLimit'">
                <h3>{{ t('defaultLimits') }}</h3>
                <p>{{ t('defaultLimitHint') }}</p>
              </template>
              <div class="line">
                <label :for="f.label">{{ t(f.label) }}</label>
                <div class="quantity">
                  <input
                    :id="f.label"
                    v-model="f.input"
                    :aria-invalid="!!fieldError(f)"
                    aria-describedby="limit-feedback"
                    inputmode="numeric"
                    :placeholder="f.fallback !== undefined ? limit(f.fallback, f.capacity) : undefined"
                  />
                  <select
                    v-if="f.capacity"
                    :class="{ reserved: !f.input && !server }"
                    v-model="f.unit"
                    :aria-label="t('storageUnit', { field: t(f.label) })"
                  >
                    <option v-for="unit in unitNames" :key="unit">{{ unit }}</option>
                  </select>
                </div>
              </div>
            </template>
            <FormFeedback
              id="limit-feedback"
              :reserve="[
                'invalidLimit',
                'capacityTooLarge',
                'countTooLarge',
                ['lowerLimit', 'alreadyFull'],
                'storageTimeout',
                'storageChanged',
                'storageFailure',
                'storageUnavailable',
              ]"
            >
              <span v-if="changes?.error" role="alert">{{ t(changes.error) }}</span>
              <span v-else-if="error" role="alert">{{ t(error) }}</span>
              <span v-else-if="changes?.reduced" role="alert">
                {{ t('lowerLimit') }}
                <strong v-if="changes.blocked">{{ t('alreadyFull') }}</strong>
              </span>
            </FormFeedback>
            <SaveActions :label="t('quotaSave')" :saving="pending === 'PUT'" :disabled="!changes?.modified">
              <button
                :class="{ reserved: server && changes?.modified === false }"
                type="button"
                @click="cancel"
              >
                {{ t(server ? 'undo' : 'cancel') }}
              </button>
            </SaveActions>
          </fieldset>
        </form>
      </component>
    </article>
    <div
      v-if="!server && !target && error !== 'storageForbidden' && error !== 'storageMissing'"
      class="recalculate"
    >
      <button :disabled="disabled" :aria-busy="pending === 'POST'" @click="recalculate">
        {{ t('recalculate') }}
      </button>
    </div>
  </section>
</template>

<style scoped>
.storage {
  overflow-wrap: anywhere;
  font-variant-numeric: tabular-nums;
}
.failure {
  position: sticky;
  top: 0;
  z-index: 1;
  padding: 12px 0;
  background: var(--surface);
}
h2,
legend,
h3 {
  font-size: 16px;
  color: var(--muted);
  font-weight: 600;
  margin: 24px 0 10px;
}
legend {
  margin: 0;
}
h3 {
  border-top: 1px solid var(--line);
  padding-top: 16px;
}
.panel[aria-busy='true'] {
  position: relative;
  opacity: 0.65;
}
.panel[aria-busy='true']::before {
  position: absolute;
  inset: 0;
  margin: auto;
  color: var(--blue);
  font-size: 24px;
}
.panel {
  display: grid;
  gap: 12px;
}
.panel,
form {
  padding: 18px;
  background: var(--panel);
  border-radius: 16px;
}
.line,
.quantity {
  display: flex;
  align-items: center;
  gap: 10px;
}
.line {
  flex-wrap: wrap;
  justify-content: space-between;
}
dialog {
  color: var(--text);
  background: var(--surface);
  border: 0;
  border-radius: 22px;
  padding: clamp(16px, 4vw, 24px);
  width: min(480px, 100% - 32px);
  max-height: calc(100dvh - 32px);
}
dialog::backdrop {
  background: rgb(0 0 0 / 38%);
}
dialog h2 {
  margin: 0 0 10px;
  color: var(--text);
  font-size: 22px;
}
dialog bdi {
  font-weight: 600;
  white-space: break-spaces;
}
dialog small {
  margin-left: 8px;
}
dialog form {
  margin-top: 12px;
  padding: 14px;
}
dialog fieldset > p:first-child {
  margin-top: 0;
}
.compact .panel {
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 210px), 1fr));
  gap: 10px 24px;
  padding: 0;
  background: transparent;
  border-radius: 0;
  font-size: 13px;
  color: var(--secondary);
}
.empty {
  display: grid;
  align-items: center;
}
.empty > * {
  grid-area: 1 / 1;
}
.placeholder {
  opacity: 0.65;
}
.placeholder .line::after {
  content: '';
  width: 30%;
  height: 0.75em;
  border-radius: 4px;
  background: var(--line);
}
.compact .panel strong {
  font-weight: 550;
  color: var(--text);
}
.compact .failure {
  position: static;
  background: none;
  margin: 0;
  padding: 0;
}
.compact .panel .status {
  font-size: 12px;
  margin-top: 4px;
}
.compact .line {
  gap: 4px 8px;
}
.compact progress,
.unlimited {
  height: 4px;
  margin-top: 6px;
}
.unlimited {
  background: var(--line);
  border-radius: 4px;
}
.compact .panel[aria-busy='true']::before {
  font-size: 16px;
}

progress {
  display: block;
  width: 100%;
  height: 6px;
  border: none;
  border-radius: 4px;
  overflow: hidden;
  margin-top: 6px;
  accent-color: var(--blue);
}
progress::-webkit-progress-bar {
  background: var(--line);
}
progress::-webkit-progress-value {
  background: var(--blue);
}
.full::-webkit-progress-value {
  background: var(--error);
}
.full {
  accent-color: var(--error);
}
.recalculate button {
  color: var(--muted);
  min-height: 40px;
  font-weight: 600;
}
.recalculate button:hover {
  text-decoration: underline;
}
.recalculate {
  border-top: 1px solid var(--line);
  margin-top: 16px;
  padding-top: 12px;
}
select,
input {
  min-width: 0;
  background: var(--surface);
  color: var(--text);
  border: 1px solid var(--line);
  border-radius: 10px;
  font: inherit;
  padding: 9px;
}
.quantity {
  width: min(100%, 268px);
}
input[aria-invalid='true'] {
  border-color: var(--error);
}
input {
  flex: 1;
}
form .line {
  margin-top: 14px;
}
</style>
