using ShineMusic.Model.Entities;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>Serializes and applies the shared terminal-state rule for import batches.</summary>
internal static class ImportBatchSettlement
{
    private const int LockNamespace = 0x534D5344;

    private static readonly HashSet<string> TerminalStatuses =
    [
        LibraryImportItemStatuses.PendingReview,
        LibraryImportItemStatuses.ReadyToPublish,
        LibraryImportItemStatuses.PendingPublication,
        LibraryImportItemStatuses.Published,
        LibraryImportItemStatuses.Rejected,
        LibraryImportItemStatuses.IdentityRejected,
        LibraryImportItemStatuses.ProcessingFailed
    ];

    private static readonly HashSet<string> ErrorStatuses =
    [
        LibraryImportItemStatuses.Rejected,
        LibraryImportItemStatuses.IdentityRejected,
        LibraryImportItemStatuses.ProcessingFailed
    ];

    internal static async Task UpdateAsync(ISqlSugarClient db, Guid batchId, CancellationToken cancellationToken)
    {
        var ownsTransaction = db.Ado.Transaction is null;
        if (ownsTransaction) await db.Ado.BeginTranAsync();

        try
        {
            // Acquire this before reading item states. A writer that waited here must
            // read the preceding writer's committed state, never settle from an old snapshot.
            await db.Ado.ExecuteCommandAsync(
                $"SELECT pg_advisory_xact_lock({LockNamespace}, hashtext(@identity))",
                new { identity = $"import-batch-settlement:{batchId:N}" }, cancellationToken);

            var statuses = await db.Queryable<LibraryImportItem>()
                .Where(item => item.BatchId == batchId)
                .Select(item => item.Status)
                .ToListAsync(cancellationToken);

            if (statuses.Count > 0 && statuses.All(TerminalStatuses.Contains))
            {
                var hasErrors = statuses.Any(ErrorStatuses.Contains);
                await db.Ado.ExecuteCommandAsync("""
                    UPDATE library_import_batches
                    SET status = @status,
                        completed_at_utc = COALESCE(completed_at_utc, @completedAtUtc)
                    WHERE id = @batchId
                    """,
                    new { status = hasErrors ? LibraryImportStatuses.CompletedWithErrors : LibraryImportStatuses.Completed,
                        completedAtUtc = DateTime.UtcNow, batchId }, cancellationToken);
            }

            if (ownsTransaction) await db.Ado.CommitTranAsync();
        }
        catch
        {
            if (ownsTransaction) await db.Ado.RollbackTranAsync();
            throw;
        }
    }
}
