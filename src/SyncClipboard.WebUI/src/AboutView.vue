<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { useSession } from './session'

const { t, locale } = useI18n()
const { notice } = useSession()
const repository = 'https://github.com/Jeric-X/SyncClipboard'
const links = computed(() => [
  {
    label: t('documentation'),
    href: locale.value === 'zh' ? 'https://syncclipboard.top/' : 'https://syncclipboard.top/en/',
  },
  { label: t('download'), href: repository + '/releases/latest' },
  { label: t('source'), href: repository },
  { label: t('issues'), href: repository + '/issues' },
  { label: t('license'), href: repository + '/blob/master/LICENSE' },
])
</script>

<template>
  <section>
    <h1>{{ t('about') }}</h1>
    <p>{{ t('aboutHint') }}</p>
    <div class="links">
      <a v-for="link in links" :key="link.href" :href="link.href" target="_blank" rel="noreferrer">
        {{ link.label }}
        <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M6 18 18 6M7 6h11v11" /></svg>
      </a>
    </div>
    <p v-if="notice" class="status" role="alert">{{ t(notice) }}</p>
  </section>
</template>

<style scoped>
.links {
  margin-top: 25px;
  border-radius: 18px;
  background: var(--panel);
  padding: 0 20px;
}
.links a {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 16px 0;
  font-weight: 600;
  text-decoration: none;
}
.links a + a {
  border-top: 1px solid var(--line);
}
.links a:hover {
  text-decoration: underline;
}
.links svg {
  width: 18px;
  height: 18px;
}
</style>
