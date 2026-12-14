/** Explicit contracts for the App's import review response models. */
import {
  ApiImportDiagnosisContract, ApiImportPublicationRetryContract, ApiImportScoreBreakdownContract,
  contract, stringEnumContract,
} from './api-contracts'
import type {
  BulkReviewItemResult, BulkReviewResult, EnrichResult, ImportMetadata, ImportSourceFile,
  ImportTranscode, LibraryImportBatch, LibraryImportItem, SongRequestMatch,
} from './admin-import'

const SourceFileContract = contract.object<ImportSourceFile>({
  displayName: { contract: contract.string },
  sizeBytes: { contract: contract.number },
  container: { contract: contract.nullable(contract.string) },
  codec: { contract: contract.nullable(contract.string) },
})
const MetadataContract = contract.object<ImportMetadata>({
  title: { contract: contract.nullable(contract.string) },
  artists: { contract: contract.array(contract.string) },
  albumTitle: { contract: contract.nullable(contract.string) },
  trackNumber: { contract: contract.nullable(contract.number) },
  discNumber: { contract: contract.nullable(contract.number) },
  releaseYear: { contract: contract.nullable(contract.number) },
  genres: { contract: contract.array(contract.string) },
  durationMs: { contract: contract.nullable(contract.number) },
  container: { contract: contract.nullable(contract.string) },
  codec: { contract: contract.nullable(contract.string) },
  bitrateKbps: { contract: contract.nullable(contract.number) },
  artworkAvailable: { contract: contract.boolean },
  lyrics: { contract: contract.nullable(contract.string) },
  translatedLyrics: { contract: contract.nullable(contract.string), optional: true },
  translationSource: { contract: contract.nullable(contract.string), optional: true },
  lyricsSource: { contract: contract.nullable(contract.string) },
  lyricsConfidence: { contract: contract.nullable(contract.number) },
  // Extension metadata is the backend DTO's explicitly arbitrary JSON map.
  extensionMetadata: { contract: contract.nullable(contract.record(contract.unknown)), optional: true },
  regionCategory: { contract: contract.nullable(contract.string), optional: true },
})
const TranscodeContract = contract.object<ImportTranscode>({
  status: { contract: contract.nullable(contract.string) },
  outputFormat: { contract: contract.nullable(contract.string) },
  bitrateKbps: { contract: contract.nullable(contract.number) },
  errorCode: { contract: contract.nullable(contract.string) },
})
const SongRequestMatchContract = contract.object<SongRequestMatch>({
  kind: { contract: stringEnumContract(['match', 'fuzzy', 'mismatch'] as const) },
  trackDisplay: { contract: contract.string },
  requestDisplay: { contract: contract.string },
  blocking: { contract: contract.boolean },
  message: { contract: contract.string },
})
export const LibraryImportItemContract = contract.object<LibraryImportItem>({
  id: { contract: contract.string },
  status: { contract: contract.string },
  sourceFile: { contract: SourceFileContract },
  metadata: { contract: MetadataContract },
  transcode: { contract: TranscodeContract },
  warnings: { contract: contract.array(contract.string) },
  createdAt: { contract: contract.string },
  updatedAt: { contract: contract.string },
  songRequestId: { contract: contract.nullable(contract.string) },
  songRequestMatch: { contract: contract.nullable(SongRequestMatchContract) },
  autoScore: { contract: contract.nullable(contract.number), optional: true },
  autoPublished: { contract: contract.boolean, optional: true },
  publicationRetry: { contract: contract.nullable(ApiImportPublicationRetryContract), optional: true },
  scoreBreakdown: { contract: contract.nullable(ApiImportScoreBreakdownContract), optional: true },
})
export const LibraryImportBatchContract = contract.object<LibraryImportBatch>({
  id: { contract: contract.string },
  status: { contract: contract.string },
  items: { contract: contract.array(LibraryImportItemContract) },
  createdAt: { contract: contract.string },
})
export const PublishImportItemContract = contract.object<{ trackId: string; status: string }>({
  trackId: { contract: contract.string },
  status: { contract: contract.string },
})
export const EnrichImportItemContract = contract.object<EnrichResult>({
  item: { contract: LibraryImportItemContract },
  filled: { contract: contract.array(contract.string) },
  diagnosis: { contract: contract.nullable(ApiImportDiagnosisContract), optional: true },
})
const BulkReviewItemContract = contract.object<BulkReviewItemResult>({
  itemId: { contract: contract.string },
  displayName: { contract: contract.string },
  success: { contract: contract.boolean },
  error: { contract: contract.nullable(contract.string) },
})
export const BulkReviewResultContract = contract.object<BulkReviewResult>({
  total: { contract: contract.number },
  success: { contract: contract.number },
  results: { contract: contract.array(BulkReviewItemContract) },
})
