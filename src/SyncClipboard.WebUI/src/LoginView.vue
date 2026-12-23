<script setup lang="ts">
import { ref } from 'vue'
import { useI18n } from 'vue-i18n'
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
        <fieldset :disabled="busy">
          <CredentialField v-model="userName" :label="t('userName')" autocomplete="username" />
          <CredentialField v-model="password" :label="t('password')" autocomplete="current-password" />
          <p
            v-if="notice"
            class="status"
            :class="{
              success: notice === 'changed' || notice === 'renamed' || notice === 'credentialsChanged',
            }"
            role="status"
          >
            {{ t(notice) }}
          </p>
          <button class="action">
            {{ t(busy ? 'signingIn' : 'login') }}
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 12h16m-6-6 6 6-6 6" /></svg>
          </button>
        </fieldset>
      </form>
    </section>
  </main>
</template>
