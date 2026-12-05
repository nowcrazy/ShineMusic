<script setup lang="ts">
import AdminDialogActions from '@/components/common/AdminDialogActions.vue'
/**
 * 管理后台主布局：左侧固定导航 + 顶部访问标签条与账号菜单 + 右侧内容区。
 */
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessageBox, ElMessage } from 'element-plus'
import {
  ArrowDown,
  ChatDotRound,
  Close,
  Coin,
  Collection,
  Document,
  Download,
  EditPen,
  Bell,
  Expand,
  Fold,
  Headset,
  HomeFilled,
  Key,
  Link,
  Odometer,
  Picture,
  Postcard,
  SwitchButton,
  UploadFilled,
  User,
  UserFilled,
} from '@element-plus/icons-vue'
import { useAdminStore } from '@/stores/admin'
import { currentUser, loadCurrentUser, logout } from '@/services/session'
import { useCurrentAvatar } from '@/services/avatar'
import { changePassword, deleteAvatar, updateDisplayName, uploadAvatar } from '@/services/profile'
import AdminPlayerBar from '@/components/AdminPlayerBar.vue'

const route = useRoute()
const router = useRouter()
const store = useAdminStore()
const compactQuery = typeof window === 'undefined' ? null : window.matchMedia('(max-width: 768px)')
function adaptSidebar() {
  if (compactQuery?.matches) store.sidebarCollapsed = true
}
onMounted(() => {
  adaptSidebar()
  compactQuery?.addEventListener('change', adaptSidebar)
})
onUnmounted(() => compactQuery?.removeEventListener('change', adaptSidebar))

const menuGroups = [
  {
    index: 'library',
    label: '曲库与推荐',
    icon: Headset,
    items: [
      { path: '/catalog', label: '曲库管理', icon: Headset },
      { path: '/playlists', label: '歌单管理', icon: Collection },
      { path: '/recommendation-settings', label: '推荐策略', icon: Odometer },
    ],
  },
  {
    index: 'acquisition',
    label: '音源采集',
    icon: Download,
    items: [
      { path: '/source-download', label: '音源抓歌', icon: Download },
      { path: '/playlist-import', label: '歌单解析', icon: Link },
    ],
  },
  {
    index: 'review',
    label: '入库审核',
    icon: UploadFilled,
    items: [
      { path: '/import', label: '导入审核', icon: UploadFilled },
      { path: '/library-candidates', label: '公共收录审核', icon: Headset },
    ],
  },
  {
    index: 'users',
    label: '用户运营',
    icon: UserFilled,
    items: [
      { path: '/requests', label: '点歌需求', icon: ChatDotRound },
      { path: '/invitations', label: '邀请管理', icon: Postcard },
      { path: '/users', label: '用户管理', icon: UserFilled },
    ],
  },
  {
    index: 'system',
    label: '系统运维',
    icon: Coin,
    items: [
      { path: '/storage', label: '存储治理', icon: Coin },
      { path: '/mq', label: '消息队列', icon: Bell },
      { path: '/logs', label: '日志管理', icon: Document },
    ],
  },
]

const routeGroupIndex = new Map(
  menuGroups.flatMap((group) => group.items.map((item) => [item.path, group.index] as const)),
)
const menuRef = ref<{ open: (index: string) => void; close: (index: string) => void } | null>(null)

function syncExpandedGroup(path: string) {
  const activeGroup = routeGroupIndex.get(path)
  if (activeGroup) {
    // In collapsed mode the menu's opened state controls the floating popover.
    // Keep it closed after route changes; the active item still updates from route.path.
    if (store.sidebarCollapsed) return
    menuRef.value?.open(activeGroup)
    return
  }

  // The dashboard is a direct entry, so it leaves every business group closed.
  for (const group of menuGroups) menuRef.value?.close(group.index)
}

watch(() => route.path, syncExpandedGroup, { immediate: true })
watch(
  () => store.sidebarCollapsed,
  (collapsed) => {
    if (!collapsed) syncExpandedGroup(route.path)
  },
)
onMounted(() => syncExpandedGroup(route.path))

const userName = computed(() => currentUser.value?.displayName || currentUser.value?.email || '管理员')
const { avatarSrc, loadCurrentAvatar } = useCurrentAvatar()

// 面包屑历史：每次进入新页面（按路径去重）记录一条，点击可跳回对应页面。
watch(
  () => route.path,
  () => {
    const title = typeof route.meta.title === 'string' ? route.meta.title : ''
    if (title) store.pushBreadcrumb({ path: route.path, title })
  },
  { immediate: true },
)

function goBreadcrumb(path: string) {
  if (path !== route.path) void router.push(path)
}

/** 关闭面包屑：调用 store 移除对应条目；如果关的是当前页则自动跳回前一条。 */
function closeBreadcrumb(path: string, e: MouseEvent) {
  e.stopPropagation()
  const jumpTarget = store.closeBreadcrumb(path, route.path)
  if (jumpTarget && jumpTarget !== route.path) void router.push(jumpTarget)
}

// ---------------------------------------------------------------------------
// 个人资料：修改昵称 / 头像 / 密码
// ---------------------------------------------------------------------------

const errorText = (e: unknown, fallback: string) => (e instanceof Error && e.message ? e.message : fallback)

// --- 修改昵称 ---
const nameDialogVisible = ref(false)
const nameSaving = ref(false)
const nameInput = ref('')

function openNameDialog() {
  nameInput.value = currentUser.value?.displayName ?? ''
  nameDialogVisible.value = true
}

async function saveDisplayName() {
  const displayName = nameInput.value.trim()
  if (!displayName) {
    ElMessage.warning('昵称不能为空')
    return
  }
  nameSaving.value = true
  try {
    await updateDisplayName(displayName)
    await loadCurrentUser()
    ElMessage.success('昵称已更新')
    nameDialogVisible.value = false
  } catch (e) {
    ElMessage.error(errorText(e, '昵称更新失败'))
  } finally {
    nameSaving.value = false
  }
}

// --- 修改头像 ---
const avatarDialogVisible = ref(false)
const avatarSaving = ref(false)
const avatarFileInput = ref<HTMLInputElement | null>(null)

function openAvatarDialog() {
  avatarDialogVisible.value = true
  void loadCurrentAvatar()
}

function pickAvatarFile() {
  avatarFileInput.value?.click()
}

async function onAvatarFileChange(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  if (file.size > 2 * 1024 * 1024) {
    ElMessage.warning('头像文件不能超过 2MB')
    return
  }
  avatarSaving.value = true
  const objectUrl = URL.createObjectURL(file)
  try {
    await uploadAvatar(objectUrl)
    await loadCurrentUser()
    await loadCurrentAvatar()
    ElMessage.success('头像已更新')
    avatarDialogVisible.value = false
  } catch (e) {
    ElMessage.error(errorText(e, '头像上传失败'))
  } finally {
    URL.revokeObjectURL(objectUrl)
    avatarSaving.value = false
  }
}

async function removeAvatar() {
  avatarSaving.value = true
  try {
    await deleteAvatar()
    await loadCurrentUser()
    await loadCurrentAvatar()
    ElMessage.success('头像已删除')
    avatarDialogVisible.value = false
  } catch (e) {
    ElMessage.error(errorText(e, '头像删除失败'))
  } finally {
    avatarSaving.value = false
  }
}

// --- 修改密码 ---
const passwordDialogVisible = ref(false)
const passwordSaving = ref(false)
const passwordForm = ref({ current: '', next: '', confirm: '' })

function openPasswordDialog() {
  passwordForm.value = { current: '', next: '', confirm: '' }
  passwordDialogVisible.value = true
}

async function savePassword() {
  const { current, next, confirm } = passwordForm.value
  if (!current || !next) {
    ElMessage.warning('请填写当前密码与新密码')
    return
  }
  if (next !== confirm) {
    ElMessage.warning('两次输入的新密码不一致')
    return
  }
  passwordSaving.value = true
  try {
    await changePassword(current, next)
    ElMessage.success('密码已修改')
    passwordDialogVisible.value = false
  } catch (e) {
    ElMessage.error(errorText(e, '密码修改失败'))
  } finally {
    passwordSaving.value = false
  }
}

async function handleLogout() {
  try {
    await ElMessageBox.confirm('确定退出当前账号吗？', '退出登录', {
      confirmButtonText: '退出',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  await logout()
  ElMessage.success('已退出登录')
  void router.replace({ name: 'login' })
}
</script>

<template>
  <el-container class="layout">
    <el-aside :width="store.sidebarCollapsed ? '64px' : '232px'" class="aside">
      <div class="brand" :class="{ mini: store.sidebarCollapsed }">
        <div class="brand-mark">♪</div>
        <div v-if="!store.sidebarCollapsed" class="brand-copy">
          <span class="brand-name">ShineMusic</span>
          <span class="brand-sub">管理后台</span>
        </div>
      </div>

      <el-menu
        ref="menuRef"
        :default-active="route.path"
        :collapse="store.sidebarCollapsed"
        unique-opened
        router
        class="menu"
        background-color="transparent"
        text-color="#cbd5e1"
        active-text-color="#ffffff"
      >
        <el-menu-item index="/dashboard">
          <el-icon><Odometer /></el-icon>
          <template #title>仪表盘</template>
        </el-menu-item>
        <el-sub-menu v-for="group in menuGroups" :key="group.index" :index="group.index">
          <template #title>
            <el-icon><component :is="group.icon" /></el-icon>
            <span>{{ group.label }}</span>
          </template>
          <el-menu-item v-for="item in group.items" :key="item.path" :index="item.path">
            <el-icon><component :is="item.icon" /></el-icon>
            <template #title>{{ item.label }}</template>
          </el-menu-item>
        </el-sub-menu>
      </el-menu>

      <div v-if="!store.sidebarCollapsed" class="aside-foot">ShineMusic Admin · v0.1</div>
    </el-aside>

    <el-container class="body">
      <el-header class="header">
        <div class="header-left">
          <el-button text class="collapse-btn" @click="store.toggleSidebar()">
            <el-icon :size="18">
              <Expand v-if="store.sidebarCollapsed" />
              <Fold v-else />
            </el-icon>
          </el-button>
          <nav class="tabstrip" aria-label="页面标签">
            <button
              type="button"
              class="tab home"
              :class="{ active: route.path === '/dashboard' }"
              @click="goBreadcrumb('/dashboard')"
            >
              <el-icon :size="14"><HomeFilled /></el-icon>
              <span class="tab-label">管理后台</span>
            </button>
            <button
              v-for="item in store.breadcrumbs"
              :key="item.path"
              type="button"
              class="tab"
              :class="{ active: item.path === route.path }"
              :title="item.title"
              @click="goBreadcrumb(item.path)"
            >
              <span class="tab-label">{{ item.title }}</span>
              <el-icon
                class="tab-close"
                :size="12"
                title="关闭此标签"
                @click="closeBreadcrumb(item.path, $event)"
              >
                <Close />
              </el-icon>
            </button>
          </nav>
        </div>

        <el-dropdown trigger="click">
          <span class="account">
            <el-avatar :size="30" class="avatar" :src="avatarSrc" alt="当前头像">
              <el-icon><User /></el-icon>
            </el-avatar>
            <span class="account-name">{{ userName }}</span>
            <el-icon class="account-arrow"><ArrowDown /></el-icon>
          </span>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item disabled>
                {{ currentUser?.email || '管理员账号' }}
              </el-dropdown-item>
              <el-dropdown-item divided @click="openNameDialog">
                <el-icon><EditPen /></el-icon>
                修改昵称
              </el-dropdown-item>
              <el-dropdown-item @click="openAvatarDialog">
                <el-icon><Picture /></el-icon>
                修改头像
              </el-dropdown-item>
              <el-dropdown-item @click="openPasswordDialog">
                <el-icon><Key /></el-icon>
                修改密码
              </el-dropdown-item>
              <el-dropdown-item divided @click="handleLogout">
                <el-icon><SwitchButton /></el-icon>
                退出登录
              </el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
      </el-header>

      <el-main class="main">
        <router-view />
      </el-main>
      <AdminPlayerBar />
    </el-container>

    <!-- 修改昵称 -->
    <el-dialog v-model="nameDialogVisible" title="修改昵称" width="400px" append-to-body>
      <el-form label-position="top">
        <el-form-item label="展示昵称">
          <el-input v-model="nameInput" maxlength="100" show-word-limit placeholder="请输入昵称" />
        </el-form-item>
      </el-form>
      <template #footer>
        <AdminDialogActions :loading="nameSaving" @cancel="nameDialogVisible = false" @confirm="saveDisplayName" />
      </template>
    </el-dialog>

    <!-- 修改头像 -->
    <el-dialog v-model="avatarDialogVisible" title="修改头像" width="400px" append-to-body>
      <div class="avatar-dialog">
        <el-avatar :size="96" :src="avatarSrc" class="avatar-preview" alt="当前头像">
          <el-icon :size="40"><User /></el-icon>
        </el-avatar>
        <p class="avatar-label">当前头像</p>
        <p class="avatar-tip">支持 JPEG / PNG / WebP，文件不超过 2MB</p>
        <div class="avatar-actions">
          <el-button type="primary" :loading="avatarSaving" @click="pickAvatarFile">上传新头像</el-button>
          <el-button v-if="currentUser?.avatarUrl" type="danger" plain :loading="avatarSaving" @click="removeAvatar">
            删除头像
          </el-button>
        </div>
      </div>
      <input
        ref="avatarFileInput"
        type="file"
        accept="image/jpeg,image/png,image/webp"
        style="display: none"
        @change="onAvatarFileChange"
      />
    </el-dialog>

    <!-- 修改密码 -->
    <el-dialog v-model="passwordDialogVisible" title="修改密码" width="400px" append-to-body>
      <el-form label-position="top">
        <el-form-item label="当前密码">
          <el-input v-model="passwordForm.current" type="password" show-password autocomplete="current-password" />
        </el-form-item>
        <el-form-item label="新密码">
          <el-input v-model="passwordForm.next" type="password" show-password autocomplete="new-password" />
        </el-form-item>
        <el-form-item label="确认新密码">
          <el-input v-model="passwordForm.confirm" type="password" show-password autocomplete="new-password" />
        </el-form-item>
      </el-form>
      <template #footer>
        <AdminDialogActions :loading="passwordSaving" @cancel="passwordDialogVisible = false" @confirm="savePassword" />
      </template>
    </el-dialog>
  </el-container>
</template>

<style scoped>
.layout {
  height: 100vh;
  background: var(--adm-page-bg);
}

.aside {
  display: flex;
  flex-direction: column;
  overflow: hidden;
  background: var(--adm-sidebar);
  transition: width 0.2s ease;
}

.brand {
  display: flex;
  align-items: center;
  gap: 10px;
  height: 64px;
  padding: 0 18px;
  border-bottom: 1px solid rgba(255, 255, 255, 0.06);
}

.brand.mini {
  justify-content: center;
  padding: 0;
}

.brand-mark {
  display: grid;
  flex: none;
  place-items: center;
  width: 34px;
  height: 34px;
  border-radius: 9px;
  background: linear-gradient(135deg, #5be07a, #34a56f);
  color: #07240f;
  font-size: 19px;
  font-weight: 700;
}

.brand-copy {
  display: flex;
  flex-direction: column;
  min-width: 0;
}

.brand-name {
  color: #f8fafc;
  font-size: 15px;
  font-weight: 700;
  letter-spacing: 0.3px;
}

.brand-sub {
  color: #7c8aa3;
  font-size: 11px;
}

.menu {
  flex: 1;
  border-right: 0;
  padding: 10px 8px;
}

.menu :deep(.el-menu-item) {
  height: 44px;
  margin-bottom: 4px;
  border-radius: 8px;
}

.menu :deep(.el-menu-item:hover) {
  background: var(--adm-sidebar-soft);
}

.menu :deep(.el-menu-item.is-active) {
  background: linear-gradient(90deg, rgba(91, 224, 122, 0.22), rgba(91, 224, 122, 0.06));
  color: #eafff0;
}

.menu :deep(.el-menu-item.is-active .el-icon) {
  color: #5be07a;
}

.aside-foot {
  padding: 14px 18px;
  border-top: 1px solid rgba(255, 255, 255, 0.06);
  color: #64748b;
  font-size: 11px;
}

.body {
  min-width: 0;
}

.header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  height: 64px;
  padding: 0 20px;
  border-bottom: 1px solid var(--adm-border);
  background: #ffffff;
}

.header-left {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: 1;
  min-width: 0;
}

.collapse-btn {
  padding: 6px;
  color: var(--adm-text-2);
  flex: none;
}

/* 访问记录标签条：单行横向滚动，不再换行堆叠成多行面包屑 */
.tabstrip {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  max-width: 62vw;
  overflow-x: auto;
  scrollbar-width: none;
}

.tabstrip::-webkit-scrollbar {
  display: none;
}

.tab {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  flex: none;
  max-width: 168px;
  padding: 4px 10px;
  border: none;
  border-radius: 999px;
  background: transparent;
  color: var(--adm-text-2);
  font-size: 13px;
  line-height: 1.5;
  cursor: pointer;
  transition: background 0.15s, color 0.15s;
}

.tab:hover {
  background: #f3f5f8;
  color: var(--adm-primary);
}

.tab.active {
  background: var(--adm-primary-soft);
  color: var(--adm-primary);
  font-weight: 600;
}

.tab-label {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.tab-close {
  opacity: 0;
  margin-left: 2px;
  padding: 1px;
  border-radius: 50%;
  transition: opacity 0.15s, color 0.15s;
}

.tab:hover .tab-close,
.tab.active .tab-close {
  opacity: 0.55;
}

.tab-close:hover {
  opacity: 1;
  color: var(--adm-danger);
  background: rgba(220, 90, 69, 0.12);
}

.account {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 4px 8px;
  border-radius: 8px;
  color: var(--adm-text);
  cursor: pointer;
  outline: none;
}

.account:hover {
  background: #f3f5f8;
}

.avatar {
  background: var(--adm-primary-soft);
  color: var(--adm-primary);
}

.account-name {
  max-width: 160px;
  overflow: hidden;
  font-size: 13px;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.account-arrow {
  color: var(--adm-text-3);
  font-size: 12px;
}

.main {
  padding: 20px;
  overflow-y: auto;
}

.avatar-dialog {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 12px;
  padding: 8px 0 4px;
}

.avatar-preview {
  background: var(--adm-primary-soft);
  color: var(--adm-primary);
}

.avatar-label {
  margin: 0;
  color: var(--adm-text);
  font-size: 14px;
}

.avatar-tip {
  margin: 0;
  color: var(--adm-text-3);
  font-size: 12px;
}

.avatar-actions {
  display: flex;
  gap: 12px;
}
/* 视觉升级：以更强的层次和低对比边界区分导航与工作区 */
.layout {
  background: radial-gradient(circle at 88% -12%, rgba(22, 166, 106, 0.1), transparent 34%), var(--adm-page-bg);
}

.aside { box-shadow: 10px 0 32px rgba(5, 25, 18, 0.12); position: relative; z-index: 2; }
.brand { height: 72px; padding: 0 20px; border-bottom-color: rgba(180, 229, 207, 0.12); }
.brand-mark { width: 38px; height: 38px; border-radius: 12px; background: linear-gradient(145deg, #7af0ae, #16a66a 70%); box-shadow: 0 8px 20px rgba(22, 166, 106, 0.25); color: #082417; }
.brand-name { letter-spacing: 0.5px; }
.brand-sub { margin-top: 2px; color: #78988b; }
.menu { padding: 18px 10px; }
.menu :deep(.el-sub-menu__title), .menu :deep(.el-menu-item) { height: 46px; margin-bottom: 5px; border-radius: 11px; color: var(--adm-sidebar-text); }
.menu :deep(.el-sub-menu__title:hover), .menu :deep(.el-menu-item:hover) { background: rgba(152, 228, 188, 0.1); color: #eafff2; }
.menu :deep(.el-menu-item.is-active) { background: linear-gradient(100deg, rgba(77, 224, 139, 0.26), rgba(77, 224, 139, 0.07)); box-shadow: inset 3px 0 0 #67e59d, 0 8px 20px rgba(0, 0, 0, 0.12); color: #f2fff7; }
.header { height: 72px; padding: 0 28px; background: rgba(255, 255, 255, 0.86); backdrop-filter: blur(16px); }
.collapse-btn { width: 36px; height: 36px; border: 1px solid var(--adm-border); border-radius: 10px; background: #fff; }
.collapse-btn:hover { border-color: #b8d9ca; color: var(--adm-primary); background: var(--adm-primary-soft); }
.tabstrip { gap: 8px; max-width: 65vw; }
.tab { padding: 7px 12px; border: 1px solid transparent; border-radius: 10px; }
.tab.active { border-color: #ccebdc; background: #effaf4; box-shadow: 0 4px 12px rgba(22, 166, 106, 0.08); }
.account { padding: 6px 10px 6px 7px; border: 1px solid transparent; border-radius: 12px; }
.account:hover { border-color: var(--adm-border); background: #f5faf7; }
.main { padding: 28px 32px 40px; }
@media (max-width: 720px) {
  .header { padding: 0 14px; }
  .main { padding: 18px 14px 28px; }
  .account-name { display: none; }
}
</style>
