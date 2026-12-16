/**
 * 自动生成，请勿手工修改。与 api.generated.ts 一起来自后端 DTO。
 * 必填字段、类型、数组、可空值均在运行时校验；允许兼容性新增字段。
 * 运行 yarn gen:contracts 更新；yarn check:contracts 同时检查类型和校验规则。
 */
import type * as Api from './api.generated'

export interface ApiContract<T> {
  check(value: unknown, path?: string): void
  readonly __type?: T
}

export class ApiContractError extends Error {
  constructor(public readonly path: string, public readonly expected: string) {
    super(`Invalid API response at ${path}: expected ${expected}`)
    this.name = 'ApiContractError'
  }
}

type ContractField = { contract: ApiContract<unknown>; optional?: boolean }
const owns = (value: object, key: string) => Object.prototype.hasOwnProperty.call(value, key)

function checked<T>(validate: (value: unknown, path: string) => void): ApiContract<T> {
  return { check: (value, path = '$') => validate(value, path) }
}

function requireObject(value: unknown, path: string): asserts value is Record<string, unknown> {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) throw new ApiContractError(path, 'object')
}

export const contract = {
  string: checked<string>((value, path) => {
    if (typeof value !== 'string') throw new ApiContractError(path, 'string')
  }),
  number: checked<number>((value, path) => {
    if (typeof value !== 'number' || !Number.isFinite(value)) throw new ApiContractError(path, 'finite number')
  }),
  boolean: checked<boolean>((value, path) => {
    if (typeof value !== 'boolean') throw new ApiContractError(path, 'boolean')
  }),
  unknown: checked<unknown>(() => {}),
  empty: checked<void>((value, path) => {
    if (value !== undefined) throw new ApiContractError(path, 'undefined response data')
  }),
  array<T>(item: ApiContract<T>): ApiContract<T[]> {
    return checked((value, path) => {
      if (!Array.isArray(value)) throw new ApiContractError(path, 'array')
      value.forEach((entry, index) => item.check(entry, `${path}[${index}]`))
    })
  },
  nullable<T>(item: ApiContract<T>): ApiContract<T | null> {
    return checked((value, path) => { if (value !== null) item.check(value, path) })
  },
  object<T>(fields: Readonly<Record<string, ContractField>>): ApiContract<T> {
    return checked((value, path) => {
      requireObject(value, path)
      for (const [key, field] of Object.entries(fields)) {
        if (!owns(value, key)) {
          if (!field.optional) throw new ApiContractError(`${path}.${key}`, 'required field')
          continue
        }
        field.contract.check(value[key], `${path}.${key}`)
      }
    })
  },
  record<T>(item: ApiContract<T>): ApiContract<Record<string, T>> {
    return checked((value, path) => {
      requireObject(value, path)
      for (const [key, entry] of Object.entries(value)) item.check(entry, `${path}.${key}`)
    })
  },
  lazy<T>(factory: () => ApiContract<T>): ApiContract<T> {
    return checked((value, path) => factory().check(value, path))
  },
}

function requireEnvelope(value: unknown): asserts value is { data: unknown; error: unknown } {
  requireObject(value, '$')
  for (const key of ['data', 'error']) {
    if (!owns(value, key)) throw new ApiContractError(`$.${key}`, 'required envelope field')
  }
}

export function parseApiResponse<T>(value: unknown, payload: ApiContract<T>): T {
  requireEnvelope(value)
  if (value.error !== null) throw new ApiContractError('$.error', 'null in a successful response')
  payload.check(value.data, '$.data')
  return value.data as T
}

export function parseApiErrorResponse<T>(value: unknown, detail: ApiContract<T>): T {
  requireEnvelope(value)
  if (value.data !== null) throw new ApiContractError('$.data', 'null in an error response')
  detail.check(value.error, '$.error')
  return value.error as T
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiAddToLibraryRequestContract: ApiContract<Api.ApiAddToLibraryRequest> = contract.object<Api.ApiAddToLibraryRequest>({
  trackIds: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminCollectionDtos.cs` */
export const ApiAdminCollectionDetailContract: ApiContract<Api.ApiAdminCollectionDetail> = contract.object<Api.ApiAdminCollectionDetail>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  description: { contract: contract.nullable(contract.string), optional: true },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  artworkId: { contract: contract.nullable(contract.string), optional: true },
  isPublished: { contract: contract.boolean },
  tracks: { contract: contract.array(contract.lazy(() => ApiTrackContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminCollectionDtos.cs` */
export const ApiAdminCollectionSummaryContract: ApiContract<Api.ApiAdminCollectionSummary> = contract.object<Api.ApiAdminCollectionSummary>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  description: { contract: contract.nullable(contract.string), optional: true },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  trackCount: { contract: contract.number },
  isPublished: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export const ApiAdminCreateUserContract: ApiContract<Api.ApiAdminCreateUser> = contract.object<Api.ApiAdminCreateUser>({
  email: { contract: contract.string },
  userName: { contract: contract.string },
  displayName: { contract: contract.string },
  password: { contract: contract.string },
  role: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export const ApiAdminPlaylistDetailContract: ApiContract<Api.ApiAdminPlaylistDetail> = contract.object<Api.ApiAdminPlaylistDetail>({
  playlist: { contract: contract.lazy(() => ApiAdminPlaylistSummaryContract) },
  tracks: { contract: contract.array(contract.lazy(() => ApiTrackContract)) },
  pendingTracks: { contract: contract.array(contract.lazy(() => ApiPlaylistPendingTrackContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export const ApiAdminPlaylistSummaryContract: ApiContract<Api.ApiAdminPlaylistSummary> = contract.object<Api.ApiAdminPlaylistSummary>({
  id: { contract: contract.string },
  name: { contract: contract.string },
  description: { contract: contract.nullable(contract.string), optional: true },
  userId: { contract: contract.string },
  ownerDisplayName: { contract: contract.string },
  ownerUserName: { contract: contract.nullable(contract.string), optional: true },
  ownerEmail: { contract: contract.nullable(contract.string), optional: true },
  trackCount: { contract: contract.number },
  pendingTrackCount: { contract: contract.number },
  createdAtUtc: { contract: contract.string },
  updatedAtUtc: { contract: contract.string },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export const ApiAdminResetPasswordContract: ApiContract<Api.ApiAdminResetPassword> = contract.object<Api.ApiAdminResetPassword>({
  newPassword: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export const ApiAdminSetRoleContract: ApiContract<Api.ApiAdminSetRole> = contract.object<Api.ApiAdminSetRole>({
  role: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export const ApiAdminUserItemContract: ApiContract<Api.ApiAdminUserItem> = contract.object<Api.ApiAdminUserItem>({
  id: { contract: contract.string },
  email: { contract: contract.nullable(contract.string), optional: true },
  userName: { contract: contract.nullable(contract.string), optional: true },
  displayName: { contract: contract.string },
  roles: { contract: contract.array(contract.string) },
  tempAdminUntilUtc: { contract: contract.nullable(contract.string), optional: true },
  createdAtUtc: { contract: contract.string },
  lockoutEnabled: { contract: contract.boolean },
  lockoutEnd: { contract: contract.nullable(contract.string), optional: true },
  accessFailedCount: { contract: contract.number },
  isLockedOut: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiAlbumDetailContract: ApiContract<Api.ApiAlbumDetail> = contract.object<Api.ApiAlbumDetail>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  releaseYear: { contract: contract.nullable(contract.number), optional: true },
  artists: { contract: contract.array(contract.lazy(() => ApiArtistSummaryContract)) },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  tracks: { contract: contract.array(contract.lazy(() => ApiTrackContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiAlbumSummaryContract: ApiContract<Api.ApiAlbumSummary> = contract.object<Api.ApiAlbumSummary>({
  id: { contract: contract.string },
  title: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiErrorDetailContract: ApiContract<Api.ApiErrorDetail> = contract.object<Api.ApiErrorDetail>({
  code: { contract: contract.string },
  message: { contract: contract.string },
  traceId: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiErrorResponseContract: ApiContract<Api.ApiErrorResponse> = contract.object<Api.ApiErrorResponse>({
  error: { contract: contract.lazy(() => ApiErrorDetailContract) },
  data: { contract: contract.nullable(contract.unknown), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ApiResponse.cs` */
export function ApiResponseContract<T>(contractT: ApiContract<T>): ApiContract<Api.ApiResponse<T>> {
  return contract.object<Api.ApiResponse<T>>({
    data: { contract: contract.nullable(contractT), optional: true },
    error: { contract: contract.nullable(contract.lazy(() => ApiErrorDetailContract)), optional: true },
  })
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiArtistDetailContract: ApiContract<Api.ApiArtistDetail> = contract.object<Api.ApiArtistDetail>({
  id: { contract: contract.string },
  name: { contract: contract.string },
  biography: { contract: contract.nullable(contract.string), optional: true },
  albums: { contract: contract.array(contract.lazy(() => ApiAlbumSummaryContract)) },
  tracks: { contract: contract.array(contract.lazy(() => ApiTrackContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiArtistSummaryContract: ApiContract<Api.ApiArtistSummary> = contract.object<Api.ApiArtistSummary>({
  id: { contract: contract.string },
  name: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiArtworkUploadResultContract: ApiContract<Api.ApiArtworkUploadResult> = contract.object<Api.ApiArtworkUploadResult>({
  id: { contract: contract.string },
  artworkUrl: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiAudioContract: ApiContract<Api.ApiAudio> = contract.object<Api.ApiAudio>({
  container: { contract: contract.string },
  codec: { contract: contract.string },
  bitrateKbps: { contract: contract.nullable(contract.number), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Service/TokenService.cs` */
export const ApiAuthTokenContract: ApiContract<Api.ApiAuthToken> = contract.object<Api.ApiAuthToken>({
  accessToken: { contract: contract.string },
  refreshToken: { contract: contract.string },
  tokenType: { contract: contract.string },
  expiresIn: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export const ApiAvatarUrlContract: ApiContract<Api.ApiAvatarUrl> = contract.object<Api.ApiAvatarUrl>({
  avatarUrl: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiBulkPublishItemResultContract: ApiContract<Api.ApiBulkPublishItemResult> = contract.object<Api.ApiBulkPublishItemResult>({
  itemId: { contract: contract.string },
  displayName: { contract: contract.string },
  published: { contract: contract.boolean },
  trackId: { contract: contract.nullable(contract.string), optional: true },
  error: { contract: contract.nullable(contract.string), optional: true },
  diagnosis: { contract: contract.nullable(contract.lazy(() => ApiImportDiagnosisContract)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiBulkPublishResultContract: ApiContract<Api.ApiBulkPublishResult> = contract.object<Api.ApiBulkPublishResult>({
  total: { contract: contract.number },
  success: { contract: contract.number },
  items: { contract: contract.array(contract.lazy(() => ApiBulkPublishItemResultContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiBulkReviewItemResultContract: ApiContract<Api.ApiBulkReviewItemResult> = contract.object<Api.ApiBulkReviewItemResult>({
  itemId: { contract: contract.string },
  displayName: { contract: contract.string },
  success: { contract: contract.boolean },
  error: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiBulkReviewRequestContract: ApiContract<Api.ApiBulkReviewRequest> = contract.object<Api.ApiBulkReviewRequest>({
  itemIds: { contract: contract.array(contract.string) },
  action: { contract: contract.string },
  reason: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiBulkReviewResultContract: ApiContract<Api.ApiBulkReviewResult> = contract.object<Api.ApiBulkReviewResult>({
  total: { contract: contract.number },
  success: { contract: contract.number },
  results: { contract: contract.array(contract.lazy(() => ApiBulkReviewItemResultContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AdminCatalogMappingsController.cs` */
export const ApiCatalogMappingContract: ApiContract<Api.ApiCatalogMapping> = contract.object<Api.ApiCatalogMapping>({
  id: { contract: contract.string },
  trackId: { contract: contract.string },
  trackIdNamespace: { contract: contract.string },
  externalTrackId: { contract: contract.string },
  identifierType: { contract: contract.string },
  conflictTrackId: { contract: contract.nullable(contract.string), optional: true },
  isActive: { contract: contract.boolean },
  verificationMethod: { contract: contract.nullable(contract.string), optional: true },
  evidenceVersion: { contract: contract.nullable(contract.string), optional: true },
  verifiedAtUtc: { contract: contract.nullable(contract.string), optional: true },
  revokedAtUtc: { contract: contract.nullable(contract.string), optional: true },
  revokeReason: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export const ApiCatalogMetadataApplyContract: ApiContract<Api.ApiCatalogMetadataApply> = contract.object<Api.ApiCatalogMetadataApply>({
  items: { contract: contract.array(contract.lazy(() => ApiCatalogMetadataSelectionContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export const ApiCatalogMetadataChangeContract: ApiContract<Api.ApiCatalogMetadataChange> = contract.object<Api.ApiCatalogMetadataChange>({
  field: { contract: contract.string },
  before: { contract: contract.nullable(contract.string), optional: true },
  after: { contract: contract.nullable(contract.string), optional: true },
  source: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export const ApiCatalogMetadataPreviewContract: ApiContract<Api.ApiCatalogMetadataPreview> = contract.object<Api.ApiCatalogMetadataPreview>({
  trackIds: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export const ApiCatalogMetadataResultContract: ApiContract<Api.ApiCatalogMetadataResult> = contract.object<Api.ApiCatalogMetadataResult>({
  items: { contract: contract.array(contract.lazy(() => ApiCatalogMetadataRowContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export const ApiCatalogMetadataRollbackContract: ApiContract<Api.ApiCatalogMetadataRollback> = contract.object<Api.ApiCatalogMetadataRollback>({
  operationIds: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export const ApiCatalogMetadataRowContract: ApiContract<Api.ApiCatalogMetadataRow> = contract.object<Api.ApiCatalogMetadataRow>({
  trackId: { contract: contract.string },
  title: { contract: contract.string },
  version: { contract: contract.string },
  status: { contract: contract.string },
  changes: { contract: contract.array(contract.lazy(() => ApiCatalogMetadataChangeContract)) },
  sharedAlbumTracks: { contract: contract.number },
  originalScore: { contract: contract.nullable(contract.number), optional: true },
  estimatedScore: { contract: contract.nullable(contract.number), optional: true },
  operationId: { contract: contract.nullable(contract.string), optional: true },
  issues: { contract: contract.array(contract.string) },
  canRepairStatus: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogMetadataDtos.cs` */
export const ApiCatalogMetadataSelectionContract: ApiContract<Api.ApiCatalogMetadataSelection> = contract.object<Api.ApiCatalogMetadataSelection>({
  trackId: { contract: contract.string },
  version: { contract: contract.string },
  repairStatus: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export const ApiChangePasswordContract: ApiContract<Api.ApiChangePassword> = contract.object<Api.ApiChangePassword>({
  currentPassword: { contract: contract.string },
  newPassword: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ChartDtos.cs` */
export const ApiChartContract: ApiContract<Api.ApiChart> = contract.object<Api.ApiChart>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  description: { contract: contract.string },
  source: { contract: contract.string },
  computedAtUtc: { contract: contract.string },
  periodStartUtc: { contract: contract.nullable(contract.string), optional: true },
  metric: { contract: contract.string },
  entries: { contract: contract.array(contract.lazy(() => ApiChartEntryContract)) },
  tracks: { contract: contract.array(contract.lazy(() => ApiTrackContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ChartDtos.cs` */
export const ApiChartEntryContract: ApiContract<Api.ApiChartEntry> = contract.object<Api.ApiChartEntry>({
  rank: { contract: contract.number },
  trackId: { contract: contract.string },
  listenerCount: { contract: contract.nullable(contract.number), optional: true },
  playCount: { contract: contract.nullable(contract.number), optional: true },
  favoriteCount: { contract: contract.nullable(contract.number), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ChartDtos.cs` */
export const ApiChartsResponseContract: ApiContract<Api.ApiChartsResponse> = contract.object<Api.ApiChartsResponse>({
  items: { contract: contract.array(contract.lazy(() => ApiChartContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiCollectionDetailContract: ApiContract<Api.ApiCollectionDetail> = contract.object<Api.ApiCollectionDetail>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  description: { contract: contract.nullable(contract.string), optional: true },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  tracks: { contract: contract.array(contract.lazy(() => ApiTrackContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiCollectionSummaryContract: ApiContract<Api.ApiCollectionSummary> = contract.object<Api.ApiCollectionSummary>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  description: { contract: contract.nullable(contract.string), optional: true },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  trackCount: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export const ApiCommentLikeResultContract: ApiContract<Api.ApiCommentLikeResult> = contract.object<Api.ApiCommentLikeResult>({
  likeCount: { contract: contract.number },
  likedByMe: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AdminCatalogMappingsController.cs` */
export const ApiConfirmCatalogMappingContract: ApiContract<Api.ApiConfirmCatalogMapping> = contract.object<Api.ApiConfirmCatalogMapping>({
  trackId: { contract: contract.string },
  trackIdNamespace: { contract: contract.string },
  externalTrackId: { contract: contract.string },
  identifierType: { contract: contract.nullable(contract.string), optional: true },
  reason: { contract: contract.string },
  confirmed: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export const ApiCreateCollectionContract: ApiContract<Api.ApiCreateCollection> = contract.object<Api.ApiCreateCollection>({
  title: { contract: contract.string },
  description: { contract: contract.nullable(contract.string), optional: true },
  trackIds: { contract: contract.array(contract.string) },
  artworkId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export const ApiCreateCommentContract: ApiContract<Api.ApiCreateComment> = contract.object<Api.ApiCreateComment>({
  content: { contract: contract.string },
  parentId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export const ApiCreateInvitationContract: ApiContract<Api.ApiCreateInvitation> = contract.object<Api.ApiCreateInvitation>({
  email: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiCreateLyricContract: ApiContract<Api.ApiCreateLyric> = contract.object<Api.ApiCreateLyric>({
  language: { contract: contract.nullable(contract.string), optional: true },
  format: { contract: contract.nullable(contract.string), optional: true },
  content: { contract: contract.string },
  isDefault: { contract: contract.boolean },
  role: { contract: contract.nullable(contract.string), optional: true },
  translationOfLyricId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiCreatePlaylistContract: ApiContract<Api.ApiCreatePlaylist> = contract.object<Api.ApiCreatePlaylist>({
  name: { contract: contract.nullable(contract.string), optional: true },
  description: { contract: contract.nullable(contract.string), optional: true },
  artworkId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiCreateSongRequestContract: ApiContract<Api.ApiCreateSongRequest> = contract.object<Api.ApiCreateSongRequest>({
  title: { contract: contract.nullable(contract.string), optional: true },
  artistName: { contract: contract.nullable(contract.string), optional: true },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  note: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiCreateSourceDownloadTasksContract: ApiContract<Api.ApiCreateSourceDownloadTasks> = contract.object<Api.ApiCreateSourceDownloadTasks>({
  provider: { contract: contract.nullable(contract.string), optional: true },
  providerTrackIds: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  metadata: { contract: contract.nullable(contract.record(contract.lazy(() => ApiSourceSearchItemContract))), optional: true },
  candidates: { contract: contract.nullable(contract.array(contract.lazy(() => ApiSourceSearchItemContract))), optional: true },
  expectedTrack: { contract: contract.nullable(contract.lazy(() => ApiSourceExpectedTrackContract)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiCreateSourceDownloadTasksResultContract: ApiContract<Api.ApiCreateSourceDownloadTasksResult> = contract.object<Api.ApiCreateSourceDownloadTasksResult>({
  created: { contract: contract.array(contract.lazy(() => ApiExternalDownloadTaskContract)) },
  skippedDuplicates: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export const ApiCurrentUserContract: ApiContract<Api.ApiCurrentUser> = contract.object<Api.ApiCurrentUser>({
  id: { contract: contract.string },
  email: { contract: contract.string },
  displayName: { contract: contract.string },
  roles: { contract: contract.array(contract.string) },
  avatarUrl: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export const ApiDailyRecommendationContract: ApiContract<Api.ApiDailyRecommendation> = contract.object<Api.ApiDailyRecommendation>({
  date: { contract: contract.string },
  personalized: { contract: contract.boolean },
  tracks: { contract: contract.array(contract.lazy(() => ApiTrackContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiEnrichImportItemResultContract: ApiContract<Api.ApiEnrichImportItemResult> = contract.object<Api.ApiEnrichImportItemResult>({
  item: { contract: contract.lazy(() => ApiLibraryImportItemContract) },
  filled: { contract: contract.array(contract.string) },
  diagnosis: { contract: contract.nullable(contract.lazy(() => ApiImportDiagnosisContract)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ExternalChartDtos.cs` */
export const ApiExternalChartContract: ApiContract<Api.ApiExternalChart> = contract.object<Api.ApiExternalChart>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  source: { contract: contract.string },
  sourceUrl: { contract: contract.string },
  updatedAt: { contract: contract.nullable(contract.string), optional: true },
  fetchedAt: { contract: contract.nullable(contract.string), optional: true },
  stale: { contract: contract.boolean },
  status: { contract: contract.string },
  tracks: { contract: contract.array(contract.lazy(() => ApiExternalChartEntryContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ExternalChartDtos.cs` */
export const ApiExternalChartEntryContract: ApiContract<Api.ApiExternalChartEntry> = contract.object<Api.ApiExternalChartEntry>({
  rank: { contract: contract.number },
  sourceTrackId: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  sourceUrl: { contract: contract.string },
  track: { contract: contract.nullable(contract.lazy(() => ApiTrackContract)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ExternalChartDtos.cs` */
export const ApiExternalChartsContract: ApiContract<Api.ApiExternalCharts> = contract.object<Api.ApiExternalCharts>({
  source: { contract: contract.string },
  items: { contract: contract.array(contract.lazy(() => ApiExternalChartContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiExternalDownloadTaskContract: ApiContract<Api.ApiExternalDownloadTask> = contract.object<Api.ApiExternalDownloadTask>({
  id: { contract: contract.string },
  provider: { contract: contract.string },
  providerTrackId: { contract: contract.string },
  title: { contract: contract.nullable(contract.string), optional: true },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  quality: { contract: contract.nullable(contract.string), optional: true },
  license: { contract: contract.nullable(contract.string), optional: true },
  sourcePageUrl: { contract: contract.nullable(contract.string), optional: true },
  coverUrl: { contract: contract.nullable(contract.string), optional: true },
  status: { contract: contract.string },
  autoScore: { contract: contract.nullable(contract.number), optional: true },
  autoPublished: { contract: contract.boolean },
  errorCode: { contract: contract.nullable(contract.string), optional: true },
  errorMessage: { contract: contract.nullable(contract.string), optional: true },
  autoRetryCount: { contract: contract.number },
  nextRetryAtUtc: { contract: contract.nullable(contract.string), optional: true },
  importItemId: { contract: contract.nullable(contract.string), optional: true },
  createdAtUtc: { contract: contract.string },
  updatedAtUtc: { contract: contract.string },
  hasLyrics: { contract: contract.nullable(contract.boolean), optional: true },
  releaseYear: { contract: contract.nullable(contract.number), optional: true },
  attemptErrors: { contract: contract.nullable(contract.array(contract.lazy(() => ApiTaskAttemptErrorContract))), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiExternalDownloadTaskListContract: ApiContract<Api.ApiExternalDownloadTaskList> = contract.object<Api.ApiExternalDownloadTaskList>({
  items: { contract: contract.array(contract.lazy(() => ApiExternalDownloadTaskContract)) },
  total: { contract: contract.number },
  page: { contract: contract.number },
  pageSize: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export const ApiFailedMessageOutboxContract: ApiContract<Api.ApiFailedMessageOutbox> = contract.object<Api.ApiFailedMessageOutbox>({
  id: { contract: contract.string },
  queueName: { contract: contract.string },
  taskId: { contract: contract.string },
  attempts: { contract: contract.number },
  createdAtUtc: { contract: contract.string },
  availableAtUtc: { contract: contract.string },
  lastError: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export const ApiFailedMessageOutboxListContract: ApiContract<Api.ApiFailedMessageOutboxList> = contract.object<Api.ApiFailedMessageOutboxList>({
  items: { contract: contract.array(contract.lazy(() => ApiFailedMessageOutboxContract)) },
  total: { contract: contract.number },
  page: { contract: contract.number },
  pageSize: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export const ApiFeedbackContract: ApiContract<Api.ApiFeedback> = contract.object<Api.ApiFeedback>({
  kind: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export const ApiFollowStatusContract: ApiContract<Api.ApiFollowStatus> = contract.object<Api.ApiFollowStatus>({
  isFollowing: { contract: contract.boolean },
  followersCount: { contract: contract.number },
  followingCount: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ApiResponse.cs` */
export const ApiHealthStatusContract: ApiContract<Api.ApiHealthStatus> = contract.object<Api.ApiHealthStatus>({
  status: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AdminCatalogMappingsController.cs` */
export const ApiHistoricalCatalogMappingCandidateContract: ApiContract<Api.ApiHistoricalCatalogMappingCandidate> = contract.object<Api.ApiHistoricalCatalogMappingCandidate>({
  downloadTaskId: { contract: contract.string },
  trackIdNamespace: { contract: contract.string },
  externalTrackId: { contract: contract.string },
  identifierType: { contract: contract.string },
  candidateTrackId: { contract: contract.string },
  sourceTitle: { contract: contract.nullable(contract.string), optional: true },
  catalogTitle: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportAudioCheckContract: ApiContract<Api.ApiImportAudioCheck> = contract.object<Api.ApiImportAudioCheck>({
  status: { contract: contract.string },
  reason: { contract: contract.nullable(contract.string), optional: true },
  messages: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportDiagnosisContract: ApiContract<Api.ApiImportDiagnosis> = contract.object<Api.ApiImportDiagnosis>({
  localReason: { contract: contract.string },
  audioStatus: { contract: contract.string },
  filled: { contract: contract.array(contract.string) },
  missing: { contract: contract.array(contract.string) },
  skipped: { contract: contract.array(contract.string) },
  sources: { contract: contract.array(contract.string) },
  candidates: { contract: contract.array(contract.string) },
  beforeScore: { contract: contract.nullable(contract.number), optional: true },
  afterScore: { contract: contract.nullable(contract.number), optional: true },
  action: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportMetadataContract: ApiContract<Api.ApiImportMetadata> = contract.object<Api.ApiImportMetadata>({
  title: { contract: contract.nullable(contract.string), optional: true },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  trackNumber: { contract: contract.nullable(contract.number), optional: true },
  discNumber: { contract: contract.nullable(contract.number), optional: true },
  releaseYear: { contract: contract.nullable(contract.number), optional: true },
  genres: { contract: contract.array(contract.string) },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  container: { contract: contract.nullable(contract.string), optional: true },
  codec: { contract: contract.nullable(contract.string), optional: true },
  bitrateKbps: { contract: contract.nullable(contract.number), optional: true },
  artworkAvailable: { contract: contract.boolean },
  lyrics: { contract: contract.nullable(contract.string), optional: true },
  lyricsSource: { contract: contract.nullable(contract.string), optional: true },
  lyricsConfidence: { contract: contract.nullable(contract.number), optional: true },
  releaseDate: { contract: contract.nullable(contract.string), optional: true },
  isrc: { contract: contract.nullable(contract.string), optional: true },
  albumArtists: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  originalGenres: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  fieldAudit: { contract: contract.nullable(contract.array(contract.lazy(() => ApiMetadataFieldAuditContract))), optional: true },
  translatedLyrics: { contract: contract.nullable(contract.string), optional: true },
  translationSource: { contract: contract.nullable(contract.string), optional: true },
  extensionMetadata: { contract: contract.nullable(contract.record(contract.unknown)), optional: true },
  regionCategory: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportPublicationRetryContract: ApiContract<Api.ApiImportPublicationRetry> = contract.object<Api.ApiImportPublicationRetry>({
  attempts: { contract: contract.number },
  maxAttempts: { contract: contract.number },
  disposition: { contract: contract.string },
  reason: { contract: contract.string },
  message: { contract: contract.string },
  nextRetryAtUtc: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportRescoreItemContract: ApiContract<Api.ApiImportRescoreItem> = contract.object<Api.ApiImportRescoreItem>({
  id: { contract: contract.string },
  oldScore: { contract: contract.nullable(contract.number), optional: true },
  newScore: { contract: contract.number },
  policyVersion: { contract: contract.number },
  verificationStatus: { contract: contract.string },
  changed: { contract: contract.boolean },
  reasons: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportRescoreResultContract: ApiContract<Api.ApiImportRescoreResult> = contract.object<Api.ApiImportRescoreResult>({
  items: { contract: contract.array(contract.lazy(() => ApiImportRescoreItemContract)) },
  page: { contract: contract.number },
  pageSize: { contract: contract.number },
  total: { contract: contract.number },
  updated: { contract: contract.number },
  skipped: { contract: contract.number },
  hasMore: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportScoreBreakdownContract: ApiContract<Api.ApiImportScoreBreakdown> = contract.object<Api.ApiImportScoreBreakdown>({
  total: { contract: contract.number },
  title: { contract: contract.lazy(() => ApiScoreSegmentContract) },
  artists: { contract: contract.lazy(() => ApiScoreSegmentContract) },
  album: { contract: contract.lazy(() => ApiScoreSegmentContract) },
  duration: { contract: contract.lazy(() => ApiScoreSegmentContract) },
  region: { contract: contract.lazy(() => ApiScoreSegmentContract) },
  lyrics: { contract: contract.lazy(() => ApiScoreSegmentContract) },
  releaseYear: { contract: contract.nullable(contract.lazy(() => ApiScoreSegmentContract)), optional: true },
  artwork: { contract: contract.nullable(contract.lazy(() => ApiScoreSegmentContract)), optional: true },
  policyVersion: { contract: contract.number },
  policyId: { contract: contract.nullable(contract.string), optional: true },
  verificationStatus: { contract: contract.nullable(contract.string), optional: true },
  scoredAt: { contract: contract.nullable(contract.string), optional: true },
  isCurrent: { contract: contract.boolean },
  audioCheck: { contract: contract.nullable(contract.lazy(() => ApiImportAudioCheckContract)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportSourceFileContract: ApiContract<Api.ApiImportSourceFile> = contract.object<Api.ApiImportSourceFile>({
  displayName: { contract: contract.string },
  sizeBytes: { contract: contract.number },
  container: { contract: contract.nullable(contract.string), optional: true },
  codec: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiImportTranscodeContract: ApiContract<Api.ApiImportTranscode> = contract.object<Api.ApiImportTranscode>({
  status: { contract: contract.nullable(contract.string), optional: true },
  outputFormat: { contract: contract.nullable(contract.string), optional: true },
  bitrateKbps: { contract: contract.nullable(contract.number), optional: true },
  errorCode: { contract: contract.nullable(contract.string), optional: true },
  errorMessage: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export const ApiInvitationCodeContract: ApiContract<Api.ApiInvitationCode> = contract.object<Api.ApiInvitationCode>({
  code: { contract: contract.string },
  invitation: { contract: contract.lazy(() => ApiInvitationContract) },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/InvitationController.cs` */
export const ApiInvitationContract: ApiContract<Api.ApiInvitation> = contract.object<Api.ApiInvitation>({
  id: { contract: contract.string },
  email: { contract: contract.nullable(contract.string), optional: true },
  status: { contract: contract.string },
  createdAt: { contract: contract.string },
  expiresAt: { contract: contract.string },
  sentAt: { contract: contract.nullable(contract.string), optional: true },
  redeemedAt: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export const ApiInvitationValidationContract: ApiContract<Api.ApiInvitationValidation> = contract.object<Api.ApiInvitationValidation>({
  email: { contract: contract.string },
  channel: { contract: contract.string },
  expiresAt: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiLibraryImportBatchContract: ApiContract<Api.ApiLibraryImportBatch> = contract.object<Api.ApiLibraryImportBatch>({
  id: { contract: contract.string },
  status: { contract: contract.string },
  items: { contract: contract.array(contract.lazy(() => ApiLibraryImportItemContract)) },
  createdAt: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiLibraryImportItemContract: ApiContract<Api.ApiLibraryImportItem> = contract.object<Api.ApiLibraryImportItem>({
  id: { contract: contract.string },
  status: { contract: contract.string },
  sourceFile: { contract: contract.lazy(() => ApiImportSourceFileContract) },
  metadata: { contract: contract.lazy(() => ApiImportMetadataContract) },
  transcode: { contract: contract.lazy(() => ApiImportTranscodeContract) },
  warnings: { contract: contract.array(contract.string) },
  createdAt: { contract: contract.string },
  updatedAt: { contract: contract.string },
  songRequestId: { contract: contract.nullable(contract.string), optional: true },
  songRequestMatch: { contract: contract.nullable(contract.lazy(() => ApiSongRequestMatchContract)), optional: true },
  autoScore: { contract: contract.nullable(contract.number), optional: true },
  autoPublished: { contract: contract.boolean },
  scoreBreakdown: { contract: contract.nullable(contract.lazy(() => ApiImportScoreBreakdownContract)), optional: true },
  publicationRetry: { contract: contract.nullable(contract.lazy(() => ApiImportPublicationRetryContract)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiLibraryImportItemWithUploaderContract: ApiContract<Api.ApiLibraryImportItemWithUploader> = contract.object<Api.ApiLibraryImportItemWithUploader>({
  item: { contract: contract.lazy(() => ApiLibraryImportItemContract) },
  uploadedByUserId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export function ApiLibraryWorkflowPageContract<T>(contractT: ApiContract<T>): ApiContract<Api.ApiLibraryWorkflowPage<T>> {
  return contract.object<Api.ApiLibraryWorkflowPage<T>>({
    items: { contract: contract.array(contractT) },
    page: { contract: contract.number },
    pageSize: { contract: contract.number },
    total: { contract: contract.number },
  })
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export const ApiLibraryWorkflowResolveRequestContract: ApiContract<Api.ApiLibraryWorkflowResolveRequest> = contract.object<Api.ApiLibraryWorkflowResolveRequest>({
  decision: { contract: contract.string },
  reason: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export const ApiLibraryWorkflowReviewContract: ApiContract<Api.ApiLibraryWorkflowReview> = contract.object<Api.ApiLibraryWorkflowReview>({
  id: { contract: contract.string },
  kind: { contract: contract.string },
  status: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  originalContainer: { contract: contract.nullable(contract.string), optional: true },
  originalCodec: { contract: contract.nullable(contract.string), optional: true },
  originalBitrateKbps: { contract: contract.nullable(contract.number), optional: true },
  sampleRateHz: { contract: contract.nullable(contract.number), optional: true },
  bitsPerSample: { contract: contract.nullable(contract.number), optional: true },
  channels: { contract: contract.nullable(contract.number), optional: true },
  codecProfile: { contract: contract.nullable(contract.string), optional: true },
  expiresAtUtc: { contract: contract.string },
  sourceTrackId: { contract: contract.nullable(contract.string), optional: true },
  existingTrackId: { contract: contract.nullable(contract.string), optional: true },
  existingTrackTitle: { contract: contract.nullable(contract.string), optional: true },
  existingTrackArtists: { contract: contract.array(contract.string) },
  existingCodec: { contract: contract.nullable(contract.string), optional: true },
  existingBitrateKbps: { contract: contract.nullable(contract.number), optional: true },
  reviewReason: { contract: contract.string },
  resolutionReason: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export const ApiLibraryWorkflowSettingsContract: ApiContract<Api.ApiLibraryWorkflowSettings> = contract.object<Api.ApiLibraryWorkflowSettings>({
  privateReviewDays: { contract: contract.number },
  publicReviewDays: { contract: contract.number },
  recycleDays: { contract: contract.number },
  reminderHours: { contract: contract.number },
  mp3MinimumKbps: { contract: contract.number },
  aacLcMinimumKbps: { contract: contract.number },
  opusMinimumKbps: { contract: contract.number },
  vorbisMinimumKbps: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export const ApiLibraryWorkflowTrackContract: ApiContract<Api.ApiLibraryWorkflowTrack> = contract.object<Api.ApiLibraryWorkflowTrack>({
  trackId: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  isPublic: { contract: contract.boolean },
  addedAtUtc: { contract: contract.string },
  recycleExpiresAtUtc: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export const ApiListeningHistoryItemContract: ApiContract<Api.ApiListeningHistoryItem> = contract.object<Api.ApiListeningHistoryItem>({
  track: { contract: contract.lazy(() => ApiTrackContract) },
  lastPlayedAtUtc: { contract: contract.string },
  playCount: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export const ApiLoginAuditItemContract: ApiContract<Api.ApiLoginAuditItem> = contract.object<Api.ApiLoginAuditItem>({
  id: { contract: contract.string },
  login: { contract: contract.string },
  userId: { contract: contract.nullable(contract.string), optional: true },
  result: { contract: contract.string },
  reason: { contract: contract.string },
  ip: { contract: contract.string },
  clientType: { contract: contract.nullable(contract.string), optional: true },
  deviceInfo: { contract: contract.nullable(contract.string), optional: true },
  createdAtUtc: { contract: contract.string },
  clientPlatform: { contract: contract.nullable(contract.string), optional: true },
  publicIpv4: { contract: contract.nullable(contract.string), optional: true },
  localIpv4: { contract: contract.nullable(contract.string), optional: true },
  directIp: { contract: contract.nullable(contract.string), optional: true },
  directIpStatus: { contract: contract.nullable(contract.string), optional: true },
  directIpCheckedAtUtc: { contract: contract.nullable(contract.string), optional: true },
  directIpReason: { contract: contract.nullable(contract.string), optional: true },
  localIpv4Status: { contract: contract.nullable(contract.string), optional: true },
  localIpv4CheckedAtUtc: { contract: contract.nullable(contract.string), optional: true },
  localIpv4Reason: { contract: contract.nullable(contract.string), optional: true },
  localIpv4Source: { contract: contract.nullable(contract.string), optional: true },
  localIpv4s: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export const ApiLoginContract: ApiContract<Api.ApiLogin> = contract.object<Api.ApiLogin>({
  email: { contract: contract.nullable(contract.string), optional: true },
  username: { contract: contract.nullable(contract.string), optional: true },
  password: { contract: contract.string },
  clientType: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiLyricContract: ApiContract<Api.ApiLyric> = contract.object<Api.ApiLyric>({
  id: { contract: contract.string },
  trackId: { contract: contract.string },
  language: { contract: contract.nullable(contract.string), optional: true },
  format: { contract: contract.string },
  content: { contract: contract.string },
  isDefault: { contract: contract.boolean },
  updatedAtUtc: { contract: contract.string },
  role: { contract: contract.string },
  translationOfLyricId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export const ApiMessageDeadLetterContract: ApiContract<Api.ApiMessageDeadLetter> = contract.object<Api.ApiMessageDeadLetter>({
  id: { contract: contract.string },
  queueName: { contract: contract.string },
  taskId: { contract: contract.nullable(contract.string), optional: true },
  bodyBase64: { contract: contract.string },
  failureReason: { contract: contract.string },
  failedAtUtc: { contract: contract.string },
  replayCount: { contract: contract.number },
  lastReplayAtUtc: { contract: contract.nullable(contract.string), optional: true },
  replayedAtUtc: { contract: contract.nullable(contract.string), optional: true },
  replayOutboxId: { contract: contract.nullable(contract.string), optional: true },
  replayLeaseUntilUtc: { contract: contract.nullable(contract.string), optional: true },
  lastReplayError: { contract: contract.nullable(contract.string), optional: true },
  canReplay: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageDeadLetterDtos.cs` */
export const ApiMessageDeadLetterListContract: ApiContract<Api.ApiMessageDeadLetterList> = contract.object<Api.ApiMessageDeadLetterList>({
  items: { contract: contract.array(contract.lazy(() => ApiMessageDeadLetterContract)) },
  total: { contract: contract.number },
  page: { contract: contract.number },
  pageSize: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export const ApiMessageQueueStatusContract: ApiContract<Api.ApiMessageQueueStatus> = contract.object<Api.ApiMessageQueueStatus>({
  name: { contract: contract.string },
  role: { contract: contract.string },
  state: { contract: contract.string },
  messagesReady: { contract: contract.number },
  messagesUnacknowledged: { contract: contract.number },
  consumers: { contract: contract.number },
  prefetch: { contract: contract.number },
  concurrency: { contract: contract.number },
  mode: { contract: contract.string },
  publishRate: { contract: contract.nullable(contract.number), optional: true },
  deliverRate: { contract: contract.nullable(contract.number), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export const ApiMessageQueueTaskContract: ApiContract<Api.ApiMessageQueueTask> = contract.object<Api.ApiMessageQueueTask>({
  id: { contract: contract.string },
  queueName: { contract: contract.string },
  state: { contract: contract.string },
  status: { contract: contract.string },
  title: { contract: contract.nullable(contract.string), optional: true },
  artistsJson: { contract: contract.nullable(contract.string), optional: true },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  originalFileName: { contract: contract.nullable(contract.string), optional: true },
  provider: { contract: contract.nullable(contract.string), optional: true },
  providerTrackId: { contract: contract.nullable(contract.string), optional: true },
  sourcePageUrl: { contract: contract.nullable(contract.string), optional: true },
  fileSizeBytes: { contract: contract.nullable(contract.number), optional: true },
  container: { contract: contract.nullable(contract.string), optional: true },
  codec: { contract: contract.nullable(contract.string), optional: true },
  bitrateKbps: { contract: contract.nullable(contract.number), optional: true },
  retryCount: { contract: contract.number },
  nextRetryAtUtc: { contract: contract.nullable(contract.string), optional: true },
  errorCode: { contract: contract.nullable(contract.string), optional: true },
  errorMessage: { contract: contract.nullable(contract.string), optional: true },
  detailsJson: { contract: contract.string },
  createdAtUtc: { contract: contract.string },
  updatedAtUtc: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export const ApiMessageQueueTaskListContract: ApiContract<Api.ApiMessageQueueTaskList> = contract.object<Api.ApiMessageQueueTaskList>({
  queueName: { contract: contract.string },
  state: { contract: contract.string },
  total: { contract: contract.number },
  page: { contract: contract.number },
  limit: { contract: contract.number },
  items: { contract: contract.array(contract.lazy(() => ApiMessageQueueTaskContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MetadataAuditDtos.cs` */
export const ApiMetadataFieldAuditContract: ApiContract<Api.ApiMetadataFieldAudit> = contract.object<Api.ApiMetadataFieldAudit>({
  field: { contract: contract.string },
  valueJson: { contract: contract.nullable(contract.string), optional: true },
  source: { contract: contract.string },
  sourceId: { contract: contract.nullable(contract.string), optional: true },
  observedAtUtc: { contract: contract.string },
  manualLocked: { contract: contract.boolean },
  candidateJson: { contract: contract.nullable(contract.string), optional: true },
  candidateSource: { contract: contract.nullable(contract.string), optional: true },
  reason: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiMusicHomeContract: ApiContract<Api.ApiMusicHome> = contract.object<Api.ApiMusicHome>({
  featured: { contract: contract.nullable(contract.lazy(() => ApiTrackContract)), optional: true },
  collections: { contract: contract.array(contract.lazy(() => ApiCollectionSummaryContract)) },
  recentlyAdded: { contract: contract.lazy(() => ApiPageResultContract(contract.lazy(() => ApiTrackContract))) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NeteaseAccountDtos.cs` */
export const ApiNeteaseAccountStatusContract: ApiContract<Api.ApiNeteaseAccountStatus> = contract.object<Api.ApiNeteaseAccountStatus>({
  configured: { contract: contract.boolean },
  authenticated: { contract: contract.boolean },
  userId: { contract: contract.nullable(contract.string), optional: true },
  nickname: { contract: contract.nullable(contract.string), optional: true },
  avatarUrl: { contract: contract.nullable(contract.string), optional: true },
  message: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NeteaseAccountDtos.cs` */
export const ApiNeteaseQrLoginContract: ApiContract<Api.ApiNeteaseQrLogin> = contract.object<Api.ApiNeteaseQrLogin>({
  key: { contract: contract.string },
  qrImage: { contract: contract.string },
  qrUrl: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NeteaseAccountDtos.cs` */
export const ApiNeteaseQrLoginStatusContract: ApiContract<Api.ApiNeteaseQrLoginStatus> = contract.object<Api.ApiNeteaseQrLoginStatus>({
  status: { contract: contract.string },
  message: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NotificationDtos.cs` */
export const ApiNotificationContract: ApiContract<Api.ApiNotification> = contract.object<Api.ApiNotification>({
  id: { contract: contract.string },
  kind: { contract: contract.string },
  title: { contract: contract.string },
  body: { contract: contract.nullable(contract.string), optional: true },
  linkUrl: { contract: contract.nullable(contract.string), optional: true },
  resourceType: { contract: contract.nullable(contract.string), optional: true },
  resourceId: { contract: contract.nullable(contract.string), optional: true },
  isRead: { contract: contract.boolean },
  createdAt: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminUserDtos.cs` */
export const ApiOperationAuditItemContract: ApiContract<Api.ApiOperationAuditItem> = contract.object<Api.ApiOperationAuditItem>({
  id: { contract: contract.string },
  actorUserId: { contract: contract.string },
  actorName: { contract: contract.nullable(contract.string), optional: true },
  action: { contract: contract.string },
  resourceType: { contract: contract.string },
  resourceId: { contract: contract.string },
  resourceName: { contract: contract.nullable(contract.string), optional: true },
  detailsJson: { contract: contract.nullable(contract.string), optional: true },
  ip: { contract: contract.nullable(contract.string), optional: true },
  clientType: { contract: contract.nullable(contract.string), optional: true },
  deviceInfo: { contract: contract.nullable(contract.string), optional: true },
  createdAtUtc: { contract: contract.string },
  clientPlatform: { contract: contract.nullable(contract.string), optional: true },
  publicIpv4: { contract: contract.nullable(contract.string), optional: true },
  localIpv4: { contract: contract.nullable(contract.string), optional: true },
  directIp: { contract: contract.nullable(contract.string), optional: true },
  directIpStatus: { contract: contract.nullable(contract.string), optional: true },
  directIpCheckedAtUtc: { contract: contract.nullable(contract.string), optional: true },
  directIpReason: { contract: contract.nullable(contract.string), optional: true },
  localIpv4Status: { contract: contract.nullable(contract.string), optional: true },
  localIpv4CheckedAtUtc: { contract: contract.nullable(contract.string), optional: true },
  localIpv4Reason: { contract: contract.nullable(contract.string), optional: true },
  localIpv4Source: { contract: contract.nullable(contract.string), optional: true },
  localIpv4s: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export function ApiPageResultContract<T>(contractT: ApiContract<T>): ApiContract<Api.ApiPageResult<T>> {
  return contract.object<Api.ApiPageResult<T>>({
    items: { contract: contract.array(contractT) },
    page: { contract: contract.number },
    pageSize: { contract: contract.number },
    total: { contract: contract.number },
  })
}

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export const ApiPlayEventContract: ApiContract<Api.ApiPlayEvent> = contract.object<Api.ApiPlayEvent>({
  trackId: { contract: contract.string },
  eventType: { contract: contract.string },
  positionMs: { contract: contract.nullable(contract.number), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiPlaylistDetailContract: ApiContract<Api.ApiPlaylistDetail> = contract.object<Api.ApiPlaylistDetail>({
  id: { contract: contract.string },
  name: { contract: contract.string },
  description: { contract: contract.nullable(contract.string), optional: true },
  tracks: { contract: contract.array(contract.lazy(() => ApiTrackContract)) },
  updatedAt: { contract: contract.string },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  pendingTracks: { contract: contract.nullable(contract.array(contract.lazy(() => ApiPlaylistPendingTrackContract))), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export const ApiPlaylistDownloadQueueContract: ApiContract<Api.ApiPlaylistDownloadQueue> = contract.object<Api.ApiPlaylistDownloadQueue>({
  total: { contract: contract.number },
  matched: { contract: contract.number },
  queued: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export const ApiPlaylistImportParseRequestContract: ApiContract<Api.ApiPlaylistImportParseRequest> = contract.object<Api.ApiPlaylistImportParseRequest>({
  url: { contract: contract.nullable(contract.string), optional: true },
  selectedIndices: { contract: contract.nullable(contract.array(contract.number)), optional: true },
  snapshotId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export const ApiPlaylistImportParseResponseContract: ApiContract<Api.ApiPlaylistImportParseResponse> = contract.object<Api.ApiPlaylistImportParseResponse>({
  platform: { contract: contract.string },
  name: { contract: contract.string },
  coverUrl: { contract: contract.nullable(contract.string), optional: true },
  total: { contract: contract.number },
  tracks: { contract: contract.array(contract.lazy(() => ApiPlaylistImportPreviewTrackContract)) },
  snapshotId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export const ApiPlaylistImportPreviewTrackContract: ApiContract<Api.ApiPlaylistImportPreviewTrack> = contract.object<Api.ApiPlaylistImportPreviewTrack>({
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  matched: { contract: contract.boolean },
  matchedTrackId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/PlaylistImportProgressDtos.cs` */
export const ApiPlaylistImportProgressContract: ApiContract<Api.ApiPlaylistImportProgress> = contract.object<Api.ApiPlaylistImportProgress>({
  playlistId: { contract: contract.string },
  originalCount: { contract: contract.nullable(contract.number), optional: true },
  linkedCount: { contract: contract.number },
  pendingCount: { contract: contract.number },
  originalSnapshotJson: { contract: contract.nullable(contract.string), optional: true },
  items: { contract: contract.array(contract.lazy(() => ApiPlaylistImportProgressItemContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/PlaylistImportProgressDtos.cs` */
export const ApiPlaylistImportProgressItemContract: ApiContract<Api.ApiPlaylistImportProgressItem> = contract.object<Api.ApiPlaylistImportProgressItem>({
  position: { contract: contract.number },
  title: { contract: contract.string },
  sourcePlatform: { contract: contract.string },
  sourceTrackId: { contract: contract.nullable(contract.string), optional: true },
  sourceUrl: { contract: contract.nullable(contract.string), optional: true },
  status: { contract: contract.string },
  downloadTaskId: { contract: contract.nullable(contract.string), optional: true },
  downloadStatus: { contract: contract.nullable(contract.string), optional: true },
  importItemId: { contract: contract.nullable(contract.string), optional: true },
  importStatus: { contract: contract.nullable(contract.string), optional: true },
  errorCode: { contract: contract.nullable(contract.string), optional: true },
  errorMessage: { contract: contract.nullable(contract.string), optional: true },
  searchDiagnosticsJson: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export const ApiPlaylistImportRequestContract: ApiContract<Api.ApiPlaylistImportRequest> = contract.object<Api.ApiPlaylistImportRequest>({
  url: { contract: contract.nullable(contract.string), optional: true },
  name: { contract: contract.nullable(contract.string), optional: true },
  downloadMissing: { contract: contract.nullable(contract.boolean), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export const ApiPlaylistImportResponseContract: ApiContract<Api.ApiPlaylistImportResponse> = contract.object<Api.ApiPlaylistImportResponse>({
  playlistId: { contract: contract.string },
  total: { contract: contract.number },
  matched: { contract: contract.number },
  pending: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiPlaylistPendingTrackContract: ApiContract<Api.ApiPlaylistPendingTrack> = contract.object<Api.ApiPlaylistPendingTrack>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  coverUrl: { contract: contract.nullable(contract.string), optional: true },
  sortOrder: { contract: contract.number },
  status: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/PlaylistImportController.cs` */
export const ApiPlaylistRematchContract: ApiContract<Api.ApiPlaylistRematch> = contract.object<Api.ApiPlaylistRematch>({
  playlistId: { contract: contract.string },
  total: { contract: contract.number },
  promoted: { contract: contract.number },
  retried: { contract: contract.number },
  noSource: { contract: contract.number },
  unchanged: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/PlaylistShareDtos.cs` */
export const ApiPlaylistShareContract: ApiContract<Api.ApiPlaylistShare> = contract.object<Api.ApiPlaylistShare>({
  playlistId: { contract: contract.string },
  shareToken: { contract: contract.string },
  sharePath: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiPlaylistSummaryContract: ApiContract<Api.ApiPlaylistSummary> = contract.object<Api.ApiPlaylistSummary>({
  id: { contract: contract.string },
  name: { contract: contract.string },
  description: { contract: contract.nullable(contract.string), optional: true },
  trackCount: { contract: contract.number },
  updatedAt: { contract: contract.string },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiPrecheckMatchContract: ApiContract<Api.ApiPrecheckMatch> = contract.object<Api.ApiPrecheckMatch>({
  trackId: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  isPublic: { contract: contract.boolean },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryWorkflowDtos.cs` */
export const ApiPrivateOriginalStorageContract: ApiContract<Api.ApiPrivateOriginalStorage> = contract.object<Api.ApiPrivateOriginalStorage>({
  usedBytes: { contract: contract.number },
  limitBytes: { contract: contract.number },
  remainingBytes: { contract: contract.nullable(contract.number), optional: true },
  originalCount: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiPublishImportItemResultContract: ApiContract<Api.ApiPublishImportItemResult> = contract.object<Api.ApiPublishImportItemResult>({
  trackId: { contract: contract.string },
  status: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiQueuedUploadContract: ApiContract<Api.ApiQueuedUpload> = contract.object<Api.ApiQueuedUpload>({
  itemId: { contract: contract.string },
  displayName: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export const ApiRecommendationStrategyAdminContract: ApiContract<Api.ApiRecommendationStrategyAdmin> = contract.object<Api.ApiRecommendationStrategyAdmin>({
  active: { contract: contract.lazy(() => ApiRecommendationStrategyValuesContract) },
  scheduled: { contract: contract.nullable(contract.lazy(() => ApiRecommendationStrategyValuesContract)), optional: true },
  scheduledEffectiveDate: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export const ApiRecommendationStrategyValuesContract: ApiContract<Api.ApiRecommendationStrategyValues> = contract.object<Api.ApiRecommendationStrategyValues>({
  dailyTrackCount: { contract: contract.number },
  artistAffinityWeight: { contract: contract.number },
  playCountWeight: { contract: contract.number },
  playCountCap: { contract: contract.number },
  skipPenalty: { contract: contract.number },
  favoriteBoost: { contract: contract.number },
  likeBoost: { contract: contract.number },
  dislikePenalty: { contract: contract.number },
  nonRepeatDays: { contract: contract.number },
  recentRecommendationPenalty: { contract: contract.number },
  newTrackBoostDays: { contract: contract.number },
  newTrackBoostMax: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiReferencedTrackContract: ApiContract<Api.ApiReferencedTrack> = contract.object<Api.ApiReferencedTrack>({
  trackId: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export const ApiRefreshTokenContract: ApiContract<Api.ApiRefreshToken> = contract.object<Api.ApiRefreshToken>({
  refreshToken: { contract: contract.nullable(contract.string), optional: true },
  clientType: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export const ApiRegisterContract: ApiContract<Api.ApiRegister> = contract.object<Api.ApiRegister>({
  invitationToken: { contract: contract.nullable(contract.string), optional: true },
  password: { contract: contract.string },
  displayName: { contract: contract.string },
  email: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiRejectedUploadContract: ApiContract<Api.ApiRejectedUpload> = contract.object<Api.ApiRejectedUpload>({
  displayName: { contract: contract.string },
  reason: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiReopenSongRequestContract: ApiContract<Api.ApiReopenSongRequest> = contract.object<Api.ApiReopenSongRequest>({
  reason: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export const ApiReplaceCollectionTracksContract: ApiContract<Api.ApiReplaceCollectionTracks> = contract.object<Api.ApiReplaceCollectionTracks>({
  trackIds: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiRescoreImportItemsContract: ApiContract<Api.ApiRescoreImportItems> = contract.object<Api.ApiRescoreImportItems>({
  dryRun: { contract: contract.boolean },
  page: { contract: contract.number },
  pageSize: { contract: contract.number },
  includePublished: { contract: contract.boolean },
  itemIds: { contract: contract.nullable(contract.array(contract.string)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AdminCatalogMappingsController.cs` */
export const ApiRevokeCatalogMappingContract: ApiContract<Api.ApiRevokeCatalogMapping> = contract.object<Api.ApiRevokeCatalogMapping>({
  reason: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiScoreSegmentContract: ApiContract<Api.ApiScoreSegment> = contract.object<Api.ApiScoreSegment>({
  score: { contract: contract.number },
  maxScore: { contract: contract.number },
  reason: { contract: contract.string },
  status: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiSongRequestContract: ApiContract<Api.ApiSongRequest> = contract.object<Api.ApiSongRequest>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  artistName: { contract: contract.string },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  status: { contract: contract.string },
  voteCount: { contract: contract.number },
  myVote: { contract: contract.boolean },
  matchedTrackId: { contract: contract.nullable(contract.string), optional: true },
  createdAt: { contract: contract.string },
  updatedAt: { contract: contract.string },
  createdByMe: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiSongRequestMatchContract: ApiContract<Api.ApiSongRequestMatch> = contract.object<Api.ApiSongRequestMatch>({
  kind: { contract: contract.string },
  trackDisplay: { contract: contract.string },
  requestDisplay: { contract: contract.string },
  blocking: { contract: contract.boolean },
  message: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiSongRequestTimelineItemContract: ApiContract<Api.ApiSongRequestTimelineItem> = contract.object<Api.ApiSongRequestTimelineItem>({
  id: { contract: contract.string },
  kind: { contract: contract.string },
  fromStatus: { contract: contract.nullable(contract.string), optional: true },
  toStatus: { contract: contract.nullable(contract.string), optional: true },
  actorKind: { contract: contract.string },
  note: { contract: contract.nullable(contract.string), optional: true },
  createdAt: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiSourceDownloadRetryCandidateContract: ApiContract<Api.ApiSourceDownloadRetryCandidate> = contract.object<Api.ApiSourceDownloadRetryCandidate>({
  provider: { contract: contract.string },
  providerTrackId: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiSourceDownloadRetryContract: ApiContract<Api.ApiSourceDownloadRetry> = contract.object<Api.ApiSourceDownloadRetry>({
  expectedUpdatedAtUtc: { contract: contract.string },
  candidate: { contract: contract.nullable(contract.lazy(() => ApiSourceDownloadRetryCandidateContract)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiSourceExpectedTrackContract: ApiContract<Api.ApiSourceExpectedTrack> = contract.object<Api.ApiSourceExpectedTrack>({
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export const ApiSourceMetadataFieldContract: ApiContract<Api.ApiSourceMetadataField> = contract.object<Api.ApiSourceMetadataField>({
  field: { contract: contract.string },
  search: { contract: contract.lazy(() => ApiSourceMetadataFieldOriginContract) },
  detail: { contract: contract.lazy(() => ApiSourceMetadataFieldOriginContract) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export const ApiSourceMetadataFieldOriginContract: ApiContract<Api.ApiSourceMetadataFieldOrigin> = contract.object<Api.ApiSourceMetadataFieldOrigin>({
  supported: { contract: contract.boolean },
  source: { contract: contract.string },
  meaning: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export const ApiSourceProviderAbilityContract: ApiContract<Api.ApiSourceProviderAbility> = contract.object<Api.ApiSourceProviderAbility>({
  implemented: { contract: contract.boolean },
  enabled: { contract: contract.boolean },
  status: { contract: contract.string },
  evidence: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceProviderDtos.cs` */
export const ApiSourceProviderContract: ApiContract<Api.ApiSourceProvider> = contract.object<Api.ApiSourceProvider>({
  provider: { contract: contract.string },
  priority: { contract: contract.number },
  enabled: { contract: contract.boolean },
  disabledReason: { contract: contract.nullable(contract.string), optional: true },
  metadata: { contract: contract.lazy(() => ApiSourceProviderAbilityContract) },
  search: { contract: contract.lazy(() => ApiSourceProviderAbilityContract) },
  download: { contract: contract.lazy(() => ApiSourceProviderAbilityContract) },
  metadataFields: { contract: contract.array(contract.lazy(() => ApiSourceMetadataFieldContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiSourceProviderErrorContract: ApiContract<Api.ApiSourceProviderError> = contract.object<Api.ApiSourceProviderError>({
  provider: { contract: contract.string },
  message: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiSourceSearchItemContract: ApiContract<Api.ApiSourceSearchItem> = contract.object<Api.ApiSourceSearchItem>({
  provider: { contract: contract.string },
  providerTrackId: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  genres: { contract: contract.array(contract.string) },
  coverUrl: { contract: contract.nullable(contract.string), optional: true },
  sourcePageUrl: { contract: contract.nullable(contract.string), optional: true },
  license: { contract: contract.nullable(contract.string), optional: true },
  quality: { contract: contract.string },
  isLosslessAvailable: { contract: contract.boolean },
  releaseYear: { contract: contract.nullable(contract.number), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiSourceSearchContract: ApiContract<Api.ApiSourceSearch> = contract.object<Api.ApiSourceSearch>({
  results: { contract: contract.array(contract.lazy(() => ApiSourceSearchItemContract)) },
  providerErrors: { contract: contract.array(contract.lazy(() => ApiSourceProviderErrorContract)) },
  filteredCount: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export const ApiStorageAuditContract: ApiContract<Api.ApiStorageAudit> = contract.object<Api.ApiStorageAudit>({
  referencedFileCount: { contract: contract.number },
  trackCount: { contract: contract.number },
  diskFileCount: { contract: contract.number },
  missingFileCount: { contract: contract.number },
  orphanFileCount: { contract: contract.number },
  reclaimableBytes: { contract: contract.number },
  emptyDirectoryCount: { contract: contract.number },
  orphans: { contract: contract.array(contract.lazy(() => ApiStorageOrphanFileContract)) },
  missing: { contract: contract.array(contract.lazy(() => ApiStorageMissingFileContract)) },
  emptyDirectories: { contract: contract.array(contract.string) },
  groups: { contract: contract.array(contract.lazy(() => ApiStorageFileGroupContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export const ApiStorageCleanupContract: ApiContract<Api.ApiStorageCleanup> = contract.object<Api.ApiStorageCleanup>({
  deletedOrphanCount: { contract: contract.number },
  deletedBytes: { contract: contract.number },
  removedEmptyDirectoryCount: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export const ApiStorageFileGroupContract: ApiContract<Api.ApiStorageFileGroup> = contract.object<Api.ApiStorageFileGroup>({
  trackId: { contract: contract.nullable(contract.string), optional: true },
  title: { contract: contract.string },
  artists: { contract: contract.nullable(contract.string), optional: true },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  isPublished: { contract: contract.boolean },
  totalBytes: { contract: contract.number },
  files: { contract: contract.array(contract.lazy(() => ApiStorageGroupFileContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export const ApiStorageFileRefContract: ApiContract<Api.ApiStorageFileRef> = contract.object<Api.ApiStorageFileRef>({
  storageKey: { contract: contract.string },
  sizeBytes: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export const ApiStorageGroupFileContract: ApiContract<Api.ApiStorageGroupFile> = contract.object<Api.ApiStorageGroupFile>({
  storageKey: { contract: contract.string },
  sizeBytes: { contract: contract.number },
  kind: { contract: contract.string },
  role: { contract: contract.string },
  detail: { contract: contract.nullable(contract.string), optional: true },
  onDisk: { contract: contract.boolean },
  isPublished: { contract: contract.nullable(contract.boolean), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export const ApiStorageMissingFileContract: ApiContract<Api.ApiStorageMissingFile> = contract.object<Api.ApiStorageMissingFile>({
  storageKey: { contract: contract.string },
  kind: { contract: contract.string },
  referencedBy: { contract: contract.array(contract.string) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export const ApiStorageOrphanFileContract: ApiContract<Api.ApiStorageOrphanFile> = contract.object<Api.ApiStorageOrphanFile>({
  storageKey: { contract: contract.string },
  sizeBytes: { contract: contract.number },
  kind: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiSwitchSourceRequestContract: ApiContract<Api.ApiSwitchSourceRequest> = contract.object<Api.ApiSwitchSourceRequest>({
  provider: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiSwitchSourceResponseContract: ApiContract<Api.ApiSwitchSourceResponse> = contract.object<Api.ApiSwitchSourceResponse>({
  newTaskId: { contract: contract.string },
  newProvider: { contract: contract.string },
  newProviderTrackId: { contract: contract.string },
  title: { contract: contract.nullable(contract.string), optional: true },
  artists: { contract: contract.array(contract.string) },
  autoMatched: { contract: contract.boolean },
  message: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiSystemCapabilitiesContract: ApiContract<Api.ApiSystemCapabilities> = contract.object<Api.ApiSystemCapabilities>({
  anonymousPlayback: { contract: contract.boolean },
  userCollections: { contract: contract.boolean },
  songRequests: { contract: contract.boolean },
  adminLibraryImport: { contract: contract.boolean },
  manualReview: { contract: contract.boolean },
  editorialCollections: { contract: contract.boolean },
  listeningEvents: { contract: contract.boolean },
  personalizedRecommendations: { contract: contract.boolean },
  serverTranscoding: { contract: contract.boolean },
  userUploads: { contract: contract.boolean },
  allowedFormats: { contract: contract.array(contract.string) },
  maxUploadSizeBytes: { contract: contract.nullable(contract.number), optional: true },
  minimumPasswordStrength: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiTaskAttemptDiagnosticsContract: ApiContract<Api.ApiTaskAttemptDiagnostics> = contract.object<Api.ApiTaskAttemptDiagnostics>({
  resolvedCandidates: { contract: contract.number },
  qualityFilteredCandidates: { contract: contract.number },
  downloadAttempts: { contract: contract.number },
  audioRejectedCandidates: { contract: contract.number },
  resolutionErrors: { contract: contract.number },
  downloadErrors: { contract: contract.number },
  resolution: { contract: contract.nullable(contract.array(contract.lazy(() => ApiTaskResolutionDiagnosticContract))), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiTaskAttemptErrorContract: ApiContract<Api.ApiTaskAttemptError> = contract.object<Api.ApiTaskAttemptError>({
  provider: { contract: contract.string },
  attemptIndex: { contract: contract.number },
  errorCode: { contract: contract.nullable(contract.string), optional: true },
  message: { contract: contract.nullable(contract.string), optional: true },
  reasonCode: { contract: contract.nullable(contract.string), optional: true },
  stage: { contract: contract.nullable(contract.string), optional: true },
  diagnostics: { contract: contract.nullable(contract.lazy(() => ApiTaskAttemptDiagnosticsContract)), optional: true },
  fallbackDiscoveryAttempted: { contract: contract.boolean },
  fallbackDiscoveryOutcome: { contract: contract.nullable(contract.string), optional: true },
  fallbackCandidatesFound: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiTaskResolutionDiagnosticContract: ApiContract<Api.ApiTaskResolutionDiagnostic> = contract.object<Api.ApiTaskResolutionDiagnostic>({
  stage: { contract: contract.string },
  code: { contract: contract.string },
  httpStatus: { contract: contract.nullable(contract.number), optional: true },
  candidateCount: { contract: contract.nullable(contract.number), optional: true },
  resolverId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export const ApiTrackCommentContract: ApiContract<Api.ApiTrackComment> = contract.object<Api.ApiTrackComment>({
  id: { contract: contract.string },
  trackId: { contract: contract.string },
  userId: { contract: contract.string },
  userName: { contract: contract.string },
  parentId: { contract: contract.nullable(contract.string), optional: true },
  content: { contract: contract.string },
  createdAtUtc: { contract: contract.string },
  replies: { contract: contract.nullable(contract.array(contract.lazy(() => ApiTrackCommentContract))), optional: true },
  likeCount: { contract: contract.number },
  likedByMe: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/StorageDtos.cs` */
export const ApiTrackDeleteResultContract: ApiContract<Api.ApiTrackDeleteResult> = contract.object<Api.ApiTrackDeleteResult>({
  trackId: { contract: contract.string },
  title: { contract: contract.string },
  deletedFileCount: { contract: contract.number },
  deletedBytes: { contract: contract.number },
  artworkDeleted: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiTrackContract: ApiContract<Api.ApiTrack> = contract.object<Api.ApiTrack>({
  id: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.lazy(() => ApiArtistSummaryContract)) },
  album: { contract: contract.nullable(contract.lazy(() => ApiAlbumSummaryContract)), optional: true },
  trackNumber: { contract: contract.nullable(contract.number), optional: true },
  discNumber: { contract: contract.nullable(contract.number), optional: true },
  releaseYear: { contract: contract.nullable(contract.number), optional: true },
  genres: { contract: contract.array(contract.string) },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  audio: { contract: contract.nullable(contract.lazy(() => ApiAudioContract)), optional: true },
  releaseDate: { contract: contract.nullable(contract.string), optional: true },
  isrc: { contract: contract.nullable(contract.string), optional: true },
  albumArtists: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  originalGenres: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  extensionMetadata: { contract: contract.nullable(contract.record(contract.unknown)), optional: true },
  regionCategory: { contract: contract.nullable(contract.string), optional: true },
  missingCoreMetadata: { contract: contract.nullable(contract.array(contract.string)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiUnmatchedTrackContract: ApiContract<Api.ApiUnmatchedTrack> = contract.object<Api.ApiUnmatchedTrack>({
  id: { contract: contract.string },
  origin: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  sourcePlatform: { contract: contract.nullable(contract.string), optional: true },
  playlistName: { contract: contract.nullable(contract.string), optional: true },
  status: { contract: contract.string },
  reason: { contract: contract.string },
  createdAtUtc: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SourceDownloadDtos.cs` */
export const ApiUnmatchedTrackListContract: ApiContract<Api.ApiUnmatchedTrackList> = contract.object<Api.ApiUnmatchedTrackList>({
  items: { contract: contract.array(contract.lazy(() => ApiUnmatchedTrackContract)) },
  total: { contract: contract.number },
  page: { contract: contract.number },
  pageSize: { contract: contract.number },
  noSource: { contract: contract.number },
  taskFailed: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/NotificationDtos.cs` */
export const ApiUnreadNotificationCountContract: ApiContract<Api.ApiUnreadNotificationCount> = contract.object<Api.ApiUnreadNotificationCount>({
  count: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export const ApiUpdateAdminAlbumContract: ApiContract<Api.ApiUpdateAdminAlbum> = contract.object<Api.ApiUpdateAdminAlbum>({
  title: { contract: contract.nullable(contract.string), optional: true },
  artists: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  releaseYear: { contract: contract.nullable(contract.number), optional: true },
  artworkId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export const ApiUpdateAdminArtistContract: ApiContract<Api.ApiUpdateAdminArtist> = contract.object<Api.ApiUpdateAdminArtist>({
  name: { contract: contract.nullable(contract.string), optional: true },
  biography: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/AdminPlaylistDtos.cs` */
export const ApiUpdateAdminPlaylistContract: ApiContract<Api.ApiUpdateAdminPlaylist> = contract.object<Api.ApiUpdateAdminPlaylist>({
  name: { contract: contract.nullable(contract.string), optional: true },
  description: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CatalogManagementController.cs` */
export const ApiUpdateAdminTrackContract: ApiContract<Api.ApiUpdateAdminTrack> = contract.object<Api.ApiUpdateAdminTrack>({
  title: { contract: contract.nullable(contract.string), optional: true },
  artists: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  albumId: { contract: contract.nullable(contract.string), optional: true },
  trackNumber: { contract: contract.nullable(contract.number), optional: true },
  discNumber: { contract: contract.nullable(contract.number), optional: true },
  releaseYear: { contract: contract.nullable(contract.number), optional: true },
  genres: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  artworkId: { contract: contract.nullable(contract.string), optional: true },
  extensionMetadata: { contract: contract.nullable(contract.record(contract.unknown)), optional: true },
  regionCategory: { contract: contract.nullable(contract.string), optional: true },
  clearTrackNumber: { contract: contract.nullable(contract.boolean), optional: true },
  clearDiscNumber: { contract: contract.nullable(contract.boolean), optional: true },
  clearReleaseYear: { contract: contract.nullable(contract.boolean), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/CollectionManagementController.cs` */
export const ApiUpdateCollectionContract: ApiContract<Api.ApiUpdateCollection> = contract.object<Api.ApiUpdateCollection>({
  title: { contract: contract.nullable(contract.string), optional: true },
  description: { contract: contract.nullable(contract.string), optional: true },
  isPublished: { contract: contract.nullable(contract.boolean), optional: true },
  artworkId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export const ApiUpdateDisplayNameContract: ApiContract<Api.ApiUpdateDisplayName> = contract.object<Api.ApiUpdateDisplayName>({
  displayName: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiUpdateImportItemContract: ApiContract<Api.ApiUpdateImportItem> = contract.object<Api.ApiUpdateImportItem>({
  title: { contract: contract.nullable(contract.string), optional: true },
  artists: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  trackNumber: { contract: contract.nullable(contract.number), optional: true },
  discNumber: { contract: contract.nullable(contract.number), optional: true },
  releaseYear: { contract: contract.nullable(contract.number), optional: true },
  genres: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  lyrics: { contract: contract.nullable(contract.string), optional: true },
  songRequestId: { contract: contract.nullable(contract.string), optional: true },
  releaseDate: { contract: contract.nullable(contract.string), optional: true },
  isrc: { contract: contract.nullable(contract.string), optional: true },
  albumArtists: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  originalGenres: { contract: contract.nullable(contract.array(contract.string)), optional: true },
  translatedLyrics: { contract: contract.nullable(contract.string), optional: true },
  extensionMetadata: { contract: contract.nullable(contract.record(contract.unknown)), optional: true },
  regionCategory: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/CatalogDtos.cs` */
export const ApiUpdateLyricContract: ApiContract<Api.ApiUpdateLyric> = contract.object<Api.ApiUpdateLyric>({
  language: { contract: contract.nullable(contract.string), optional: true },
  format: { contract: contract.nullable(contract.string), optional: true },
  content: { contract: contract.nullable(contract.string), optional: true },
  isDefault: { contract: contract.nullable(contract.boolean), optional: true },
  role: { contract: contract.nullable(contract.string), optional: true },
  translationOfLyricId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiUpdatePlaylistContract: ApiContract<Api.ApiUpdatePlaylist> = contract.object<Api.ApiUpdatePlaylist>({
  name: { contract: contract.nullable(contract.string), optional: true },
  description: { contract: contract.nullable(contract.string), optional: true },
  artworkId: { contract: contract.nullable(contract.string), optional: true },
  clearArtwork: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/MessageQueueDtos.cs` */
export const ApiUpdateRecommendationStrategyContract: ApiContract<Api.ApiUpdateRecommendationStrategy> = contract.object<Api.ApiUpdateRecommendationStrategy>({
  dailyTrackCount: { contract: contract.number },
  artistAffinityWeight: { contract: contract.number },
  playCountWeight: { contract: contract.number },
  playCountCap: { contract: contract.number },
  skipPenalty: { contract: contract.number },
  favoriteBoost: { contract: contract.number },
  likeBoost: { contract: contract.number },
  dislikePenalty: { contract: contract.number },
  nonRepeatDays: { contract: contract.number },
  recentRecommendationPenalty: { contract: contract.number },
  newTrackBoostDays: { contract: contract.number },
  newTrackBoostMax: { contract: contract.number },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserLibraryDtos.cs` */
export const ApiUpdateSongRequestContract: ApiContract<Api.ApiUpdateSongRequest> = contract.object<Api.ApiUpdateSongRequest>({
  status: { contract: contract.nullable(contract.string), optional: true },
  adminNote: { contract: contract.nullable(contract.string), optional: true },
  matchedTrackId: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export const ApiUpdateUserThemeContract: ApiContract<Api.ApiUpdateUserTheme> = contract.object<Api.ApiUpdateUserTheme>({
  accent: { contract: contract.nullable(contract.string), optional: true },
  accent2: { contract: contract.nullable(contract.string), optional: true },
  accent3: { contract: contract.nullable(contract.string), optional: true },
  maskOpacity: { contract: contract.number },
  enabled: { contract: contract.boolean },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiUploadPrecheckFileContract: ApiContract<Api.ApiUploadPrecheckFile> = contract.object<Api.ApiUploadPrecheckFile>({
  fileName: { contract: contract.string },
  sizeBytes: { contract: contract.nullable(contract.number), optional: true },
  title: { contract: contract.nullable(contract.string), optional: true },
  artist: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiUploadPrecheckRequestContract: ApiContract<Api.ApiUploadPrecheckRequest> = contract.object<Api.ApiUploadPrecheckRequest>({
  files: { contract: contract.array(contract.lazy(() => ApiUploadPrecheckFileContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiUploadPrecheckResponseContract: ApiContract<Api.ApiUploadPrecheckResponse> = contract.object<Api.ApiUploadPrecheckResponse>({
  results: { contract: contract.array(contract.lazy(() => ApiUploadPrecheckResultContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiUploadPrecheckResultContract: ApiContract<Api.ApiUploadPrecheckResult> = contract.object<Api.ApiUploadPrecheckResult>({
  fileName: { contract: contract.string },
  match: { contract: contract.nullable(contract.lazy(() => ApiPrecheckMatchContract)), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ListeningDtos.cs` */
export const ApiUserFeedbackContract: ApiContract<Api.ApiUserFeedback> = contract.object<Api.ApiUserFeedback>({
  trackId: { contract: contract.string },
  kind: { contract: contract.string },
  updatedAtUtc: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiUserLibraryItemContract: ApiContract<Api.ApiUserLibraryItem> = contract.object<Api.ApiUserLibraryItem>({
  trackId: { contract: contract.string },
  title: { contract: contract.string },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string), optional: true },
  durationMs: { contract: contract.nullable(contract.number), optional: true },
  artworkUrl: { contract: contract.nullable(contract.string), optional: true },
  isPublic: { contract: contract.boolean },
  addedAtUtc: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/SocialDtos.cs` */
export const ApiUserSummaryContract: ApiContract<Api.ApiUserSummary> = contract.object<Api.ApiUserSummary>({
  id: { contract: contract.string },
  displayName: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/ProfileDtos.cs` */
export const ApiUserThemeContract: ApiContract<Api.ApiUserTheme> = contract.object<Api.ApiUserTheme>({
  accent: { contract: contract.nullable(contract.string), optional: true },
  accent2: { contract: contract.nullable(contract.string), optional: true },
  accent3: { contract: contract.nullable(contract.string), optional: true },
  maskOpacity: { contract: contract.number },
  enabled: { contract: contract.boolean },
  wallpaperUrl: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiUserUploadBatchContract: ApiContract<Api.ApiUserUploadBatch> = contract.object<Api.ApiUserUploadBatch>({
  id: { contract: contract.string },
  status: { contract: contract.string },
  items: { contract: contract.array(contract.lazy(() => ApiUserUploadItemContract)) },
  createdAt: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiUserUploadItemContract: ApiContract<Api.ApiUserUploadItem> = contract.object<Api.ApiUserUploadItem>({
  itemId: { contract: contract.string },
  displayName: { contract: contract.string },
  status: { contract: contract.string },
  trackId: { contract: contract.nullable(contract.string), optional: true },
  errorCode: { contract: contract.nullable(contract.string), optional: true },
  errorMessage: { contract: contract.nullable(contract.string), optional: true },
  updatedAt: { contract: contract.string },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/UserUploadDtos.cs` */
export const ApiUserUploadResponseContract: ApiContract<Api.ApiUserUploadResponse> = contract.object<Api.ApiUserUploadResponse>({
  batchId: { contract: contract.nullable(contract.string), optional: true },
  referenced: { contract: contract.array(contract.lazy(() => ApiReferencedTrackContract)) },
  queued: { contract: contract.array(contract.lazy(() => ApiQueuedUploadContract)) },
  rejected: { contract: contract.array(contract.lazy(() => ApiRejectedUploadContract)) },
})

/** 来源：`ShineMusicApi/ShineMusic.Api/Controllers/AuthController.cs` */
export const ApiValidateInvitationContract: ApiContract<Api.ApiValidateInvitation> = contract.object<Api.ApiValidateInvitation>({
  invitationToken: { contract: contract.nullable(contract.string), optional: true },
})

/** 来源：`ShineMusicApi/ShineMusic.Model/Contracts/LibraryImportDtos.cs` */
export const ApiVerifyImportScoreContract: ApiContract<Api.ApiVerifyImportScore> = contract.object<Api.ApiVerifyImportScore>({
  fields: { contract: contract.array(contract.string) },
  reason: { contract: contract.nullable(contract.string), optional: true },
  expectedUpdatedAt: { contract: contract.nullable(contract.string), optional: true },
})
