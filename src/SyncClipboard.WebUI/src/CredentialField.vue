<script setup lang="ts">
import { ref, useId } from 'vue'
import { useI18n } from 'vue-i18n'

defineProps<{
  label: string
  row?: number
  autocomplete: 'username' | 'current-password' | 'new-password'
}>()
const value = defineModel<string>({ required: true })
const { t } = useI18n()
const id = useId()
const visible = ref(false)
</script>

<template>
  <div class="field" :style="{ gridRow: row }">
    <svg aria-hidden="true"><use :href="autocomplete === 'username' ? '#person' : '#lock'" /></svg>
    <input
      :id="id"
      v-model="value"
      :type="autocomplete === 'username' || visible ? 'text' : 'password'"
      :autocomplete="autocomplete"
      :placeholder="label"
      autocapitalize="none"
      autocorrect="off"
      spellcheck="false"
      required
    />
    <label :for="id">{{ label }}</label>
  </div>
  <!-- Keep the visibility controls after submit in the native tab order. -->
  <Teleport v-if="autocomplete !== 'username'" defer to="#password-toggles">
    <button
      class="password-toggle"
      :style="{ gridRow: row }"
      :aria-controls="id"
      type="button"
      :aria-label="t(visible ? 'hide' : 'show', { field: label })"
      @click="visible = !visible"
    >
      <svg aria-hidden="true"><use :href="visible ? '#hide' : '#eye'" /></svg>
    </button>
  </Teleport>
</template>
