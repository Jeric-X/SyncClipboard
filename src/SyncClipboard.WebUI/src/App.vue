<script setup lang="ts">
import { computed, onUnmounted, ref, watch } from 'vue'
import { PopoverContent, PopoverRoot, PopoverTrigger } from 'reka-ui'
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
  activeAction,
  savingHistory,
  checking,
  toast,
  checkError,
  restore,
  checkVisibleSession,
  leavePage,
  logout,
  historyDirty,
} = useSession()
const router = useRouter()
const page = router.currentRoute
const narrowScreen = window.matchMedia('(max-width: 720px)')
const narrow = ref(narrowScreen.matches)
const menuOpen = ref(false)
function updateLayout() {
  menuOpen.value = false
  narrow.value = narrowScreen.matches
}
narrowScreen.addEventListener('change', updateLayout)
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

watch(toast, (message, _, onCleanup) => {
  if (!message) return
  const timer = setTimeout(() => {
    if (toast.value === message) toast.value = undefined
  }, 5000)
  onCleanup(() => clearTimeout(timer))
})

watch(page, restore, { immediate: true, flush: 'sync' })

watch([page, signedIn], () => {
  menuOpen.value = false
})

function onPageShow(event: PageTransitionEvent) {
  if (event.persisted) void restore()
}
document.addEventListener('visibilitychange', checkVisibleSession)
window.addEventListener('pagehide', leavePage)
window.addEventListener('pageshow', onPageShow)
onUnmounted(() => {
  narrowScreen.removeEventListener('change', updateLayout)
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
          :disabled="activeAction === 'logout'"
          :aria-label="t('logout')"
          @click="confirmLeave() && logout()"
        >
          <svg aria-hidden="true"><use href="#exit" /></svg>
          <span>{{ t('logout') }}</span>
        </button>
      </div>
    </header>
    <p v-if="toast" class="toast" :role="toast.role">{{ t(toast.message) }}</p>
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
        <Artwork v-if="!narrow || firstChange" name="server" />
        <svg v-else class="avatar" aria-hidden="true"><use href="#person" /></svg>
        <div class="identity">
          <strong>{{ account.userName }}</strong>
          <p>{{ server }}</p>
        </div>
        <PopoverRoot v-if="!firstChange" v-model:open="menuOpen">
          <PopoverTrigger v-if="narrow" class="menu-trigger">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 6h16M4 12h16M4 18h16" /></svg>
            {{ t('menu') }}
            <span v-if="historyDirty" class="dot" role="img" :aria-label="t('unsaved')"></span>
          </PopoverTrigger>
          <component
            :is="narrow ? PopoverContent : 'div'"
            class="settings-navigation"
            v-bind="
              narrow ? { align: 'end', sideOffset: 8, collisionPadding: 12, 'aria-label': t('menu') } : {}
            "
            @click="menuOpen = false"
          >
            <nav :aria-label="t('settings')">
              <RouterLink to="/settings/history" draggable="false">
                <svg viewBox="0 0 24 24" aria-hidden="true">
                  <path d="M3 4v5h5M3.7 8.5A9 9 0 1 1 3 14M12 7v5l3.5 2" />
                </svg>
                {{ t('history') }}
                <span v-if="historyDirty" class="dot" :aria-label="t('unsaved')" role="img"></span>
              </RouterLink>
              <RouterLink to="/settings/account" draggable="false">
                <svg aria-hidden="true"><use href="#person" /></svg>
                {{ t('account') }}
              </RouterLink>
              <RouterLink to="/settings/storage" draggable="false">
                <svg viewBox="0 0 24 24" aria-hidden="true">
                  <ellipse cx="12" cy="5" rx="8" ry="3" />
                  <path d="M4 5v14a8 3 0 0 0 16 0V5M4 12a8 3 0 0 0 16 0" />
                </svg>
                {{ t('storage') }}
              </RouterLink>
              <RouterLink to="/settings/about" draggable="false">
                <svg viewBox="0 0 24 24" aria-hidden="true">
                  <circle cx="12" cy="12" r="9" />
                  <path d="M12 8v.2M11 12h1v4h1" />
                </svg>
                {{ t('about') }}
              </RouterLink>
            </nav>
            <nav v-if="account.isOwner === true" class="admin" :aria-label="t('serverManagement')">
              <strong>{{ t('serverManagement') }}</strong>
              <RouterLink to="/admin/users" draggable="false">
                <svg viewBox="0 0 24 24" aria-hidden="true">
                  <circle cx="9" cy="8" r="4" />
                  <path d="M2 21v-2a6 6 0 0 1 6-6h2a6 6 0 0 1 6 6v2M16 4a4 4 0 0 1 0 8m2 2a6 6 0 0 1 4 6v1" />
                </svg>
                {{ t('users') }}
              </RouterLink>
              <RouterLink to="/admin/storage" draggable="false">
                <svg viewBox="0 0 24 24" aria-hidden="true">
                  <rect x="3" y="3" width="18" height="7" rx="2" />
                  <rect x="3" y="14" width="18" height="7" rx="2" />
                  <path d="M7 6.5h.1M7 17.5h.1" />
                </svg>
                {{ t('adminStorage') }}
              </RouterLink>
            </nav>
          </component>
        </PopoverRoot>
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
.toast[role='alert'] {
  inset: 16px 16px auto;
}
nav {
  display: grid;
  -webkit-user-select: none;
  user-select: none;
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
    gap: 10px;
    padding: 4px 0 16px;
    border-bottom: 1px solid var(--line);
    margin-bottom: 22px;
  }
  .avatar {
    width: 40px;
    height: 40px;
    padding: 9px;
    color: var(--blue);
    background: color-mix(in srgb, var(--blue) 10%, transparent);
    border-radius: 50%;
  }
  .identity {
    flex: 1;
    min-width: 0;
  }
  .identity strong {
    font-size: 16px;
  }
  .identity p {
    font-size: 13px;
    margin-top: 1px;
  }
  .menu-trigger {
    flex: none;
    gap: 6px;
    color: var(--muted);
    font-size: 15px;
    font-weight: 600;
    padding: 10px 12px;
    border-radius: 12px;
    background: var(--panel);
  }
  .menu-trigger svg {
    width: 18px;
  }
  .menu-trigger[aria-expanded='true'] {
    color: var(--blue);
  }
  :global(.settings-navigation) {
    width: min(264px, 100vw - 24px);
    max-height: var(--reka-popover-content-available-height);
    overflow-y: auto;
    background: var(--surface);
    padding: 6px;
    border: 1px solid var(--line);
    border-radius: 18px;
    box-shadow: 0 8px 28px #0002;
    z-index: 5;
  }
  nav {
    margin: 0;
    gap: 2px;
  }
  .admin {
    margin-top: 6px;
    padding-top: 10px;
    border-top: 1px solid var(--line);
  }
  .admin strong {
    padding: 0 12px 4px;
    font-size: 12px;
  }
  nav a {
    padding: 11px 12px;
    font-size: 15px;
    border-radius: 12px;
  }
}
</style>
