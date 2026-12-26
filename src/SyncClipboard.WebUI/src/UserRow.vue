<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuPortal,
  DropdownMenuRoot,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from 'reka-ui'
import StorageView from './StorageView.vue'
import type { AdminUser } from './session'

const { t } = useI18n()
const { user, disabled } = defineProps<{
  user: AdminUser
  disabled: boolean
}>()
const emit = defineEmits<{
  manage: [kind: 'resetUser' | 'disableUser' | 'enableUser' | 'deleteUser']
  forbidden: []
}>()
const quota = ref<InstanceType<typeof StorageView>>()
</script>

<template>
  <li>
    <div class="identity">
      <div class="name">
        <bdi>{{ user.userName }}</bdi>
        <span v-if="user.isOwner" class="owner">{{ t('owner') }}</span>
        <span v-if="user.deletionFailed" class="danger">{{ t('cleanupFailed') }}</span>
        <span v-else-if="user.state === 'deleting'" class="loading">{{ t('deleting') }}</span>
        <span v-else-if="user.state === 'disabled'">{{ t('disabled') }}</span>
        <span v-if="user.passwordChangeRequired && user.state !== 'deleting'" class="pending">
          {{ t('pendingPassword') }}
        </span>
      </div>
      <small>{{ user.userId }}</small>
    </div>
    <DropdownMenuRoot v-if="user.state !== 'deleting' || user.deletionFailed" :modal="false">
      <DropdownMenuTrigger
        class="more"
        :aria-label="t('userActions', { name: user.userName })"
        :disabled="disabled"
      >
        <svg aria-hidden="true" viewBox="0 0 24 24">
          <circle
            v-for="y in [5, 12, 19]"
            :key="y"
            cx="12"
            :cy="y"
            r="1.9"
            fill="currentColor"
            stroke="none"
          />
        </svg>
      </DropdownMenuTrigger>
      <DropdownMenuPortal>
        <DropdownMenuContent class="user-actions-menu" align="end" :side-offset="4" :collision-padding="10">
          <template v-if="user.state !== 'deleting'">
            <DropdownMenuItem :disabled="disabled || !quota?.canEdit" @select="quota?.edit()">{{
              t('editOverrides')
            }}</DropdownMenuItem>
            <DropdownMenuItem :disabled="disabled || !quota?.canRecalculate" @select="quota?.recalculate()">{{
              t('recalculate')
            }}</DropdownMenuItem>
            <DropdownMenuSeparator v-if="!user.isOwner" class="separator" />
          </template>
          <template v-if="!user.isOwner">
            <template v-if="user.state === 'enabled'">
              <DropdownMenuItem :disabled="disabled" @select="emit('manage', 'resetUser')">{{
                t('resetUser')
              }}</DropdownMenuItem>
              <DropdownMenuItem :disabled="disabled" class="danger" @select="emit('manage', 'disableUser')">{{
                t('disableUser')
              }}</DropdownMenuItem>
            </template>
            <DropdownMenuItem
              v-if="user.state === 'disabled'"
              :disabled="disabled"
              @select="emit('manage', 'enableUser')"
              >{{ t('enableUser') }}</DropdownMenuItem
            >
            <DropdownMenuItem
              v-if="user.state === 'disabled' || user.deletionFailed"
              :disabled="disabled"
              class="danger"
              @select="emit('manage', 'deleteUser')"
              >{{ t(user.deletionFailed ? 'retryCleanup' : 'deleteUser') }}</DropdownMenuItem
            >
          </template>
        </DropdownMenuContent>
      </DropdownMenuPortal>
    </DropdownMenuRoot>
    <StorageView v-if="user.state !== 'deleting'" ref="quota" :target="user" @forbidden="emit('forbidden')" />
  </li>
</template>

<style scoped>
li {
  display: grid;
  grid-template-columns: minmax(0, 1fr) auto;
  gap: 10px 8px;
  padding: 18px 0;
}
li + li {
  border-top: 1px solid var(--line);
}
.identity {
  min-width: 0;
  overflow-wrap: anywhere;
}
.name {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px 8px;
}
bdi {
  display: block;
  font-weight: 650;
  white-space: break-spaces;
}
small {
  display: block;
  font-size: 12px;
  margin: 1px 0 0;
}
.name span {
  font-size: 12px;
  font-weight: 550;
  color: var(--secondary);
  background: color-mix(in srgb, currentColor 9%, transparent);
  border-radius: 6px;
  padding: 3px 7px;
}
.name .owner {
  color: light-dark(#175fbb, #88beff);
}
.name .pending {
  color: light-dark(#945000, #ffbc62);
}
.name .danger {
  color: var(--error);
}
.more {
  width: 38px;
  height: 38px;
  margin-right: -6px;
  color: var(--muted);
  align-self: start;
}
.more:hover,
.more[data-state='open'] {
  background: var(--surface);
}
.storage {
  grid-column: 1/-1;
}
</style>

<style>
/* The portal renders the menu outside the scoped user row. */
.user-actions-menu {
  z-index: 10;
  min-width: 176px;
  max-height: var(--reka-dropdown-menu-content-available-height);
  overflow-y: auto;
  padding: 5px;
  color: var(--text);
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 15px;
  box-shadow: 0 6px 24px rgb(0 0 0 / 14%);
}
.user-actions-menu [role='menuitem'] {
  outline: none;
  padding: 10px 12px;
  font-size: 15px;
  border-radius: 10px;
  cursor: pointer;
  user-select: none;
}
.user-actions-menu [data-highlighted] {
  background: var(--panel);
}
.user-actions-menu [data-disabled] {
  opacity: 0.5;
  cursor: not-allowed;
}
.user-actions-menu .danger {
  color: var(--error);
}
.user-actions-menu .separator {
  margin: 4px 8px;
  border-top: 1px solid var(--line);
}
</style>
