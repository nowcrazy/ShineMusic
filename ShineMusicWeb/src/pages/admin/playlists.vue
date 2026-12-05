<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Delete, Edit, Refresh, Search, VideoPause, VideoPlay } from '@element-plus/icons-vue'
import EditorialCollections from './collections.vue'
import AdminPlaylistPlayback from '@/components/AdminPlaylistPlayback.vue'
import AdminPageHeader from '@/components/common/AdminPageHeader.vue'
import AdminPagination from '@/components/common/AdminPagination.vue'
import AdminSearchInput from '@/components/common/AdminSearchInput.vue'
import AdminTrackTable from '@/components/AdminTrackTable.vue'
import AdminArtwork from '@/components/common/AdminArtwork.vue'
import AdminDialogActions from '@/components/common/AdminDialogActions.vue'
import {
  deleteAdminPlaylist,
  getAdminPlaylist,
  getAdminPlaylists,
  removeAdminPlaylistPendingTrack,
  removeAdminPlaylistTrack,
  updateAdminPlaylist,
} from '@/services/admin-playlists'
import { describeError } from '@/services/errors'
import { assertSessionRevisionCurrent, captureSessionRevision, isSessionRevisionCurrent } from '@/services/http'
import { isPlaylistTrackPlaying, playPlaylist, playPlaylistTrack } from '@/services/playlist-playback'
import { usePlayer } from '@/services/player'
import { formatDateTime } from '@/utils/format'
import type { ApiAdminPlaylistDetail, ApiAdminPlaylistSummary, ApiTrack } from '@/types/music'

const route = useRoute()
const router = useRouter()
const player = usePlayer()
const activeTab = computed(() => route.query.tab === 'editorial' ? 'editorial' : 'users')
const ownerFilter = computed(() => typeof route.query.userId === 'string' ? route.query.userId : '')
const keyword = ref('')
const page = ref(1)
const pageSize = ref(100)
const total = ref(0)
const rows = ref<ApiAdminPlaylistSummary[]>([])
const loading = ref(false)
const listError = ref('')
let listRequest = 0
let playlistPlayRequest = 0
const playingPlaylistId = ref('')
let disposed = false

const drawerOpen = ref(false)
const detailId = ref('')
const detail = ref<ApiAdminPlaylistDetail | null>(null)
const detailLoading = ref(false)
const detailError = ref('')
const trackKeyword = ref('')
const detailTab = ref('tracks')
let detailRequest = 0

const editing = ref<ApiAdminPlaylistSummary | null>(null)
const editorOpen = ref(false)
const form = reactive({ name: '', description: '' })
const saving = ref(false)
const mutationKey = ref('')
const busy = computed(() => saving.value || mutationKey.value.length > 0)

const artistText = (track: ApiTrack) => track.artists.map((artist) => artist.name).join(' / ') || '未知艺人'
const ownerName = (playlist: ApiAdminPlaylistSummary) =>
  playlist.ownerDisplayName || playlist.ownerUserName || playlist.ownerEmail || playlist.userId
const ownerAccount = (playlist: ApiAdminPlaylistSummary) =>
  playlist.ownerEmail || playlist.ownerUserName || playlist.userId
const visibleTracks = computed(() => {
  const tracks = [...(detail.value?.tracks ?? [])]
  const term = trackKeyword.value.trim().toLocaleLowerCase()
  return term ? tracks.filter((track) => `${track.title} ${artistText(track)} ${track.album?.title ?? ''}`.toLocaleLowerCase().includes(term)) : tracks
})
const pendingTracks = computed(() => [...(detail.value?.pendingTracks ?? [])])
const isPlaying = (track: ApiTrack) => isPlaylistTrackPlaying(track, detail.value?.tracks ?? [])
const pendingLabels: Record<string, string> = {
  pending: '待补齐', downloading: '下载中', no_source: '无音源', failed: '失败',
  needs_review: '待审核', rejected: '已拒绝', skipped: '未下载',
}
function pendingType(status: string): 'primary' | 'success' | 'warning' | 'info' | 'danger' {
  if (status === 'downloading') return 'primary'
  if (status === 'failed' || status === 'no_source') return 'danger'
  if (status === 'pending' || status === 'needs_review') return 'warning'
  return 'info'
}

function changeTab(name: string | number) {
  void router.replace({ query: { ...route.query, tab: name === 'editorial' ? 'editorial' : undefined } })
}

async function load() {
  if (disposed) return
  cancelPendingPlaylistPlay()
  const revision = captureSessionRevision()
  const request = ++listRequest
  loading.value = true
  listError.value = ''
  try {
    const result = await getAdminPlaylists({ q: keyword.value, userId: ownerFilter.value, page: page.value, pageSize: pageSize.value })
    if (request !== listRequest) return
    assertSessionRevisionCurrent(revision)
    rows.value = [...result.items]
    total.value = result.total
    if (page.value > 1 && rows.value.length === 0) {
      page.value = Math.max(1, Math.ceil(result.total / pageSize.value))
      await load()
    }
  } catch (error) {
    if (request !== listRequest) return
    rows.value = []
    total.value = 0
    listError.value = describeError(error, '歌单列表加载失败')
  } finally {
    if (request === listRequest) loading.value = false
  }
}

function search() {
  page.value = 1
  void load()
}

function resizePage() {
  page.value = 1
  void load()
}

function clearOwner() {
  void router.replace({ query: { ...route.query, userId: undefined } })
}

async function loadDetail(id = detailId.value) {
  if (disposed) return
  const revision = captureSessionRevision()
  const request = ++detailRequest
  detailLoading.value = true
  detailError.value = ''
  try {
    const result = await getAdminPlaylist(id)
    if (request !== detailRequest || !drawerOpen.value || detailId.value !== id) return
    assertSessionRevisionCurrent(revision)
    detail.value = result
  } catch (error) {
    if (request !== detailRequest || !drawerOpen.value || detailId.value !== id) return
    detail.value = null
    detailError.value = describeError(error, '歌单详情加载失败')
  } finally {
    if (request === detailRequest) detailLoading.value = false
  }
}

function openDetail(playlist: ApiAdminPlaylistSummary) {
  if (disposed) return
  cancelPendingPlaylistPlay()
  detail.value = null
  detailId.value = playlist.id
  detailTab.value = 'tracks'
  trackKeyword.value = ''
  drawerOpen.value = true
  void loadDetail(playlist.id)
}

function openEditor(playlist: ApiAdminPlaylistSummary) {
  if (busy.value || disposed) return
  cancelPendingPlaylistPlay()
  editing.value = playlist
  form.name = playlist.name
  form.description = playlist.description ?? ''
  editorOpen.value = true
}

async function save() {
  const playlist = editing.value
  if (!playlist || busy.value) return
  if (!form.name.trim() || form.name.trim().length > 100) {
    ElMessage.warning('歌单名称需为 1–100 个字符')
    return
  }
  if (form.description.length > 500) {
    ElMessage.warning('歌单描述最多 500 个字符')
    return
  }
  saving.value = true
  const revision = captureSessionRevision()
  try {
    await updateAdminPlaylist(playlist.id, { name: form.name.trim(), description: form.description.trim() })
    if (disposed) return
    assertSessionRevisionCurrent(revision)
    ElMessage.success('歌单信息已更新')
    editorOpen.value = false
    await Promise.all([load(), drawerOpen.value && detailId.value === playlist.id ? loadDetail(playlist.id) : Promise.resolve()])
  } catch (error) {
    if (!disposed && isSessionRevisionCurrent(revision)) ElMessage.error(describeError(error, '歌单信息更新失败'))
  } finally {
    saving.value = false
  }
}

async function confirmAction(message: string, title: string): Promise<boolean> {
  try {
    await ElMessageBox.confirm(message, title, { type: 'warning', confirmButtonText: '确认', cancelButtonText: '取消' })
    return true
  } catch {
    return false
  }
}

async function removePlaylist(playlist: ApiAdminPlaylistSummary) {
  if (busy.value) return
  const revision = captureSessionRevision()
  mutationKey.value = `playlist:${playlist.id}`
  try {
    if (!await confirmAction(`确认删除「${ownerName(playlist)}」的歌单「${playlist.name}」？歌单及其中的曲目关联将被移除，曲库中的歌曲会保留。`, '删除歌单')) return
    if (disposed) return
    assertSessionRevisionCurrent(revision)
    await deleteAdminPlaylist(playlist.id)
    if (disposed) return
    assertSessionRevisionCurrent(revision)
    ElMessage.success('歌单已删除')
    cancelPendingPlaylistPlay()
    if (detailId.value === playlist.id) drawerOpen.value = false
    await load()
  } catch (error) {
    if (!disposed && isSessionRevisionCurrent(revision)) ElMessage.error(describeError(error, '删除歌单失败'))
  } finally {
    mutationKey.value = ''
  }
}

async function removeTrack(id: string, title: string, pending = false) {
  const playlist = detail.value?.playlist
  if (!playlist || busy.value) return
  const revision = captureSessionRevision()
  mutationKey.value = `${pending ? 'pending' : 'track'}:${id}`
  try {
    if (!await confirmAction(`确认从歌单「${playlist.name}」中移除「${title}」？`, '移除曲目')) return
    if (disposed) return
    assertSessionRevisionCurrent(revision)
    if (pending) await removeAdminPlaylistPendingTrack(playlist.id, id)
    else await removeAdminPlaylistTrack(playlist.id, id)
    if (disposed) return
    assertSessionRevisionCurrent(revision)
    ElMessage.success('曲目已移出歌单')
    await Promise.all([load(), drawerOpen.value && detailId.value === playlist.id ? loadDetail(playlist.id) : Promise.resolve()])
  } catch (error) {
    if (!disposed && isSessionRevisionCurrent(revision)) ElMessage.error(describeError(error, '移除曲目失败'))
  } finally {
    mutationKey.value = ''
  }
}

function cancelPendingPlaylistPlay() {
  ++playlistPlayRequest
  playingPlaylistId.value = ''
}

async function playFromList(playlist: ApiAdminPlaylistSummary) {
  if (disposed || playlist.trackCount === 0) return
  const request = ++playlistPlayRequest
  const revision = captureSessionRevision()
  playingPlaylistId.value = playlist.id
  try {
    const result = await getAdminPlaylist(playlist.id)
    if (disposed || request !== playlistPlayRequest || activeTab.value !== 'users') return
    assertSessionRevisionCurrent(revision)
    if (!result.tracks.length) {
      ElMessage.info('歌单暂无可播放曲目，待补齐曲目入库后即可播放')
      return
    }
    playPlaylist(result.tracks)
  } catch (error) {
    if (!disposed && request === playlistPlayRequest && isSessionRevisionCurrent(revision)) {
      ElMessage.error(describeError(error, '歌单播放失败'))
    }
  } finally {
    if (request === playlistPlayRequest) playingPlaylistId.value = ''
  }
}

function playRow(track: ApiTrack) {
  if (!detail.value || detailLoading.value) return
  cancelPendingPlaylistPlay()
  playPlaylistTrack(track, detail.value.tracks)
}

function playDoubleClickedRow(track: ApiTrack, _column: unknown, event: MouseEvent) {
  if (event.target instanceof Element && event.target.closest('button, a, input')) return
  playRow(track)
}

function trackRowClass({ row }: { row: ApiTrack }) {
  return player.state.currentTrack?.id === row.id ? 'current-track' : ''
}

watch(ownerFilter, () => { cancelPendingPlaylistPlay(); page.value = 1; if (activeTab.value === 'users') void load() })
watch(activeTab, (tab) => { cancelPendingPlaylistPlay(); if (tab === 'users') void load() })
watch(drawerOpen, (open) => {
  if (!open) { ++detailRequest; detailLoading.value = false; detail.value = null }
})
onMounted(() => { if (activeTab.value === 'users') void load() })
onBeforeUnmount(() => { disposed = true; ++listRequest; ++detailRequest; cancelPendingPlaylistPlay() })
</script>

<template>
  <div class="page playlist-management">
    <AdminPageHeader title="歌单管理" description="查看用户歌单，维护公开精选内容" />

    <el-tabs :model-value="activeTab" @tab-change="changeTab">
      <el-tab-pane label="用户歌单" name="users">
        <el-alert class="privacy-note" type="info" :closable="false" title="用户歌单仅本人可见，管理员可在此查看和维护。" />
        <div class="panel">
          <div class="list-toolbar">
            <AdminSearchInput v-model="keyword" class="search-input" placeholder="搜索歌单名称、用户昵称、用户名或邮箱" clearable @keyup.enter="search" @clear="search" />
            <el-button type="primary" :icon="Search" :loading="loading" @click="search">搜索</el-button>
            <el-button :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
            <span class="list-total">共 {{ total }} 个歌单</span>
          </div>
          <div v-if="ownerFilter" class="owner-filter">
            <el-tag closable @close="clearOwner">当前用户：{{ rows[0] ? ownerName(rows[0]) : ownerFilter }}</el-tag>
            <el-button link type="primary" @click="clearOwner">查看所有用户</el-button>
          </div>
          <el-alert v-if="listError" :title="listError" type="error" :closable="false" show-icon class="error-note">
            <el-button link type="primary" @click="load">重新加载</el-button>
          </el-alert>
          <el-table v-loading="loading" class="desktop-playlist-table" :data="rows" row-key="id" :empty-text="listError ? '暂时无法加载歌单' : keyword || ownerFilter ? '没有符合条件的歌单' : '暂无用户歌单'">
            <el-table-column label="封面" width="72">
              <template #default="{ row }"><div class="cover"><AdminArtwork :src="row.artworkUrl" /></div></template>
            </el-table-column>
            <el-table-column label="歌单名称" min-width="210">
              <template #default="{ row }"><div class="cell-copy"><el-button link type="primary" class="playlist-name" @click="openDetail(row)">{{ row.name }}</el-button><span class="text-muted ellipsis" :title="row.description || ''">{{ row.description || '暂无描述' }}</span></div></template>
            </el-table-column>
            <el-table-column label="所属用户" min-width="200">
              <template #default="{ row }"><div class="cell-copy"><strong>{{ ownerName(row) }}</strong><span class="text-muted ellipsis" :title="ownerAccount(row)">{{ ownerAccount(row) }}</span></div></template>
            </el-table-column>
            <el-table-column label="可见性" width="90"><template #default><el-tag type="info" effect="plain">私人</el-tag></template></el-table-column>
            <el-table-column label="已入库" prop="trackCount" width="88" />
            <el-table-column label="待补齐" prop="pendingTrackCount" width="88"><template #default="{ row }"><el-tag v-if="row.pendingTrackCount" type="warning" size="small">{{ row.pendingTrackCount }}</el-tag><span v-else>0</span></template></el-table-column>
            <el-table-column label="更新时间" min-width="175"><template #default="{ row }">{{ formatDateTime(row.updatedAtUtc) }}</template></el-table-column>
            <el-table-column label="操作" width="255" fixed="right">
              <template #default="{ row }">
                <el-button link type="primary" :icon="VideoPlay" :loading="playingPlaylistId === row.id" :disabled="!row.trackCount" @click="playFromList(row)">播放</el-button>
                <el-button link type="primary" @click="openDetail(row)">查看</el-button>
                <el-button link type="primary" :disabled="busy" @click="openEditor(row)">编辑</el-button>
                <el-button link type="danger" :disabled="busy" @click="removePlaylist(row)">删除</el-button>
              </template>
            </el-table-column>
          </el-table>
          <div v-loading="loading" class="mobile-playlist-list">
            <el-empty v-if="!rows.length" :image-size="64" :description="listError ? '暂时无法加载歌单' : keyword || ownerFilter ? '没有符合条件的歌单' : '暂无用户歌单'" />
            <article v-for="playlist in rows" :key="playlist.id" class="playlist-card">
              <div class="playlist-card-heading">
                <div class="cover"><AdminArtwork :src="playlist.artworkUrl" /></div>
                <div class="playlist-card-copy"><el-button link type="primary" class="playlist-name" @click="openDetail(playlist)">{{ playlist.name }}</el-button><p>{{ playlist.description || '暂无描述' }}</p></div>
              </div>
              <div class="playlist-card-owner"><strong>{{ ownerName(playlist) }}</strong><span>{{ ownerAccount(playlist) }}</span></div>
              <div class="playlist-card-stats"><el-tag type="info" size="small" effect="plain">私人</el-tag><span>已入库 <b>{{ playlist.trackCount }}</b> 首</span><span :class="{ 'has-pending': playlist.pendingTrackCount > 0 }">待补齐 <b>{{ playlist.pendingTrackCount }}</b> 首</span></div>
              <div class="playlist-card-updated">更新于 {{ formatDateTime(playlist.updatedAtUtc) }}</div>
              <div class="playlist-card-actions"><el-button size="small" type="primary" :icon="VideoPlay" :loading="playingPlaylistId === playlist.id" :disabled="!playlist.trackCount" @click="playFromList(playlist)">播放</el-button><el-button size="small" type="primary" plain @click="openDetail(playlist)">查看</el-button><el-button size="small" :disabled="busy" @click="openEditor(playlist)">编辑</el-button><el-button size="small" type="danger" plain :disabled="busy" @click="removePlaylist(playlist)">删除</el-button></div>
            </article>
          </div>
          <AdminPagination v-model:current-page="page" v-model:page-size="pageSize" :total="total" :page-sizes="[20, 50, 100, 200]" @current-change="load" @size-change="resizePage" />
        </div>
      </el-tab-pane>
      <el-tab-pane label="精选歌单" name="editorial" lazy><EditorialCollections v-if="activeTab === 'editorial'" embedded /></el-tab-pane>
    </el-tabs>

    <el-drawer v-model="drawerOpen" title="歌单详情" size="min(1050px, 96vw)" append-to-body destroy-on-close>
      <div v-loading="detailLoading" class="detail-body">
        <el-alert v-if="detailError" :title="detailError" type="error" :closable="false" show-icon><el-button link type="primary" @click="loadDetail()">重新加载</el-button></el-alert>
        <template v-if="detail">
          <div class="detail-heading">
            <div class="cover detail-cover"><AdminArtwork :src="detail.playlist.artworkUrl" /></div>
            <div class="detail-heading-copy"><h3>{{ detail.playlist.name }}</h3><div class="detail-owner"><span>{{ ownerName(detail.playlist) }}</span><el-tag size="small" type="info" effect="plain">私人歌单</el-tag></div><p>{{ detail.playlist.description || '暂无描述' }}</p></div>
          </div>
          <el-descriptions :column="1" size="small" class="detail-meta">
            <el-descriptions-item label="用户账号">{{ ownerAccount(detail.playlist) }}</el-descriptions-item>
            <el-descriptions-item label="创建时间">{{ formatDateTime(detail.playlist.createdAtUtc) }}</el-descriptions-item>
            <el-descriptions-item label="更新时间">{{ formatDateTime(detail.playlist.updatedAtUtc) }}</el-descriptions-item>
          </el-descriptions>
          <AdminPlaylistPlayback :tracks="detail.tracks" :loading="detailLoading" :title="detail.playlist.name" />
          <div class="detail-actions"><el-button :icon="Edit" :disabled="busy || detailLoading" @click="openEditor(detail.playlist)">编辑信息</el-button><el-button type="danger" plain :icon="Delete" :disabled="busy || detailLoading" @click="removePlaylist(detail.playlist)">删除歌单</el-button></div>
          <el-tabs v-model="detailTab">
            <el-tab-pane :label="`已入库曲目（${detail.tracks.length}）`" name="tracks">
              <AdminSearchInput v-model="trackKeyword" placeholder="筛选曲名、艺人或专辑" clearable class="track-search" />
              <AdminTrackTable :tracks="visibleTracks" :artist-text="artistText" :row-class-name="trackRowClass" :actions-width="150" empty-text="暂无匹配的已入库曲目" @row-dblclick="playDoubleClickedRow">
                <template #actions="{ row }">
                  <el-button link type="primary" :icon="isPlaying(row) ? VideoPause : VideoPlay" :disabled="detailLoading" @click="playRow(row)">{{ isPlaying(row) ? '暂停' : '播放' }}</el-button>
                  <el-button link type="danger" :disabled="busy || detailLoading" @click="removeTrack(row.id, row.title)">移除</el-button>
                </template>
              </AdminTrackTable>
            </el-tab-pane>
            <el-tab-pane :label="`待补齐曲目（${detail.pendingTracks.length}）`" name="pending">
              <p v-if="detail.pendingTracks.length" class="pending-playback-note">待补齐曲目入库后即可播放。</p>
              <el-table :data="pendingTracks" row-key="id" empty-text="没有待补齐曲目">
                <el-table-column type="index" label="#" width="48" />
                <el-table-column prop="title" label="曲目" min-width="180" show-overflow-tooltip />
                <el-table-column label="艺人" min-width="130" show-overflow-tooltip><template #default="{ row }">{{ row.artists.join(' / ') || '未知艺人' }}</template></el-table-column>
                <el-table-column prop="albumTitle" label="专辑" min-width="130" show-overflow-tooltip />
                <el-table-column label="状态" width="95"><template #default="{ row }"><el-tag :type="pendingType(row.status)" size="small">{{ pendingLabels[row.status] || row.status }}</el-tag></template></el-table-column>
                <el-table-column label="操作" width="75" fixed="right"><template #default="{ row }"><el-button link type="danger" :disabled="busy || detailLoading" @click="removeTrack(row.id, row.title, true)">移除</el-button></template></el-table-column>
              </el-table>
            </el-tab-pane>
          </el-tabs>
        </template>
      </div>
    </el-drawer>

    <el-dialog v-model="editorOpen" title="编辑歌单信息" width="min(520px, 92vw)" append-to-body :close-on-click-modal="!saving" :close-on-press-escape="!saving" :show-close="!saving">
      <p v-if="editing" class="editor-owner">所属用户：{{ ownerName(editing) }} <el-tag size="small" type="info" effect="plain">私人</el-tag></p>
      <el-form label-position="top" @submit.prevent="save">
        <el-form-item label="歌单名称" required><el-input v-model="form.name" maxlength="100" show-word-limit :disabled="saving" @keyup.enter="save" /></el-form-item>
        <el-form-item label="描述"><el-input v-model="form.description" type="textarea" :rows="4" maxlength="500" show-word-limit :disabled="saving" /></el-form-item>
      </el-form>
      <template #footer><AdminDialogActions :loading="saving" :cancel-disabled="saving" @cancel="editorOpen = false" @confirm="save" /></template>
    </el-dialog>
  </div>
</template>

<style scoped>
.privacy-note { margin-bottom: 16px; }
.list-toolbar { display: flex; align-items: center; flex-wrap: wrap; gap: 10px; margin-bottom: 18px; }
.search-input { width: 370px; max-width: 100%; }
.list-total { margin-left: auto; color: var(--adm-text-3); font-size: 13px; }
.owner-filter { display: flex; align-items: center; flex-wrap: wrap; gap: 10px; margin-bottom: 14px; }
.error-note { margin-bottom: 16px; }
.mobile-playlist-list { display: none; }
.playlist-card { padding: 16px 0; border-bottom: 1px solid var(--adm-border); }
.playlist-card:first-child { padding-top: 0; }
.playlist-card:last-child { border-bottom: none; padding-bottom: 0; }
.playlist-card-heading { display: flex; gap: 12px; align-items: flex-start; }
.playlist-card-copy { min-width: 0; flex: 1; }
.playlist-card-copy .playlist-name { font-size: 14px; font-weight: 600; }
.playlist-card-copy p { margin: 5px 0 0; color: var(--adm-text-2); font-size: 12px; line-height: 1.6; overflow-wrap: anywhere; }
.playlist-card-owner { display: flex; flex-direction: column; gap: 3px; margin-top: 13px; font-size: 12px; overflow-wrap: anywhere; }
.playlist-card-owner strong { font-weight: 500; }
.playlist-card-owner span { color: var(--adm-text-3); }
.playlist-card-stats { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; margin-top: 12px; color: var(--adm-text-2); font-size: 12px; }
.playlist-card-stats b { font-weight: 600; }
.playlist-card-stats .has-pending { color: var(--el-color-warning-dark-2); }
.playlist-card-updated { margin-top: 10px; font-size: 11px; color: var(--adm-text-3); }
.playlist-card-actions { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 14px; }
.playlist-card-actions .el-button + .el-button { margin-left: 0; }
.cover { display: grid; place-items: center; width: 44px; height: 44px; flex: none; overflow: hidden; border-radius: 8px; background: var(--adm-bg, #f1f4f8); color: var(--adm-text-3); font-size: 20px; }
.cell-copy { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
.cell-copy strong { font-size: 13px; font-weight: 500; }
.cell-copy .text-muted { font-size: 12px; }
.playlist-name { justify-content: flex-start; height: auto; padding: 0; white-space: normal; line-height: 1.5; text-align: left; overflow-wrap: anywhere; }
.ellipsis { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.detail-body { min-height: 200px; }
.detail-heading { display: flex; align-items: flex-start; gap: 18px; margin-bottom: 20px; }
.detail-cover { width: 88px; height: 88px; font-size: 34px; }
.detail-heading-copy { min-width: 0; }
.detail-heading h3 { margin: 0 0 9px; font-size: 20px; overflow-wrap: anywhere; }
.detail-heading p { margin: 10px 0 0; color: var(--adm-text-2); white-space: pre-wrap; overflow-wrap: anywhere; line-height: 1.65; }
.detail-owner { display: flex; align-items: center; flex-wrap: wrap; gap: 10px; color: var(--adm-text-2); font-size: 13px; }
.detail-meta { margin-bottom: 12px; overflow-wrap: anywhere; }
.detail-actions { display: flex; flex-wrap: wrap; gap: 8px; margin-bottom: 20px; }
.pending-playback-note { margin: 4px 0 14px; color: var(--adm-text-3); font-size: 12px; }
.track-search { max-width: 420px; margin: 4px 0 16px; }
.editor-owner { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; margin: 0 0 18px; color: var(--adm-text-2); }
@media (max-width: 700px) {
  .desktop-playlist-table { display: none; }
  .mobile-playlist-list { display: block; min-height: 120px; }
  .search-input { width: 100%; }
  .list-total { margin-left: 0; }
  .detail-heading { gap: 12px; }
  .detail-cover { width: 64px; height: 64px; }
  .detail-heading h3 { font-size: 18px; }
  .pagination { overflow-x: auto; }
}
</style>
