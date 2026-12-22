import { createApp } from 'vue'
import { createRouter, createWebHistory } from 'vue-router'
import App from './App.vue'
import HomeView from './HomeView.vue'
import LoginView from './LoginView.vue'
import HistoryView from './HistoryView.vue'
import AccountView from './AccountView.vue'
import { i18n } from './preferences'
import './style.css'

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/', name: 'home', component: HomeView, meta: { public: true } },
    { path: '/login', name: 'login', component: LoginView },
    { path: '/change-password', name: 'changePassword', component: AccountView },
    { path: '/settings', redirect: '/settings/history' },
    { path: '/settings/history', name: 'history', component: HistoryView },
    { path: '/settings/account', name: 'account', component: AccountView },
    { path: '/:pathMatch(.*)*', name: 'notFound', component: HomeView, meta: { public: true } },
  ],
})

createApp(App).use(i18n).use(router).mount('#app')
