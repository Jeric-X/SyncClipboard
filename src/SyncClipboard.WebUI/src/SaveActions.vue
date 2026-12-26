<script setup lang="ts">
defineProps<{
  label: string
  saving: boolean
  disabled?: boolean
}>()
</script>

<template>
  <div class="save-actions">
    <slot />
    <button type="submit" class="action save" :aria-busy="saving" :disabled="saving || disabled">
      {{ label }}
    </button>
  </div>
</template>

<style scoped>
.save-actions {
  display: flex;
  align-items: center;
  justify-content: flex-end;
  gap: 20px;
  margin-top: 22px;
  color: var(--muted);
}
.save-actions :slotted(button) {
  min-height: 44px;
  font-weight: 600;
}
.save-actions .save {
  position: relative;
  margin: 0;
  width: auto;
  min-width: 120px;
  padding: 5px 28px;
}
.save:disabled {
  opacity: 1;
  filter: none;
}
.save:disabled:not([aria-busy='true']) {
  background: color-mix(in srgb, var(--blue) 12%, transparent);
  color: var(--muted);
}
.save[aria-busy='true']::before {
  position: absolute;
  inset-inline-start: 10px;
  width: 14px;
  height: 14px;
}
@media (max-width: 720px) {
  .save-actions {
    gap: 12px;
  }
  .save-actions .save {
    flex: 1;
    min-width: 0;
  }
}
@media (max-width: 365px) {
  .save-actions {
    font-size: 14px;
  }
}
</style>
