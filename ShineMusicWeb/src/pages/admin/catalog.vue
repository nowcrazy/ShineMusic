<script setup lang="ts">
import { useI18n } from 'vue-i18n'
import AdminFilterBar from '@/components/common/AdminFilterBar.vue'
import AdminDialogActions from '@/components/common/AdminDialogActions.vue'
import AdminPageHeader from '@/components/common/AdminPageHeader.vue'
import AdminPagination from '@/components/common/AdminPagination.vue'
import AdminSearchInput from '@/components/common/AdminSearchInput.vue'
/**
 * 曲库管理：检索/筛选曲目，编辑元数据与封面，维护多语言歌词，删除曲目。
 */
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage, ElMessageBox, type UploadRequestOptions } from 'element-plus'
import { Delete, Download, Edit, Headset, Plus, Refresh, Search, Upload, VideoPlay, VideoPause } from '@element-plus/icons-vue'
import {
  createTrackLyric,
  deleteAdminTrack,
  deleteLyric,
  getAdminTracks,
  getTrackLyrics,
  applyCatalogMetadata,
  previewCatalogMetadata,
  rollbackCatalogMetadata,
  updateAdminTrack,
  updateLyric,
} from '@/services/admin-catalog'
import { uploadArtwork } from '@/services/admin-artwork'
import { resolveUrl } from '@/services/http'
import { describeError } from '@/services/errors'
import { downloadAdminOriginalAudio } from '@/services/original-audio'
import { formatTime } from '@/utils/format'
import type { ApiLyric, ApiTrack } from '@/types/music'
import type { ApiCatalogMetadataRow } from '@/types/api.generated'
import { mapTrack } from '@/services/catalog'
import { usePlayer } from '@/services/player'

const { t } = useI18n()
const player = usePlayer()
function playRow(track: ApiTrack) {
  if (player.state.currentTrack?.id === track.id) player.togglePlayback()
  else player.playTrack(mapTrack(track), tracks.value.map(mapTrack))
}
function playRowOnDoubleClick(track: ApiTrack, _column: unknown, event: MouseEvent) {
  const target = event.target
  if (target instanceof Element && target.closest('button, a, input, select, textarea, [role="button"], [data-prevent-row-play]')) return
  if (player.state.currentTrack?.id === track.id) {
    if (!player.state.isPlaying && !player.state.isLoading) player.togglePlayback()
    return
  }
  player.playTrack(mapTrack(track), tracks.value.map(mapTrack))
}
function trackRowClassName({ row }: { row: ApiTrack }) {
  return player.state.currentTrack?.id === row.id ? 'current-track' : ''
}
function playPage() {
  player.playQueue(tracks.value.map(mapTrack))
}

const loading = ref(false)
const tracks = ref<ApiTrack[]>([])
const total = ref(0)
const page = ref(1)
const pageSize = ref(100)
const query = ref('')
const missingMetadata = ref(false)
const duplicates = ref(false)
const downloadingId = ref<string | null>(null)
let listRevision = 0
let editorRevision = 0
let lyricsRequest = 0
let lyricDialogRevision = 0
let disposed = false
let artistBaseline: string[] = []

async function downloadOriginal(track: ApiTrack) {
  if (downloadingId.value) return
  downloadingId.value = track.id
  try {
    await downloadAdminOriginalAudio(track.id, track.title)
    ElMessage.success('原件已交给浏览器保存')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '原件下载失败')
  } finally {
    downloadingId.value = null
  }
}

const drawerOpen = ref(false)
const editing = ref<ApiTrack | null>(null)
const metadataPreview = ref<ApiCatalogMetadataRow | null>(null)
const metadataWorking = ref(false)
const metadataRepairStatus = ref(false)
const previewReady = computed(() => {
  const row = metadataPreview.value
  return !!row && !!row.version && ['preview', 'unchanged'].includes(row.status)
})
const canApplyMetadata = computed(() => previewReady.value && !!(metadataPreview.value?.changes.length ||
  (metadataPreview.value?.canRepairStatus && metadataRepairStatus.value)))
const canRollbackMetadata = computed(() => !!metadataPreview.value?.operationId &&
  ['preview', 'unchanged', 'applied', 'already_applied'].includes(metadataPreview.value.status))
const saving = ref(false)
const coverUploading = ref(false)
const form = reactive({
  title: '',
  artists: [] as { id?: string; name: string }[],
  trackNumber: '' as string | number,
  discNumber: '' as string | number,
  releaseYear: '' as string | number,
  genres: '',
  regionCategory: '',
  extensionMetadataText: '{}',
  artworkUrl: '' as string | null,
  artworkId: '' as string | null,
})

const lyrics = ref<ApiLyric[]>([])
const lyricsLoading = ref(false)
const lyricDialogOpen = ref(false)
const lyricSaving = ref(false)
const lyricForm = reactive({
  id: '',
  language: '',
  format: 'plain' as 'plain' | 'lrc',
  content: '',
  isDefault: false,
  role: 'original',
  translationOfLyricId: '',
})
const originalLyrics = computed(() => lyrics.value.filter(lyric => lyric.role !== 'translation' && lyric.id !== lyricForm.id))

function changeLyricRole() {
  if (lyricForm.role === 'translation') {
    lyricForm.language = 'zh-CN'
    lyricForm.isDefault = false
    lyricForm.translationOfLyricId = originalLyrics.value.find(lyric => lyric.isDefault)?.id ?? originalLyrics.value[0]?.id ?? ''
  } else {
    lyricForm.translationOfLyricId = ''
  }
}

function originalLyricLabel(lyric: ApiLyric) {
  return `${lyric.language || '未指定语言'} · ${lyric.format.toUpperCase()} · ${lyric.content.replace(/\s+/g, ' ').slice(0, 45)}`
}

const artistText = (track: ApiTrack) => track.artists.map((artist) => artist.name).join('、') || '未知艺人'

function missingCoreMetadata(track: ApiTrack) {
  const labels: Record<string, string> = { title: '曲名', artists: '艺人', album: '专辑', releaseYear: '发行年', artwork: '封面' }
  if (track.missingCoreMetadata != null) return track.missingCoreMetadata.map(field => labels[field] ?? field).join('、')
  const missing: string[] = []
  if (!track.title.trim()) missing.push('曲名')
  if (!track.artists.some(artist => artist.name.trim())) missing.push('艺人')
  if (!track.album?.title.trim()) missing.push('专辑')
  if (track.releaseYear == null || track.releaseYear < 1800 || track.releaseYear > 2200) missing.push('发行年')
  if (!track.artworkUrl?.trim()) missing.push('封面')
  return missing.join('、')
}
const filterMismatch = computed(() => missingMetadata.value && tracks.value.some(track => !missingCoreMetadata(track)))

async function loadTracks() {
  if (disposed) return
  const revision = ++listRevision
  loading.value = true
  try {
    const result = await getAdminTracks({
      q: query.value,
      missingMetadata: missingMetadata.value,
      duplicates: duplicates.value,
      page: page.value,
      pageSize: pageSize.value,
    })
    if (disposed || revision !== listRevision) return
    const lastPage = Math.max(1, Math.ceil(result.total / pageSize.value))
    if (!result.items.length && page.value > lastPage) {
      page.value = lastPage
      await loadTracks()
      return
    }
    tracks.value = [...result.items]
    total.value = result.total
  } catch (error) {
    if (disposed || revision !== listRevision) return
    ElMessage.error(describeError(error, '曲目列表加载失败'))
  } finally {
    if (revision === listRevision) loading.value = false
  }
}

function search() {
  page.value = 1
  void loadTracks()
}

function openEditor(track: ApiTrack) {
  invalidateEditor()
  editing.value = track
  metadataPreview.value = null
  metadataRepairStatus.value = false
  form.title = track.title
  form.artists = track.artists.map((artist) => ({ id: artist.id, name: artist.name }))
  artistBaseline = form.artists.map(artist => artist.name)
  form.trackNumber = track.trackNumber ?? ''
  form.discNumber = track.discNumber ?? ''
  form.releaseYear = track.releaseYear ?? ''
  form.genres = track.genres.join('、')
  form.regionCategory = track.regionCategory ?? ''
  form.extensionMetadataText = JSON.stringify(track.extensionMetadata ?? {}, null, 2)
  form.artworkUrl = track.artworkUrl ?? ''
  form.artworkId = ''
  drawerOpen.value = true
  void loadLyrics(track.id)
}

function isEditorCurrent(revision: number, trackId: string) {
  return !disposed && revision === editorRevision && drawerOpen.value && editing.value?.id === trackId
}

function invalidateEditor() {
  ++editorRevision
  ++lyricsRequest
  ++lyricDialogRevision
  saving.value = false
  coverUploading.value = false
  metadataWorking.value = false
  lyricsLoading.value = false
  lyrics.value = []
  lyricSaving.value = false
  lyricDialogOpen.value = false
  resetLyricForm()
}

function maintenanceLabel(category: 'status' | 'issue' | 'field', code: string) {
  const key = 'catalogAdmin.maintenance.' + category + '.' + code.replace(/^import\./, '')
  const label = t(key)
  return label === key ? code : label
}

async function previewMetadataMaintenance() {
  const track = editing.value
  const revision = editorRevision
  if (!track || !isEditorCurrent(revision, track.id) || metadataWorking.value || saving.value || coverUploading.value) return
  metadataWorking.value = true
  metadataPreview.value = null
  metadataRepairStatus.value = false
  try {
    const result = await previewCatalogMetadata({ trackIds: [track.id] })
    if (!isEditorCurrent(revision, track.id)) return
    const row = result.items.find(entry => entry.trackId === track.id)
    if (!row) throw new Error(t('catalogAdmin.maintenance.empty'))
    metadataPreview.value = row
  } catch (error) {
    if (!isEditorCurrent(revision, track.id)) return
    const key = 'catalogAdmin.maintenance.previewFailed'
    ElMessage.error(describeError(error, t(key)))
  } finally {
    if (isEditorCurrent(revision, track.id)) metadataWorking.value = false
  }
}

async function confirmMaintenance(key: string) {
  try {
    await ElMessageBox.confirm(t(key + 'Confirm'), t(key), { type: 'warning' })
    return true
  } catch { return false }
}

async function writeMaintenance(action: 'apply' | 'rollback') {
  const preview = metadataPreview.value
  const revision = editorRevision
  if (!preview || metadataWorking.value || saving.value || coverUploading.value ||
      !isEditorCurrent(revision, preview.trackId) ||
      !(action === 'apply' ? canApplyMetadata.value : canRollbackMetadata.value)) return
  const { trackId, version, operationId } = preview
  const repairStatus = !!(preview.canRepairStatus && metadataRepairStatus.value)
  metadataWorking.value = true
  try {
    if (!await confirmMaintenance('catalogAdmin.maintenance.' + action)) return
    if (preview !== metadataPreview.value || !isEditorCurrent(revision, trackId)) return
    const result = action === 'apply'
      ? await applyCatalogMetadata({ items: [{ trackId, version, repairStatus }] })
      : await rollbackCatalogMetadata({ operationIds: [operationId!] })
    const returned = result.items.find(entry => entry.trackId === trackId) ?? result.items[0]
    const row = returned ? { ...returned, trackId, title: returned.title || preview.title } : null
    if (!isEditorCurrent(revision, trackId)) return
    metadataPreview.value = row ?? null
    metadataRepairStatus.value = false
    if (!row) throw new Error(t('catalogAdmin.maintenance.empty'))
    await loadTracks()
    if (!isEditorCurrent(revision, trackId)) return
    const updated = tracks.value.find(track => track.id === trackId)
    if (updated) {
      editing.value = updated
      form.trackNumber = updated.trackNumber ?? ''
      form.discNumber = updated.discNumber ?? ''
      form.releaseYear = updated.releaseYear ?? ''
      form.genres = updated.genres.join('、')
      form.artworkUrl = updated.artworkUrl ?? ''
    }
    metadataPreview.value = { ...row, trackId, title: row.title || preview.title }
    if (['applied', 'already_applied', 'rolled_back'].includes(row.status)) ElMessage.success(t('catalogAdmin.maintenance.status.' + row.status))
    else ElMessage.warning(maintenanceLabel('status', row.status))
  } catch (error) {
    if (!isEditorCurrent(revision, trackId)) return
    const key = 'catalogAdmin.maintenance.' + action + 'Failed'
    ElMessage.error(describeError(error, t(key)))
  } finally {
    if (isEditorCurrent(revision, trackId)) metadataWorking.value = false
  }
}

function splitValues(value: string) {
  return [...new Set(value.split(/[、,，]/).map((item) => item.trim()).filter(Boolean))]
}

function optionalNumber(value: string | number, label: string, minimum = 1, maximum = 2147483647) {
  const text = String(value).trim()
  if (!text) return null
  const parsed = Number(text)
  if (!Number.isInteger(parsed) || parsed < minimum || parsed > maximum) {
    throw new Error(`${label}必须是 ${minimum} 至 ${maximum} 之间的整数`)
  }
  return parsed
}

function parseExtensionMetadata(value: string): Record<string, unknown> {
  const parsed: unknown = value.trim() ? JSON.parse(value) : {}
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('扩展元数据必须是 JSON 对象')
  return parsed as Record<string, unknown>
}

async function saveTrack() {
  const track = editing.value
  const revision = editorRevision
  if (!track || !isEditorCurrent(revision, track.id) || saving.value || coverUploading.value || metadataWorking.value) return
  if (!form.title.trim() || !form.artists.length || form.artists.some(artist => !artist.name.trim())) {
    ElMessage.warning('曲名与艺人不能为空')
    return
  }
  let extensionMetadata: Record<string, unknown>
  let trackNumber: number | null
  let discNumber: number | null
  let releaseYear: number | null
  try {
    trackNumber = optionalNumber(form.trackNumber, '曲序')
    discNumber = optionalNumber(form.discNumber, '碟序')
    releaseYear = optionalNumber(form.releaseYear, '发行年', 1800, 2200)
  } catch (error) {
    ElMessage.warning((error as Error).message)
    return
  }
  try {
    extensionMetadata = parseExtensionMetadata(form.extensionMetadataText)
  } catch {
    ElMessage.warning('扩展元数据必须是有效的 JSON 对象')
    return
  }
  saving.value = true
  const artistNames = form.artists.map(artist => artist.name)
  const artistsChanged = artistNames.length !== artistBaseline.length ||
    artistNames.some((name, index) => name !== artistBaseline[index])
  try {
    const updated = await updateAdminTrack(track.id, {
      title: form.title.trim(),
      ...(artistsChanged ? { artists: artistNames.map(name => name.trim()) } : {}),
      ...(trackNumber === (track.trackNumber ?? null) ? {} : trackNumber === null ? { clearTrackNumber: true } : { trackNumber }),
      ...(discNumber === (track.discNumber ?? null) ? {} : discNumber === null ? { clearDiscNumber: true } : { discNumber }),
      ...(releaseYear === (track.releaseYear ?? null) ? {} : releaseYear === null ? { clearReleaseYear: true } : { releaseYear }),
      genres: splitValues(form.genres),
      ...(form.regionCategory === (track.regionCategory ?? '') ? {} : { regionCategory: form.regionCategory }),
      extensionMetadata,
      ...(form.artworkId ? { artworkId: form.artworkId } : {}),
    })
    if (!isEditorCurrent(revision, track.id)) return
    const index = tracks.value.findIndex((item) => item.id === updated.id)
    if (index >= 0) tracks.value.splice(index, 1, updated)
    editing.value = updated
    artistBaseline = artistNames
    form.artworkUrl = updated.artworkUrl ?? ''
    form.artworkId = ''
    ElMessage.success('曲目已保存')
    if (missingMetadata.value) await loadTracks()
  } catch (error) {
    if (!isEditorCurrent(revision, track.id)) return
    ElMessage.error(describeError(error, '保存失败'))
  } finally {
    if (isEditorCurrent(revision, track.id)) saving.value = false
  }
}

async function handleCoverUpload(options: UploadRequestOptions) {
  const track = editing.value
  const revision = editorRevision
  if (!track || !isEditorCurrent(revision, track.id) || coverUploading.value || saving.value || metadataWorking.value) return
  coverUploading.value = true
  try {
    const result = await uploadArtwork(options.file)
    if (!isEditorCurrent(revision, track.id)) return
    form.artworkUrl = result.artworkUrl
    form.artworkId = result.id
    const updated = await updateAdminTrack(track.id, { artworkId: result.id })
    if (!isEditorCurrent(revision, track.id)) return
    const index = tracks.value.findIndex((item) => item.id === updated.id)
    if (index >= 0) tracks.value.splice(index, 1, updated)
    editing.value = updated
    ElMessage.success('封面已更新')
    if (missingMetadata.value) await loadTracks()
  } catch (error) {
    if (!isEditorCurrent(revision, track.id)) return
    ElMessage.error(describeError(error, '封面上传失败'))
  } finally {
    if (isEditorCurrent(revision, track.id)) coverUploading.value = false
  }
}

async function removeTrack(track: ApiTrack) {
  try {
    await ElMessageBox.confirm(`确定删除曲目「${track.title}」吗？将删除歌曲、歌词、收藏、歌单关联及未被共享引用的音频和封面。播放历史、导入记录、审核记录、点歌匹配和通知保留，此操作不可恢复。`, '删除曲目', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  try {
    await deleteAdminTrack(track.id)
    player.removeFromQueue(track.id)
    ElMessage.success('曲目已删除')
    if (editing.value?.id === track.id) drawerOpen.value = false
    await loadTracks()
  } catch (error) {
    ElMessage.error(describeError(error, '删除失败'))
  }
}

// ===== 歌词 =====

async function loadLyrics(trackId: string) {
  const revision = editorRevision
  if (!isEditorCurrent(revision, trackId)) return
  const request = ++lyricsRequest
  const current = () => isEditorCurrent(revision, trackId) && request === lyricsRequest
  lyricsLoading.value = true
  lyrics.value = []
  try {
    const result = await getTrackLyrics(trackId)
    if (current()) lyrics.value = result
  } catch {
    if (current()) lyrics.value = []
  } finally {
    if (current()) lyricsLoading.value = false
  }
}

function resetLyricForm() {
  lyricForm.id = ''
  lyricForm.language = ''
  lyricForm.format = 'plain'
  lyricForm.content = ''
  lyricForm.isDefault = false
  lyricForm.role = 'original'
  lyricForm.translationOfLyricId = ''
}

function openLyricDialog(lyric?: ApiLyric) {
  if (!editing.value || !isEditorCurrent(editorRevision, editing.value.id) ||
      (lyric && !lyrics.value.some(item => item.id === lyric.id))) return
  ++lyricDialogRevision
  lyricSaving.value = false
  if (lyric) {
    lyricForm.id = lyric.id
    lyricForm.language = lyric.language ?? ''
    lyricForm.format = lyric.format
    lyricForm.content = lyric.content
    lyricForm.isDefault = lyric.isDefault
    lyricForm.role = lyric.role || 'original'
    lyricForm.translationOfLyricId = lyric.translationOfLyricId ?? ''
  } else {
    resetLyricForm()
  }
  lyricDialogOpen.value = true
}

function importLyricFile(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  const track = editing.value
  const revision = editorRevision
  const dialogRevision = lyricDialogRevision
  if (!file || !track || !lyricDialogOpen.value || !isEditorCurrent(revision, track.id)) return
  const reader = new FileReader()
  reader.onload = () => {
    if (!isEditorCurrent(revision, track.id) || !lyricDialogOpen.value || dialogRevision !== lyricDialogRevision) return
    const text = String(reader.result ?? '')
    lyricForm.content = text
    if (/^\s*\[\d{1,2}:\d{2}(\.\d{1,3})?\]/m.test(text)) lyricForm.format = 'lrc'
    ElMessage.success('歌词文件已读取')
  }
  reader.readAsText(file)
  input.value = ''
}

async function saveLyric() {
  const track = editing.value
  const revision = editorRevision
  const dialogRevision = lyricDialogRevision
  const current = () => !!track && isEditorCurrent(revision, track.id) && lyricDialogOpen.value && dialogRevision === lyricDialogRevision
  if (!track || !current() || lyricSaving.value ||
      (lyricForm.id && !lyrics.value.some(lyric => lyric.id === lyricForm.id))) return
  if (!lyricForm.content.trim()) {
    ElMessage.warning('歌词内容不能为空')
    return
  }
  if (lyricForm.role === 'translation' && !originalLyrics.value.some(lyric => lyric.id === lyricForm.translationOfLyricId)) {
    ElMessage.warning('请先添加原文歌词，再选择这份译文对应的原文')
    return
  }
  lyricSaving.value = true
  const lyricId = lyricForm.id
  const body = {
    language: lyricForm.language || null,
    format: lyricForm.format,
    content: lyricForm.content,
    isDefault: lyricForm.role === 'translation' ? false : lyricForm.isDefault,
    role: lyricForm.role,
    translationOfLyricId: lyricForm.role === 'translation' ? lyricForm.translationOfLyricId : null,
  }
  try {
    if (lyricId) {
      await updateLyric(lyricId, body)
    } else {
      await createTrackLyric(track.id, body)
    }
    if (!current()) return
    ElMessage.success(lyricId ? '歌词已更新' : '歌词已新增')
    lyricDialogOpen.value = false
    await loadLyrics(track.id)
  } catch (error) {
    if (!current()) return
    ElMessage.error(describeError(error, '歌词保存失败'))
  } finally {
    if (current()) lyricSaving.value = false
  }
}

async function removeLyric(lyric: ApiLyric) {
  const track = editing.value
  const revision = editorRevision
  const current = () => !!track && isEditorCurrent(revision, track.id) && lyrics.value.some(item => item.id === lyric.id)
  if (!current()) return
  try {
    await ElMessageBox.confirm('确定删除这份歌词吗？', '删除歌词', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  if (!current()) return
  try {
    await deleteLyric(lyric.id)
    if (!current()) return
    ElMessage.success('歌词已删除')
    await loadLyrics(track!.id)
  } catch (error) {
    if (!current()) return
    ElMessage.error(describeError(error, '删除失败'))
  }
}

const coverPreview = computed(() => (form.artworkUrl ? resolveUrl(form.artworkUrl) : ''))

watch(drawerOpen, open => { if (!open) invalidateEditor() }, { flush: 'sync' })
watch(lyricDialogOpen, open => {
  if (!open) {
    ++lyricDialogRevision
    lyricSaving.value = false
  }
}, { flush: 'sync' })
onMounted(loadTracks)
onBeforeUnmount(() => {
  disposed = true
  ++listRevision
  invalidateEditor()
})
</script>

<template>
  <div class="page">
    <AdminPageHeader title="曲库管理" description="检索、修正曲目元数据，维护封面与歌词">
      <template #actions>
        <el-button :icon="Refresh" :loading="loading" @click="loadTracks">刷新</el-button>
      </template>
    </AdminPageHeader>

    <div class="panel">
      <AdminFilterBar class="filter-bar">
        <AdminSearchInput
          v-model="query"
          placeholder="搜索曲名 / 艺人 / 专辑"
          clearable
          style="width: 280px"
          @keyup.enter="search"
          @clear="search"
        />
        <el-tooltip content="筛选缺少曲名、艺人、专辑、发行年或封面的曲目；曲序、碟序、流派为可选信息。" placement="top">
          <el-checkbox v-model="missingMetadata" @change="search">仅缺核心元数据</el-checkbox>
        </el-tooltip>
        <el-checkbox v-model="duplicates" @change="search">仅重复项</el-checkbox>
        <el-button type="primary" :icon="Search" @click="search">查询</el-button>
        <el-button :icon="VideoPlay" :disabled="loading || !tracks.length" @click="playPage">播放本页</el-button>
        <span class="play-hint"><el-icon><Headset /></el-icon>双击歌曲播放</span>
        <span class="text-muted total">共 {{ total }} 首</span>
      </AdminFilterBar>
      <el-alert v-if="filterMismatch" class="filter-mismatch" type="warning" :closable="false" show-icon title="部分结果与当前筛选规则不一致，请更新服务后重试。" />

      <el-table
        v-loading="loading"
        class="catalog-table"
        :data="tracks"
        :row-class-name="trackRowClassName"
        style="width: 100%; margin-top: 16px"
        row-key="id"
        :empty-text="missingMetadata ? '没有符合条件的核心元数据缺失曲目' : '没有匹配的曲目'"
        @row-dblclick="playRowOnDoubleClick"
      >
        <el-table-column label="封面" width="76">
          <template #default="{ row }">
            <div class="cover track-cover">
              <img v-if="row.artworkUrl" :src="resolveUrl(row.artworkUrl)" alt="" />
              <el-icon v-if="!row.artworkUrl"><Headset /></el-icon>
              <span
                v-if="player.state.currentTrack?.id === row.id && (player.state.isPlaying || player.state.isLoading)"
                class="cover-playing" :class="{ 'is-playing': player.state.isPlaying }" aria-hidden="true"
              ><i /><i /><i /></span>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="曲名" prop="title" sortable min-width="200">
          <template #default="{ row }">
            <div class="title-cell">
              <div class="title-line">
                <strong :title="row.title">{{ row.title }}</strong>
                <el-tag v-if="player.state.currentTrack?.id === row.id" class="play-state-tag" size="small" :type="player.state.audioError ? 'danger' : 'success'">{{ player.state.isLoading ? '加载中' : player.state.isPlaying ? '正在播放' : player.state.audioError ? '播放失败' : '已暂停' }}</el-tag>
              </div>
              <span class="text-faint mono">{{ row.id }}</span>
              <span v-if="missingMetadata && missingCoreMetadata(row)" class="metadata-missing">缺少：{{ missingCoreMetadata(row) }}</span>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="艺人" sortable :sort-method="(a, b) => artistText(a).localeCompare(artistText(b))" min-width="150">
          <template #default="{ row }">{{ artistText(row) }}</template>
        </el-table-column>
        <el-table-column label="专辑" sortable :sort-method="(a, b) => (a.album?.title || '').localeCompare(b.album?.title || '')" min-width="150">
          <template #default="{ row }">{{ row.album?.title || '—' }}</template>
        </el-table-column>
        <el-table-column label="时长" prop="durationMs" sortable width="90">
          <template #default="{ row }">{{ formatTime((row.durationMs ?? 0) / 1000) }}</template>
        </el-table-column>
        <el-table-column label="年份" prop="releaseYear" sortable width="80">
          <template #default="{ row }">{{ row.releaseYear ?? '—' }}</template>
        </el-table-column>
        <el-table-column label="操作" width="340" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" :icon="player.state.currentTrack?.id === row.id && player.state.isPlaying ? VideoPause : VideoPlay" @click="playRow(row)">{{ player.state.currentTrack?.id === row.id && (player.state.isPlaying || player.state.isLoading) ? '暂停' : '播放' }}</el-button>
            <el-button link type="primary" :icon="Edit" @click="openEditor(row)">编辑</el-button>
            <el-button link type="primary" :icon="Download" :loading="downloadingId === row.id" :disabled="!!downloadingId && downloadingId !== row.id" @click="downloadOriginal(row)">下载原件</el-button>
            <el-button link type="danger" :icon="Delete" @click="removeTrack(row)">删除</el-button>
          </template>
        </el-table-column>
      </el-table>

      <AdminPagination
        v-model:current-page="page"
        v-model:page-size="pageSize"
        :total="total"
        @current-change="loadTracks"
        @size-change="search"
      />
    </div>

    <el-drawer v-model="drawerOpen" title="编辑曲目" size="560px" destroy-on-close>
      <template v-if="editing">
        <section class="metadata-maintenance">
          <h3>{{ t('catalogAdmin.maintenance.title') }}</h3>
          <p>{{ t('catalogAdmin.maintenance.hint') }}</p>
          <el-button :loading="metadataWorking" :disabled="saving" @click="previewMetadataMaintenance">{{ t('catalogAdmin.maintenance.preview') }}</el-button>
          <div v-if="metadataPreview" class="maintenance-result" aria-live="polite">
            <strong>{{ maintenanceLabel('status', metadataPreview.status) }}</strong>
            <div>{{ t('catalogAdmin.maintenance.score') }} {{ metadataPreview.originalScore ?? '—' }} → {{ metadataPreview.estimatedScore ?? '—' }}</div>
            <div v-if="metadataPreview.sharedAlbumTracks">{{ t('catalogAdmin.maintenance.sharedAlbum', { count: metadataPreview.sharedAlbumTracks }) }}</div>
            <ul v-if="metadataPreview.changes.length">
              <li v-for="change in metadataPreview.changes" :key="change.field">{{ maintenanceLabel('field', change.field) }} · {{ change.before ?? '—' }} → {{ change.after ?? '—' }} <small>({{ change.source }})</small></li>
            </ul>
            <div v-if="metadataPreview.issues.length" class="maintenance-issues">
              <div v-for="issue in metadataPreview.issues" :key="issue">{{ maintenanceLabel('issue', issue) }}</div>
            </div>
            <el-checkbox v-if="previewReady && metadataPreview.canRepairStatus" v-model="metadataRepairStatus" :disabled="metadataWorking">{{ t('catalogAdmin.maintenance.repairStatus') }}</el-checkbox>
            <div class="maintenance-actions">
              <el-button type="primary" :loading="metadataWorking" :disabled="!canApplyMetadata" @click="writeMaintenance('apply')">{{ t('catalogAdmin.maintenance.apply') }}</el-button>
              <el-button v-if="canRollbackMetadata" type="warning" plain :loading="metadataWorking" @click="writeMaintenance('rollback')">{{ t('catalogAdmin.maintenance.rollback') }}</el-button>
            </div>
          </div>
        </section>
        <div class="cover-block">
          <div class="cover cover-lg">
            <img v-if="coverPreview" :src="coverPreview" alt="" />
            <el-icon v-if="!coverPreview"><Headset /></el-icon>
          </div>
          <div class="cover-ops">
            <el-upload
              :show-file-list="false"
              accept="image/*"
              :http-request="handleCoverUpload"
              :disabled="coverUploading"
            >
              <el-button :icon="Upload" :loading="coverUploading">更换封面</el-button>
            </el-upload>
            <span class="text-faint">支持 JPG / PNG / WebP，上传后立即生效</span>
          </div>
        </div>

        <el-form label-position="top" class="edit-form">
          <el-divider content-position="left">核心信息</el-divider>
          <el-form-item label="曲名" required>
            <el-input v-model="form.title" maxlength="300" />
          </el-form-item>
          <el-form-item label="艺人" required>
            <div class="artist-editor">
              <div v-for="(artist, index) in form.artists" :key="index" class="artist-editor-row">
                <el-input v-model="artist.name" maxlength="200" placeholder="完整艺人名称，保留名称中的标点" />
                <el-button :icon="Delete" :aria-label="`移除艺人 ${artist.name || index + 1}`" @click="form.artists.splice(index, 1)" />
              </div>
              <el-button :icon="Plus" :disabled="form.artists.length >= 10" @click="form.artists.push({ name: '' })">添加艺人</el-button>
            </div>
          </el-form-item>
          <el-form-item label="地区">
            <el-select v-model="form.regionCategory" clearable placeholder="选择地区">
              <el-option label="华语" value="华语" />
              <el-option label="欧美" value="欧美" />
              <el-option label="日韩" value="日韩" />
              <el-option label="其他" value="其他" />
            </el-select>
          </el-form-item>
          <el-divider content-position="left">扩展元数据</el-divider>
          <div class="form-row">
            <el-form-item label="曲序">
              <el-input v-model="form.trackNumber" type="number" />
            </el-form-item>
            <el-form-item label="碟序">
              <el-input v-model="form.discNumber" type="number" />
            </el-form-item>
            <el-form-item label="发行年">
              <el-input v-model="form.releaseYear" type="number" />
            </el-form-item>
          </div>
          <el-form-item label="风格（用顿号或逗号分隔）">
            <el-input v-model="form.genres" placeholder="例如：流行、摇滚" />
          </el-form-item>
          <el-divider content-position="left">扩展元数据</el-divider>
          <el-form-item label="自定义扩展字段（JSON 对象，可留空）">
            <el-input v-model="form.extensionMetadataText" type="textarea" :rows="6" maxlength="16384" placeholder="{&#10;  &quot;mood&quot;: &quot;calm&quot;&#10;}" />
          </el-form-item>
          <el-button type="primary" :loading="saving" @click="saveTrack">保存修改</el-button>
        </el-form>

        <el-divider content-position="left">歌词</el-divider>
        <div class="lyric-head">
          <span class="text-muted">共 {{ lyrics.length }} 份</span>
          <el-button size="small" :icon="Plus" @click="openLyricDialog()">新增歌词</el-button>
        </div>
        <div v-loading="lyricsLoading" class="lyric-list">
          <el-empty v-if="!lyricsLoading && lyrics.length === 0" description="暂无歌词" :image-size="64" />
          <div v-for="lyric in lyrics" :key="lyric.id" class="lyric-item">
            <div class="lyric-meta">
              <el-tag size="small" :type="lyric.role === 'translation' ? 'success' : 'info'">{{ lyric.role === 'translation' ? '译文' : '原文' }}</el-tag>
              <el-tag v-if="lyric.role === 'translation' && !lyric.translationOfLyricId" size="small" type="warning">待关联原文</el-tag>
              <el-tag size="small" type="info">{{ lyric.language || '未指定语言' }}</el-tag>
              <el-tag size="small" :type="lyric.format === 'lrc' ? 'warning' : 'success'">
                {{ lyric.format === 'lrc' ? 'LRC' : '纯文本' }}
              </el-tag>
              <el-tag v-if="lyric.isDefault" size="small">默认</el-tag>
            </div>
            <p class="lyric-preview">{{ lyric.content }}</p>
            <div class="lyric-actions">
              <el-button link type="primary" @click="openLyricDialog(lyric)">编辑</el-button>
              <el-button link type="danger" @click="removeLyric(lyric)">删除</el-button>
            </div>
          </div>
        </div>
      </template>
    </el-drawer>

    <el-dialog v-model="lyricDialogOpen" :title="lyricForm.id ? '编辑歌词' : '新增歌词'" width="620px">
      <el-form label-position="top">
        <el-form-item label="歌词类型">
          <el-radio-group v-model="lyricForm.role" @change="changeLyricRole">
            <el-radio-button value="original">原文</el-radio-button>
            <el-radio-button value="translation">译文</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item v-if="lyricForm.role === 'translation'" label="对应原文（必选）">
          <el-select v-model="lyricForm.translationOfLyricId" placeholder="请选择对应原文" style="width: 100%">
            <el-option v-for="lyric in originalLyrics" :key="lyric.id" :value="lyric.id" :label="originalLyricLabel(lyric)" />
          </el-select>
          <span class="text-muted">{{ originalLyrics.length ? '中文译文与原文按 LRC 时间轴对照；纯文本译文可单独阅读。' : '请先为这首歌添加原文歌词。' }}</span>
        </el-form-item>
        <div class="form-row">
          <el-form-item label="语言">
            <el-input v-model="lyricForm.language" placeholder="zh / en 等，可留空" />
          </el-form-item>
          <el-form-item label="格式">
            <el-radio-group v-model="lyricForm.format">
              <el-radio-button value="plain">纯文本</el-radio-button>
              <el-radio-button value="lrc">LRC</el-radio-button>
            </el-radio-group>
          </el-form-item>
          <el-form-item v-if="lyricForm.role !== 'translation'" label="设为默认">
            <el-switch v-model="lyricForm.isDefault" />
          </el-form-item>
        </div>
        <el-form-item label="歌词内容">
          <el-input
            v-model="lyricForm.content"
            type="textarea"
            :rows="12"
            :placeholder="lyricForm.format === 'lrc' ? '[00:12.34]歌词内容' : '每行一句歌词'"
          />
          <span v-if="lyricForm.id && lyricForm.role !== 'translation'" class="text-muted">修改原文内容、格式或语言后，已有译文会保留并解除关联；请编辑译文重新选择原文确认。删除原文也会解除关联。</span>
        </el-form-item>
        <el-form-item>
          <label class="file-pick">
            <el-button :icon="Upload" size="small">从 .lrc / .txt 导入</el-button>
            <input type="file" accept=".lrc,.txt" @change="importLyricFile" />
          </label>
        </el-form-item>
      </el-form>
      <template #footer>
        <AdminDialogActions
          :confirm-text="lyricForm.id ? '保存' : '新增'"
          :loading="lyricSaving"
          @cancel="lyricDialogOpen = false"
          @confirm="saveLyric"
        />
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.play-hint {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  color: var(--adm-text-3);
  font-size: 12px;
  white-space: nowrap;
}

.catalog-table :deep(.el-table__body .el-table__row) {
  cursor: pointer;
}

.catalog-table :deep(.current-track > td.el-table__cell) {
  background: var(--adm-primary-soft);
}

.catalog-table :deep(.el-table__body tr.current-track:hover > td.el-table__cell) {
  background: var(--el-color-primary-light-8);
}

.catalog-table :deep(.current-track > td.el-table__cell:first-child) {
  box-shadow: inset 3px 0 var(--adm-primary);
}

@media (max-width: 760px) {
  .catalog-table :deep(.el-table-fixed-column--right) {
    position: static !important;
  }

  .catalog-table :deep(.el-table-fixed-column--right::before) {
    display: none;
  }
}

.total {
  margin-left: auto;
  font-size: 13px;
}

.cover {
  display: grid;
  place-items: center;
  width: 42px;
  height: 42px;
  overflow: hidden;
  border-radius: 6px;
  background: #f1f4f8;
  color: #98a4b3;
}

.cover img {
  width: 100%;
  height: 100%;
  object-fit: cover;
}

.track-cover {
  position: relative;
  border-radius: 9px;
  box-shadow: 0 2px 6px rgb(20 34 29 / 7%);
}

.cover-playing {
  position: absolute;
  inset: 0;
  display: flex;
  align-items: flex-end;
  justify-content: center;
  gap: 3px;
  padding-bottom: 12px;
  background: rgb(9 36 25 / 42%);
}

.cover-playing i {
  width: 3px;
  height: 12px;
  border-radius: 2px;
  background: #fff;
  transform-origin: bottom;
}

.cover-playing i:nth-child(2) { height: 18px; }
.cover-playing i:nth-child(3) { height: 9px; }
.cover-playing.is-playing i { animation: playback-bars .8s ease-in-out infinite alternate; }
.cover-playing.is-playing i:nth-child(2) { animation-delay: -.4s; }
.cover-playing.is-playing i:nth-child(3) { animation-delay: -.2s; }

@keyframes playback-bars {
  from { transform: scaleY(.45); }
  to { transform: scaleY(1); }
}

@media (prefers-reduced-motion: reduce) {
  .cover-playing.is-playing i { animation: none; }
}

.cover-lg {
  width: 96px;
  height: 96px;
  border-radius: 10px;
  font-size: 26px;
}

.title-cell {
  display: flex;
  flex-direction: column;
  gap: 5px;
  min-width: 0;
}

.title-line {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.play-state-tag { flex: 0 0 auto; }

.title-cell > .mono { font-size: 11px; }

.metadata-missing {
  color: var(--el-color-warning-dark-2);
  font-size: 12px;
}
.filter-mismatch { margin-top: 14px; }
.metadata-maintenance { margin: 12px 0 22px; padding: 14px; border: 1px solid var(--el-border-color); border-radius: 8px; }
.metadata-maintenance h3 { margin: 0 0 6px; font-size: 15px; }
.metadata-maintenance p { color: var(--el-text-color-secondary); font-size: 12px; }
.maintenance-result { margin-top: 12px; font-size: 13px; line-height: 1.65; }
.maintenance-result ul { padding-left: 22px; }
.maintenance-issues { color: var(--el-color-warning-dark-2); }
.maintenance-actions { display: flex; gap: 8px; margin-top: 10px; }

.title-cell strong {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.cover-block {
  display: flex;
  align-items: center;
  gap: 18px;
  margin-bottom: 22px;
}

.cover-ops {
  display: flex;
  flex-direction: column;
  gap: 8px;
  font-size: 12px;
}

.artist-editor {
  display: grid;
  gap: 8px;
  width: 100%;
}

.artist-editor-row {
  display: flex;
  gap: 8px;
}

.artist-editor > .el-button {
  justify-self: start;
}

.form-row {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 12px;
}

.lyric-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 12px;
}

.lyric-list {
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-height: 60px;
}

.lyric-item {
  padding: 12px;
  border: 1px solid var(--adm-border);
  border-radius: 8px;
  background: #fafbfc;
}

.lyric-meta {
  display: flex;
  align-items: center;
  gap: 6px;
  margin-bottom: 8px;
}

.lyric-preview {
  display: -webkit-box;
  overflow: hidden;
  margin: 0;
  color: var(--adm-text-2);
  font-size: 12px;
  line-height: 1.6;
  white-space: pre-wrap;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 4;
}

.lyric-actions {
  display: flex;
  justify-content: flex-end;
}

.file-pick input {
  display: none;
}
</style>
