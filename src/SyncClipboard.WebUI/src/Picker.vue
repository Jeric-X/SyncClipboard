<script setup lang="ts" generic="T extends string | number">
import { computed, ref } from 'vue'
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
const open = ref(false)
const { locale } = useI18n()
const selectedLabel = computed(() => props.options.find(item => item.value === model.value)?.label)
const accessibleName = computed(() =>
  selectedLabel.value
    ? [props.label, selectedLabel.value].join(locale.value === 'zh' ? '，' : ', ')
    : props.label,
)
</script>

<template>
  <SelectRoot v-model="model" v-model:open="open" :disabled="disabled">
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
    <!-- Keep unit menus inside their modal dialog, above the browser's inert page. -->
    <SelectPortal :disabled="!$slots.default">
      <SelectContent
        class="picker-menu"
        position="popper"
        align="end"
        :side-offset="6"
        :collision-padding="8"
        @escape-key-down.prevent="open = false"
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
  position: relative;
  height: 100%;
  min-width: 76px;
  padding: 0 10px 0 12px;
  gap: 6px;
  justify-content: space-between;
  color: var(--muted);
  border-radius: 0 9px 9px 0;
  font-weight: 400;
}
.unit::before {
  content: '';
  position: absolute;
  left: 0;
  height: 65%;
  border-left: 1px solid var(--line);
}
.unit:hover:not(:disabled),
.unit[data-state='open'] {
  background: var(--panel);
}
.unit svg,
.option svg {
  width: 16px;
  height: 16px;
}
:global(.picker-menu) {
  z-index: 2;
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
</style>
