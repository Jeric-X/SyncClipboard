import { onUnmounted, ref, watch, watchEffect } from 'vue'
import { createI18n } from 'vue-i18n'

const en = {
  settings: 'Settings',
  language: 'Language',
  theme: 'Appearance',
  system: 'System',
  light: 'Light',
  dark: 'Dark',
  loginTitle: 'Sign in to your server',
  login: 'Sign in',
  logout: 'Sign out',
  userName: 'Username',
  password: 'Password',
  show: 'Show {field}',
  hide: 'Hide {field}',
  firstChange: 'Change your initial password',
  firstChangeHint: 'To access settings, change your password and sign in again with your new password.',
  account: 'Account and security',
  shared: 'This account is used for server settings and clipboard sync.',
  edit: 'Edit',
  editUserName: 'Edit username',
  rename: 'Change username',
  newUserName: 'New username',
  nameHint: 'After saving, sign in again and update the username on all your sync clients.',
  nameLimit: 'Use at most {limit} Unicode code points.',
  invalidUserName: 'Enter a non-blank username without colons or control characters.',
  sameUserName: 'Enter a different username.',
  rejectedUserName: 'The server rejected this username. Try a different one.',
  renameFailed: 'Could not save the new username. Please try again.',
  cancel: 'Cancel',
  saveUserName: 'Save username',
  renamed:
    'Username changed. Sign in with your new username and original password. Update the username on all your sync clients.',
  change: 'Change password',
  current: 'Current password',
  newPassword: 'New password',
  confirm: 'Confirm new password',
  updateClients: 'After saving, update the password on all your sync clients.',
  save: 'Save new password',
  changed: 'Password changed. Sign in again with your new password.',
  loading: 'Checking your session…',
  retry: 'Retry',
  timeout: 'Request timed out. Please try again.',
  unavailable: 'Could not reach the server. Check your connection and try again.',
  invalidLogin: 'Incorrect username or password.',
  cookies: 'Sign-in did not persist. Allow cookies for this site and try again.',
  expired: 'Your session has expired. Please sign in again.',
  wrongPassword: 'Incorrect current password.',
  mismatch: 'The new passwords do not match.',
  different: 'Enter a different, non-blank password.',
  invalidPassword: 'The server rejected the new password. Check its length and try again.',
  saveFailed: 'Could not save the new password. Please try again.',
  logoutFailed: 'Could not sign out. Please try again.',
  notFound: 'Page not found',
  home: 'Home',
}

const zh: typeof en = {
  settings: '设置',
  language: '语言',
  theme: '外观',
  system: '跟随系统',
  light: '明亮',
  dark: '深色',
  loginTitle: '登录服务器',
  login: '登录',
  logout: '退出登录',
  userName: '用户名',
  password: '密码',
  show: '显示{field}',
  hide: '隐藏{field}',
  firstChange: '修改初始密码',
  firstChangeHint: '首次登录时，请先修改密码，再用新密码重新登录以进入设置。',
  account: '账号与安全',
  shared: '服务器管理页和同步客户端共用此账号。',
  edit: '修改',
  editUserName: '修改用户名',
  rename: '修改用户名',
  newUserName: '新用户名',
  nameHint: '保存后请重新登录，并在所有同步客户端更新用户名。',
  nameLimit: '用户名最多包含 {limit} 个 Unicode 码点。',
  invalidUserName: '用户名不能为空或包含英文冒号、控制字符。',
  sameUserName: '请输入不同的用户名。',
  rejectedUserName: '服务器拒绝了此用户名，请换一个重试。',
  renameFailed: '用户名保存失败，请重试。',
  cancel: '取消',
  saveUserName: '保存用户名',
  renamed: '用户名已修改，请使用新用户名和原密码重新登录，并在所有同步客户端更新用户名。',
  change: '修改密码',
  current: '当前密码',
  newPassword: '新密码',
  confirm: '确认新密码',
  updateClients: '修改密码后，请在所有同步客户端更新密码。',
  save: '保存新密码',
  changed: '密码已修改，请使用新密码重新登录。',
  loading: '正在检查登录状态…',
  retry: '重试',
  timeout: '请求超时，请重试。',
  unavailable: '无法连接服务器，请检查网络后重试。',
  invalidLogin: '用户名或密码错误。',
  cookies: '无法保持登录状态，请允许本站使用 Cookie 后重试。',
  expired: '登录已失效，请重新登录。',
  wrongPassword: '当前密码错误。',
  mismatch: '两次输入的新密码不一致。',
  different: '新密码不能为空或与当前密码相同。',
  invalidPassword: '服务器拒绝了新密码，请检查密码长度后重试。',
  saveFailed: '新密码保存失败，请重试。',
  logoutFailed: '退出登录失败，请重试。',
  notFound: '页面不存在',
  home: '返回主页',
}

export type Message = keyof typeof en

export const i18n = createI18n({
  legacy: false,
  locale: 'en',
  fallbackLocale: 'en',
  messages: { en, zh },
})

function preference(key: string, options: string[]) {
  const value = ref('system')
  try {
    const saved = localStorage.getItem(key)
    if (saved && options.includes(saved)) value.value = saved
  } catch {
    // Storage may be disabled. Preferences still work for this tab.
  }
  watch(value, current => {
    try {
      localStorage.setItem(key, current)
    } catch {
      // Keep the in-memory selection.
    }
  })
  return value
}

export function usePreferences() {
  const language = preference('syncclipboard.language', ['en', 'zh'])
  const theme = preference('syncclipboard.theme', ['light', 'dark'])
  const browserLanguage = ref(navigator.language)
  function updateLanguage() {
    browserLanguage.value = navigator.language
  }
  window.addEventListener('languagechange', updateLanguage)
  onUnmounted(() => window.removeEventListener('languagechange', updateLanguage))

  watchEffect(() => {
    const preferred = language.value === 'system' ? browserLanguage.value : language.value
    const locale = /^zh(-|$)/i.test(preferred) ? 'zh' : 'en'
    i18n.global.locale.value = locale
    document.documentElement.lang = locale === 'zh' ? 'zh-CN' : 'en'
    document.documentElement.dataset.theme = theme.value
  })

  return { language, theme }
}
