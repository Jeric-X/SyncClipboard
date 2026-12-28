import { env } from 'node:process'
import vue from '@vitejs/plugin-vue'
import { defineConfig } from 'vite'

export default defineConfig({
  plugins: [vue()],
  base: './',
  server: {
    cors: false,
    proxy: {
      '^/api(?:[/?]|$)': env.SYNCCLIPBOARD_API_TARGET || 'http://127.0.0.1:5033',
    },
  },
  preview: {
    proxy: {},
  },
})
