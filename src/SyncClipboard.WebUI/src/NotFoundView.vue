<script setup lang="ts">
import { useI18n } from 'vue-i18n'

const { t } = useI18n()
</script>

<template>
  <main class="center">
    <h1>{{ t('notFound') }}</h1>
    <RouterLink to="/">{{ t('home') }}</RouterLink>
  </main>
</template>
