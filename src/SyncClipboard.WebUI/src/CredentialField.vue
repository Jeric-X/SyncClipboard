<script setup lang="ts">
import { ref, useId } from 'vue'
import { useI18n } from 'vue-i18n'

defineProps<{
  label: string
  autocomplete: 'username' | 'current-password' | 'new-password'
}>()
const value = defineModel<string>({ required: true })
const { t } = useI18n()
const id = useId()
const visible = ref(false)
</script>

<template>
  <div class="field">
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
    <button
      v-if="autocomplete !== 'username'"
      type="button"
      :aria-label="t(visible ? 'hide' : 'show', { field: label })"
      @click="visible = !visible"
    >
      <svg aria-hidden="true"><use :href="visible ? '#hide' : '#eye'" /></svg>
    </button>
  </div>
</template>
