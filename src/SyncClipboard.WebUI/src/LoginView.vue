<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import Artwork from './Artwork.vue'
import CredentialField from './CredentialField.vue'
import { server, useSession } from './session'

const { t } = useI18n()
const { busy, notice, login } = useSession()
const userName = ref('')
const password = ref('')
const success = computed(
  () => notice.value === 'changed' || notice.value === 'renamed' || notice.value === 'credentialsChanged',
)
watch(
  success,
  (show, _, onCleanup) => {
    if (!show) return
    const timer = setTimeout(() => {
      if (success.value) notice.value = undefined
    }, 5000)
    onCleanup(() => clearTimeout(timer))
  },
  { immediate: true },
)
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
          <p v-if="notice" :class="success ? 'toast' : 'status'" role="status">
            {{ t(notice) }}
          </p>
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

<style scoped>
.toast {
  position: fixed;
  inset: auto 16px 24px;
  margin: auto;
  width: fit-content;
  max-width: min(440px, 100% - 32px);
  padding: 12px 18px;
  border-radius: 14px;
  background: var(--text);
  color: var(--surface);
  box-shadow: 0 4px 16px #0002;
  pointer-events: none;
  z-index: 2;
}
</style>
