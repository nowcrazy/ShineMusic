/**
 * ============================================================================
 * 【自动生成，请勿手工修改】
 *
 * 本文件由 `python ShineMusicApi/tools/generate-ts-contracts.py` 从后端
 * `ShineMusicApi` 目录下的 `public sealed record` DTO 生成。
 *
 * 单一来源：后端 Contracts → App 与 Web 两份同名文件，内容完全一致。
 *
 * 修改契约的流程：
 *   1. 改后端 Contracts/ 下的 record；
 *   2. 跑 `yarn gen:contracts`（App / Web 任一目录）重新生成两份文件；
 *   3. `git diff` 里同步出现的前端变化就是「本次契约变更的影响面」。
 *
 * 若后端的改动没有反映到这里，说明命令没跑；直接手改本文件会在下次生成时被覆盖。
 *
 * 命名规则：C# `XxxDto` / `XxxRequest` / `XxxResponse` → TS `ApiXxx`。
 * 与历史手写名不一致的类型，在 `src/types/music.ts` 中以 export alias 收口，
 * 页面只需 import 老名字，迁移期不需要改业务代码。
 * ============================================================================
 */


/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiAddToLibraryRequest {
  trackIds: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminCollectionDtos.cs` */
export interface ApiAdminCollectionDetail {
  id: string
  title: string
  description?: string | null
  artworkUrl?: string | null
  artworkId?: string | null
  isPublished: boolean
  tracks: readonly ApiTrack[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminCollectionDtos.cs` */
export interface ApiAdminCollectionSummary {
  id: string
  title: string
  description?: string | null
  artworkUrl?: string | null
  trackCount: number
  isPublished: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiAdminCreateUser {
  email: string
  userName: string
  displayName: string
  password: string
  role: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export interface ApiAdminPlaylistDetail {
  playlist: ApiAdminPlaylistSummary
  tracks: readonly ApiTrack[]
  pendingTracks: readonly ApiPlaylistPendingTrack[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export interface ApiAdminPlaylistSummary {
  id: string
  name: string
  description?: string | null
  userId: string
  ownerDisplayName: string
  ownerUserName?: string | null
  ownerEmail?: string | null
  trackCount: number
  pendingTrackCount: number
  createdAtUtc: string
  updatedAtUtc: string
  artworkUrl?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiAdminResetPassword {
  newPassword: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiAdminSetRole {
  role: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiAdminUserItem {
  id: string
  email?: string | null
  userName?: string | null
  displayName: string
  roles: readonly string[]
  tempAdminUntilUtc?: string | null
  createdAtUtc: string
  lockoutEnabled: boolean
  lockoutEnd?: string | null
  accessFailedCount: number
  isLockedOut: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiAlbumDetail {
  id: string
  title: string
  releaseYear?: number | null
  artists: readonly ApiArtistSummary[]
  artworkUrl?: string | null
  tracks: readonly ApiTrack[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiAlbumSummary {
  id: string
  title: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiErrorDetail {
  code: string
  message: string
  traceId: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiErrorResponse {
  error: ApiErrorDetail
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiArtistDetail {
  id: string
  name: string
  biography?: string | null
  albums: readonly ApiAlbumSummary[]
  tracks: readonly ApiTrack[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiArtistSummary {
  id: string
  name: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiArtworkUploadResult {
  id: string
  artworkUrl: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiAudio {
  container: string
  codec: string
  bitrateKbps?: number | null
}

/** 来源：`ShineMusicApi/ShineMusic.Service/TokenService.cs` */
export interface ApiAuthToken {
  accessToken: string
  refreshToken: string
  tokenType: string
  expiresIn: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiAvatarUrl {
  avatarUrl?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkPublishItemResult {
  itemId: string
  displayName: string
  published: boolean
  trackId?: string | null
  error?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkPublishResult {
  total: number
  success: number
  items: readonly ApiBulkPublishItemResult[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkReviewItemResult {
  itemId: string
  displayName: string
  success: boolean
  error?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkReviewRequest {
  itemIds: readonly string[]
  action: string
  reason?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiBulkReviewResult {
  total: number
  success: number
  results: readonly ApiBulkReviewItemResult[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiChangePassword {
  currentPassword: string
  newPassword: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiCollectionDetail {
  id: string
  title: string
  description?: string | null
  artworkUrl?: string | null
  tracks: readonly ApiTrack[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiCollectionSummary {
  id: string
  title: string
  description?: string | null
  artworkUrl?: string | null
  trackCount: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiCommentLikeResult {
  likeCount: number
  likedByMe: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export interface ApiCreateCollection {
  title: string
  description?: string | null
  trackIds: readonly string[]
  artworkId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiCreateComment {
  content: string
  parentId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export interface ApiCreateInvitation {
  email?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiCreateLyric {
  language?: string | null
  format?: string | null
  content: string
  isDefault: boolean
  role?: string | null
  translationOfLyricId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiCreatePlaylist {
  name?: string | null
  description?: string | null
  artworkId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiCreateSongRequest {
  title?: string | null
  artistName?: string | null
  albumTitle?: string | null
  note?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiCreateSourceDownloadTasks {
  provider?: string | null
  providerTrackIds?: readonly string[] | null
  metadata?: Record<string, ApiSourceSearchItem> | null
  candidates?: readonly ApiSourceSearchItem[] | null
  expectedTrack?: ApiSourceExpectedTrack | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiCreateSourceDownloadTasksResult {
  created: readonly ApiExternalDownloadTask[]
  skippedDuplicates: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiCurrentUser {
  id: string
  email: string
  displayName: string
  roles: readonly string[]
  avatarUrl?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiDailyRecommendation {
  date: string
  personalized: boolean
  tracks: readonly ApiTrack[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiEnrichImportItemResult {
  item: ApiLibraryImportItem
  filled: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiExternalDownloadTask {
  id: string
  provider: string
  providerTrackId: string
  title?: string | null
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  quality?: string | null
  license?: string | null
  sourcePageUrl?: string | null
  coverUrl?: string | null
  status: string
  autoScore?: number | null
  autoPublished: boolean
  errorCode?: string | null
  errorMessage?: string | null
  autoRetryCount: number
  nextRetryAtUtc?: string | null
  importItemId?: string | null
  createdAtUtc: string
  updatedAtUtc: string
  hasLyrics?: boolean | null
  releaseYear?: number | null
  attemptErrors?: readonly ApiTaskAttemptError[] | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiExternalDownloadTaskList {
  items: readonly ApiExternalDownloadTask[]
  total: number
  page: number
  pageSize: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export interface ApiFailedMessageOutbox {
  id: string
  queueName: string
  taskId: string
  attempts: number
  createdAtUtc: string
  availableAtUtc: string
  lastError?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export interface ApiFailedMessageOutboxList {
  items: readonly ApiFailedMessageOutbox[]
  total: number
  page: number
  pageSize: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiFeedback {
  kind: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiFollowStatus {
  isFollowing: boolean
  followersCount: number
  followingCount: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportAudioCheck {
  status: string
  reason?: string | null
  messages: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportMetadata {
  title?: string | null
  artists: readonly string[]
  albumTitle?: string | null
  trackNumber?: number | null
  discNumber?: number | null
  releaseYear?: number | null
  genres: readonly string[]
  durationMs?: number | null
  container?: string | null
  codec?: string | null
  bitrateKbps?: number | null
  artworkAvailable: boolean
  lyrics?: string | null
  lyricsSource?: string | null
  lyricsConfidence?: number | null
  releaseDate?: string | null
  isrc?: string | null
  albumArtists?: readonly string[] | null
  originalGenres?: readonly string[] | null
  fieldAudit?: readonly ApiMetadataFieldAudit[] | null
  translatedLyrics?: string | null
  translationSource?: string | null
  extensionMetadata?: Record<string, unknown> | null
  regionCategory?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportPublicationRetry {
  attempts: number
  maxAttempts: number
  disposition: string
  reason: string
  message: string
  nextRetryAtUtc?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportRescoreItem {
  id: string
  oldScore?: number | null
  newScore: number
  policyVersion: number
  verificationStatus: string
  changed: boolean
  reasons: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportRescoreResult {
  items: readonly ApiImportRescoreItem[]
  page: number
  pageSize: number
  total: number
  updated: number
  skipped: number
  hasMore: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportScoreBreakdown {
  total: number
  title: ApiScoreSegment
  artists: ApiScoreSegment
  album: ApiScoreSegment
  duration: ApiScoreSegment
  region: ApiScoreSegment
  lyrics: ApiScoreSegment
  releaseYear?: ApiScoreSegment | null
  artwork?: ApiScoreSegment | null
  policyVersion: number
  policyId?: string | null
  verificationStatus?: string | null
  scoredAt?: string | null
  isCurrent: boolean
  audioCheck?: ApiImportAudioCheck | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportSourceFile {
  displayName: string
  sizeBytes: number
  container?: string | null
  codec?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiImportTranscode {
  status?: string | null
  outputFormat?: string | null
  bitrateKbps?: number | null
  errorCode?: string | null
  errorMessage?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export interface ApiInvitationCode {
  code: string
  invitation: ApiInvitation
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export interface ApiInvitation {
  id: string
  email?: string | null
  status: string
  createdAt: string
  expiresAt: string
  sentAt?: string | null
  redeemedAt?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiInvitationValidation {
  email: string
  channel: string
  expiresAt: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiLibraryImportBatch {
  id: string
  status: string
  items: readonly ApiLibraryImportItem[]
  createdAt: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiLibraryImportItem {
  id: string
  status: string
  sourceFile: ApiImportSourceFile
  metadata: ApiImportMetadata
  transcode: ApiImportTranscode
  warnings: readonly string[]
  createdAt: string
  updatedAt: string
  songRequestId?: string | null
  songRequestMatch?: ApiSongRequestMatch | null
  autoScore?: number | null
  autoPublished: boolean
  scoreBreakdown?: ApiImportScoreBreakdown | null
  publicationRetry?: ApiImportPublicationRetry | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiLibraryImportItemWithUploader {
  item: ApiLibraryImportItem
  uploadedByUserId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowPage<T> {
  items: readonly T[]
  page: number
  pageSize: number
  total: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowResolveRequest {
  decision: string
  reason?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowReview {
  id: string
  kind: string
  status: string
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  originalContainer?: string | null
  originalCodec?: string | null
  originalBitrateKbps?: number | null
  sampleRateHz?: number | null
  bitsPerSample?: number | null
  channels?: number | null
  codecProfile?: string | null
  expiresAtUtc: string
  sourceTrackId?: string | null
  existingTrackId?: string | null
  existingTrackTitle?: string | null
  existingTrackArtists: readonly string[]
  existingCodec?: string | null
  existingBitrateKbps?: number | null
  reviewReason: string
  resolutionReason?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowSettings {
  privateReviewDays: number
  publicReviewDays: number
  recycleDays: number
  reminderHours: number
  mp3MinimumKbps: number
  aacLcMinimumKbps: number
  opusMinimumKbps: number
  vorbisMinimumKbps: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiLibraryWorkflowTrack {
  trackId: string
  title: string
  artists: readonly string[]
  isPublic: boolean
  addedAtUtc: string
  recycleExpiresAtUtc?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiListeningHistoryItem {
  track: ApiTrack
  lastPlayedAtUtc: string
  playCount: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiLoginAuditItem {
  id: string
  login: string
  userId?: string | null
  result: string
  reason: string
  ip: string
  clientType?: string | null
  deviceInfo?: string | null
  createdAtUtc: string
  clientPlatform?: string | null
  publicIpv4?: string | null
  localIpv4?: string | null
  directIp?: string | null
  directIpStatus?: string | null
  directIpCheckedAtUtc?: string | null
  directIpReason?: string | null
  localIpv4Status?: string | null
  localIpv4CheckedAtUtc?: string | null
  localIpv4Reason?: string | null
  localIpv4Source?: string | null
  localIpv4s: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiLogin {
  email?: string | null
  username?: string | null
  password: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiLyric {
  id: string
  trackId: string
  language?: string | null
  format: string
  content: string
  isDefault: boolean
  updatedAtUtc: string
  role: string
  translationOfLyricId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export interface ApiMessageDeadLetter {
  id: string
  queueName: string
  taskId?: string | null
  bodyBase64: string
  failureReason: string
  failedAtUtc: string
  replayCount: number
  lastReplayAtUtc?: string | null
  replayedAtUtc?: string | null
  replayOutboxId?: string | null
  replayLeaseUntilUtc?: string | null
  lastReplayError?: string | null
  canReplay: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export interface ApiMessageDeadLetterList {
  items: readonly ApiMessageDeadLetter[]
  total: number
  page: number
  pageSize: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiMessageQueueStatus {
  name: string
  role: string
  state: string
  messagesReady: number
  messagesUnacknowledged: number
  consumers: number
  prefetch: number
  concurrency: number
  mode: string
  publishRate?: number | null
  deliverRate?: number | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiMessageQueueTask {
  id: string
  queueName: string
  state: string
  status: string
  title?: string | null
  artistsJson?: string | null
  albumTitle?: string | null
  originalFileName?: string | null
  provider?: string | null
  providerTrackId?: string | null
  sourcePageUrl?: string | null
  fileSizeBytes?: number | null
  container?: string | null
  codec?: string | null
  bitrateKbps?: number | null
  retryCount: number
  nextRetryAtUtc?: string | null
  errorCode?: string | null
  errorMessage?: string | null
  detailsJson: string
  createdAtUtc: string
  updatedAtUtc: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiMessageQueueTaskList {
  queueName: string
  state: string
  total: number
  page: number
  limit: number
  items: readonly ApiMessageQueueTask[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MetadataAuditDtos.cs` */
export interface ApiMetadataFieldAudit {
  field: string
  valueJson?: string | null
  source: string
  sourceId?: string | null
  observedAtUtc: string
  manualLocked: boolean
  candidateJson?: string | null
  candidateSource?: string | null
  reason?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiMusicHome {
  featured?: ApiTrack | null
  collections: readonly ApiCollectionSummary[]
  recentlyAdded: ApiPageResult<ApiTrack>
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NotificationDtos.cs` */
export interface ApiNotification {
  id: string
  kind: string
  title: string
  body?: string | null
  linkUrl?: string | null
  resourceType?: string | null
  resourceId?: string | null
  isRead: boolean
  createdAt: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export interface ApiOperationAuditItem {
  id: string
  actorUserId: string
  actorName?: string | null
  action: string
  resourceType: string
  resourceId: string
  resourceName?: string | null
  detailsJson?: string | null
  ip?: string | null
  clientType?: string | null
  deviceInfo?: string | null
  createdAtUtc: string
  clientPlatform?: string | null
  publicIpv4?: string | null
  localIpv4?: string | null
  directIp?: string | null
  directIpStatus?: string | null
  directIpCheckedAtUtc?: string | null
  directIpReason?: string | null
  localIpv4Status?: string | null
  localIpv4CheckedAtUtc?: string | null
  localIpv4Reason?: string | null
  localIpv4Source?: string | null
  localIpv4s: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiPageResult<T> {
  items: readonly T[]
  page: number
  pageSize: number
  total: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiPlayEvent {
  trackId: string
  eventType: string
  positionMs?: number | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiPlaylistDetail {
  id: string
  name: string
  description?: string | null
  tracks: readonly ApiTrack[]
  updatedAt: string
  artworkUrl?: string | null
  pendingTracks?: readonly ApiPlaylistPendingTrack[] | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistDownloadQueue {
  total: number
  matched: number
  queued: number
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportParseRequest {
  url?: string | null
  selectedIndices?: readonly number[] | null
  snapshotId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportParseResponse {
  platform: string
  name: string
  coverUrl?: string | null
  total: number
  tracks: readonly ApiPlaylistImportPreviewTrack[]
  snapshotId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportPreviewTrack {
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  matched: boolean
  matchedTrackId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/PlaylistImportProgressDtos.cs` */
export interface ApiPlaylistImportProgress {
  playlistId: string
  originalCount?: number | null
  linkedCount: number
  pendingCount: number
  originalSnapshotJson?: string | null
  items: readonly ApiPlaylistImportProgressItem[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/PlaylistImportProgressDtos.cs` */
export interface ApiPlaylistImportProgressItem {
  position: number
  title: string
  sourcePlatform: string
  sourceTrackId?: string | null
  sourceUrl?: string | null
  status: string
  downloadTaskId?: string | null
  downloadStatus?: string | null
  importItemId?: string | null
  importStatus?: string | null
  errorCode?: string | null
  errorMessage?: string | null
  searchDiagnosticsJson?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportRequest {
  url?: string | null
  name?: string | null
  downloadMissing?: boolean | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistImportResponse {
  playlistId: string
  total: number
  matched: number
  pending: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiPlaylistPendingTrack {
  id: string
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  coverUrl?: string | null
  sortOrder: number
  status: string
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export interface ApiPlaylistRematch {
  playlistId: string
  total: number
  promoted: number
  retried: number
  noSource: number
  unchanged: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiPlaylistSummary {
  id: string
  name: string
  description?: string | null
  trackCount: number
  updatedAt: string
  artworkUrl?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiPrecheckMatch {
  trackId: string
  title: string
  artists: readonly string[]
  isPublic: boolean
  artworkUrl?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export interface ApiPrivateOriginalStorage {
  usedBytes: number
  limitBytes: number
  remainingBytes?: number | null
  originalCount: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiPublishImportItemResult {
  trackId: string
  status: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiQueuedUpload {
  itemId: string
  displayName: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiRecommendationStrategyAdmin {
  active: ApiRecommendationStrategyValues
  scheduled?: ApiRecommendationStrategyValues | null
  scheduledEffectiveDate?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiRecommendationStrategyValues {
  dailyTrackCount: number
  artistAffinityWeight: number
  playCountWeight: number
  playCountCap: number
  skipPenalty: number
  favoriteBoost: number
  likeBoost: number
  dislikePenalty: number
  nonRepeatDays: number
  recentRecommendationPenalty: number
  newTrackBoostDays: number
  newTrackBoostMax: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiReferencedTrack {
  trackId: string
  title: string
  artists: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiRefreshToken {
  refreshToken?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiRegister {
  invitationToken?: string | null
  password: string
  displayName: string
  email?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiRejectedUpload {
  displayName: string
  reason: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiReopenSongRequest {
  reason?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export interface ApiReplaceCollectionTracks {
  trackIds: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiRescoreImportItems {
  dryRun: boolean
  page: number
  pageSize: number
  includePublished: boolean
  itemIds?: readonly string[] | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiScoreSegment {
  score: number
  maxScore: number
  reason: string
  status?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiSongRequest {
  id: string
  title: string
  artistName: string
  albumTitle?: string | null
  status: string
  voteCount: number
  myVote: boolean
  matchedTrackId?: string | null
  createdAt: string
  updatedAt: string
  createdByMe: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiSongRequestMatch {
  kind: string
  trackDisplay: string
  requestDisplay: string
  blocking: boolean
  message: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiSongRequestTimelineItem {
  id: string
  kind: string
  fromStatus?: string | null
  toStatus?: string | null
  actorKind: string
  note?: string | null
  createdAt: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceExpectedTrack {
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export interface ApiSourceMetadataField {
  field: string
  search: ApiSourceMetadataFieldOrigin
  detail: ApiSourceMetadataFieldOrigin
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export interface ApiSourceMetadataFieldOrigin {
  supported: boolean
  source: string
  meaning: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export interface ApiSourceProviderAbility {
  implemented: boolean
  enabled: boolean
  status: string
  evidence?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export interface ApiSourceProvider {
  provider: string
  priority: number
  enabled: boolean
  disabledReason?: string | null
  metadata: ApiSourceProviderAbility
  search: ApiSourceProviderAbility
  download: ApiSourceProviderAbility
  metadataFields: readonly ApiSourceMetadataField[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceProviderError {
  provider: string
  message: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceSearchItem {
  provider: string
  providerTrackId: string
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  genres: readonly string[]
  coverUrl?: string | null
  sourcePageUrl?: string | null
  license?: string | null
  quality: string
  isLosslessAvailable: boolean
  releaseYear?: number | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSourceSearch {
  results: readonly ApiSourceSearchItem[]
  providerErrors: readonly ApiSourceProviderError[]
  filteredCount: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageAudit {
  referencedFileCount: number
  trackCount: number
  diskFileCount: number
  missingFileCount: number
  orphanFileCount: number
  reclaimableBytes: number
  emptyDirectoryCount: number
  orphans: readonly ApiStorageOrphanFile[]
  missing: readonly ApiStorageMissingFile[]
  emptyDirectories: readonly string[]
  groups: readonly ApiStorageFileGroup[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageCleanup {
  deletedOrphanCount: number
  deletedBytes: number
  removedEmptyDirectoryCount: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageFileGroup {
  trackId?: string | null
  title: string
  artists?: string | null
  albumTitle?: string | null
  durationMs?: number | null
  isPublished: boolean
  totalBytes: number
  files: readonly ApiStorageGroupFile[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageFileRef {
  storageKey: string
  sizeBytes: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageGroupFile {
  storageKey: string
  sizeBytes: number
  kind: string
  role: string
  detail?: string | null
  onDisk: boolean
  isPublished?: boolean | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageMissingFile {
  storageKey: string
  kind: string
  referencedBy: readonly string[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiStorageOrphanFile {
  storageKey: string
  sizeBytes: number
  kind: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSwitchSourceRequest {
  provider?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiSwitchSourceResponse {
  newTaskId: string
  newProvider: string
  newProviderTrackId: string
  title?: string | null
  artists: readonly string[]
  autoMatched: boolean
  message?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiSystemCapabilities {
  anonymousPlayback: boolean
  userCollections: boolean
  songRequests: boolean
  adminLibraryImport: boolean
  manualReview: boolean
  editorialCollections: boolean
  listeningEvents: boolean
  personalizedRecommendations: boolean
  serverTranscoding: boolean
  userUploads: boolean
  allowedFormats: readonly string[]
  maxUploadSizeBytes?: number | null
  minimumPasswordStrength: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiTaskAttemptError {
  provider: string
  attemptIndex: number
  errorCode?: string | null
  message?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiTrackComment {
  id: string
  trackId: string
  userId: string
  userName: string
  parentId?: string | null
  content: string
  createdAtUtc: string
  replies?: readonly ApiTrackComment[] | null
  likeCount: number
  likedByMe: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export interface ApiTrackDeleteResult {
  trackId: string
  title: string
  deletedFileCount: number
  deletedBytes: number
  artworkDeleted: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiTrack {
  id: string
  title: string
  artists: readonly ApiArtistSummary[]
  album?: ApiAlbumSummary | null
  trackNumber?: number | null
  discNumber?: number | null
  releaseYear?: number | null
  genres: readonly string[]
  durationMs?: number | null
  artworkUrl?: string | null
  audio?: ApiAudio | null
  releaseDate?: string | null
  isrc?: string | null
  albumArtists?: readonly string[] | null
  originalGenres?: readonly string[] | null
  extensionMetadata?: Record<string, unknown> | null
  regionCategory?: string | null
  missingCoreMetadata?: readonly string[] | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiUnmatchedTrack {
  id: string
  origin: string
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  sourcePlatform?: string | null
  playlistName?: string | null
  status: string
  reason: string
  createdAtUtc: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export interface ApiUnmatchedTrackList {
  items: readonly ApiUnmatchedTrack[]
  total: number
  page: number
  pageSize: number
  noSource: number
  taskFailed: number
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NotificationDtos.cs` */
export interface ApiUnreadNotificationCount {
  count: number
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export interface ApiUpdateAdminAlbum {
  title?: string | null
  artists?: readonly string[] | null
  releaseYear?: number | null
  artworkId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export interface ApiUpdateAdminArtist {
  name?: string | null
  biography?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export interface ApiUpdateAdminPlaylist {
  name?: string | null
  description?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export interface ApiUpdateAdminTrack {
  title?: string | null
  artists?: readonly string[] | null
  albumId?: string | null
  trackNumber?: number | null
  discNumber?: number | null
  releaseYear?: number | null
  genres?: readonly string[] | null
  artworkId?: string | null
  extensionMetadata?: Record<string, unknown> | null
  regionCategory?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export interface ApiUpdateCollection {
  title?: string | null
  description?: string | null
  isPublished?: boolean | null
  artworkId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiUpdateDisplayName {
  displayName: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiUpdateImportItem {
  title?: string | null
  artists?: readonly string[] | null
  albumTitle?: string | null
  trackNumber?: number | null
  discNumber?: number | null
  releaseYear?: number | null
  genres?: readonly string[] | null
  lyrics?: string | null
  songRequestId?: string | null
  releaseDate?: string | null
  isrc?: string | null
  albumArtists?: readonly string[] | null
  originalGenres?: readonly string[] | null
  translatedLyrics?: string | null
  extensionMetadata?: Record<string, unknown> | null
  regionCategory?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export interface ApiUpdateLyric {
  language?: string | null
  format?: string | null
  content?: string | null
  isDefault?: boolean | null
  role?: string | null
  translationOfLyricId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiUpdatePlaylist {
  name?: string | null
  description?: string | null
  artworkId?: string | null
  clearArtwork: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export interface ApiUpdateRecommendationStrategy {
  [key: string]: never
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export interface ApiUpdateSongRequest {
  status?: string | null
  adminNote?: string | null
  matchedTrackId?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiUpdateUserTheme {
  accent?: string | null
  accent2?: string | null
  accent3?: string | null
  maskOpacity: number
  enabled: boolean
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUploadPrecheckFile {
  fileName: string
  sizeBytes?: number | null
  title?: string | null
  artist?: string | null
  durationMs?: number | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUploadPrecheckRequest {
  files: readonly ApiUploadPrecheckFile[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUploadPrecheckResponse {
  results: readonly ApiUploadPrecheckResult[]
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUploadPrecheckResult {
  fileName: string
  match?: ApiPrecheckMatch | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export interface ApiUserFeedback {
  trackId: string
  kind: string
  updatedAtUtc: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUserLibraryItem {
  trackId: string
  title: string
  artists: readonly string[]
  albumTitle?: string | null
  durationMs?: number | null
  artworkUrl?: string | null
  isPublic: boolean
  addedAtUtc: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export interface ApiUserSummary {
  id: string
  displayName: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export interface ApiUserTheme {
  accent?: string | null
  accent2?: string | null
  accent3?: string | null
  maskOpacity: number
  enabled: boolean
  wallpaperUrl?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUserUploadBatch {
  id: string
  status: string
  items: readonly ApiUserUploadItem[]
  createdAt: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUserUploadItem {
  itemId: string
  displayName: string
  status: string
  trackId?: string | null
  errorCode?: string | null
  errorMessage?: string | null
  updatedAt: string
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export interface ApiUserUploadResponse {
  batchId?: string | null
  referenced: readonly ApiReferencedTrack[]
  queued: readonly ApiQueuedUpload[]
  rejected: readonly ApiRejectedUpload[]
}

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export interface ApiValidateInvitation {
  invitationToken?: string | null
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export interface ApiVerifyImportScore {
  fields: readonly string[]
  reason?: string | null
  expectedUpdatedAt?: string | null
}
