<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import Artwork from './Artwork.vue'
import CredentialField from './CredentialField.vue'
import UserNameDialog from './UserNameDialog.vue'
import { server, useSession } from './session'

const { t } = useI18n()
const { account, busy, notice, changePassword } = useSession()
const current = ref('')
const replacement = ref('')
const confirmation = ref('')

function save() {
  if (!replacement.value.trim() || replacement.value === current.value) {
    notice.value = 'different'
  } else if (replacement.value !== confirmation.value) {
    notice.value = 'mismatch'
  } else {
    void changePassword(current.value, replacement.value)
  }
}
</script>

<template>
  <main v-if="account" class="settings">
    <aside>
      <Artwork name="server" />
      <div>
        <strong>{{ account.userName }}</strong>
        <p>{{ server }}</p>
      </div>
    </aside>
    <section>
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
      </template>
      <form method="post" @submit.prevent="save">
        <fieldset :disabled="busy">
          <legend>{{ t('change') }}</legend>
          <input type="hidden" autocomplete="username" :value="account.userName" />
          <CredentialField v-model="current" :label="t('current')" autocomplete="current-password" />
          <CredentialField v-model="replacement" :label="t('newPassword')" autocomplete="new-password" />
          <CredentialField v-model="confirmation" :label="t('confirm')" autocomplete="new-password" />
          <p>{{ t('updateClients') }}</p>
          <p v-if="notice" class="status" role="alert">{{ t(notice) }}</p>
          <button class="action">{{ t('save') }}</button>
        </fieldset>
      </form>
    </section>
  </main>
</template>
