using System.Security.Cryptography;
using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Ports;
using ShineMusic.Repository.Persistence;
using ShineMusic.Service.Messaging;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>Uploads are staged before opening a transaction so concurrent retries only wait on database work.</summary>
public static class LibraryUploadSubmission
{
    public enum Outcome { Created, Replayed, KeyConflict, BatchUnavailable, RequestNotFound, DuplicateAudio }
    public sealed record Result(Outcome Status, LibraryImportBatch? Batch = null, IReadOnlyList<Guid>? OutboxIds = null);

    /// <summary>Ignore multipart boundaries and generated storage paths. Reuse the streaming audio hashes.</summary>
    public static async Task<string> FingerprintAsync(ImportStagingService.StagedResult staged,
        Guid? songRequestId, CancellationToken cancellationToken)
    {
        var files = new List<object>();
        var audioIndex = 0;
        foreach (var file in staged.Form.Files)
        {
            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            string digest;
            if (extension is ".lrc" or ".txt")
            {
                await using var stream = file.OpenReadStream();
                digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            }
            else
            {
                digest = staged.Audio[audioIndex++].ContentHash;
            }
            files.Add(new { file.FileName, file.Length, digest });
        }
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { songRequestId, files })));
    }

    /// <summary>The caller commits only Created. All other outcomes roll back, releasing any new key.</summary>
    public static async Task<Result> SaveInTransactionAsync(ISqlSugarClient db, AdminAuditContext actor,
        ImportStagingService.StagedResult staged, Guid? songRequestId, Guid? requestKey, string? fingerprint,
        CancellationToken cancellationToken)
    {
        if (db.Ado.Transaction is null)
            throw new InvalidOperationException("An upload receipt must share the batch transaction.");

        if (requestKey is Guid key)
        {
            ArgumentException.ThrowIfNullOrEmpty(fingerprint);
            var ownerId = actor.ActorUserId;
            // PostgreSQL waits for any other writer of this key. After commit a fresh READ COMMITTED
            // statement sees its batch; after rollback this request becomes the writer.
            var inserted = await db.Ado.ExecuteCommandAsync("""
                INSERT INTO library_upload_receipts (owner_id, request_key, fingerprint, batch_id, created_at_utc)
                VALUES (@ownerId, @key, @fingerprint, @batchId, now())
                ON CONFLICT (owner_id, request_key) DO NOTHING
                """, new { ownerId, key, fingerprint, batchId = staged.BatchId }, cancellationToken);
            if (inserted == 0)
            {
                var receipt = await db.Queryable<LibraryUploadReceipt>()
                    .FirstAsync(row => row.OwnerId == ownerId && row.RequestKey == key, cancellationToken);
                if (receipt is null || receipt.Fingerprint != fingerprint) return new(Outcome.KeyConflict);
                var previous = await db.Queryable<LibraryImportBatch>()
                    .FirstAsync(row => row.Id == receipt.BatchId && row.CreatedByUserId == ownerId, cancellationToken);
                if (previous is null) return new(Outcome.BatchUnavailable);
                previous.Items = await db.Queryable<LibraryImportItem>()
                    .Where(item => item.BatchId == previous.Id && !item.IsDeleted && !item.IsUserUpload)
                    .ToListAsync(cancellationToken);
                return previous.Items.Count == 0 ? new(Outcome.BatchUnavailable) : new(Outcome.Replayed, previous);
            }
        }

        if (songRequestId.HasValue && !await db.Queryable<SongRequestRecord>()
                .AnyAsync(request => request.Id == songRequestId.Value, cancellationToken))
            return new(Outcome.RequestNotFound);

        var hashes = staged.Audio.Select(file => file.ContentHash).ToList();
        if (hashes.Distinct(StringComparer.Ordinal).Count() != hashes.Count ||
            await db.Queryable<MediaAsset>().AnyAsync(asset => hashes.Contains(asset.ContentHash), cancellationToken) ||
            await db.Queryable<LibraryImportItem>().AnyAsync(item => hashes.Contains(item.ContentHash) &&
                item.Status != LibraryImportItemStatuses.Rejected && item.Status != LibraryImportItemStatuses.ProcessingFailed,
                cancellationToken))
            return new(Outcome.DuplicateAudio);

        var batch = new LibraryImportBatch
        {
            Id = staged.BatchId,
            CreatedByUserId = actor.ActorUserId,
            Items = staged.Audio.Select(file => new LibraryImportItem
            {
                Id = file.ItemId,
                BatchId = staged.BatchId,
                DisplayName = file.DisplayName,
                SourceStorageKey = file.StorageKey,
                ContentHash = file.ContentHash,
                SizeBytes = file.SizeBytes,
                SongRequestId = songRequestId
            }).ToList()
        };
        await db.Insertable(batch).ExecuteCommandAsync(cancellationToken);
        await db.Insertable(batch.Items.ToList()).ExecuteCommandAsync(cancellationToken);
        var outboxIds = new List<Guid>();
        foreach (var file in staged.Audio)
            outboxIds.Add(await MessageOutbox.EnqueueAsync(db, QueueNames.Imports, file.ItemId, cancellationToken));
        AdminAuditWriter.Add(actor, db, "library_import.created", "import_batch", batch.Id, new { itemCount = batch.Items.Count });
        return new(Outcome.Created, batch, outboxIds);
    }
}
