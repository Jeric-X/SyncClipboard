<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
import FormFeedback from './FormFeedback.vue'
import Artwork from './Artwork.vue'
import CredentialField from './CredentialField.vue'
import { server, useSession } from './session'

const { t } = useI18n()
const { busy, notice, login } = useSession()
const userName = ref('')
const password = ref('')
</script>

<template>
  <main class="center">
    <section class="login">
      <Artwork name="login" />
      <h1>{{ t('loginTitle') }}</h1>
      <p class="address">
        <svg aria-hidden="true"><use href="#cloud" /></svg>
        {{ server }}
      </p>
      <form method="post" @submit.prevent="login(userName, password)">
        <fieldset class="credentials" :disabled="busy">
          <CredentialField v-model="userName" :label="t('userName')" autocomplete="username" />
          <CredentialField
            v-model="password"
            :row="2"
            :label="t('password')"
            autocomplete="current-password"
          />
          <FormFeedback
            :reserve="['invalidLogin', 'tooManyAttempts', 'expired', 'cookies', 'timeout', 'unavailable']"
          >
            <span v-if="notice" role="alert">{{ t(notice) }}</span>
          </FormFeedback>
          <button class="action" :aria-busy="busy">
            {{ t(busy ? 'signingIn' : 'login') }}
            <svg v-if="!busy" viewBox="0 0 24 24" aria-hidden="true"><path d="M4 12h16m-6-6 6 6-6 6" /></svg>
          </button>
          <div id="password-toggles"></div>
        </fieldset>
      </form>
    </section>
  </main>
</template>
