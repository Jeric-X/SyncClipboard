<script setup lang="ts">
import { computed, onUnmounted, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { RouterLink, useRouter } from 'vue-router'
import Artwork from './Artwork.vue'
import { usePreferences } from './preferences'
import { useSession } from './session'

const { t } = useI18n()
const { language, theme } = usePreferences()
const { account, busy, checking, checkError, restore, leavePage, logout } = useSession()
const page = useRouter().currentRoute
const firstChange = computed(() => page.value.name === 'changePassword')
const signedIn = computed(() => account.value && !checking.value && !checkError.value)

watch(page, restore, { immediate: true, flush: 'sync' })

function onPageShow(event: PageTransitionEvent) {
  if (event.persisted) void restore()
}
window.addEventListener('pagehide', leavePage)
window.addEventListener('pageshow', onPageShow)
onUnmounted(() => {
  leavePage()
  window.removeEventListener('pagehide', leavePage)
  window.removeEventListener('pageshow', onPageShow)
})
</script>

<template>
  <RouterView v-if="page.meta.public" />
  <template v-else-if="page.matched.length">
    <Artwork name="symbols" />
    <header>
      <component :is="firstChange ? 'span' : RouterLink" class="brand" :to="firstChange ? undefined : '/'">
        <svg aria-hidden="true"><use href="#brand" /></svg>
        SyncClipboard
      </component>
      <span v-if="signedIn && !firstChange" class="site-title">{{ t('settings') }}</span>
      <div class="tools">
        <label class="picker">
          <svg aria-hidden="true"><use href="#language" /></svg>
          <select v-model="language" :aria-label="t('language')" :title="t('language')">
            <option value="system">{{ t('system') }}</option>
            <option value="zh" lang="zh-CN">简体中文</option>
            <option value="en" lang="en">English</option>
          </select>
        </label>
        <label class="picker">
          <svg aria-hidden="true">
            <use :href="theme === 'system' ? '#system' : theme === 'light' ? '#sun' : '#moon'" />
          </svg>
          <select v-model="theme" :aria-label="t('theme')" :title="t('theme')">
            <option value="system">{{ t('system') }}</option>
            <option value="light">{{ t('light') }}</option>
            <option value="dark">{{ t('dark') }}</option>
          </select>
        </label>
        <button v-if="signedIn" class="logout" :disabled="busy" :aria-label="t('logout')" @click="logout">
          <svg aria-hidden="true"><use href="#exit" /></svg>
          <span>{{ t('logout') }}</span>
        </button>
      </div>
    </header>
    <main v-if="checking" class="center" role="status">{{ t('loading') }}</main>
    <main v-else-if="checkError" class="center">
      <p role="alert">{{ t(checkError) }}</p>
      <button class="action" @click="restore">{{ t('retry') }}</button>
    </main>
    <RouterView v-else />
  </template>
</template>
