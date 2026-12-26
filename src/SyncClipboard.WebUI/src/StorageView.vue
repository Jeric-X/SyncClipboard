<script setup lang="ts">
import { computed, ref, shallowRef } from 'vue'
import { useI18n } from 'vue-i18n'
import { useRoute } from 'vue-router'
import type { Message } from './preferences'
import { listUsers, request, requestError, useSession, type AdminUser } from './session'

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
const { pageSignal, submit, busy, notice, endSession } = useSession()
const signal = pageSignal()
const admin = useRoute().meta.owner === true
const users = shallowRef<AdminUser[]>([])
const selected = ref('')
const target = computed(() => users.value.find(user => user.userId === selected.value))
const instance = shallowRef<Instance>()
const personal = shallowRef<Personal>()
const loading = ref(false)
const error = ref<Message>()
const failure = computed(() => notice.value ?? error.value)
const success = ref<Message>()
const disabled = computed(() => busy.value || loading.value)
const path = computed(() =>
  admin ? 'admin/storage/users/' + encodeURIComponent(selected.value) : 'account/storage',
)

function check(status: number) {
  if (status === 200) return
  if (status === 401) void endSession('expired')
  if (status === 403 || status === 401) {
    users.value = []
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

async function refresh() {
  personal.value = instance.value = undefined
  if (admin) {
    const list = await listUsers(signal)
    if (signal.aborted) return
    check(list.status)
    if (!list.data) return check(500)
    users.value = list.data
    if (!selected.value) selected.value = users.value.find(user => user.isOwner)?.userId ?? ''
    if (!target.value) return check(404)

    const summary = await request(signal, 'admin/storage')
    if (signal.aborted) return
    // A missing account measurement also makes the server total unavailable.
    if (summary.status === 503) error.value = 'storageUnavailable'
    else {
      check(summary.status)
      const data: Instance = summary.data
      if (!validUsage(data?.usage) || !validBytes(data.instanceBytes) || !validLimits(data.defaults))
        return check(500)
      instance.value = data
    }
  }

  const response = await request(signal, path.value)
  if (signal.aborted) return
  check(response.status)
  const data: Personal = response.data
  if (!validUsage(data?.usage) || !validLimits(data.effectiveLimits)) return check(500)
  const overrides = data.overrides
  if (
    admin &&
    (!overrides ||
      (overrides.storageBytes !== null && !validBytes(overrides.storageBytes)) ||
      (overrides.historyCount !== null && !validCount(overrides.historyCount)))
  )
    return check(500)
  personal.value = data
}

async function load() {
  if (signal.aborted || disabled.value) return
  loading.value = true
  error.value = success.value = undefined
  try {
    await refresh()
  } catch (reason) {
    reportFailure(reason)
  } finally {
    if (!signal.aborted) loading.value = false
  }
}

function write(method: 'POST' | 'PUT', url: string, body: object, revision?: string) {
  success.value = undefined
  return submit(
    'storage',
    async () => {
      try {
        const response = await request(signal, url, method, body, revision)
        if (signal.aborted) return
        check(response.status)
        draft.value = undefined
        await refresh()
        if (!signal.aborted && !error.value) success.value = method === 'POST' ? 'recalculated' : 'saved'
      } catch (reason) {
        reportFailure(reason)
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

const summaries = computed(() => {
  const server = instance.value
  const user = personal.value
  const groups = []
  if (server)
    groups.push({
      title: t('serverUsage'),
      usage: server.usage,
      server: true,
      meters: [
        meter('storageUsed', server.usage.usedBytes, server.instanceBytes, true),
        meter('activeRecords', server.usage.activeHistoryCount, undefined, false),
      ],
    })
  if (user)
    groups.push({
      title: t('accountUsage'),
      usage: user.usage,
      server: false,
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
    })
  return groups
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
    current: value ?? fallback!,
    fallback,
  }
}
type Field = ReturnType<typeof field>
const draft = ref<{ server: boolean; fields: Field[]; revision?: string }>()

function edit(server: boolean) {
  const settings = instance.value
  if (!settings) return
  success.value = error.value = undefined
  const { defaults } = settings
  const { overrides, usage } = personal.value ?? {}
  if (server) {
    draft.value = {
      server,
      fields: [
        field('instanceLimit', settings.instanceBytes, settings.usage.usedBytes),
        field(
          'storageLimit',
          defaults.storageBytes,
          overrides?.storageBytes === null ? usage?.usedBytes : undefined,
        ),
        field(
          'historyLimit',
          defaults.historyCount,
          overrides?.historyCount === null ? usage?.activeHistoryCount : undefined,
        ),
      ],
    }
  } else if (overrides && usage && target.value) {
    draft.value = {
      server,
      revision: target.value.revision,
      fields: [
        field('storageLimit', overrides.storageBytes, usage.usedBytes, defaults.storageBytes),
        field('historyLimit', overrides.historyCount, usage.activeHistoryCount, defaults.historyCount),
      ],
    }
  }
}

function parse(f: Field) {
  if (f.input === '' && f.fallback !== undefined) return null
  return /^\d+$/.test(f.input) ? Number(f.input) * (f.capacity ? units[f.unit] : 1) : NaN
}

const changes = computed(() => {
  const form = draft.value
  if (!form) return
  let reduced = false
  let blocked = false
  const values = []
  for (const f of form.fields) {
    const value = parse(f)
    if (value !== null && !(f.capacity ? validBytes(value) : validCount(value))) return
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
    url: form.server ? 'admin/storage/limits' : path.value,
    revision: form.revision,
    body: form.server ? { instanceBytes: values[0], defaults: limits } : limits,
  }
})

function save() {
  if (changes.value) void write('PUT', changes.value.url, changes.value.body, changes.value.revision)
}

void load()
</script>

<template>
  <section class="storage">
    <h1>{{ t(admin ? 'adminStorage' : 'storage') }}</h1>
    <p>{{ t('storageHint') }}</p>
    <p v-if="failure" class="status failure" role="alert">{{ t(failure) }}</p>
    <p v-if="loading || busy" role="status">{{ t('loadingSettings') }}</p>
    <p v-if="success && !failure" class="success" role="status">{{ t(success) }}</p>

    <label v-if="admin && users.length" class="target">
      {{ t('storageTarget') }}
      <select v-model="selected" :disabled="disabled || !!draft" @change="load">
        <option v-for="user in users" :key="user.userId" :value="user.userId">
          {{ user.userName }} · {{ user.userId }}
        </option>
      </select>
    </label>

    <article v-for="group in summaries" :key="group.title">
      <h2>{{ group.title }}</h2>
      <div class="panel">
        <div v-for="m in group.meters" :key="m.label">
          <div class="line">
            <span
              >{{ t(m.label) }}
              <small v-if="m.override !== undefined">{{
                t(m.override === null ? 'inheritedLimit' : 'customLimit')
              }}</small>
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
          <p v-if="m.max && m.used >= m.max" class="status">
            {{ t(m.used === m.max ? 'limitReached' : 'limitExceeded') }}
          </p>
        </div>
        <div v-if="group.server && instance" class="line">
          <span>{{ t('defaultLimits') }}</span>
          <strong
            >{{ limit(instance.defaults.storageBytes) }} · {{ t('activeRecords') }}
            {{ limit(instance.defaults.historyCount, false) }}</strong
          >
        </div>
      </div>
      <p>{{ t('usageTime', { time: new Date(group.usage.measuredAt).toLocaleString(locale) }) }}</p>
      <p v-if="group.meters.some(m => m.max && m.used >= m.max)">{{ t('growthHint') }}</p>
      <p v-if="!group.server && target?.state === 'deleting'">{{ t('storageDeleting') }}</p>
      <button v-else-if="admin && instance && !draft" :disabled="disabled" @click="edit(group.server)">
        {{ t(group.server ? 'editDefaults' : 'editOverrides') }}
      </button>

      <form v-if="draft?.server === group.server" @submit.prevent="save">
        <fieldset :disabled="disabled">
          <legend>{{ t(group.server ? 'editDefaults' : 'editOverrides') }}</legend>
          <p>{{ t(group.server ? 'defaultsHint' : 'inheritHint') }}</p>
          <p>{{ t('limitHint') }}</p>
          <div v-for="f in draft.fields" :key="f.label" class="line">
            <label :for="f.label">{{ t(f.label) }}</label>
            <div class="quantity">
              <input
                :id="f.label"
                v-model="f.input"
                inputmode="numeric"
                :placeholder="f.fallback !== undefined ? limit(f.fallback, f.capacity) : undefined"
              />
              <select
                v-if="f.capacity && (f.input || group.server)"
                v-model="f.unit"
                :aria-label="t('storageUnit', { field: t(f.label) })"
              >
                <option v-for="unit in unitNames" :key="unit">{{ unit }}</option>
              </select>
            </div>
          </div>
          <p v-if="!changes" role="alert" class="status">{{ t('invalidLimit') }}</p>
          <p v-else-if="changes.reduced" role="alert" class="status">
            {{ t('lowerLimit') }}
            <strong v-if="changes.blocked">{{ t('alreadyFull') }}</strong>
          </p>
          <div class="actions">
            <button type="button" @click="draft = undefined">{{ t('cancel') }}</button>
            <button type="submit" class="action" :disabled="!changes">{{ t('quotaSave') }}</button>
          </div>
        </fieldset>
      </form>
    </article>
    <div
      v-if="!draft && error !== 'storageForbidden' && error !== 'storageMissing' && (!admin || target)"
      class="recalculate"
    >
      <button :disabled="disabled" @click="write('POST', path + '/recalculate', {})">
        {{ t('recalculate') }}
      </button>
      <p>{{ t('recalculateHint') }}</p>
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
.target {
  font-size: 16px;
  color: var(--muted);
  font-weight: 600;
  margin: 24px 0 10px;
}
.target,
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
.actions,
.quantity {
  display: flex;
  align-items: center;
  gap: 10px;
}
.line {
  flex-wrap: wrap;
  justify-content: space-between;
}
small {
  margin-left: 6px;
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
button:not(.action) {
  color: var(--muted);
  min-height: 40px;
  font-weight: 600;
}
button:hover {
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
.target select {
  width: 100%;
}
.quantity {
  width: min(100%, 268px);
}
input {
  flex: 1;
}
form .line,
.actions {
  margin-top: 14px;
}
form .action {
  margin-top: 0;
  width: auto;
}
.actions button:first-child {
  flex: none;
}
</style>
