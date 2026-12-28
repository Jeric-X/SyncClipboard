<script setup lang="ts" generic="T extends string | number">
import Picker from './Picker.vue'

defineOptions({ inheritAttrs: false })
defineProps<{
  disabled?: boolean
  units?: { value: T; label: string }[]
  unitLabel?: string
}>()
const value = defineModel<string>({ required: true })
const unit = defineModel<T>('unit')
</script>

<template>
  <span class="quantity">
    <input v-bind="$attrs" v-model="value" :disabled="disabled" inputmode="numeric" />
    <Picker
      v-if="units && unitLabel && unit !== undefined"
      v-model="unit"
      :options="units"
      :label="unitLabel"
      :disabled="disabled"
    />
  </span>
</template>

<style scoped>
.quantity {
  display: inline-flex;
  align-items: center;
  width: min(100%, 268px);
  height: 42px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
  font-size: 16px;
  font-weight: 400;
  font-variant-numeric: tabular-nums;
}
.quantity:has(input[aria-invalid='true']) {
  border-color: var(--error);
}
input {
  flex: 1;
  height: 100%;
  padding: 0 12px;
  border-radius: inherit;
}
</style>
