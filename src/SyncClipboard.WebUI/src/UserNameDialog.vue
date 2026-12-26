<script setup lang="ts">
import {
  DialogClose,
  DialogContent,
  DialogDescription,
  DialogOverlay,
  DialogPortal,
  DialogRoot,
  DialogTitle,
  DialogTrigger,
} from 'reka-ui'
import { computed, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import FormFeedback from './FormFeedback.vue'
import CredentialField from './CredentialField.vue'
import SaveActions from './SaveActions.vue'
import { useSession, validNewUserName } from './session'

const props = defineProps<{ userName: string }>()
const { t } = useI18n()
const { busy, activeAction, changeUserName, userNameError } = useSession()
const open = ref(false)
const draft = ref('')
const limit = 64
const count = computed(() => Array.from(draft.value).length)

function toggle(value: boolean) {
  if (busy.value) return
  open.value = value
  draft.value = props.userName
  userNameError.value = undefined
}

function save() {
  if (count.value > limit) return
  if (!validNewUserName(draft.value)) {
    userNameError.value = 'invalidUserName'
  } else if (draft.value === props.userName) {
    userNameError.value = 'sameUserName'
  } else {
    void changeUserName(draft.value)
  }
}
</script>

<template>
  <DialogRoot :open="open" @update:open="toggle">
    <DialogTrigger class="edit" :aria-label="t('editUserName')" :disabled="busy">{{
      t('edit')
    }}</DialogTrigger>
    <DialogPortal>
      <DialogOverlay class="overlay" />
      <DialogContent class="rename">
        <DialogTitle>{{ t('rename') }}</DialogTitle>
        <DialogDescription>{{ t('nameHint') }}</DialogDescription>
        <form method="post" novalidate @submit.prevent="save">
          <fieldset :disabled="busy">
            <CredentialField
              v-model="draft"
              :label="t('newUserName')"
              autocomplete="username"
              @update:model-value="userNameError = undefined"
            />
            <p class="count">{{ count }} / {{ limit }}</p>
            <FormFeedback
              :reserve="[
                'nameLimit',
                'invalidUserName',
                'sameUserName',
                'userTaken',
                'rejectedUserName',
                'renameFailed',
                'unavailable',
              ]"
            >
              <span v-if="count > limit" role="alert">{{ t('nameLimit', { limit }) }}</span>
              <span v-else-if="userNameError" role="alert">{{ t(userNameError) }}</span>
            </FormFeedback>
            <SaveActions
              :label="t('saveUserName')"
              :saving="activeAction === 'changeUserName'"
              :disabled="count > limit"
            >
              <DialogClose>{{ t('cancel') }}</DialogClose>
            </SaveActions>
          </fieldset>
        </form>
      </DialogContent>
    </DialogPortal>
  </DialogRoot>
</template>

<style scoped>
.edit {
  margin-left: auto;
  flex: none;
  color: var(--muted);
  background: var(--surface);
  padding: 8px 16px;
  font-weight: 600;
}
.overlay {
  position: fixed;
  inset: 0;
  background: rgb(0 0 0 / 38%);
}
.rename {
  position: fixed;
  top: 50%;
  left: 50%;
  transform: translate(-50%, -50%);
  width: min(440px, 100% - 32px);
  max-height: calc(100dvh - 32px);
  overflow: auto;
  background: var(--surface);
  border-radius: 22px;
  padding: 24px;
}
h2 {
  margin: 0;
  font-size: 22px;
}
.count {
  text-align: right;
  font-variant-numeric: tabular-nums;
}
</style>
