<script setup lang="ts">
import AdminFilterBar from '@/components/common/AdminFilterBar.vue'
import AdminDialogActions from '@/components/common/AdminDialogActions.vue'
import AdminPageHeader from '@/components/common/AdminPageHeader.vue'
import AdminPagination from '@/components/common/AdminPagination.vue'
import AdminSearchInput from '@/components/common/AdminSearchInput.vue'
import AdminStatusTag from '@/components/common/AdminStatusTag.vue'
import type { TagProps } from 'element-plus'
/**
 * 导入审核：批量上传音频/歌词，跟踪处理状态，试听并修正元数据后发布或拒绝。
 */
import { computed, onMounted, reactive, ref, watch } from 'vue'
import {
  ElMessage,
  ElMessageBox,
  type UploadFile,
  type UploadRawFile,
  type UploadUserFile,
} from 'element-plus'
import { Delete, InfoFilled, Refresh, Search, Upload, UploadFilled, View } from '@element-plus/icons-vue'
import {
  dismissImportItem,
  discardPendingImportUpload,
  getPendingImportUpload,
  enrichImportItem,
  getPreviewUrl,
  listImportItems,
  publishImportItem,
  rejectImportItem,
  updateImportItem,
  uploadImportFilesBatches,
  bulkPublishCandidates,
  rematchPublishImportItems,
  bulkReviewImportItems,
  rescoreImportItems,
  verifyImportScore,
  type BulkReviewAction,
} from '@/services/admin-import'
import { getUnmatchedTracks } from '@/services/admin-source-download'
import UnmatchedTracksDialog from '@/components/UnmatchedTracksDialog.vue'
import { describeError } from '@/services/errors'
import { ApiError } from '@/services/http'
import { loadCurrentUser } from '@/services/session'
import { formatTime } from '@/utils/format'
import ImportDiagnosis from '@/components/ImportDiagnosis.vue'
import type { ApiBulkPublishResult, ApiImportDiagnosis, ApiImportRescoreResult, ApiLibraryImportItem } from '@/types/api.generated'

const statusTabs = [
  { name: '', label: '全部' },
  { name: 'pending_review', label: '待审核' },
  { name: 'pending_publication', label: '待转公开' },
  { name: 'published', label: '已发布' },
  { name: 'rejected', label: '已拒绝' },
  { name: 'identity_rejected', label: '身份拒绝' },
  { name: 'processing_failed', label: '处理失败' },
]

const statusText: Record<string, string> = {
  uploaded: '已上传',
  validating: '校验中',
  parsing_metadata: '解析元数据',
  transcoding: '转码中',
  pending_review: '待审核',
  ready_to_publish: '可发布',
  pending_publication: '待转公开',
  published: '已发布',
  rejected: '已拒绝',
  identity_rejected: '身份拒绝',
  processing_failed: '处理失败',
}

function publicationRetryStatus(disposition: string): string {
  if (disposition === 'scheduled') return '自动发布等待重试'
  if (disposition === 'exhausted') return '自动发布重试已达上限'
  return '自动发布已停止，等待人工审核'
}

function publicationRetryTime(value: string): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString()
}

const statusTone: Record<string, TagProps['type']> = {
  pending_review: 'warning',
  ready_to_publish: 'success',
  pending_publication: 'warning',
  published: 'success',
  rejected: 'info',
  identity_rejected: 'danger',
  processing_failed: 'danger',
}

const activeStatus = ref('')
/** 关键词：服务端匹配曲名 / 艺人 / 专辑 / 源文件名。 */
const keyword = ref('')
const loading = ref(false)
const items = ref<ApiLibraryImportItem[]>([])
const total = ref(0)
const page = ref(1)
const pageSize = ref(100)
/** 服务端排序：默认按创建时间倒序；评分/标题/状态/时长可按列头切换。 */
const sortField = ref('created')
const sortOrder = ref('desc')

const drawerOpen = ref(false)
const current = ref<ApiLibraryImportItem | null>(null)
const saving = ref(false)
const enriching = ref(false)
const publishing = ref(false)
const bulkPublishing = ref(false)
const rematching = ref(false)
const rematchResultOpen = ref(false)
const rematchResult = ref<ApiBulkPublishResult | null>(null)
const currentDiagnosis = ref<ApiImportDiagnosis | null>(null)
const bulkReviewing = ref(false)
const rescoreOpen = ref(false)
const rescoreLoading = ref(false)
const rescoreApplying = ref(false)
const rescorePage = ref(1)
const rescorePageSize = 50
const rescoreIncludePublished = ref(false)
const rescoreResult = ref<ApiImportRescoreResult | null>(null)
const rescoreApplied = ref(false)
const verifiedFields = ref<string[]>([])
const verificationReason = ref('')
const verifyingScore = ref(false)
const savedReviewSnapshot = ref('')
/** 表格多选：选中的导入条目。 */
const selectedItems = ref<ApiLibraryImportItem[]>([])
const forceFulfill = ref(false)
const overrideReason = ref('')
const translationConfirmed = ref(false)
const form = reactive({
  title: '',
  artists: '',
  albumTitle: '',
  regionCategory: '',
  trackNumber: '' as string | number,
  discNumber: '' as string | number,
  releaseYear: '' as string | number,
  releaseDate: '',
  isrc: '',
  albumArtists: '',
  originalGenres: '',
  genres: '',
  extensionMetadataText: '{}',
  lyrics: '',
  translatedLyrics: '',
})
const originalLyricsChanged = computed(() => form.lyrics.trim() !== (current.value?.metadata.lyrics ?? ''))
const reviewHasUnsavedChanges = computed(() => JSON.stringify(form) !== savedReviewSnapshot.value)
watch(() => form.lyrics, () => { translationConfirmed.value = false })

const uploadOpen = ref(false)
const uploading = ref(false)
const uploadProgress = ref('')
const uploadFiles = ref<UploadUserFile[]>([])
const uploadRequestId = ref('')
const retryUpload = ref(false)

function discardUploadRetry() {
  discardPendingImportUpload()
  retryUpload.value = false
}
watch(uploadOpen, open => {
  if (!open) {
    discardUploadRetry()
    uploadFiles.value = []
    uploadRequestId.value = ''
  }
})

const previewUrl = computed(() => (current.value ? getPreviewUrl(current.value.id) : ''))
const previewFailed = ref(false)
const previewLoading = ref(false)
const previewRevision = ref(0)
watch(previewUrl, () => { previewFailed.value = false })
async function reloadPreview() {
  previewLoading.value = true
  try {
    await loadCurrentUser()
    previewFailed.value = false
    previewRevision.value++
  } catch (error) {
    ElMessage.error(describeError(error, '试听加载失败，请重新登录后再试'))
  } finally {
    previewLoading.value = false
  }
}
const canReview = (item: ApiLibraryImportItem) =>
  ['pending_review', 'ready_to_publish'].includes(item.status)
const canReject = (item: ApiLibraryImportItem) => !['published', 'rejected', 'identity_rejected'].includes(item.status)
const canDismiss = (item: ApiLibraryImportItem) =>
  ['published', 'rejected', 'identity_rejected', 'processing_failed'].includes(item.status)

/** AutoScore 分段颜色：分数用于展示；是否自动发布由身份、完整性、质量和发布校验共同决定。 */
function scoreTone(score: number | null | undefined) {
  if (score == null) return { color: 'var(--adm-text-3)', tone: 'info' as const, label: '未评' }
  if (score >= 90) return { color: '#22c55e', tone: 'success' as const, label: '高分' }
  if (score >= 75) return { color: '#f59e0b', tone: 'warning' as const, label: '待补充' }
  return { color: '#ef4444', tone: 'danger' as const, label: '需核对' }
}

function scoreStatus(item: ApiLibraryImportItem) {
  const breakdown = item.scoreBreakdown
  if (!breakdown || (breakdown.policyVersion ?? 1) < 2) return '旧版评分 · 待重算'
  if (!breakdown.isCurrent) return '评分已过期 · 待重算'
  if (breakdown.verificationStatus === 'conflict') return '存在冲突'
  if (breakdown.verificationStatus === 'matched') return '核验通过'
  return '待核验'
}

function segmentStatus(status: string | null | undefined) {
  return ({ missing: '缺失', invalid: '无效', unverified: '待核验', matched: '已核验', conflict: '存在冲突', not_applicable: '不适用' } as Record<string, string>)[status ?? ''] ?? '旧版依据'
}

function audioStatus(item: ApiLibraryImportItem) {
  const status = item.scoreBreakdown?.audioCheck?.status
  if (status === 'passed' || status === 'accepted') return '检查通过'
  if (status === 'failed' || status === 'rejected') return '检查未通过'
  return '未验证'
}

function toggleVerifiedField(field: string, checked: boolean) {
  verifiedFields.value = checked ? [...new Set([...verifiedFields.value, field])] : verifiedFields.value.filter(value => value !== field)
}

/** 待审核条目统计：高分仅表示评分较高，不能单独代表自动发布资格。 */
const pendingScoreStats = computed(() => {
  const pending = items.value.filter(i => i.status === 'pending_review')
  const highScore = pending.filter(i => (i.autoScore ?? 0) >= 90 && i.scoreBreakdown?.isCurrent && (i.scoreBreakdown.policyVersion ?? 1) >= 2).length
  const manual = pending.length - highScore
  return { total: pending.length, autoPublish: highScore, lowQuality: manual }
})

/** 把后端 scoreBreakdown 转成模板渲染用的数组（label 为中文）。 */
function scoreSegments(bd: NonNullable<ApiLibraryImportItem['scoreBreakdown']>) {
  const tone = (seg: { score: number; maxScore: number }) => {
    const pct = seg.maxScore > 0 ? seg.score / seg.maxScore : 0
    if (pct >= 0.85) return '#22c55e'
    if (pct >= 0.5) return '#f59e0b'
    return '#ef4444'
  }
  const dimensions = [
    { field: 'title', label: '歌曲名', value: bd.title },
    { field: 'artists', label: '歌手', value: bd.artists },
    { field: 'album', label: '专辑', value: bd.album },
    { field: 'duration', label: '时长', value: bd.duration },
    { field: 'releaseYear', label: '发行年', value: bd.releaseYear },
    { field: 'artwork', label: '封面', value: bd.artwork },
    { field: 'region', label: '地区', value: bd.region },
    { field: 'lyrics', label: '歌词', value: bd.lyrics },
  ]
  return dimensions.flatMap(({ field, label, value }) => value ? [{
    field, label, score: value.score, max: value.maxScore,
    pct: value.maxScore > 0 ? Math.min(100, Math.max(0, value.score / value.maxScore * 100)) : 0,
    reason: value.reason, status: segmentStatus(value.status), rawStatus: value.status, color: tone(value),
  }] : [])
}

async function previewScores() {
  if (rescoreLoading.value || rescoreApplying.value) return
  rescoreLoading.value = true
  rescoreResult.value = null
  rescoreApplied.value = false
  try {
    rescoreResult.value = await rescoreImportItems({ dryRun: true, page: rescorePage.value, pageSize: rescorePageSize, includePublished: rescoreIncludePublished.value })
  } catch (error) {
    ElMessage.error(describeError(error, '评分预览失败'))
  } finally {
    rescoreLoading.value = false
  }
}

function openRescore() {
  rescorePage.value = 1
  rescoreOpen.value = true
  void previewScores()
}

function changeRescoreScope() {
  rescorePage.value = 1
  void previewScores()
}

async function applyScores() {
  if (!rescoreResult.value || rescoreLoading.value || rescoreApplying.value || rescoreApplied.value) return
  rescoreApplying.value = true
  try {
    rescoreResult.value = await rescoreImportItems({ dryRun: false, page: rescorePage.value, pageSize: rescorePageSize, includePublished: rescoreIncludePublished.value, itemIds: rescoreResult.value.items.map(item => item.id) })
    rescoreApplied.value = true
    ElMessage.success(`已更新 ${rescoreResult.value.updated} 条评分，跳过 ${rescoreResult.value.skipped} 条`)
    await loadItems()
  } catch (error) {
    ElMessage.error(describeError(error, '评分更新失败'))
  } finally {
    rescoreApplying.value = false
  }
}

async function confirmVerifiedFields() {
  const item = current.value
  if (!item || !verifiedFields.value.length || verifyingScore.value || reviewHasUnsavedChanges.value) return
  verifyingScore.value = true
  try {
    const updated = await verifyImportScore(item.id, { fields: [...verifiedFields.value], reason: verificationReason.value.trim() || null, expectedUpdatedAt: item.updatedAt })
    const index = items.value.findIndex(row => row.id === updated.id)
    if (index >= 0) items.value.splice(index, 1, updated)
    openReview(updated)
    ElMessage.success('已记录所选字段的人工核验')
  } catch (error) {
    ElMessage.error(describeError(error, '核验记录失败，请重试'))
    if (error instanceof ApiError && error.status === 409) {
      await loadItems()
      const latest = items.value.find(row => row.id === item.id)
      if (latest) openReview(latest)
      else drawerOpen.value = false
    }
  } finally {
    verifyingScore.value = false
  }
}

function processingFailure(item: ApiLibraryImportItem): string {
  const messages: Record<string, string> = {
    media_corrupt: '完整性校验失败：音频数据损坏或不完整，请重新导出音频后上传。',
    media_parse_failed: '音频解析失败：无法读取有效音轨，请检查文件是否完整并重新导出。',
    transcode_failed: '音频转码失败，请重新导出为常用音频格式后上传。',
    unsupported_media_format: '文件格式或实际音频容器不受支持。',
    resource_not_found: '服务器找不到已上传的暂存文件，请重新上传。',
    upload_too_large: '文件超过上传大小上限。',
    duplicate_private_upload: '相同音频已属于其他用户的私有曲库，无法引用。',
    media_processor_unavailable: '服务器音频处理工具不可用，请联系管理员检查服务配置。',
    media_processing_timeout: '音频处理超时，请稍后重试；若持续超时，请联系管理员。',
  }
  return (item.transcode.errorCode && messages[item.transcode.errorCode])
    || item.transcode.errorMessage || '处理失败，请稍后重试或重新上传文件。'
}

async function loadItems() {
  loading.value = true
  try {
    const result = await listImportItems(
      activeStatus.value || undefined,
      page.value,
      pageSize.value,
      sortField.value,
      sortOrder.value,
      keyword.value.trim() || undefined,
    )
    items.value = result.items.map((row) => row.item)
    total.value = result.total
  } catch (error) {
    ElMessage.error(describeError(error, '导入列表加载失败'))
  } finally {
    loading.value = false
  }
}

/** 列头排序：prop 为列绑定的字段名，order 为 ascending/descending（取消排序回落到创建时间倒序）。 */
function handleSortChange({ prop, order }: { prop: string; order: 'ascending' | 'descending' | null }) {
  const fieldMap: Record<string, string> = {
    title: 'title',
    status: 'status',
    score: 'score',
    duration: 'duration',
    createdAt: 'created',
  }
  if (order && !fieldMap[prop]) return
  sortField.value = order ? fieldMap[prop] : 'created'
  sortOrder.value = order === 'ascending' ? 'asc' : 'desc'
  page.value = 1
  void loadItems()
}

function changeTab() {
  page.value = 1
  void loadItems()
}

/** 关键词/状态查询：回到第一页重新拉取。 */
function search() {
  page.value = 1
  void loadItems()
}

function openReview(item: ApiLibraryImportItem) {
  currentDiagnosis.value = null
  verifiedFields.value = []
  verificationReason.value = ''
  translationConfirmed.value = false
  current.value = item
  form.title = item.metadata.title ?? ''
  form.artists = item.metadata.artists.join('、')
  form.albumTitle = item.metadata.albumTitle ?? ''
  form.regionCategory = item.metadata.regionCategory ?? ''
  form.trackNumber = item.metadata.trackNumber ?? ''
  form.discNumber = item.metadata.discNumber ?? ''
  form.releaseYear = item.metadata.releaseYear ?? ''
  form.releaseDate = item.metadata.releaseDate ?? ''
  form.isrc = item.metadata.isrc ?? ''
  form.albumArtists = (item.metadata.albumArtists ?? []).join('、')
  form.originalGenres = (item.metadata.originalGenres ?? []).join('、')
  form.genres = item.metadata.genres.join('、')
  form.extensionMetadataText = JSON.stringify(item.metadata.extensionMetadata ?? {}, null, 2)
  form.lyrics = item.metadata.lyrics ?? ''
  form.translatedLyrics = item.metadata.translatedLyrics ?? ''
  forceFulfill.value = false
  overrideReason.value = ''
  savedReviewSnapshot.value = JSON.stringify(form)
  drawerOpen.value = true
}

function splitValues(value: string) {
  return [...new Set(value.split(/[、,，]/).map((part) => part.trim()).filter(Boolean))]
}

function parseExtensionMetadata(value: string): Record<string, unknown> {
  const parsed: unknown = value.trim() ? JSON.parse(value) : {}
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('扩展元数据必须是 JSON 对象')
  return parsed as Record<string, unknown>
}

function optionalNumber(value: string | number) {
  const text = String(value).trim()
  if (!text) return null
  const parsed = Number(text)
  return Number.isInteger(parsed) && parsed >= 0 ? parsed : null
}

async function saveMetadata() {
  const item = current.value
  if (!item || saving.value) return
  if (form.lyrics.length > 20000 || form.translatedLyrics.length > 20000) {
    ElMessage.warning('原文和中文译文各不能超过 20,000 个字符')
    return
  }
  let extensionMetadata: Record<string, unknown>
  try {
    extensionMetadata = parseExtensionMetadata(form.extensionMetadataText)
  } catch {
    ElMessage.warning('扩展元数据必须是有效的 JSON 对象')
    return
  }
  saving.value = true
  try {
    const updated = await updateImportItem(item.id, {
      title: form.title.trim() !== (item.metadata.title ?? '') ? form.title.trim() || undefined : undefined,
      artists: form.artists !== item.metadata.artists.join('、') ? splitValues(form.artists) : undefined,
      albumTitle: form.albumTitle.trim() !== (item.metadata.albumTitle ?? '') ? form.albumTitle.trim() : undefined,
      regionCategory: form.regionCategory !== (item.metadata.regionCategory ?? '') ? form.regionCategory || null : undefined,
      trackNumber: (optionalNumber(form.trackNumber) ?? 0) !== (item.metadata.trackNumber ?? 0) ? optionalNumber(form.trackNumber) ?? 0 : undefined,
      discNumber: (optionalNumber(form.discNumber) ?? 0) !== (item.metadata.discNumber ?? 0) ? optionalNumber(form.discNumber) ?? 0 : undefined,
      releaseYear: (optionalNumber(form.releaseYear) ?? 0) !== (item.metadata.releaseYear ?? 0) ? optionalNumber(form.releaseYear) ?? 0 : undefined,
      genres: form.genres !== item.metadata.genres.join('、') ? splitValues(form.genres) : undefined,
      lyrics: form.lyrics.trim() !== (item.metadata.lyrics ?? '') ? form.lyrics.trim() : undefined,
      translatedLyrics: translationConfirmed.value || form.translatedLyrics.trim() !== (item.metadata.translatedLyrics ?? '') ? form.translatedLyrics.trim() : undefined,
      releaseDate: form.releaseDate.trim() !== (item.metadata.releaseDate ?? '') ? form.releaseDate.trim() : undefined,
      isrc: form.isrc.trim() !== (item.metadata.isrc ?? '') ? form.isrc.trim() : undefined,
      albumArtists: form.albumArtists !== (item.metadata.albumArtists ?? []).join('、') ? splitValues(form.albumArtists) : undefined,
      originalGenres: form.originalGenres !== (item.metadata.originalGenres ?? []).join('、') ? splitValues(form.originalGenres) : undefined,
      extensionMetadata,
    })
    current.value = { ...updated }
    savedReviewSnapshot.value = JSON.stringify(form)
    verifiedFields.value = []
    replaceRow(current.value)
    fillForm(current.value)
    ElMessage.success('元数据已保存')
  } catch (error) {
    ElMessage.error(describeError(error, '保存失败'))
  } finally {
    saving.value = false
  }
}

async function enrich() {
  const item = current.value
  if (!item || enriching.value || rematching.value || saving.value || publishing.value || verifyingScore.value) return
  if (reviewHasUnsavedChanges.value) {
    ElMessage.warning('请先保存手动编辑的资料，再执行一键补全')
    return
  }
  currentDiagnosis.value = null
  enriching.value = true
  try {
    const result = await enrichImportItem(item.id)
    replaceRow(result.item)
    if (current.value?.id !== item.id) return
    currentDiagnosis.value = result.diagnosis ?? null
    if (reviewHasUnsavedChanges.value) return
    current.value = { ...result.item }
    ElMessage.info(result.filled.length ? `已补全 ${result.filled.length} 项，未执行发布` : '本次未新增资料')
    fillForm(current.value)
  } catch (error) {
    ElMessage.error(describeError(error, '一键补全失败'))
  } finally {
    enriching.value = false
  }
}

async function publish() {
  const item = current.value
  if (!item || publishing.value) return
  publishing.value = true
  try {
    const result = await publishImportItem(item.id, {
      forceFulfill: forceFulfill.value || undefined,
      overrideReason: forceFulfill.value ? overrideReason.value.trim() : undefined,
    })
    ElMessage.success(`已发布入库（曲目 ${result.trackId}）`)
    drawerOpen.value = false
    await loadItems()
  } catch (error) {
    ElMessage.error(describeError(error, '发布失败'))
  } finally {
    publishing.value = false
  }
}

async function handleRematchPublish() {
  if (rematching.value || enriching.value || publishing.value || saving.value || bulkPublishing.value || bulkReviewing.value || rescoreApplying.value) return
  try {
    await ElMessageBox.confirm(
      '将重新匹配并校验所有状态为“未审核”的管理员曲目，符合条件的会发布入库，其余保留并显示原因。范围包含所有分页，不受当前筛选或勾选限制；已审核、用户上传、已有关联、已拒绝及正在处理的曲目不在本次范围内。',
      '重新匹配入库',
      { confirmButtonText: '开始校验入库', cancelButtonText: '取消', type: 'warning' },
    )
  } catch {
    return
  }
  if (rematching.value) return
  rematching.value = true
  try {
    rematchResult.value = await rematchPublishImportItems()
    rematchResultOpen.value = true
    await loadItems()
  } catch (error) {
    ElMessage.error(describeError(error, '重新匹配入库失败，请刷新列表确认当前状态后重试'))
  } finally {
    rematching.value = false
  }
}

/** 一键发布所有自动发布候选（分数 ≥ 90 的 pending_review 条目）。 */
async function handleBulkPublish() {
  const candidateCount = pendingScoreStats.value.autoPublish
  if (candidateCount === 0) {
    ElMessage.info('当前没有可一键发布的高分条目')
    return
  }
  try {
    await ElMessageBox.confirm(
      `将一键发布 ${candidateCount} 条高分待审核曲目（分数 ≥ 90，非用户上传，转码已完成）。低分曲目（< 90）不受影响。`,
      '一键发布高分曲目',
      {
        confirmButtonText: '确认发布',
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
  } catch {
    return // 用户取消
  }

  bulkPublishing.value = true
  try {
    const result = await bulkPublishCandidates()
    if (result.success === result.total) {
      ElMessage.success(`全部 ${result.total} 条发布成功！`)
    } else {
      const failed = result.items.filter(i => !i.published)
      ElMessage.warning({
        message: `发布完成：成功 ${result.success}/${result.total}。${failed.length} 条失败，详情请看控制台。`,
        duration: 5000,
      })
      // 失败明细只在 console 打，不堆 UI
      failed.forEach(f => console.warn(`[bulk-publish 失败] ${f.displayName}`, f.error))
    }
    await loadItems()
  } catch (error) {
    ElMessage.error(describeError(error, '一键发布失败'))
  } finally {
    bulkPublishing.value = false
  }
}

async function reject(item: ApiLibraryImportItem) {
  try {
    await ElMessageBox.confirm(`确定拒绝「${item.metadata.title || item.sourceFile.displayName}」吗？隔离区文件会被删除。`, '拒绝导入', {
      confirmButtonText: '拒绝',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  try {
    await rejectImportItem(item.id)
    ElMessage.success('已拒绝')
    if (current.value?.id === item.id) drawerOpen.value = false
    await loadItems()
  } catch (error) {
    ElMessage.error(describeError(error, '操作失败'))
  }
}

/** 表格多选变化时同步选中列表。 */
function handleSelectionChange(selection: ApiLibraryImportItem[]) {
  selectedItems.value = selection
}

/** 批量审核：通过选中的条目。 */
async function handleBulkApprove() {
  const candidates = selectedItems.value.filter(item => canReview(item))
  if (candidates.length === 0) {
    ElMessage.warning('请先选择可审核的条目（待审核/可发布/待转公开）')
    return
  }
  try {
    await ElMessageBox.confirm(
      `将批量通过 ${candidates.length} 条待审核条目，元数据齐全的将置为「可发布」。`,
      '批量通过',
      { confirmButtonText: '确认通过', cancelButtonText: '取消', type: 'warning' },
    )
  } catch {
    return
  }
  bulkReviewing.value = true
  try {
    const result = await bulkReviewImportItems({
      itemIds: candidates.map(item => item.id),
      action: 'approve' as BulkReviewAction,
    })
    if (result.success === result.total) {
      ElMessage.success(`全部 ${result.total} 条审核通过！`)
    } else {
      const failed = result.results.filter(r => !r.success)
      ElMessage.warning(`审核完成：成功 ${result.success}/${result.total}。${failed.length} 条失败，详情请看控制台。`)
      failed.forEach(f => console.warn(`[bulk-approve 失败] ${f.displayName}`, f.error))
    }
    await loadItems()
  } catch (error) {
    ElMessage.error(describeError(error, '批量审核失败'))
  } finally {
    bulkReviewing.value = false
  }
}

/** 批量审核：拒绝选中的条目（写入 identity_rejected 终态）。 */
async function handleBulkReject() {
  const candidates = selectedItems.value.filter(item => canReject(item))
  if (candidates.length === 0) {
    ElMessage.warning('请先选择可拒绝的条目')
    return
  }
  let reason = ''
  try {
    const result = await ElMessageBox.prompt(
      `将批量拒绝 ${candidates.length} 条条目，状态将置为「身份拒绝」（identity_rejected），隔离区文件会被删除。请填写拒绝原因（写入审计日志）：`,
      '批量拒绝',
      {
        confirmButtonText: '确认拒绝',
        cancelButtonText: '取消',
        type: 'warning',
        inputPlaceholder: '例如：曲目与歌单原曲不符 / 翻唱版本 / 音质不达标',
        inputValidator: (value: string) => value.trim().length > 0 || '请填写拒绝原因',
      },
    )
    reason = result.value
  } catch {
    return
  }
  bulkReviewing.value = true
  try {
    const result = await bulkReviewImportItems({
      itemIds: candidates.map(item => item.id),
      action: 'reject' as BulkReviewAction,
      reason: reason.trim(),
    })
    if (result.success === result.total) {
      ElMessage.success(`全部 ${result.total} 条已拒绝`)
    } else {
      const failed = result.results.filter(r => !r.success)
      ElMessage.warning(`拒绝完成：成功 ${result.success}/${result.total}。${failed.length} 条失败，详情请看控制台。`)
      failed.forEach(f => console.warn(`[bulk-reject 失败] ${f.displayName}`, f.error))
    }
    await loadItems()
  } catch (error) {
    ElMessage.error(describeError(error, '批量拒绝失败'))
  } finally {
    bulkReviewing.value = false
  }
}

async function dismiss(item: ApiLibraryImportItem) {
  try {
    await dismissImportItem(item.id)
    ElMessage.success('已从列表移除')
    await loadItems()
  } catch (error) {
    ElMessage.error(describeError(error, '移除失败'))
  }
}

function fillForm(item: ApiLibraryImportItem) {
  verifiedFields.value = []
  verificationReason.value = ''
  translationConfirmed.value = false
  form.title = item.metadata.title ?? ''
  form.artists = item.metadata.artists.join('、')
  form.albumTitle = item.metadata.albumTitle ?? ''
  form.regionCategory = item.metadata.regionCategory ?? ''
  form.trackNumber = item.metadata.trackNumber ?? ''
  form.discNumber = item.metadata.discNumber ?? ''
  form.releaseYear = item.metadata.releaseYear ?? ''
  form.releaseDate = item.metadata.releaseDate ?? ''
  form.isrc = item.metadata.isrc ?? ''
  form.albumArtists = (item.metadata.albumArtists ?? []).join('、')
  form.originalGenres = (item.metadata.originalGenres ?? []).join('、')
  form.genres = item.metadata.genres.join('、')
  form.extensionMetadataText = JSON.stringify(item.metadata.extensionMetadata ?? {}, null, 2)
  form.lyrics = item.metadata.lyrics ?? ''
  form.translatedLyrics = item.metadata.translatedLyrics ?? ''
  savedReviewSnapshot.value = JSON.stringify(form)
}

async function importTranslationFile(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  if (!/\.(lrc|txt)$/i.test(file.name) || file.size > 512 * 1024) {
    ElMessage.warning('请选择不超过 512 KB 的 .lrc / .txt 文件')
    return
  }
  const itemId = current.value?.id
  try {
    const text = await file.text()
    if (current.value?.id !== itemId) return
    if (text.length > 20000) {
      ElMessage.warning('中文译文不能超过 20,000 个字符，请缩短后重新导入')
      return
    }
    form.translatedLyrics = text
    ElMessage.success('中文译文已读取，保存元数据后生效')
  } catch {
    ElMessage.error('译文文件读取失败')
  }
}

function replaceRow(item: ApiLibraryImportItem) {
  const index = items.value.findIndex((row) => row.id === item.id)
  if (index >= 0) items.value.splice(index, 1, item)
}

function openUpload() {
  if (uploading.value) return
  const retry = getPendingImportUpload()
  retryUpload.value = Boolean(retry)
  uploadFiles.value = retry?.files.map(file => ({
    name: file.name, size: file.size, raw: file as UploadRawFile,
  })) ?? []
  uploadRequestId.value = retry?.songRequestId ?? ''
  uploadOpen.value = true
}

function onUploadChange(_file: UploadFile, files: UploadUserFile[]) {
  discardUploadRetry()
  uploadFiles.value = files
}

async function submitUpload() {
  if (uploading.value) return
  const rawFiles = uploadFiles.value
    .map((file) => file.raw)
    .filter((file): file is UploadRawFile => Boolean(file))
  if (rawFiles.length === 0) {
    ElMessage.warning('请选择至少一个音频文件')
    return
  }
  uploading.value = true
  try {
    const result = await uploadImportFilesBatches(rawFiles, uploadRequestId.value.trim() || undefined,
      (completed, total) => { uploadProgress.value = `正在上传第 ${Math.min(completed + 1, total)} / ${total} 批，已完成 ${completed} 批` })
    const remaining = new Set(result.remaining)
    uploadFiles.value = uploadFiles.value.filter(file => file.raw && remaining.has(file.raw))
    if (result.remaining.length) {
      retryUpload.value = true
      ElMessage.error(`已成功 ${result.completed.length} 批；剩余文件保留，可重试。${describeError(result.error, '上传未完成')}`)
    } else {
      ElMessage.success(`已成功上传 ${result.completed.length} 批，进入处理队列`)
      uploadOpen.value = false
    }
    if (result.completed.length) {
      activeStatus.value = 'pending_review'
      page.value = 1
      await loadItems()
    }
  } catch (error) {
    ElMessage.error(describeError(error, '上传失败'))
  } finally {
    uploading.value = false
    uploadProgress.value = ''
  }
}

const matchAlert = computed(() => current.value?.songRequestMatch ?? null)

/** 未匹配 / 无音源汇总：区分「匹配不到直接结束」与「建了任务但下载失败」。 */
const unmatchedSummary = ref({ total: 0, noSource: 0, taskFailed: 0 })
const unmatchedDialogVisible = ref(false)

async function loadUnmatchedSummary() {
  try {
    const result = await getUnmatchedTracks({ page: 1, pageSize: 1 })
    unmatchedSummary.value = {
      total: result.total,
      noSource: result.noSource,
      taskFailed: result.taskFailed,
    }
  } catch {
    // 汇总只是提示条，失败不影响主列表（静默降级并用 0 隐藏）。
    unmatchedSummary.value = { total: 0, noSource: 0, taskFailed: 0 }
  }
}

onMounted(() => {
  if (getPendingImportUpload()) openUpload()
  void loadItems()
  void loadUnmatchedSummary()
})
</script>

<template>
  <div class="page">
    <AdminPageHeader title="导入审核" description="音频自动解析与校验，按需生成兼容副本；符合发布条件的自动入库，其余在此审核">
      <template #actions>
        <div class="heading-actions">
          <el-button type="primary" :icon="Refresh" :loading="rematching" :disabled="bulkPublishing || bulkReviewing || rescoreApplying" @click="handleRematchPublish">重新匹配入库</el-button>
          <el-button :icon="Refresh" @click="openRescore">重新评分</el-button>
          <el-button :icon="Refresh" :loading="loading" @click="loadItems">刷新</el-button>
          <el-button type="primary" :icon="Upload" @click="openUpload">上传音频</el-button>
        </div>
      </template>
    </AdminPageHeader>

    <el-alert v-if="rematching" title="正在逐首重新匹配、校验并入库，可能需要数分钟，请保持页面打开。" type="info" :closable="false" show-icon />

    <el-alert
      v-if="unmatchedSummary.total > 0"
      class="unmatched-alert"
      type="warning"
      show-icon
      :closable="false"
      :title="`有 ${unmatchedSummary.total} 首曲目未进入导入审核：${unmatchedSummary.noSource} 首无音源（未创建下载任务），${unmatchedSummary.taskFailed} 首下载失败`"
    >
      <el-button type="primary" link @click="unmatchedDialogVisible = true">查看未匹配曲目</el-button>
    </el-alert>

    <div class="panel">
      <el-tabs v-model="activeStatus" @tab-change="changeTab">
        <el-tab-pane v-for="tab in statusTabs" :key="tab.name" :label="tab.label" :name="tab.name" />
      </el-tabs>

      <AdminFilterBar class="toolbar">
        <AdminSearchInput
          v-model="keyword"
          placeholder="搜索曲名 / 艺人 / 专辑"
          clearable
          class="keyword-input"
          @keyup.enter="search"
          @clear="search"
        />
        <el-button type="primary" :icon="Search" @click="search">查询</el-button>
        <el-select
          v-model="activeStatus"
          placeholder="状态筛选"
          class="status-select"
          @change="changeTab"
        >
          <el-option label="全部状态" value="" />
          <el-option v-for="(label, value) in statusText" :key="value" :label="label" :value="value" />
        </el-select>
        <span class="text-faint sort-hint">点击列头可排序：曲名 / 状态 / 评分</span>
      </AdminFilterBar>

      <!-- 分段统计提示：仅在全部/pending_review tab 下显示 -->
      <div
        v-if="(!activeStatus || activeStatus === 'pending_review') && pendingScoreStats.total > 0"
        class="score-hint"
      >
        <el-icon size="14"><InfoFilled /></el-icon>
        <span class="score-hint-text">
          当前待审核 <b>{{ pendingScoreStats.total }}</b> 条 ·
          <span v-if="pendingScoreStats.autoPublish > 0" class="hint-good">
            {{ pendingScoreStats.autoPublish }} 条高分仍需核对发布条件
          </span>
          <span v-if="pendingScoreStats.autoPublish > 0 && pendingScoreStats.lowQuality > 0"> · </span>
          <span v-if="pendingScoreStats.lowQuality > 0" class="hint-warn">
            {{ pendingScoreStats.lowQuality }} 条需核对身份、版本或元数据
          </span>
        </span>
        <el-button
          v-if="pendingScoreStats.autoPublish > 0"
          size="small"
          type="primary"
          :loading="bulkPublishing"
          class="bulk-publish-btn"
          @click="handleBulkPublish"
        >
          一键发布高分
        </el-button>
      </div>

      <!-- 批量审核操作栏：选中条目后出现 -->
      <div v-if="selectedItems.length > 0" class="bulk-review-bar">
        <span class="bulk-review-count">
          已选 <b>{{ selectedItems.length }}</b> 条
        </span>
        <el-button
          size="small"
          type="primary"
          :loading="bulkReviewing"
          :disabled="selectedItems.filter(i => canReview(i)).length === 0"
          @click="handleBulkApprove"
        >
          批量通过（{{ selectedItems.filter(i => canReview(i)).length }}）
        </el-button>
        <el-button
          size="small"
          type="danger"
          :loading="bulkReviewing"
          :disabled="selectedItems.filter(i => canReject(i)).length === 0"
          @click="handleBulkReject"
        >
          批量拒绝（{{ selectedItems.filter(i => canReject(i)).length }}）
        </el-button>
        <el-button size="small" link @click="selectedItems = []">取消选择</el-button>
      </div>

      <el-table
        v-loading="loading"
        :data="items"
        row-key="id"
        empty-text="当前状态暂无条目"
        @sort-change="handleSortChange"
        @selection-change="handleSelectionChange"
      >
        <el-table-column type="selection" width="42" :selectable="canReject" />
        <el-table-column label="文件 / 曲名" prop="title" sortable="custom" min-width="230">
          <template #default="{ row }">
            <div class="file-cell">
              <strong>{{ row.metadata.title || row.sourceFile.displayName }}</strong>
              <span class="text-faint">
                {{ row.sourceFile.displayName }} · {{ row.sourceFile.container || '未知格式' }}
              </span>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="艺人" prop="metadata.artists" sortable min-width="140">
          <template #default="{ row }">{{ row.metadata.artists.join('、') || '—' }}</template>
        </el-table-column>
        <el-table-column label="状态" prop="status" sortable="custom" width="120">
          <template #default="{ row }">
            <div class="status-cell">
              <AdminStatusTag :status="row.status" :labels="statusText" :tones="statusTone" size="small" />
              <el-tag
                v-if="row.status === 'published' && row.autoPublished"
                size="small"
                type="success"
                effect="plain"
                class="auto-publish-badge"
              >自动</el-tag>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="资料与匹配分" prop="score" sortable="custom" width="155" align="center">
          <template #default="{ row }">
            <template v-if="row.autoScore != null">
              <span
                class="score-value"
                :style="{ color: scoreTone(row.autoScore).color }"
                :title="`资料与匹配评分 ${row.autoScore}/100 · ${scoreStatus(row)}`"
              >
                {{ row.autoScore }}
              </span>
              <span class="score-label" :style="{ color: scoreTone(row.autoScore).color }">
                {{ scoreStatus(row) }}
              </span>
            </template>
            <span v-else class="text-faint">—</span>
          </template>
        </el-table-column>
        <el-table-column label="转码" prop="transcode.status" sortable width="120">
          <template #default="{ row }">
            <div class="transcode">
              <span>{{ row.transcode.status || '—' }}</span>
              <span class="text-faint">{{ row.transcode.outputFormat || '' }}</span>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="失败原因" min-width="300">
          <template #default="{ row }">
            <div v-if="row.publicationRetry" class="processing-failure" role="alert">
              <span>{{ publicationRetryStatus(row.publicationRetry.disposition) }} · {{ row.publicationRetry.attempts }}/{{ row.publicationRetry.maxAttempts }}</span>
              <span>{{ row.publicationRetry.message }} ({{ row.publicationRetry.reason }})</span>
              <span class="text-faint">{{ row.publicationRetry.nextRetryAtUtc ? `下次自动执行：${publicationRetryTime(row.publicationRetry.nextRetryAtUtc)}` : '不会继续自动重试，请核对原因后处理。' }}</span>
            </div>
            <div v-else-if="row.status === 'processing_failed'" class="processing-failure" role="alert">
              <span>{{ processingFailure(row) }}</span>
              <span v-if="row.transcode.errorCode" class="text-faint">{{ row.transcode.errorCode }}</span>
            </div>
            <span v-else class="text-faint">—</span>
          </template>
        </el-table-column>
        <el-table-column label="关联需求" prop="songRequestId" sortable width="100">
          <template #default="{ row }">
            <el-tag v-if="row.songRequestId" size="small" type="warning">已关联</el-tag>
            <span v-else class="text-faint">—</span>
          </template>
        </el-table-column>
        <el-table-column label="操作" width="210" fixed="right">
          <template #default="{ row }">
            <el-button v-if="canReview(row)" link type="primary" :icon="View" @click="openReview(row)">
              审核
            </el-button>
            <el-button v-if="canReject(row)" link type="danger" :icon="Delete" @click="reject(row)">
              拒绝
            </el-button>
            <el-button v-if="canDismiss(row)" link @click="dismiss(row)">移除</el-button>
          </template>
        </el-table-column>
      </el-table>

      <AdminPagination
        v-model:current-page="page"
        v-model:page-size="pageSize"
        :total="total"
        @current-change="loadItems"
        @size-change="changeTab"
      />
    </div>

    <el-dialog v-model="rematchResultOpen" title="重新匹配入库结果" width="min(900px, 96vw)">
      <p v-if="rematchResult">本次校验 {{ rematchResult.total }} 首，成功入库 {{ rematchResult.success }} 首，未入库 {{ rematchResult.total - rematchResult.success }} 首。已审核、用户上传、已发布、已拒绝及正在处理的曲目已跳过。</p>
      <el-table :data="rematchResult?.items ?? []" row-key="itemId" max-height="460" empty-text="没有待入库曲目">
        <el-table-column label="曲目" prop="displayName" min-width="200" />
        <el-table-column label="结果" width="110"><template #default="{ row }">{{ row.published ? '入库成功' : '未入库' }}</template></el-table-column>
        <el-table-column label="本次诊断" min-width="340">
          <template #default="{ row }">
            <ImportDiagnosis v-if="row.diagnosis || row.error" :diagnosis="row.diagnosis" :error="row.error" />
            <span v-else>{{ row.published ? '校验通过' : '请检查条目详情' }}</span>
          </template>
        </el-table-column>
      </el-table>
    </el-dialog>

    <el-dialog v-model="rescoreOpen" title="重新评分" width="min(980px, 96vw)" :close-on-click-modal="!rescoreApplying" :close-on-press-escape="!rescoreApplying" :show-close="!rescoreApplying">
      <p class="score-explanation">先预览本页的旧分、新分和扣分原因，再应用评分。重算不会发布或下架歌曲，已发布记录保留原发布评分。</p>
      <div class="rescore-toolbar">
        <el-checkbox v-model="rescoreIncludePublished" :disabled="rescoreLoading || rescoreApplying" @change="changeRescoreScope">包含已发布记录</el-checkbox>
        <el-button :loading="rescoreLoading" :disabled="rescoreApplying" @click="previewScores">刷新预览</el-button>
      </div>
      <el-table v-loading="rescoreLoading || rescoreApplying" :data="rescoreResult?.items ?? []" row-key="id" empty-text="没有可重算的记录" max-height="460">
        <el-table-column label="条目" prop="id" min-width="215" />
        <el-table-column label="旧分 → 新分" width="120"><template #default="{ row }">{{ row.oldScore ?? '未评' }} → {{ row.newScore }}</template></el-table-column>
        <el-table-column label="核验状态" width="100"><template #default="{ row }">{{ row.verificationStatus === 'matched' ? '核验通过' : row.verificationStatus === 'conflict' ? '存在冲突' : '待核验' }}</template></el-table-column>
        <el-table-column label="评分依据与变动" min-width="250"><template #default="{ row }"><span v-if="!row.changed">评分已是当前版本</span><div v-for="reason in row.reasons" :key="reason">{{ reason }}</div></template></el-table-column>
      </el-table>
      <div class="rescore-toolbar">
        <span v-if="rescoreApplied">已更新 {{ rescoreResult?.updated ?? 0 }} 条，跳过 {{ rescoreResult?.skipped ?? 0 }} 条；处理中的条目可稍后重试。</span>
        <el-pagination v-model:current-page="rescorePage" :page-size="rescorePageSize" :total="rescoreResult?.total ?? 0" :disabled="rescoreLoading || rescoreApplying" layout="total, prev, pager, next" @current-change="previewScores" />
      </div>
      <template #footer>
        <el-button :disabled="rescoreApplying" @click="rescoreOpen = false">关闭</el-button>
        <el-button type="primary" :loading="rescoreApplying" :disabled="rescoreLoading || rescoreApplied || !rescoreResult?.items.length" @click="applyScores">应用本页评分</el-button>
      </template>
    </el-dialog>

    <el-drawer v-model="drawerOpen" title="审核导入条目" size="min(620px, 100vw)" destroy-on-close>
      <template v-if="current">
        <el-alert
          v-if="matchAlert"
          class="match-alert"
          :type="matchAlert.kind === 'match' ? 'success' : matchAlert.blocking ? 'error' : 'warning'"
          :title="matchAlert.message"
          :closable="false"
          show-icon
        >
          <div class="match-detail">
            曲目：{{ matchAlert.trackDisplay }} ｜ 需求：{{ matchAlert.requestDisplay }}
          </div>
        </el-alert>

        <div class="source-card">
          <el-alert v-if="current.publicationRetry" :title="publicationRetryStatus(current.publicationRetry.disposition)" type="warning" :closable="false" show-icon>
            <div>{{ current.publicationRetry.message }} ({{ current.publicationRetry.reason }})</div>
            <div>发布尝试：{{ current.publicationRetry.attempts }}/{{ current.publicationRetry.maxAttempts }}</div>
            <div>{{ current.publicationRetry.nextRetryAtUtc ? `下次自动执行：${publicationRetryTime(current.publicationRetry.nextRetryAtUtc)}` : '不会继续自动重试，请核对原因后处理。' }}</div>
          </el-alert>
          <el-alert v-if="current.status === 'processing_failed'" :title="processingFailure(current)" type="error" :closable="false" show-icon />
          <div class="source-row">
            <span class="text-muted">源文件</span>
            <span>{{ current.sourceFile.displayName }}（{{ current.sourceFile.container || '未知' }} / {{ current.sourceFile.codec || '未知编码' }}）</span>
          </div>
          <div class="source-row">
            <span class="text-muted">时长</span>
            <span>{{ formatTime((current.metadata.durationMs ?? 0) / 1000) }}</span>
          </div>
          <div class="source-row">
            <span class="text-muted">转码</span>
            <span>{{ current.transcode.status || '未开始' }} {{ current.transcode.outputFormat || '' }} {{ current.transcode.errorCode || '' }}</span>
          </div>
          <div v-if="current.warnings.length" class="warnings">
            <el-tag v-for="warning in current.warnings" :key="warning" size="small" type="warning">
              {{ warning }}
            </el-tag>
          </div>
          <audio v-if="previewUrl" :key="previewRevision" class="preview" :src="previewUrl" controls preload="none" @error="previewFailed = true" @loadedmetadata="previewFailed = false" />
          <div v-if="previewFailed" role="alert">
            试听加载失败，可能是登录已过期、文件不可用或网络异常。
            <el-button :loading="previewLoading" @click="reloadPreview">重新加载试听</el-button>
          </div>
        </div>

        <!-- 自动评分面板 -->
        <div v-if="current.autoScore != null || current.scoreBreakdown" class="score-card">
          <div class="score-card-header">
            <span class="score-card-title">
              资料与匹配评分
              <el-tag
                v-if="current.autoPublished"
                size="small"
                type="success"
                effect="plain"
                class="auto-publish-badge"
              >已自动发布</el-tag>
            </span>
            <span
              v-if="current.autoScore != null"
              class="score-big"
              :style="{ color: scoreTone(current.autoScore).color }"
            >{{ current.autoScore }}</span>
          </div>

          <div class="score-verification">
            <el-tag size="small" :type="current.scoreBreakdown?.verificationStatus === 'conflict' ? 'danger' : current.scoreBreakdown?.verificationStatus === 'matched' && current.scoreBreakdown?.isCurrent ? 'success' : 'warning'">{{ scoreStatus(current) }}</el-tag>
            <span v-if="current.scoreBreakdown?.scoredAt" class="text-faint">评分时间：{{ publicationRetryTime(current.scoreBreakdown.scoredAt) }}</span>
          </div>
          <p class="score-explanation">分数反映资料完整度与匹配依据；自动发布还需通过核验和音频检查。</p>

          <template v-if="current.scoreBreakdown">
            <div class="score-segments">
              <div
                v-for="seg in scoreSegments(current.scoreBreakdown)"
                :key="seg.label"
                class="score-seg"
              >
                <div class="score-seg-head">
                  <span class="score-seg-label">{{ seg.label }} <span class="score-seg-status">{{ seg.status }}</span></span>
                  <span class="score-seg-val">{{ seg.score }}/{{ seg.max }}</span>
                </div>
                <div class="score-seg-bar">
                  <div
                    class="score-seg-fill"
                    :style="{ width: seg.pct + '%', background: seg.color }"
                  />
                </div>
                <div v-if="seg.reason" class="score-seg-reason">{{ seg.reason }}</div>
                <el-checkbox v-if="canReview(current) && (current.scoreBreakdown.policyVersion ?? 1) >= 2" :model-value="verifiedFields.includes(seg.field)" :disabled="reviewHasUnsavedChanges || verifyingScore || ['missing', 'invalid', 'conflict'].includes(seg.rawStatus ?? '')" @change="checked => toggleVerifiedField(seg.field, !!checked)">已人工核对</el-checkbox>
              </div>
            </div>
          </template>
          <div v-else class="score-no-breakdown">（详细分项数据未返回，可能是历史导入未重新评分）</div>
          <div v-if="canReview(current) && (current.scoreBreakdown?.policyVersion ?? 1) >= 2" class="score-manual-verification">
            <p class="score-explanation">只选择你已实际核对的字段。请先保存资料修改；修改资料后需重新核验。</p>
            <el-input v-model="verificationReason" maxlength="500" placeholder="核验依据（可选）" :disabled="verifyingScore" />
            <el-button :loading="verifyingScore" :disabled="!verifiedFields.length || reviewHasUnsavedChanges" @click="confirmVerifiedFields">确认所选字段</el-button>
          </div>
          <div class="audio-check" :class="{ 'audio-check-failed': ['failed', 'rejected'].includes(current.scoreBreakdown?.audioCheck?.status ?? '') }">
            <strong>音频检查：{{ audioStatus(current) }}</strong>
            <p v-for="message in current.scoreBreakdown?.audioCheck?.messages ?? []" :key="message">{{ message }}</p>
            <p v-if="!current.scoreBreakdown?.audioCheck?.messages?.length">音频检查结果单独记录，元数据分数不代表音质或文件完整性。</p>
          </div>
        </div>

        <el-form label-position="top" class="edit-form" :disabled="enriching || rematching">
          <ImportDiagnosis v-if="currentDiagnosis" :diagnosis="currentDiagnosis" />
          <el-divider content-position="left">核心信息</el-divider>
          <el-form-item label="歌曲名">
            <el-input v-model="form.title" placeholder="留空则使用源文件解析结果" />
          </el-form-item>
          <el-form-item label="艺人（顿号或逗号分隔）">
            <el-input v-model="form.artists" placeholder="例如：周杰伦、费玉清" />
          </el-form-item>
          <el-form-item label="专辑">
            <el-input v-model="form.albumTitle" />
          </el-form-item>
          <el-form-item label="地区">
            <el-select v-model="form.regionCategory" clearable placeholder="选择地区">
              <el-option label="华语" value="华语" />
              <el-option label="欧美" value="欧美" />
              <el-option label="日韩" value="日韩" />
              <el-option label="其他" value="其他" />
            </el-select>
          </el-form-item>
          <el-divider content-position="left">扩展元数据（可选）</el-divider>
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
          <el-form-item label="完整发行日期（未知可留空）"><el-input v-model="form.releaseDate" placeholder="YYYY-MM-DD" /></el-form-item>
          <el-form-item label="ISRC（来源提供时填写）"><el-input v-model="form.isrc" maxlength="12" /></el-form-item>
          <el-form-item label="专辑艺人（顿号分隔）"><el-input v-model="form.albumArtists" /></el-form-item>
          <el-form-item label="原始流派（顿号分隔）"><el-input v-model="form.originalGenres" /></el-form-item>
          <el-collapse v-if="current.metadata.fieldAudit?.length">
            <el-collapse-item title="元数据来源与冲突" name="metadata-audit">
              <div v-for="entry in current.metadata.fieldAudit" :key="entry.field">
                <strong>{{ entry.field }}</strong> · {{ entry.source }} · {{ entry.manualLocked ? '人工锁定' : '自动合并' }}
                <span v-if="entry.candidateJson"> · 候选 {{ entry.candidateJson }}（{{ entry.candidateSource }}），保留现有值</span>
              </div>
            </el-collapse-item>
          </el-collapse>
          <el-form-item label="风格（顿号或逗号分隔）">
            <el-input v-model="form.genres" />
          </el-form-item>
          <el-form-item label="自定义扩展字段（JSON 对象，可留空）">
            <el-input v-model="form.extensionMetadataText" type="textarea" :rows="6" maxlength="16384" placeholder="{&#10;  &quot;mood&quot;: &quot;calm&quot;&#10;}" />
          </el-form-item>
          <el-divider content-position="left">歌词</el-divider>
          <el-form-item label="原文歌词">
            <el-input v-model="form.lyrics" type="textarea" :rows="6" placeholder="可粘贴 LRC 或纯文本歌词" />
            <span v-if="originalLyricsChanged && current.metadata.translatedLyrics" class="text-muted">修改原文会清除旧译文，请核对后确认保留或重新填写。</span>
          </el-form-item>
          <el-form-item label="中文译文（可选）">
            <el-input v-model="form.translatedLyrics" type="textarea" :rows="6" placeholder="粘贴中文译文；逐行对照请使用与原文时间轴一致的 LRC" />
            <div class="translation-tools">
              <label><input type="file" accept=".lrc,.txt" @change="importTranslationFile" /></label>
              <span class="text-muted">{{ form.translatedLyrics.trim() ? '已有中文译文' : '暂缺中文译文，可稍后补充，不影响发布' }}</span>
              <span v-if="current.metadata.translationSource" class="text-muted">来源：{{ current.metadata.translationSource }}</span>
              <el-button v-if="originalLyricsChanged && form.translatedLyrics.trim()" size="small" :type="translationConfirmed ? 'success' : 'default'" @click="translationConfirmed = !translationConfirmed">{{ translationConfirmed ? '已确认译文适用' : '核对后保留这份译文' }}</el-button>
            </div>
          </el-form-item>

          <el-form-item v-if="matchAlert && matchAlert.kind !== 'match'" label="强制关联需求">
            <div class="force-block">
              <el-switch v-model="forceFulfill" />
              <el-input
                v-if="forceFulfill"
                v-model="overrideReason"
                placeholder="填写强制关联原因（会记入审计）"
                style="max-width: 360px"
              />
            </div>
          </el-form-item>

          <div class="drawer-actions">
            <el-button :icon="Refresh" :loading="enriching" :disabled="saving || publishing || verifyingScore" @click="enrich">一键补全</el-button>
            <el-button :loading="saving" @click="saveMetadata">保存元数据</el-button>
            <el-button type="danger" plain @click="reject(current)">拒绝</el-button>
            <el-button type="primary" :loading="publishing" @click="publish">发布入库</el-button>
          </div>
        </el-form>
      </template>
    </el-drawer>

    <el-dialog v-model="uploadOpen" title="上传音频" width="620px" :close-on-click-modal="!uploading" :close-on-press-escape="!uploading" :show-close="!uploading">
      <el-alert v-if="retryUpload" type="warning" :closable="false" show-icon
        title="仍有批次未确认。直接重试可沿用原批次。改动文件或点歌需求、关闭窗口或刷新页面会放弃本次重试记录。" />
      <el-upload
        drag
        multiple
        :auto-upload="false"
        :disabled="uploading"
        :on-change="onUploadChange"
        :on-remove="onUploadChange"
        accept=".mp3,.flac,.m4a,.aac,.wav,.ogg,.opus,.lrc,.txt"
        :file-list="uploadFiles"
      >
        <el-icon class="upload-icon"><UploadFilled /></el-icon>
        <div class="el-upload__text">拖拽文件到此处，或<em>点击选择</em></div>
        <template #tip>
          <div class="upload-tip">
            可批量选择“歌手 - 歌曲名”音频及同名歌词（.lrc / .txt），系统自动配对，将歌词嵌入音频源文件；已有歌名、歌手标签会保留。
            大批量文件自动按每批最多 10 首、约 1 GiB 拆分，单首不超过 250 MiB；歌曲和歌词始终同批。
          </div>
        </template>
      </el-upload>
      <div v-if="uploadProgress" class="upload-tip" role="status">{{ uploadProgress }}</div>
      <el-form label-position="top" style="margin-top: 16px">
        <el-form-item label="关联点歌需求 ID（可选）">
          <el-input v-model="uploadRequestId" placeholder="填写后发布时会自动满足该需求" :disabled="uploading" clearable @input="discardUploadRetry" />
        </el-form-item>
      </el-form>
      <template #footer>
        <AdminDialogActions :confirm-text="retryUpload ? '重试未确认批次' : '开始上传'" :loading="uploading" @cancel="!uploading && (uploadOpen = false)" @confirm="submitUpload" />
      </template>
    </el-dialog>

    <UnmatchedTracksDialog v-model="unmatchedDialogVisible" />
  </div>
</template>

<style scoped>
.translation-tools { display: flex; flex-wrap: wrap; align-items: center; gap: 8px 14px; width: 100%; margin-top: 8px; font-size: 12px; }
.heading-actions {
  display: flex;
  gap: 10px;
}

.unmatched-alert {
  margin-bottom: 12px;
}

.file-cell {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}

.file-cell strong,
.file-cell span {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.transcode {
  display: flex;
  flex-direction: column;
  font-size: 12px;
}
.processing-failure { display: flex; flex-direction: column; gap: 5px; color: var(--el-color-danger); font-size: 12px; line-height: 1.6; overflow-wrap: anywhere; }

/* === 状态列：自动发布标记 === */
.status-cell {
  display: inline-flex;
  align-items: center;
  gap: 4px;
}

.auto-publish-badge {
  font-size: 11px;
  padding: 0 4px;
  height: 18px;
  line-height: 16px;
  opacity: 0.85;
}

/* === 评分列 === */
.score-value {
  font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
  font-weight: 600;
  font-size: 14px;
}

.score-label {
  font-size: 11px;
  margin-left: 2px;
  opacity: 0.85;
}

/* === 分段统计提示条 === */
.score-hint {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: -4px 0 12px;
  padding: 6px 12px;
  background: var(--adm-bg-soft);
  border-radius: 6px;
  font-size: 12px;
  color: var(--adm-text-2);
}

.score-hint-text { flex: 1; }

.toolbar { --filter-bar-gap: 12px; --filter-bar-margin: 0 0 12px; --filter-bar-justify: space-between; }

.status-select { width: 200px; }

.keyword-input { width: 280px; }

.sort-hint { font-size: 12px; }

.bulk-publish-btn {
  margin-left: auto;
}

.bulk-review-bar {
  display: flex;
  align-items: center;
  gap: 10px;
  margin-bottom: 12px;
  padding: 8px 14px;
  background: var(--adm-bg-soft);
  border: 1px solid var(--adm-border);
  border-radius: 6px;
  font-size: 13px;
}

.bulk-review-count {
  color: var(--adm-text-2);
  margin-right: auto;
}

.bulk-review-count b {
  color: var(--el-color-primary);
  font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
}

.hint-good { color: #22c55e; font-weight: 500; }
.hint-warn { color: #f59e0b; font-weight: 500; }

.match-alert {
  margin-bottom: 16px;
}

.match-detail {
  margin-top: 4px;
  font-size: 12px;
}

.source-card {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 14px;
  margin-bottom: 20px;
  border: 1px solid var(--adm-border);
  border-radius: 8px;
  background: #fafbfc;
  font-size: 13px;
}

/* === 自动评分面板 === */
.score-card {
  display: flex;
  flex-direction: column;
  gap: 12px;
  padding: 14px 16px;
  margin-bottom: 20px;
  border: 1px solid var(--adm-border);
  border-radius: 8px;
  background: linear-gradient(180deg, var(--adm-bg-soft, #fafbfc), transparent 70%);
}

.score-card-header {
  display: flex;
  justify-content: space-between;
  align-items: center;
}

.score-verification { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.rescore-toolbar { display: flex; align-items: center; flex-wrap: wrap; justify-content: space-between; gap: 12px; margin: 16px 0; font-size: 12px; color: var(--adm-text-2); }
.score-manual-verification { display: grid; justify-items: start; gap: 8px; }
.score-explanation { margin: 0; color: var(--adm-text-3); font-size: 12px; line-height: 1.6; }
.score-seg-status { margin-left: 6px; color: var(--adm-text-3); font-weight: 400; }
.audio-check { padding-top: 12px; border-top: 1px solid var(--adm-border); color: var(--adm-text-2); font-size: 12px; }
.audio-check p { margin: 6px 0 0; line-height: 1.6; }
.audio-check-failed strong { color: var(--el-color-danger); }

.score-card-title {
  font-size: 13px;
  font-weight: 600;
  color: var(--adm-text-1);
  display: flex;
  align-items: center;
  gap: 6px;
}

.score-big {
  font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
  font-weight: 700;
  font-size: 28px;
  line-height: 1;
  letter-spacing: -0.02em;
}

.score-segments {
  display: flex;
  flex-direction: column;
  gap: 10px;
}

.score-seg {
  display: flex;
  flex-direction: column;
  gap: 3px;
}

.score-seg-head {
  display: flex;
  justify-content: space-between;
  font-size: 12px;
}

.score-seg-label {
  color: var(--adm-text-1);
  font-weight: 500;
}

.score-seg-val {
  font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
  color: var(--adm-text-2);
}

.score-seg-bar {
  height: 6px;
  background: var(--adm-border);
  border-radius: 3px;
  overflow: hidden;
}

.score-seg-fill {
  height: 100%;
  border-radius: 3px;
  transition: width 0.3s ease;
}

.score-seg-reason {
  font-size: 11px;
  color: var(--adm-text-3);
  line-height: 1.4;
}

.score-no-breakdown {
  font-size: 12px;
  color: var(--adm-text-3);
  font-style: italic;
}

.source-row {
  display: grid;
  grid-template-columns: 64px 1fr;
  gap: 8px;
}

.warnings {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.preview {
  width: 100%;
  margin-top: 4px;
}

.form-row {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 12px;
}

.force-block {
  display: flex;
  align-items: center;
  gap: 12px;
  flex-wrap: wrap;
}

.drawer-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  margin-top: 8px;
}

.upload-icon {
  margin-bottom: 8px;
  color: var(--adm-text-3);
  font-size: 40px;
}

.upload-tip {
  margin-top: 8px;
  color: var(--adm-text-3);
  font-size: 12px;
  line-height: 1.45;
}
</style>
