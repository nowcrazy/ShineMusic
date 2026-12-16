using System.Reflection;
using ShineMusic.Model.Entities;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

/// <summary>Verifies that every import entry reaches the same batch outcome regardless of completion order.</summary>
public sealed class ImportBatchSettlementIntegrityTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;

    public ImportBatchSettlementIntegrityTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables<LibraryImportBatch, LibraryImportItem>();
    }

    [Theory]
    [InlineData(LibraryImportItemStatuses.IdentityRejected, LibraryImportItemStatuses.PendingReview)]
    [InlineData(LibraryImportItemStatuses.PendingReview, LibraryImportItemStatuses.IdentityRejected)]
    [InlineData(LibraryImportItemStatuses.ProcessingFailed, LibraryImportItemStatuses.Published)]
    public async Task Identity_rejection_and_other_terminal_items_settle_consistently(string first, string second)
    {
        var batch = await SeedBatchAsync(first, second);

        await ImportPublishService.UpdateBatchStatusAsync(db, batch.Id, default);

        var settled = db.Queryable<LibraryImportBatch>().Single(row => row.Id == batch.Id);
        Assert.Equal(LibraryImportStatuses.CompletedWithErrors, settled.Status);
        Assert.NotNull(settled.CompletedAtUtc);
    }

    [Fact]
    public async Task Repeated_and_concurrent_settlement_preserves_the_error_result_and_completion_time()
    {
        var batch = await SeedBatchAsync(LibraryImportItemStatuses.IdentityRejected, LibraryImportItemStatuses.PendingReview);
        using var first = database.CreateClient();
        using var second = database.CreateClient();

        await Task.WhenAll(
            ImportPublishService.UpdateBatchStatusAsync(first, batch.Id, default),
            ImportPublishService.UpdateBatchStatusAsync(second, batch.Id, default));
        var settled = db.Queryable<LibraryImportBatch>().Single(row => row.Id == batch.Id);
        var completedAt = settled.CompletedAtUtc;

        await ImportPublishService.UpdateBatchStatusAsync(db, batch.Id, default);

        settled = db.Queryable<LibraryImportBatch>().Single(row => row.Id == batch.Id);
        Assert.Equal(LibraryImportStatuses.CompletedWithErrors, settled.Status);
        Assert.Equal(completedAt, settled.CompletedAtUtc);
    }

    [Fact]
    public async Task Nonterminal_item_keeps_batch_processing_even_when_another_item_was_identity_rejected()
    {
        var batch = await SeedBatchAsync(LibraryImportItemStatuses.IdentityRejected, LibraryImportItemStatuses.Uploaded);
        await db.Updateable<LibraryImportBatch>()
            .SetColumns(row => row.Status == LibraryImportStatuses.Processing)
            .Where(row => row.Id == batch.Id)
            .ExecuteCommandAsync();

        await ImportPublishService.UpdateBatchStatusAsync(db, batch.Id, default);

        var unchanged = db.Queryable<LibraryImportBatch>().Single(row => row.Id == batch.Id);
        Assert.Equal(LibraryImportStatuses.Processing, unchanged.Status);
        Assert.Null(unchanged.CompletedAtUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Identity_rejection_and_job_completion_settle_in_either_operation_order(bool rejectionFirst)
    {
        var batch = await SeedBatchAsync(LibraryImportItemStatuses.Uploaded, LibraryImportItemStatuses.Uploaded);
        var items = db.Queryable<LibraryImportItem>().Where(item => item.BatchId == batch.Id)
            .OrderBy(item => item.DisplayName).ToList();
        await MarkBatchProcessingAsync(batch.Id);

        async Task RejectIdentityAsync()
        {
            await SetItemStatusAsync(db, items[0].Id, LibraryImportItemStatuses.IdentityRejected);
            // Identity rejection uses the publication/admin settlement entry point.
            await ImportPublishService.UpdateBatchStatusAsync(db, batch.Id, default);
        }

        async Task CompleteJobAsync()
        {
            await SetItemStatusAsync(db, items[1].Id, LibraryImportItemStatuses.PendingReview);
            await SettleFromJobAsync(db, batch.Id);
        }

        if (rejectionFirst) await RejectIdentityAsync();
        else await CompleteJobAsync();
        var processing = db.Queryable<LibraryImportBatch>().Single(row => row.Id == batch.Id);
        Assert.Equal(LibraryImportStatuses.Processing, processing.Status);
        Assert.Null(processing.CompletedAtUtc);

        if (rejectionFirst) await CompleteJobAsync();
        else await RejectIdentityAsync();
        var settled = db.Queryable<LibraryImportBatch>().Single(row => row.Id == batch.Id);
        Assert.Equal(LibraryImportStatuses.CompletedWithErrors, settled.Status);
        Assert.NotNull(settled.CompletedAtUtc);

        await SettleFromJobAsync(db, batch.Id);
        await ImportPublishService.UpdateBatchStatusAsync(db, batch.Id, default);
        var retried = db.Queryable<LibraryImportBatch>().Single(row => row.Id == batch.Id);
        Assert.Equal(settled.Status, retried.Status);
        Assert.Equal(settled.CompletedAtUtc, retried.CompletedAtUtc);
    }

    [Fact]
    public async Task Concurrent_item_completions_settle_when_identity_rejection_commits_before_the_job()
    {
        var batch = await SeedBatchAsync(LibraryImportItemStatuses.Uploaded, LibraryImportItemStatuses.Uploaded);
        var items = db.Queryable<LibraryImportItem>().Where(item => item.BatchId == batch.Id)
            .OrderBy(item => item.DisplayName).ToList();
        await MarkBatchProcessingAsync(batch.Id);
        using var rejectionDb = database.CreateClient();
        using var jobDb = database.CreateClient();
        var bothWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejectionCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writesRemaining = 2;

        async Task CompleteAsync(SqlSugarClient client, Guid itemId, string status, bool job)
        {
            await client.Ado.BeginTranAsync();
            try
            {
                await SetItemStatusAsync(client, itemId, status);
                if (Interlocked.Decrement(ref writesRemaining) == 0) bothWritten.TrySetResult();
                await bothWritten.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (job)
                {
                    // The job transaction already wrote its item before rejection committed.
                    // Its later settlement query must still see that committed rejection.
                    await rejectionCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await SettleFromJobAsync(client, batch.Id);
                }
                else
                {
                    await ImportPublishService.UpdateBatchStatusAsync(client, batch.Id, default);
                }
                await client.Ado.CommitTranAsync();
                if (!job) rejectionCommitted.TrySetResult();
            }
            catch (Exception exception)
            {
                bothWritten.TrySetException(exception);
                rejectionCommitted.TrySetException(exception);
                await client.Ado.RollbackTranAsync();
                throw;
            }
        }

        await Task.WhenAll(
            CompleteAsync(rejectionDb, items[0].Id, LibraryImportItemStatuses.IdentityRejected, job: false),
            CompleteAsync(jobDb, items[1].Id, LibraryImportItemStatuses.PendingReview, job: true));

        var settled = db.Queryable<LibraryImportBatch>().Single(row => row.Id == batch.Id);
        Assert.Equal(LibraryImportStatuses.CompletedWithErrors, settled.Status);
        Assert.NotNull(settled.CompletedAtUtc);
    }

    private Task MarkBatchProcessingAsync(Guid batchId) => db.Updateable<LibraryImportBatch>()
        .SetColumns(batch => batch.Status == LibraryImportStatuses.Processing)
        .Where(batch => batch.Id == batchId).ExecuteCommandAsync();

    private static Task SetItemStatusAsync(ISqlSugarClient client, Guid itemId, string status) =>
        client.Updateable<LibraryImportItem>().SetColumns(item => item.Status == status)
            .Where(item => item.Id == itemId).ExecuteCommandAsync();

    private static Task SettleFromJobAsync(ISqlSugarClient client, Guid batchId)
    {
        // Keep this regression runnable against the original private instance entry
        // point as well as its shared static replacement, so red exercises the bug.
        var method = typeof(LibraryImportJob).GetMethod("UpdateBatchStatusAsync",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
        Assert.NotNull(method);
        if (method.IsStatic) return (Task)method.Invoke(null, [client, batchId, CancellationToken.None])!;
        var job = new LibraryImportJob(client, null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, null!);
        return (Task)method.Invoke(job, [batchId, CancellationToken.None])!;
    }

    private async Task<LibraryImportBatch> SeedBatchAsync(string firstStatus, string secondStatus)
    {
        var batch = new LibraryImportBatch { CreatedByUserId = Guid.NewGuid() };
        await db.Insertable(batch).ExecuteCommandAsync();
        await db.Insertable(new[]
        {
            Item(batch.Id, firstStatus, "one"),
            Item(batch.Id, secondStatus, "two")
        }).ExecuteCommandAsync();
        return batch;
    }

    private static LibraryImportItem Item(Guid batchId, string status, string name) => new()
    {
        BatchId = batchId,
        Status = status,
        DisplayName = name + ".mp3",
        SourceStorageKey = "uploads/" + name,
        ContentHash = name,
        SizeBytes = 1
    };

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
