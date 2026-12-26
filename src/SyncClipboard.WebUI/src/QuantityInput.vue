<script setup lang="ts" generic="T extends string | number">
defineOptions({ inheritAttrs: false })
defineProps<{
  units?: { value: T; label: string }[]
  unitLabel?: string
}>()
const value = defineModel<string>({ required: true })
const unit = defineModel<T>('unit')
</script>

<template>
  <span class="quantity">
    <input v-bind="$attrs" v-model="value" inputmode="numeric" />
    <select v-if="units" v-model="unit" :aria-label="unitLabel">
      <option v-for="item in units" :key="item.value" :value="item.value">{{ item.label }}</option>
    </select>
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
  order: -1;
  flex: 1;
  height: 100%;
  padding: 0 12px;
  border-radius: inherit;
}
select {
  margin-right: 6px;
  height: 100%;
  background: transparent;
  color: var(--muted);
  font: inherit;
  border: 0;
  border-radius: 0 9px 9px 0;
  padding: 0 8px;
  cursor: pointer;
}
select:disabled {
  cursor: not-allowed;
}
.quantity:has(select)::before {
  content: '';
  height: 65%;
  border-left: 1px solid var(--line);
}
</style>
