<script setup lang="ts">
import AdminLoadError from '@/components/common/AdminLoadError.vue'
import AdminFilterBar from '@/components/common/AdminFilterBar.vue'
/**
 * 精选歌单：创建/编辑人工编排的精选内容，上传封面，按顺序编排曲目。
 */
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import AdminArtwork from '@/components/common/AdminArtwork.vue'
import AdminPlaylistPlayback from '@/components/AdminPlaylistPlayback.vue'
import AdminPageHeader from '@/components/common/AdminPageHeader.vue'
import AdminPagination from '@/components/common/AdminPagination.vue'
import AdminSearchInput from '@/components/common/AdminSearchInput.vue'
import AdminTrackTable from '@/components/AdminTrackTable.vue'
import AdminDialogActions from '@/components/common/AdminDialogActions.vue'
import { ElMessage, ElMessageBox, type UploadRequestOptions } from 'element-plus'
import { ArrowDown, ArrowUp, Delete, Edit, Plus, Refresh, Search, Upload, VideoPause, VideoPlay } from '@element-plus/icons-vue'
import {
  createCollection,
  deleteCollection,
  getCollectionDetail,
  listCollections,
  replaceCollectionTracks,
  searchTracksForCollection,
  updateCollection,
} from '@/services/admin-collections'
import { uploadArtwork } from '@/services/admin-artwork'
import { assertSessionRevisionCurrent, captureSessionRevision, isSessionRevisionCurrent } from '@/services/http'
import { describeError } from '@/services/errors'
import { isPlaylistTrackPlaying, playPlaylist, playPlaylistTrack } from '@/services/playlist-playback'
import { usePlayer } from '@/services/player'
import { formatTime } from '@/utils/format'
import type { ApiAdminCollectionDetail, ApiAdminCollectionSummary, ApiTrack } from '@/types/music'

withDefaults(defineProps<{ embedded?: boolean }>(), { embedded: false })

const loading = ref(false)
const items = ref<ApiAdminCollectionSummary[]>([])
const total = ref(0)
const page = ref(1)
const pageSize = ref(100)
const collectionKeyword = ref('')
const publication = ref('all')
const loadError = ref('')
let listRevision = 0
let editorRevision = 0
let trackSearchRequest = 0
let uploadPreview = ''
let disposed = false
const detailLoading = ref(false)

const dialogOpen = ref(false)
const editingId = ref('')
const saving = ref(false)
const coverUploading = ref(false)
const form = reactive({
  title: '',
  description: '',
  isPublished: true,
  artworkId: '' as string,
  artworkUrl: '' as string,
})

const selectedTracks = ref<ApiTrack[]>([])
const keyword = ref('')
const searching = ref(false)
const candidates = ref<ApiTrack[]>([])
const player = usePlayer()
const viewerOpen = ref(false)
const viewerId = ref('')
const viewerDetail = ref<ApiAdminCollectionDetail | null>(null)
const viewerLoading = ref(false)
const viewerError = ref('')
const viewerKeyword = ref('')
const playingId = ref('')
let viewerRequest = 0
let playbackRequest = 0

const artistText = (track: ApiTrack) => track.artists.map((artist) => artist.name).join('、') || '未知艺人'
const viewerTracks = computed(() => {
  const tracks = [...(viewerDetail.value?.tracks ?? [])]
  const term = viewerKeyword.value.trim().toLocaleLowerCase()
  return term ? tracks.filter(track => `${track.title} ${artistText(track)} ${track.album?.title ?? ''}`.toLocaleLowerCase().includes(term)) : tracks
})
const isPlaying = (track: ApiTrack, tracks: readonly ApiTrack[] = viewerDetail.value?.tracks ?? []) => isPlaylistTrackPlaying(track, tracks)
const trackRowClass = ({ row }: { row: ApiTrack }) => player.state.currentTrack?.id === row.id ? 'current-track' : ''

async function playCollection(item: ApiAdminCollectionSummary) {
  if (disposed || !item.trackCount) return
  const request = ++playbackRequest
  const session = captureSessionRevision()
  playingId.value = item.id
  try {
    const detail = await getCollectionDetail(item.id)
    if (disposed || request !== playbackRequest) return
    assertSessionRevisionCurrent(session)
    if (!detail.tracks.length) { ElMessage.info('歌单暂无可播放曲目'); return }
    playPlaylist(detail.tracks)
  } catch (error) {
    if (!disposed && request === playbackRequest && isSessionRevisionCurrent(session)) ElMessage.error(describeError(error, '歌单播放失败'))
  } finally {
    if (request === playbackRequest) playingId.value = ''
  }
}

async function loadViewer(id = viewerId.value) {
  if (disposed || !viewerOpen.value) return
  const request = ++viewerRequest
  const session = captureSessionRevision()
  viewerLoading.value = true
  viewerError.value = ''
  try {
    const detail = await getCollectionDetail(id)
    if (disposed || request !== viewerRequest || !viewerOpen.value || viewerId.value !== id) return
    assertSessionRevisionCurrent(session)
    viewerDetail.value = detail
  } catch (error) {
    if (disposed || request !== viewerRequest || !viewerOpen.value || viewerId.value !== id) return
    viewerDetail.value = null
    if (isSessionRevisionCurrent(session)) viewerError.value = describeError(error, '歌单详情加载失败')
  } finally {
    if (request === viewerRequest) viewerLoading.value = false
  }
}

function openViewer(item: ApiAdminCollectionSummary) {
  if (disposed) return
  ++playbackRequest
  playingId.value = ''
  viewerId.value = item.id
  viewerKeyword.value = ''
  viewerDetail.value = null
  viewerOpen.value = true
  void loadViewer(item.id)
}

function editViewedCollection() {
  const detail = viewerDetail.value
  if (!detail || viewerLoading.value) return
  viewerOpen.value = false
  void openEdit({ ...detail, trackCount: detail.tracks.length })
}

function playViewedTrack(track: ApiTrack) {
  if (!viewerDetail.value || viewerLoading.value) return
  ++playbackRequest
  playingId.value = ''
  playPlaylistTrack(track, viewerDetail.value.tracks)
}

function previewSelectedTrack(track: ApiTrack) {
  if (detailLoading.value || saving.value) return
  ++playbackRequest
  playingId.value = ''
  playPlaylistTrack(track, selectedTracks.value)
}

async function load() {
  if (disposed) return
  ++playbackRequest
  playingId.value = ''
  const revision = ++listRevision
  loading.value = true
  loadError.value = ''
  try {
    const result = await listCollections(page.value, pageSize.value, collectionKeyword.value,
      publication.value === 'all' ? undefined : publication.value === 'public')
    if (revision !== listRevision) return
    items.value = [...result.items]
    total.value = result.total
    if (page.value > 1 && !items.value.length) {
      page.value = Math.max(1, Math.ceil(result.total / pageSize.value))
      await load()
    }
  } catch (error) {
    if (revision !== listRevision) return
    items.value = []
    total.value = 0
    loadError.value = describeError(error, '歌单列表加载失败')
  } finally {
    if (revision === listRevision) loading.value = false
  }
}

function search() {
  page.value = 1
  void load()
}

function resetForm() {
  if (uploadPreview) URL.revokeObjectURL(uploadPreview)
  uploadPreview = ''
  ++trackSearchRequest
  searching.value = false
  coverUploading.value = false
  form.title = ''
  form.description = ''
  form.isPublished = true
  form.artworkId = ''
  form.artworkUrl = ''
  selectedTracks.value = []
  candidates.value = []
  keyword.value = ''
}

function openCreate() {
  ++playbackRequest
  playingId.value = ''
  ++editorRevision
  detailLoading.value = false
  editingId.value = ''
  resetForm()
  dialogOpen.value = true
}

async function openEdit(item: ApiAdminCollectionSummary) {
  ++playbackRequest
  playingId.value = ''
  const revision = ++editorRevision
  editingId.value = item.id
  resetForm()
  form.title = item.title
  form.description = item.description ?? ''
  form.artworkUrl = item.artworkUrl ?? ''
  form.isPublished = item.isPublished
  dialogOpen.value = true
  detailLoading.value = true
  try {
    const detail = await getCollectionDetail(item.id)
    if (revision !== editorRevision || !dialogOpen.value) return
    selectedTracks.value = [...detail.tracks]
    form.artworkUrl = detail.artworkUrl ?? form.artworkUrl
    form.artworkId = detail.artworkId ?? ''
    form.isPublished = detail.isPublished
  } catch (error) {
    if (revision !== editorRevision || !dialogOpen.value) return
    dialogOpen.value = false
    ElMessage.error(describeError(error, '歌单详情加载失败'))
  } finally {
    if (revision === editorRevision) detailLoading.value = false
  }
}

async function searchTracks() {
  const revision = editorRevision
  const request = ++trackSearchRequest
  searching.value = true
  try {
    const result = await searchTracksForCollection(keyword.value, 1, 20)
    if (revision !== editorRevision || request !== trackSearchRequest || !dialogOpen.value) return
    candidates.value = [...result.items]
    if (candidates.value.length === 0) ElMessage.info('没有匹配的曲目')
  } catch (error) {
    if (revision !== editorRevision || request !== trackSearchRequest || !dialogOpen.value) return
    ElMessage.error(describeError(error, '曲目搜索失败'))
  } finally {
    if (revision === editorRevision && request === trackSearchRequest) searching.value = false
  }
}

function addTrack(track: ApiTrack) {
  if (selectedTracks.value.some((item) => item.id === track.id)) {
    ElMessage.info('该曲目已在歌单中')
    return
  }
  selectedTracks.value.push(track)
}

function moveTrack(index: number, offset: number) {
  const target = index + offset
  if (target < 0 || target >= selectedTracks.value.length) return
  const list = [...selectedTracks.value]
  const [moved] = list.splice(index, 1)
  list.splice(target, 0, moved)
  selectedTracks.value = list
}

function removeTrack(index: number) {
  selectedTracks.value.splice(index, 1)
}

async function handleCoverUpload(options: UploadRequestOptions) {
  if (coverUploading.value) return
  const revision = editorRevision
  coverUploading.value = true
  try {
    const result = await uploadArtwork(options.file)
    if (revision !== editorRevision || !dialogOpen.value || disposed) return
    form.artworkId = result.id
    if (uploadPreview) URL.revokeObjectURL(uploadPreview)
    uploadPreview = URL.createObjectURL(options.file)
    form.artworkUrl = uploadPreview
    ElMessage.success('封面已上传，保存后生效')
  } catch (error) {
    if (revision !== editorRevision || !dialogOpen.value || disposed) return
    ElMessage.error(describeError(error, '封面上传失败'))
  } finally {
    if (revision === editorRevision) coverUploading.value = false
  }
}

async function save() {
  if (saving.value || detailLoading.value || coverUploading.value) return
  const revision = captureSessionRevision()
  if (!form.title.trim()) {
    ElMessage.warning('请填写歌单标题')
    return
  }
  const trackIds = selectedTracks.value.map((track) => track.id)
  saving.value = true
  try {
    if (editingId.value) {
      await updateCollection(editingId.value, {
        title: form.title.trim(),
        description: form.description.trim(),
        isPublished: form.isPublished,
        ...(form.artworkId ? { artworkId: form.artworkId } : {}),
      })
      assertSessionRevisionCurrent(revision)
      await replaceCollectionTracks(editingId.value, trackIds)
      ElMessage.success('歌单已更新')
    } else {
      await createCollection({
        title: form.title.trim(),
        description: form.description.trim() || null,
        trackIds,
        ...(form.artworkId ? { artworkId: form.artworkId } : {}),
      })
      ElMessage.success('歌单已创建')
    }
    dialogOpen.value = false
    await load()
  } catch (error) {
    if (disposed || !isSessionRevisionCurrent(revision)) return
    ElMessage.error(describeError(error, '保存失败'))
  } finally {
    saving.value = false
  }
}

async function remove(item: ApiAdminCollectionSummary) {
  const revision = captureSessionRevision()
  try {
    await ElMessageBox.confirm(`确定删除歌单「${item.title}」吗？曲目本身不受影响。`, '删除歌单', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  try {
    if (disposed) return
    assertSessionRevisionCurrent(revision)
    await deleteCollection(item.id)
    ++playbackRequest
    playingId.value = ''
    if (viewerId.value === item.id) viewerOpen.value = false
    ElMessage.success('歌单已删除')
    await load()
  } catch (error) {
    if (disposed || !isSessionRevisionCurrent(revision)) return
    ElMessage.error(describeError(error, '删除失败'))
  }
}

watch(dialogOpen, (open) => {
  if (!open) {
    ++editorRevision
    ++trackSearchRequest
    detailLoading.value = false
    if (uploadPreview) URL.revokeObjectURL(uploadPreview)
    uploadPreview = ''
  }
})
watch(viewerOpen, (open) => {
  if (!open) {
    ++viewerRequest
    viewerLoading.value = false
    viewerDetail.value = null
  }
})
onMounted(load)
onBeforeUnmount(() => {
  disposed = true
  ++listRevision
  ++editorRevision
  ++trackSearchRequest
  ++viewerRequest
  ++playbackRequest
  if (uploadPreview) URL.revokeObjectURL(uploadPreview)
})
</script>

<template>
  <div :class="embedded ? 'embedded-collections' : 'page'">
    <AdminPageHeader :title="embedded ? '' : '精选歌单'" description="编排精选合集，封面、推荐语与曲目顺序均可调整" :class="{ 'embedded-heading': embedded }">
      <template #actions>
        <div class="heading-actions">
          <el-button :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
          <el-button type="primary" :icon="Plus" @click="openCreate">新建歌单</el-button>
        </div>
      </template>
    </AdminPageHeader>

    <div class="panel">
      <AdminFilterBar class="collection-filters">
        <AdminSearchInput v-model="collectionKeyword" placeholder="搜索歌单名称" clearable @keyup.enter="search" @clear="search" />
        <el-select v-model="publication" aria-label="发布状态筛选" @change="search">
          <el-option label="全部状态" value="all" />
          <el-option label="已公开" value="public" />
          <el-option label="草稿" value="draft" />
        </el-select>
        <template #actions>
          <el-button type="primary" plain @click="search">搜索</el-button>
        </template>
      </AdminFilterBar>
      <AdminLoadError v-if="loadError" :message="loadError" />
      <el-table v-loading="loading" class="collection-table" :data="items" row-key="id" empty-text="暂无匹配的歌单">
        <el-table-column label="封面" width="76">
          <template #default="{ row }">
            <div class="cover">
              <AdminArtwork :src="row.artworkUrl" />
            </div>
          </template>
        </el-table-column>
        <el-table-column label="标题" prop="title" sortable min-width="200">
          <template #default="{ row }">
            <div class="title-cell">
              <el-button link type="primary" class="collection-title" @click="openViewer(row)">{{ row.title }}</el-button>
              <span class="text-faint mono">{{ row.id }}</span>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="推荐语" prop="description" sortable min-width="260">
          <template #default="{ row }">
            <span class="text-muted">{{ row.description || '—' }}</span>
          </template>
        </el-table-column>
        <el-table-column label="曲目数" width="90" prop="trackCount" sortable />
        <el-table-column label="可见范围" width="110">
          <template #default="{ row }">
            <el-tag :type="row.isPublished ? 'success' : 'info'">{{ row.isPublished ? '公开' : '草稿' }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column label="操作" width="270" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" :icon="VideoPlay" :loading="playingId === row.id" :disabled="!row.trackCount" @click="playCollection(row)">播放</el-button>
            <el-button link type="primary" @click="openViewer(row)">查看</el-button>
            <el-button link type="primary" :icon="Edit" @click="openEdit(row)">编辑</el-button>
            <el-button link type="danger" :icon="Delete" @click="remove(row)">删除</el-button>
          </template>
        </el-table-column>
      </el-table>
      <div v-loading="loading" class="collection-cards">
        <el-empty v-if="!items.length" description="暂无匹配的歌单" :image-size="64" />
        <article v-for="item in items" :key="item.id" class="collection-card">
          <div class="collection-card-heading">
            <div class="cover"><AdminArtwork :src="item.artworkUrl" /></div>
            <div class="collection-card-copy"><el-button link type="primary" class="collection-title" @click="openViewer(item)">{{ item.title }}</el-button><p>{{ item.description || '暂无推荐语' }}</p></div>
          </div>
          <div class="collection-card-meta"><el-tag :type="item.isPublished ? 'success' : 'info'" size="small">{{ item.isPublished ? '公开' : '草稿' }}</el-tag><span>{{ item.trackCount }} 首曲目</span></div>
          <div class="collection-card-actions"><el-button type="primary" plain size="small" :icon="VideoPlay" :loading="playingId === item.id" :disabled="!item.trackCount" @click="playCollection(item)">播放</el-button><el-button size="small" @click="openViewer(item)">查看</el-button><el-button size="small" @click="openEdit(item)">编辑</el-button><el-button type="danger" plain size="small" @click="remove(item)">删除</el-button></div>
        </article>
      </div>

      <AdminPagination
        v-model:current-page="page"
        v-model:page-size="pageSize"
        :total="total"
        @current-change="load"
        @size-change="search"
      />
    </div>

    <el-drawer v-model="viewerOpen" title="精选歌单详情" size="min(1050px, 96vw)" append-to-body destroy-on-close>
      <div v-loading="viewerLoading" class="collection-detail">
        <AdminLoadError v-if="viewerError" :message="viewerError" retry-text="重新加载" @retry="loadViewer()" />
        <template v-if="viewerDetail">
          <div class="collection-detail-heading">
            <div class="cover cover-lg"><AdminArtwork :src="viewerDetail.artworkUrl" /></div>
            <div class="collection-detail-copy"><h3>{{ viewerDetail.title }}</h3><el-tag :type="viewerDetail.isPublished ? 'success' : 'info'" size="small">{{ viewerDetail.isPublished ? '公开歌单' : '草稿' }}</el-tag><p>{{ viewerDetail.description || '暂无推荐语' }}</p></div>
          </div>
          <div class="collection-detail-actions"><el-button :icon="Edit" :disabled="viewerLoading" @click="editViewedCollection">编辑歌单</el-button></div>
          <AdminPlaylistPlayback :tracks="viewerDetail.tracks" :loading="viewerLoading" :title="viewerDetail.title" />
          <AdminSearchInput v-model="viewerKeyword" class="viewer-search" placeholder="筛选曲名、艺人或专辑" clearable />
          <AdminTrackTable :tracks="viewerTracks" :artist-text="artistText" :row-class-name="trackRowClass" :empty-text="viewerDetail.tracks.length ? '没有匹配的曲目' : '歌单暂无可播放曲目'" @row-dblclick="playViewedTrack">
            <template #actions="{ row }">
              <el-button link type="primary" :icon="isPlaying(row) ? VideoPause : VideoPlay" :disabled="viewerLoading" @dblclick.stop @click.stop="playViewedTrack(row)">{{ isPlaying(row) ? '暂停' : '播放' }}</el-button>
            </template>
          </AdminTrackTable>
        </template>
      </div>
    </el-drawer>

    <el-dialog
      v-model="dialogOpen"
      :title="editingId ? '编辑歌单' : '新建歌单'"
      width="min(1120px, 90vw)"
      top="6vh"
      append-to-body
      destroy-on-close
      :close-on-click-modal="!saving"
      :close-on-press-escape="!saving"
      :show-close="!saving"
    >
      <div v-loading="detailLoading" class="editor" :class="{ 'editor-disabled': detailLoading || saving }">
        <div class="editor-form">
          <div class="cover-block">
            <div class="cover cover-lg">
              <AdminArtwork :src="form.artworkUrl" />
            </div>
            <div class="cover-ops">
              <el-upload
                :show-file-list="false"
                accept="image/*"
                :http-request="handleCoverUpload"
                :disabled="coverUploading"
              >
                <el-button size="small" :icon="Upload" :loading="coverUploading">上传封面</el-button>
              </el-upload>
              <span class="text-faint">不填则自动使用首曲封面</span>
            </div>
          </div>

          <el-form label-position="top">
            <el-form-item label="标题" required>
              <el-input v-model="form.title" maxlength="100" show-word-limit />
            </el-form-item>
            <el-form-item label="推荐语">
              <el-input
                v-model="form.description"
                type="textarea"
                :rows="3"
                maxlength="500"
                show-word-limit
                placeholder="一句话推荐这个歌单"
              />
            </el-form-item>
            <el-form-item v-if="editingId" label="发布状态">
              <el-switch v-model="form.isPublished" active-text="已发布" inactive-text="草稿" />
              <div v-if="!form.isPublished" class="publish-hint">
                草稿仅在管理后台可见，发布后对所有用户展示。
              </div>
            </el-form-item>
          </el-form>
        </div>

        <div class="editor-tracks">
          <div class="track-col">
            <div class="col-head">添加曲目</div>
            <el-input
              v-model="keyword"
              placeholder="搜索曲名 / 艺人"
              size="small"
              clearable
              @keyup.enter="searchTracks"
            >
              <template #append>
                <el-button :icon="Search" :loading="searching" @click="searchTracks" />
              </template>
            </el-input>
            <div class="candidate-list">
              <el-empty v-if="candidates.length === 0" description="搜索并添加曲目" :image-size="56" />
              <button
                v-for="track in candidates"
                :key="track.id"
                type="button"
                class="candidate"
                @click="addTrack(track)"
              >
                <div class="candidate-copy">
                  <strong>{{ track.title }}</strong>
                  <span>{{ artistText(track) }}</span>
                </div>
                <el-icon><Plus /></el-icon>
              </button>
            </div>
          </div>

          <div class="track-col">
            <div class="col-head">已选曲目（{{ selectedTracks.length }}）</div>
            <div class="selected-list">
              <el-empty v-if="selectedTracks.length === 0" description="尚未选择曲目" :image-size="56" />
              <div v-for="(track, index) in selectedTracks" :key="track.id" class="selected-row" :class="{ 'selected-playing': player.state.currentTrack?.id === track.id }" @dblclick="previewSelectedTrack(track)">
                <span class="order">{{ index + 1 }}</span>
                <div class="candidate-copy">
                  <strong>{{ track.title }}</strong>
                  <span>{{ artistText(track) }} · {{ formatTime((track.durationMs ?? 0) / 1000) }}</span>
                </div>
                <div class="row-ops" @dblclick.stop>
                  <el-button link type="primary" :icon="isPlaying(track, selectedTracks) ? VideoPause : VideoPlay" :aria-label="`${isPlaying(track, selectedTracks) ? '暂停' : '试听'} ${track.title}`" :title="isPlaying(track, selectedTracks) ? '暂停' : '试听'" @click.stop="previewSelectedTrack(track)" />
                  <el-button link :icon="ArrowUp" :disabled="index === 0" aria-label="上移曲目" @click.stop="moveTrack(index, -1)" />
                  <el-button
                    link
                    :icon="ArrowDown"
                    :disabled="index === selectedTracks.length - 1"
                    aria-label="下移曲目"
                    @click.stop="moveTrack(index, 1)"
                  />
                  <el-button link type="danger" :icon="Delete" aria-label="移除曲目" @click.stop="removeTrack(index)" />
                </div>
              </div>
            </div>
          </div>
        </div>
      </div>

      <template #footer>
        <AdminDialogActions confirm-text="保存歌单" :loading="saving" :cancel-disabled="saving" :confirm-disabled="detailLoading || coverUploading" @cancel="dialogOpen = false" @confirm="save" />
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.embedded-collections { min-width: 0; }
.embedded-heading :deep(h2) { display: none; }
.collection-filters { --filter-bar-gap: 12px; --filter-bar-margin: 0 0 16px; --filter-bar-align: normal; }
.collection-filters .el-input { width: 260px; }
.collection-filters .el-select { width: 150px; }
.collection-cards { display: none; }
.collection-title { justify-content: flex-start; height: auto; padding: 0; white-space: normal; line-height: 1.5; text-align: left; overflow-wrap: anywhere; }
.collection-card { padding: 16px 0; border-bottom: 1px solid var(--adm-border); }
.collection-card:last-child { border-bottom: 0; }
.collection-card-heading { display: flex; gap: 12px; align-items: flex-start; }
.collection-card-heading .cover { flex: none; }
.collection-card-copy { min-width: 0; flex: 1; }
.collection-card-copy p { margin: 6px 0 0; color: var(--adm-text-2); font-size: 12px; line-height: 1.6; overflow-wrap: anywhere; }
.collection-card-meta, .collection-card-actions { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; margin-top: 12px; }
.collection-card-meta { color: var(--adm-text-2); font-size: 12px; }
.collection-card-actions .el-button + .el-button { margin-left: 0; }
.collection-detail { min-height: 200px; }
.collection-detail-heading { display: flex; align-items: flex-start; gap: 18px; margin-bottom: 18px; }
.collection-detail-heading .cover { flex: none; }
.collection-detail-copy { min-width: 0; }
.collection-detail-copy h3 { margin: 0 0 10px; font-size: 20px; overflow-wrap: anywhere; }
.collection-detail-copy p { color: var(--adm-text-2); white-space: pre-wrap; overflow-wrap: anywhere; line-height: 1.65; }
.collection-detail-actions { margin-bottom: 16px; }
.viewer-search { max-width: 420px; margin: 18px 0 16px; }
.editor-disabled { pointer-events: none; }
.heading-actions {
  display: flex;
  gap: 10px;
}

.cover {
  display: grid;
  place-items: center;
  width: 44px;
  height: 44px;
  overflow: hidden;
  border-radius: 8px;
  background: #f1f4f8;
  color: #98a4b3;
  font-size: 18px;
}

.cover img {
  width: 100%;
  height: 100%;
  object-fit: cover;
}

.cover-lg {
  width: 96px;
  height: 96px;
  font-size: 28px;
}

.title-cell {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}

.editor {
  display: grid;
  /* 右侧轨道用 minmax(0, 1fr)：否则默认下限是 min-content，
     窗口变窄时两列不会均分，右侧「已选曲目」会被挤成一条并溢出弹窗。 */
  grid-template-columns: 320px minmax(0, 1fr);
  gap: 24px;
}

.cover-block {
  display: flex;
  align-items: center;
  gap: 16px;
  margin-bottom: 18px;
}

.cover-ops {
  display: flex;
  flex-direction: column;
  gap: 6px;
  font-size: 12px;
}

.publish-hint {
  margin-top: 6px;
  color: var(--adm-text-3);
  font-size: 12px;
}

.editor-tracks {
  display: grid;
  /* 同理：minmax(0, 1fr) 才能让「添加曲目」和「已选曲目」严格均分，
     长曲名走省略号而不是把列撑宽。 */
  grid-template-columns: minmax(0, 1fr) minmax(0, 1fr);
  gap: 16px;
  min-width: 0;
}

.track-col {
  min-width: 0;
}

.col-head {
  margin-bottom: 10px;
  font-size: 13px;
  font-weight: 600;
}

.candidate-list,
.selected-list {
  display: flex;
  flex-direction: column;
  gap: 6px;
  height: 380px;
  padding: 8px;
  margin-top: 10px;
  overflow-y: auto;
  border: 1px solid var(--adm-border);
  border-radius: 8px;
  background: #fbfcfd;
}

.candidate {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 8px 10px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: #ffffff;
  color: var(--adm-text);
  text-align: left;
  cursor: pointer;
}

.candidate:hover {
  border-color: var(--el-color-primary-light-5);
}

.candidate-copy {
  display: flex;
  flex-direction: column;
  gap: 1px;
  min-width: 0;
  overflow: hidden;
}

.candidate-copy strong,
.candidate-copy span {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.candidate-copy strong {
  font-size: 13px;
  font-weight: 600;
}

.candidate-copy span {
  color: var(--adm-text-2);
  font-size: 11px;
}

.selected-row {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 10px;
  border: 1px solid var(--adm-border);
  border-radius: 6px;
  background: #ffffff;
}

.selected-row .candidate-copy {
  flex: 1;
}
.selected-row.selected-playing { border-color: #9ddbb8; background: #effaf3; }

.order {
  flex: none;
  width: 20px;
  color: var(--adm-text-3);
  font-size: 12px;
  text-align: center;
}

.row-ops {
  display: flex;
  flex: none;
  align-items: center;
  gap: 2px;
}
@media (max-width: 800px) {
  .editor { grid-template-columns: minmax(0, 1fr); }
  .editor-tracks { grid-template-columns: minmax(0, 1fr); }
}
@media (max-width: 700px) {
  .collection-table { display: none; }
  .collection-cards { display: block; }
  .collection-detail-heading { gap: 12px; }
  .collection-detail-heading .cover { width: 64px; height: 64px; }
  .collection-detail-copy h3 { font-size: 18px; }
  .pagination { overflow-x: auto; }
}
</style>
