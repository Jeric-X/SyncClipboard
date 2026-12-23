<script setup lang="ts" generic="T extends string | number">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  SelectContent,
  SelectItem,
  SelectItemIndicator,
  SelectItemText,
  SelectPortal,
  SelectRoot,
  SelectTrigger,
  SelectViewport,
} from 'reka-ui'

const props = defineProps<{
  label: string
  options: { value: T; label: string; lang?: string }[]
  disabled?: boolean
}>()
const model = defineModel<T>({ required: true })
const { locale } = useI18n()
const selectedLabel = computed(() => props.options.find(item => item.value === model.value)?.label)
const accessibleName = computed(() =>
  selectedLabel.value
    ? [props.label, selectedLabel.value].join(locale.value === 'zh' ? '，' : ', ')
    : props.label,
)
</script>

<template>
  <SelectRoot v-model="model" :disabled="disabled">
    <SelectTrigger
      :class="$slots.default ? 'picker' : 'unit'"
      :aria-label="$slots.default ? accessibleName : label"
      :title="label"
    >
      <slot>
        {{ selectedLabel }}
        <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m6 9 6 6 6-6" /></svg>
      </slot>
    </SelectTrigger>
    <SelectPortal>
      <SelectContent
        class="picker-menu"
        position="popper"
        align="end"
        :side-offset="6"
        :collision-padding="8"
      >
        <SelectViewport>
          <SelectItem
            v-for="item in options"
            :key="item.value"
            :value="item.value"
            :lang="item.lang"
            class="option"
          >
            <SelectItemText>{{ item.label }}</SelectItemText>
            <SelectItemIndicator>
              <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m5 12 4 4L19 6" /></svg>
            </SelectItemIndicator>
          </SelectItem>
        </SelectViewport>
      </SelectContent>
    </SelectPortal>
  </SelectRoot>
</template>

<style scoped>
.unit {
  min-width: 86px;
  height: 40px;
  padding: 0 10px;
  justify-content: space-between;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 11px;
  font-weight: 400;
}
.unit svg,
.option svg {
  width: 16px;
  height: 16px;
}
:global(.picker-menu) {
  overflow-y: auto;
  min-width: max(150px, var(--reka-select-trigger-width));
  max-height: var(--reka-select-content-available-height);
  padding: 5px;
  color: var(--text);
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 15px;
  box-shadow: 0 6px 24px rgb(0 0 0 / 14%);
}
.option {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 22px;
  padding: 10px 12px;
  font-size: 15px;
  border-radius: 10px;
  cursor: pointer;
  user-select: none;
  outline: none;
}
.option[data-highlighted] {
  background: var(--panel);
}
.option[data-state='checked'] {
  color: var(--muted);
  font-weight: 600;
}
@media (max-width: 520px) {
  .unit {
    width: 116px;
  }
}
</style>
