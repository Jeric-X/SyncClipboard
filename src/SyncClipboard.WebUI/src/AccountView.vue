<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import EncryptionSettings from './EncryptionSettings.vue'
import FormFeedback from './FormFeedback.vue'
import CredentialField from './CredentialField.vue'
import SaveActions from './SaveActions.vue'
import UserNameDialog from './UserNameDialog.vue'
import { useSession, validNewUserName } from './session'

const { t } = useI18n()
const { account, busy, activeAction, notice, changePassword } = useSession()
const userName = ref(account.value?.userName ?? '')
const initialErrors = ['invalidUserName', 'nameLimit', 'userTaken'] as const
const current = ref('')
const replacement = ref('')
const confirmation = ref('')

function save() {
  if (!account.value) return
  const initial = account.value.passwordChangeRequired
  const renaming = initial && userName.value !== account.value.userName
  if (renaming && !validNewUserName(userName.value)) {
    notice.value = 'invalidUserName'
  } else if (renaming && Array.from(userName.value).length > 64) {
    notice.value = 'nameLimit'
  } else if (!initial && !current.value) {
    notice.value = 'enterCurrentPassword'
  } else if (!replacement.value.trim()) {
    notice.value = 'emptyPassword'
  } else if (!initial && replacement.value === current.value) {
    notice.value = 'unchangedPassword'
  } else if (replacement.value !== confirmation.value) {
    notice.value = 'mismatch'
  } else {
    const newPassword = replacement.value
    void changePassword(
      initial ? { userName: userName.value, newPassword } : { currentPassword: current.value, newPassword },
    )
  }
}
</script>

<template>
  <section v-if="account">
    <template v-if="account.passwordChangeRequired">
      <h1>{{ t('firstChange') }}</h1>
      <p>{{ t('firstChangeHint') }}</p>
    </template>
    <template v-else>
      <h1>{{ t('account') }}</h1>
      <p>{{ t('shared') }}</p>
      <div class="account-name">
        <svg aria-hidden="true"><use href="#person" /></svg>
        <div>
          <small>{{ t('userName') }}</small>
          {{ account.userName }}
        </div>
        <UserNameDialog :user-name="account.userName" />
      </div>
      <EncryptionSettings />
    </template>
    <form method="post" novalidate @submit.prevent="save">
      <fieldset class="credentials" :disabled="busy">
        <CredentialField
          v-if="account.passwordChangeRequired"
          v-model="userName"
          :label="t('userName')"
          autocomplete="username"
        />
        <template v-else>
          <legend>{{ t('change') }}</legend>
          <input type="hidden" autocomplete="username" :value="account.userName" />
          <CredentialField v-model="current" :row="1" :label="t('current')" autocomplete="current-password" />
        </template>
        <CredentialField
          v-model="replacement"
          :row="2"
          :label="t('newPassword')"
          autocomplete="new-password"
        />
        <CredentialField v-model="confirmation" :row="3" :label="t('confirm')" autocomplete="new-password" />
        <p v-if="!account.passwordChangeRequired">{{ t('updateClients') }}</p>
        <FormFeedback
          :reserve="[
            'emptyPassword',
            'unchangedPassword',
            'mismatch',
            'enterCurrentPassword',
            'wrongPassword',
            'credentialsTooLong',
            'saveFailed',
            'unavailable',
            'tooManyAttempts',
            ...(account.passwordChangeRequired ? initialErrors : []),
          ]"
        >
          <span v-if="notice" role="alert">{{ t(notice, { limit: 64 }) }}</span>
        </FormFeedback>
        <SaveActions
          :label="t(account.passwordChangeRequired ? 'saveCredentials' : 'save')"
          :saving="activeAction === 'changePassword'"
        />
        <div id="password-toggles"></div>
      </fieldset>
    </form>
  </section>
</template>
