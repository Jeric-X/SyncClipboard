import { createApp } from 'vue'
import { createRouter, createWebHistory } from 'vue-router'
import App from './App.vue'
import NotFoundView from './NotFoundView.vue'
import LoginView from './LoginView.vue'
import HistoryView from './HistoryView.vue'
import AccountView from './AccountView.vue'
import AboutView from './AboutView.vue'
import { i18n } from './preferences'
import { managementEnabled } from './session'
import './style.css'

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/', redirect: '/settings/history' },
    { path: '/login', name: 'login', component: LoginView },
    { path: '/change-password', name: 'changePassword', component: AccountView },
    { path: '/settings', redirect: '/settings/history' },
    { path: '/settings/history', name: 'history', component: HistoryView },
    { path: '/settings/account', name: 'account', component: AccountView },
    { path: '/settings/about', name: 'about', component: AboutView },
    { path: '/:pathMatch(.*)*', name: 'notFound', component: NotFoundView, meta: { public: true } },
  ],
})

if (managementEnabled) {
  router.addRoute({
    path: '/admin/users',
    name: 'users',
    component: () => import('./UsersView.vue'),
    meta: { owner: true },
  })
  const storage = () => import('./StorageView.vue')
  router.addRoute({ path: '/settings/storage', name: 'storage', component: storage })
  router.addRoute({ path: '/admin/storage', name: 'adminStorage', component: storage, meta: { owner: true } })
}

// Text inputs can match :focus-visible even after a pointer click.
document.addEventListener(
  'pointerdown',
  () => document.documentElement.setAttribute('data-pointer', ''),
  true,
)
document.addEventListener(
  'keydown',
  event => {
    if (event.key === 'Tab') document.documentElement.removeAttribute('data-pointer')
  },
  true,
)

createApp(App).use(i18n).use(router).mount('#app')
