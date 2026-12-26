<script setup lang="ts">
import { computed, onUnmounted, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { RouterLink, useRouter } from 'vue-router'
import Picker from './Picker.vue'
import Artwork from './Artwork.vue'
import { usePreferences } from './preferences'
import { server, useSession } from './session'

const { t } = useI18n()
const { language, theme } = usePreferences()
const {
  account,
  busy,
  activeAction,
  savingHistory,
  checking,
  checkError,
  restore,
  checkVisibleSession,
  leavePage,
  logout,
  historyDirty,
} = useSession()
const router = useRouter()
const page = router.currentRoute
const firstChange = computed(() => page.value.name === 'changePassword')
const settings = computed(
  () =>
    page.value.name === 'history' ||
    page.value.name === 'account' ||
    page.value.name === 'about' ||
    page.value.name === 'storage' ||
    page.value.meta.owner,
)
const signedIn = computed(
  () =>
    account.value &&
    !checkError.value &&
    (!checking.value || (settings.value && !account.value.passwordChangeRequired)),
)
const languages = computed(() => [
  { value: 'system', label: t('system') },
  { value: 'zh', label: '简体中文', lang: 'zh-CN' },
  { value: 'en', label: 'English', lang: 'en' },
])
const themes = computed(() => [
  { value: 'system', label: t('system') },
  { value: 'light', label: t('light') },
  { value: 'dark', label: t('dark') },
])

function confirmLeave() {
  return !historyDirty.value || window.confirm(t(savingHistory.value ? 'leaveSaving' : 'discardHistory'))
}

// Expired sessions and completed sign-outs must always reach the login page.
const removeGuard = router.beforeEach(() => !account.value || confirmLeave())

function beforeUnload(event: BeforeUnloadEvent) {
  event.preventDefault()
  event.returnValue = true
}

watch(historyDirty, (dirty, _, onCleanup) => {
  if (!dirty) return
  window.addEventListener('beforeunload', beforeUnload)
  onCleanup(() => window.removeEventListener('beforeunload', beforeUnload))
})

watch(page, restore, { immediate: true, flush: 'sync' })

function onPageShow(event: PageTransitionEvent) {
  if (event.persisted) void restore()
}
document.addEventListener('visibilitychange', checkVisibleSession)
window.addEventListener('pagehide', leavePage)
window.addEventListener('pageshow', onPageShow)
onUnmounted(() => {
  removeGuard()
  leavePage()
  document.removeEventListener('visibilitychange', checkVisibleSession)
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
        <Picker v-model="language" :label="t('language')" :options="languages">
          <svg aria-hidden="true"><use href="#language" /></svg>
        </Picker>
        <Picker v-model="theme" :label="t('theme')" :options="themes">
          <svg aria-hidden="true">
            <use href="#sun" stroke="light-dark(currentColor, transparent)" />
            <use href="#moon" stroke="light-dark(transparent, currentColor)" />
          </svg>
        </Picker>
        <button
          v-if="signedIn"
          class="logout"
          :aria-busy="activeAction === 'logout'"
          :disabled="busy || checking"
          :aria-label="t('logout')"
          @click="confirmLeave() && logout()"
        >
          <svg aria-hidden="true"><use href="#exit" /></svg>
          <span>{{ t('logout') }}</span>
        </button>
      </div>
    </header>
    <main v-if="checking && !signedIn" class="center loading" role="status">
      {{ t(page.name === 'login' ? 'loading' : 'loadingSettings') }}
    </main>
    <main v-else-if="checkError" class="center">
      <p role="alert">{{ t(checkError) }}</p>
      <button class="action" @click="restore">
        {{ t(checkError === 'sessionChanged' ? 'refreshUsers' : 'retry') }}
      </button>
    </main>
    <main v-else-if="account && page.name !== 'login'" class="settings">
      <aside>
        <Artwork name="server" />
        <div>
          <strong>{{ account.userName }}</strong>
          <p>{{ server }}</p>
        </div>
        <nav v-if="!firstChange" :aria-label="t('settings')">
          <RouterLink to="/settings/history">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <path d="M3 4v5h5M3.7 8.5A9 9 0 1 1 3 14M12 7v5l3.5 2" />
            </svg>
            {{ t('history') }}
            <span v-if="historyDirty" class="dot" :aria-label="t('unsaved')" role="img"></span>
          </RouterLink>
          <RouterLink to="/settings/account">
            <svg aria-hidden="true"><use href="#person" /></svg>
            {{ t('account') }}
          </RouterLink>
          <RouterLink to="/settings/storage">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <ellipse cx="12" cy="5" rx="8" ry="3" />
              <path d="M4 5v14a8 3 0 0 0 16 0V5M4 12a8 3 0 0 0 16 0" />
            </svg>
            {{ t('storage') }}
          </RouterLink>
          <RouterLink to="/settings/about">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <circle cx="12" cy="12" r="9" />
              <path d="M12 8v.2M11 12h1v4h1" />
            </svg>
            {{ t('about') }}
          </RouterLink>
        </nav>
        <nav
          v-if="!firstChange && account.isOwner === true"
          class="admin"
          :aria-label="t('serverManagement')"
        >
          <strong>{{ t('serverManagement') }}</strong>
          <RouterLink to="/admin/users">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <circle cx="9" cy="8" r="4" />
              <path d="M2 21v-2a6 6 0 0 1 6-6h2a6 6 0 0 1 6 6v2M16 4a4 4 0 0 1 0 8m2 2a6 6 0 0 1 4 6v1" />
            </svg>
            {{ t('users') }}
          </RouterLink>
          <RouterLink to="/admin/storage">
            <svg viewBox="0 0 24 24" aria-hidden="true">
              <rect x="3" y="3" width="18" height="7" rx="2" />
              <rect x="3" y="14" width="18" height="7" rx="2" />
              <path d="M7 6.5h.1M7 17.5h.1" />
            </svg>
            {{ t('adminStorage') }}
          </RouterLink>
        </nav>
      </aside>
      <section v-if="checking" class="loading" role="status">{{ t('loadingSettings') }}</section>
      <RouterView
        v-else-if="!page.meta.owner || (account.isOwner === true && !account.passwordChangeRequired)"
      />
    </main>
    <RouterView v-else-if="page.name === 'login'" />
  </template>
</template>

<style scoped>
nav {
  display: grid;
  gap: 4px;
  margin-top: 28px;
}
.admin strong {
  text-align: left;
  color: var(--secondary);
  padding: 0 16px 4px;
  font-size: 14px;
}
nav a {
  display: flex;
  align-items: center;
  gap: 12px;
  border-radius: 14px;
  padding: 14px 16px;
  color: var(--secondary);
  text-decoration: none;
  font-weight: 600;
  text-align: left;
}
nav a:hover {
  background: var(--panel);
}
nav a[aria-current] {
  color: light-dark(#0067d9, #73b7ff);
  background: color-mix(in srgb, var(--blue) 10%, transparent);
}
.dot {
  width: 7px;
  height: 7px;
  background: currentColor;
  border-radius: 50%;
  flex: none;
}
@media (max-width: 720px) {
  aside {
    display: grid;
    grid-template-columns: minmax(0, 1fr) auto;
  }
  aside nav {
    grid-column: 1 / -1;
    order: 2;
    margin: 0;
    padding: 4px;
    grid-auto-flow: column;
    grid-auto-columns: minmax(0, auto);
    background: var(--panel);
    border-radius: 26px;
  }
  aside .admin {
    grid-template-columns: 1fr auto 1fr;
    align-items: center;
  }
  .admin strong {
    padding: 0 6px;
    text-align: center;
  }
  nav a {
    padding: 10px 4px;
    border-radius: 24px;
    justify-content: center;
    text-align: center;
    gap: 6px;
    font-size: 14px;
  }
  nav a[aria-current] {
    background: var(--surface);
    box-shadow: 0 1px 5px rgb(0 0 0 / 8%);
  }
}
@media (max-width: 540px) {
  nav svg {
    display: none;
  }
}
</style>
