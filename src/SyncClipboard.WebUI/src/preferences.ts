import { onUnmounted, ref, watch, watchEffect } from 'vue'
import { createI18n } from 'vue-i18n'

const en = {
  settings: 'Settings',
  serverManagement: 'Server management',
  users: 'Users',
  owner: 'Server owner',
  enabled: 'Active',
  disabled: 'Disabled',
  pendingPassword: 'Password change required',
  deleting: 'Deleting…',
  cleanupFailed: 'Cleanup failed',
  retryCleanup: 'Retry cleanup',
  refreshUsers: 'Refresh',
  loadingUsers: 'Loading users…',
  listFailed: 'Could not load users. Refresh to try again.',
  userChanged: 'This account changed or no longer exists. Check the list before trying again.',
  userTaken: 'This username is already in use.',
  userFailed: 'The server rejected the operation. Check the account and try again.',
  userUnknown:
    'The result is unknown. Check the list before trying again. If you missed a temporary password, reset it.',
  userTimeout:
    'The request timed out. Check the list before trying again. If you missed a temporary password, reset it.',
  createUser: 'Create user',
  createUserHint: 'The server will generate a temporary password for this user.',
  resetUser: 'Reset password',
  resetUserHint:
    'This signs the user out on all devices and stops sync. Anyone with the temporary password can take over this account and access its data.',
  disableUser: 'Disable',
  disableUserHint:
    'This signs the user out and blocks sign-in and sync. Stored data still counts toward usage and remains subject to automatic cleanup.',
  enableUser: 'Enable',
  enableUserHint: 'The user can sign in again with the same password. Old sessions stay signed out.',
  deleteUser: 'Delete permanently',
  deleteUserHint:
    'This cannot be undone. The account, clipboard, attachments and all history, including favorites, pinned and protected records, will be erased from the server. Backups and local copies will remain. Remove saved credentials from old devices.',
  deleteAccepted:
    'Deletion requested. Cleanup may take time. The account disappears from the list when complete.',
  deleteComplete: 'Account deleted.',
  temporaryPassword: 'Temporary password',
  temporaryHint:
    'Shown only once. Send it privately to the user. They must change it before syncing. If lost, reset the password again.',
  close: 'Close',
  language: 'Language',
  theme: 'Appearance',
  system: 'System',
  light: 'Light',
  dark: 'Dark',
  loginTitle: 'Sign in to your server',
  login: 'Sign in',
  signingIn: 'Signing in…',
  loadingSettings: 'Loading settings…',
  logout: 'Sign out',
  userName: 'Username',
  password: 'Password',
  show: 'Show {field}',
  hide: 'Hide {field}',
  firstChange: 'Set up your account',
  saveCredentials: 'Save username and password',
  credentialsChanged: 'Account updated. Sign in again with your new credentials.',
  invalidCredentials:
    'Choose a different password and check that the username is available and the credentials are not too long.',
  firstChangeHint: 'Please set a new password.',
  about: 'About',
  aboutHint: 'SyncClipboard syncs text, images, files and clipboard history across your devices.',
  documentation: 'Documentation',
  download: 'Download the latest release',
  source: 'Source code on GitHub',
  issues: 'Report an issue',
  history: 'History',
  historyHint: 'These rules apply to server history. Each device has its own local settings.',
  retention: 'Retention rules',
  count: 'Record limit',
  countHint: 'Enter 0 for no limit.',
  duration: 'Keep records for',
  durationHint: 'From the last access or edit. Enter 0 for no limit.',
  unit: 'Time unit',
  minutes: 'Minutes',
  hours: 'Hours',
  days: 'Days',
  protection: 'Automatic cleanup exceptions',
  tagged: 'Keep tagged records',
  titled: 'Keep titled records',
  protectionHint:
    'Cleanup skips favorites, pinned records and protected records, so the total may exceed the limit.',
  invalidCount: 'Enter a whole number from 0 to 4294967295.',
  invalidDuration: 'Enter a non-negative whole number equivalent to at most 4294967295 minutes.',
  loadingHistory: 'Loading history settings…',
  historyLoadFailed: 'Could not load history settings.',
  historySaveFailed: 'Could not save history settings. Please try again.',
  unconfirmedHint: 'The save could not be confirmed. Choose Undo changes to reload the server settings.',
  historyRejected: 'The server rejected these settings. Check the record limit and retention period.',
  saveHistory: 'Save settings',
  undo: 'Undo changes',
  saved: 'Settings saved',
  unsaved: 'Unsaved changes',
  leaveSaving: 'Leave while saving? The server may still apply these settings.',
  discardHistory: 'Discard unsaved changes to history settings and leave?',
  account: 'Account and security',
  shared: 'This account is used for server settings and clipboard sync.',
  edit: 'Edit',
  editUserName: 'Edit username',
  rename: 'Change username',
  newUserName: 'New username',
  nameHint: 'After saving, sign in again and update the username on all your sync clients.',
  nameLimit: 'Use at most {limit} Unicode code points.',
  invalidUserName:
    'Enter a non-blank username without leading or trailing spaces, colons, control characters or invisible characters.',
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
  tooManyAttempts: 'Too many attempts. Please try again later.',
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
  serverManagement: '服务器管理',
  users: '用户管理',
  owner: '站长',
  enabled: '正常',
  disabled: '已禁用',
  pendingPassword: '待改密',
  deleting: '删除中…',
  cleanupFailed: '清理失败',
  retryCleanup: '重试清理',
  refreshUsers: '刷新',
  loadingUsers: '正在加载用户…',
  listFailed: '用户列表加载失败，请刷新重试。',
  userChanged: '账号已变更或不存在，请核对列表后再操作。',
  userTaken: '该用户名已被使用。',
  userFailed: '服务器拒绝了本次操作，请核对账号后重试。',
  userUnknown: '无法确认操作结果，请先核对列表。如未收到临时密码，请重新重置密码。',
  userTimeout: '请求超时，请先核对列表。如未收到临时密码，请重新重置密码。',
  createUser: '创建用户',
  createUserHint: '服务器将为普通用户生成临时密码。',
  resetUser: '重置密码',
  resetUserHint: '该用户的所有设备将退出登录并停止同步。持有临时密码的人可以接管此账号并访问其中的数据。',
  disableUser: '禁用',
  disableUserHint: '该用户将退出登录，无法再登录或同步。已有数据仍占用配额，自动清理规则继续生效。',
  enableUser: '恢复',
  enableUserHint: '该用户可使用原密码重新登录，旧会话不会恢复。',
  deleteUser: '永久删除',
  deleteUserHint:
    '此操作不可恢复。服务器将删除账号、剪贴板、附件和全部历史记录，包括收藏、置顶和受保护的记录。外部备份和设备本地副本仍会保留，请移除旧设备保存的凭据。',
  deleteAccepted: '删除请求已受理。清理可能需要一些时间，完成后该账号会从列表中消失。',
  deleteComplete: '账号已删除。',
  temporaryPassword: '临时密码',
  temporaryHint: '临时密码仅显示一次，请私下转交给用户。用户需先修改密码才能同步。如有遗失，请再次重置。',
  close: '关闭',
  language: '语言',
  theme: '外观',
  system: '跟随系统',
  light: '明亮',
  dark: '深色',
  loginTitle: '登录服务器',
  login: '登录',
  signingIn: '正在登录…',
  loadingSettings: '正在加载设置…',
  logout: '退出登录',
  userName: '用户名',
  password: '密码',
  show: '显示{field}',
  hide: '隐藏{field}',
  firstChange: '设置用户名和密码',
  saveCredentials: '保存用户名和密码',
  credentialsChanged: '账号已更新，请使用新凭据重新登录。',
  invalidCredentials: '请使用不同的新密码，并检查用户名是否已被使用或凭据过长。',
  firstChangeHint: '请设置新密码。',
  about: '关于',
  aboutHint: 'SyncClipboard 可在多台设备间同步文本、图片、文件和剪贴板历史记录。',
  documentation: '使用文档',
  download: '下载最新版本',
  source: 'GitHub 源码',
  issues: '反馈问题',
  history: '历史记录',
  historyHint: '设置服务器的清理规则。各设备的本地保留设置独立生效。',
  retention: '保留规则',
  count: '记录上限',
  countHint: '设为 0 则不限条数',
  duration: '保留时长',
  durationHint: '从最近一次访问或修改算起，设为 0 则不限时长',
  unit: '时间单位',
  minutes: '分钟',
  hours: '小时',
  days: '天',
  protection: '自动清理保护',
  tagged: '保留带标签的记录',
  titled: '保留带标题的记录',
  protectionHint: '自动清理会跳过收藏、置顶和受保护的记录，实际条数可能超过上限。',
  invalidCount: '记录上限请输入 0 到 4294967295 之间的整数。',
  invalidDuration: '请输入非负整数，换算后不能超过 4294967295 分钟。',
  loadingHistory: '正在加载历史记录设置…',
  historyLoadFailed: '历史记录设置加载失败。',
  historySaveFailed: '历史记录设置保存失败，请重试。',
  unconfirmedHint: '无法确认是否已保存。点“撤销修改”将重新加载服务器上的设置。',
  historyRejected: '服务器拒绝了此设置，请检查记录上限和保留时长。',
  saveHistory: '保存设置',
  undo: '撤销修改',
  saved: '设置已保存',
  unsaved: '有未保存的修改',
  leaveSaving: '正在保存，确定离开？服务器仍可能应用这些设置。',
  discardHistory: '放弃历史记录设置中未保存的修改并离开？',
  account: '账号与安全',
  shared: '服务器管理页和同步客户端共用此账号。',
  edit: '修改',
  editUserName: '修改用户名',
  rename: '修改用户名',
  newUserName: '新用户名',
  nameHint: '保存后请重新登录，并在所有同步客户端更新用户名。',
  nameLimit: '用户名最多包含 {limit} 个 Unicode 码点。',
  invalidUserName: '用户名不能为空，首尾不能有空白，也不能包含英文冒号、控制字符或不可见字符。',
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
  tooManyAttempts: '尝试次数过多，请稍后重试。',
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
