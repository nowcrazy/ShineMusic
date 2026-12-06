import { createRouter, createWebHistory, type RouteRecordRaw } from 'vue-router'
import { enforceIdleTimeout, isAdmin, isAuthenticated, restoreSession } from '@/services/session'
import { authenticatedLoginRedirect } from '@/services/login-redirect'

const routes: RouteRecordRaw[] = [
  {
    path: '/login',
    name: 'login',
    component: () => import('@/pages/auth/LoginView.vue'),
    meta: { title: '登录', public: true },
  },
  {
    path: '/share/playlist/:token',
    name: 'playlist-share',
    component: () => import('@/pages/share/PlaylistShareView.vue'),
    meta: { title: '分享歌单' },
  },
  {
    path: '/403',
    name: 'forbidden',
    component: () => import('@/pages/error/Forbidden.vue'),
    meta: { title: '无访问权限' },
  },
  {
    path: '/',
    component: () => import('@/layouts/AdminLayout.vue'),
    redirect: '/dashboard',
    meta: { requiresAdmin: true },
    children: [
      {
        path: 'dashboard',
        name: 'dashboard',
        component: () => import('@/pages/dashboard/index.vue'),
        meta: { title: '仪表盘' },
      },
      {
        path: 'catalog',
        name: 'catalog',
        component: () => import('@/pages/admin/catalog.vue'),
        meta: { title: '曲库管理' },
      },
      {
        path: 'import',
        name: 'import',
        component: () => import('@/pages/admin/import.vue'),
        meta: { title: '导入审核' },
      },
      {
        path: 'library-candidates',
        name: 'library-candidates',
        component: () => import('@/pages/admin/library-candidates.vue'),
        meta: { title: '公共收录审核' },
      },
      {
        path: 'requests',
        name: 'requests',
        component: () => import('@/pages/admin/requests.vue'),
        meta: { title: '点歌需求' },
      },
      {
        path: 'collections',
        name: 'collections',
        redirect: { path: '/playlists', query: { tab: 'editorial' } },
      },
      {
        path: 'playlists',
        name: 'playlists',
        component: () => import('@/pages/admin/playlists.vue'),
        meta: { title: '歌单管理' },
      },
      {
        path: 'recommendation-settings',
        name: 'recommendation-settings',
        component: () => import('@/pages/admin/recommendation-settings.vue'),
        meta: { title: '推荐策略' },
      },
      {
        path: 'invitations',
        name: 'invitations',
        component: () => import('@/pages/admin/invitation.vue'),
        meta: { title: '邀请管理' },
      },
      {
        path: 'users',
        name: 'users',
        component: () => import('@/pages/admin/users.vue'),
        meta: { title: '用户管理' },
      },
      {
        path: 'logs',
        name: 'logs',
        component: () => import('@/pages/admin/logs.vue'),
        meta: { title: '日志管理' },
      },
      {
        path: 'source-download',
        name: 'source-download',
        component: () => import('@/pages/admin/source-download.vue'),
        meta: { title: '音源抓歌' },
      },
      {
        path: 'playlist-import',
        name: 'playlist-import',
        component: () => import('@/pages/admin/playlist-import.vue'),
        meta: { title: '歌单解析' },
      },
      {
        path: 'storage',
        name: 'storage',
        component: () => import('@/pages/admin/storage.vue'),
        meta: { title: '存储治理' },
      },
      {
        path: 'mq',
        name: 'mq',
        component: () => import('@/pages/admin/mq.vue'),
        meta: { title: '消息队列' },
      },
    ],
  },
  { path: '/:pathMatch(.*)*', redirect: '/dashboard' },
]

const router = createRouter({
  history: createWebHistory(),
  routes,
})

/** Authenticated calls are cheap; unavailable sessions can retry on navigation. */
function ensureSession() {
  return restoreSession()
}

router.beforeEach(async (to) => {
  await ensureSession()
  // 空闲超时兜底：标签页长时间挂起后直接点导航，也要先清理会话再跳登录页。
  enforceIdleTimeout()
  const publicPage = to.meta.public === true

  if (publicPage) {
    if (to.name === 'login' && isAuthenticated.value) {
      const redirect = authenticatedLoginRedirect(to.query.redirect, isAdmin.value)
      if (redirect) return redirect
    }
    return true
  }

  if (!isAuthenticated.value) {
    return { name: 'login', query: { redirect: to.fullPath } }
  }
  if (to.meta.requiresAdmin === true && !isAdmin.value) {
    return { name: 'forbidden' }
  }
  return true
})

router.afterEach((to) => {
  const title = typeof to.meta.title === 'string' ? to.meta.title : ''
  const brand = to.name === 'playlist-share' ? 'ShineMusic' : 'ShineMusic 管理后台'
  document.title = title ? `${title} · ${brand}` : brand
})

export default router
