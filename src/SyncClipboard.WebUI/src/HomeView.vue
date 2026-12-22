<script setup lang="ts">
import { useI18n } from 'vue-i18n'
import { useRoute } from 'vue-router'

const { t } = useI18n()
const route = useRoute()
</script>

<template>
  <main class="center">
    <template v-if="route.name === 'notFound'">
      <h1>{{ t('notFound') }}</h1>
      <RouterLink to="/">{{ t('home') }}</RouterLink>
    </template>
    <RouterLink v-else class="action" to="/settings">{{ t('settings') }}</RouterLink>
  </main>
</template>
