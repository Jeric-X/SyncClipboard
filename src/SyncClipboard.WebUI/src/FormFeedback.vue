<script setup lang="ts">
import { useI18n } from 'vue-i18n'
import type { Message } from './preferences'

defineProps<{
  reserve: (Message | [Message, Message])[]
  heading?: string
  labelFor?: string
}>()

const { t } = useI18n()
</script>

<template>
  <span class="feedback" :class="{ caption: heading }">
    <!-- Stack sizing samples in one grid cell so wrapping follows the current width and locale. -->
    <span
      v-for="sample in reserve"
      :key="String(sample)"
      aria-hidden="true"
      class="sample"
      :data-heading="heading"
    >
      <span :data-text="t(typeof sample === 'string' ? sample : sample[0], { limit: 64 })"></span>
      <strong v-if="typeof sample !== 'string'" :data-text="' ' + t(sample[1])"></strong>
    </span>
    <span class="message">
      <component v-if="heading" :is="labelFor ? 'label' : 'span'" :for="labelFor" class="heading">{{
        heading
      }}</component>
      <slot />
    </span>
  </span>
</template>

<style scoped>
.feedback {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  width: 100%;
  margin-top: 8px;
  text-align: left;
  color: var(--secondary);
  font-size: 14px;
  font-weight: 400;
  overflow-wrap: anywhere;
}
.feedback > span {
  grid-area: 1/1;
}
.sample {
  visibility: hidden;
  user-select: none;
}
[data-heading]::before {
  content: attr(data-heading);
}
.heading,
[data-heading]::before {
  display: block;
  margin-bottom: 3px;
  font-weight: 600;
  color: var(--text);
  font-size: var(--heading-size, 16px);
}
.caption {
  align-items: center;
}
[data-text]::before {
  content: attr(data-text);
}
.message :slotted([role='alert']) {
  color: var(--error);
}
</style>
