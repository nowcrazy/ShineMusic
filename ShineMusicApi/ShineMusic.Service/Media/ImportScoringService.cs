using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using SqlSugar;

namespace ShineMusic.Service;

/// <summary>Versioned score previews and fenced updates; scoring never advances the import workflow.</summary>
public sealed class ImportScoringService(ISqlSugarClient db, IOptions<SourceDownloadOptions> options)
{
    public Task<LibraryImportItem> FindAsync(Guid itemId, CancellationToken ct) =>
        db.Queryable<LibraryImportItem>().FirstAsync(row => row.Id == itemId && !row.IsDeleted, ct);

    public async Task<SourceScoreResult> EvaluateAsync(LibraryImportItem item, CancellationToken ct)
    {
        var task = item.SourceProvider is null ? null : await db.Queryable<ExternalDownloadTask>()
            .FirstAsync(row => row.ImportItemId == item.Id, ct);
        return ImportScoringPolicy.Evaluate(item, options.Value.ScoreWeights,
            SourceScoreCalculator.EvaluateTaskIdentity(item, task));
    }

    public async Task<ImportRescoreResultDto> RescoreAsync(RescoreImportItemsRequest request, CancellationToken ct)
    {
        var query = db.Queryable<LibraryImportItem>()
            .Where(item => !item.IsDeleted && item.TranscodeStatus == "succeeded");
        if (!request.IncludePublished) query = query.Where(item => item.Status != LibraryImportItemStatuses.Published);
        if (request.ItemIds is not null)
        {
            var ids = request.ItemIds.Distinct().ToArray();
            query = query.Where(item => ids.Contains(item.Id));
        }
        var total = await query.CountAsync(ct);
        var offset = request.ItemIds is null ? (request.Page - 1) * request.PageSize : 0;
        var rows = await query.OrderBy(item => item.Id).Skip(offset)
            .Take(request.PageSize).ToListAsync(ct);
        var results = new List<ImportRescoreItemDto>();
        var updated = 0;
        var skipped = 0;
        foreach (var item in rows)
        {
            ct.ThrowIfCancellationRequested();
            var old = item.AutoScore;
            var snapshot = Snapshot.Capture(item);
            var score = await EvaluateAsync(item, ct);
            var changed = old != score.Total || !SourceScoreCalculator.IsCurrent(item, options.Value.ScoreWeights);
            var dimensions = new[] { score.Title, score.Artists, score.Album, score.Duration,
                score.ReleaseYear, score.Artwork, score.Region, score.Lyrics };
            var reasons = dimensions.Where(part => part is not null && part.Score < part.MaxScore)
                .Select(part => part!.Reason).ToArray();
            if (item.LeaseUntilUtc > DateTime.UtcNow)
            {
                skipped++;
                reasons = [.. reasons, "条目正在处理，已跳过；可稍后重试。"];
            }
            else if (!request.DryRun && changed)
            {
                ImportScoringPolicy.Apply(item, score);
                if (await SaveAsync(item, snapshot, ct)) updated++;
                else
                {
                    skipped++;
                    reasons = [.. reasons, "条目已被修改，旧快照未写入；请重新计算。"];
                }
            }
            results.Add(new(item.Id, old, score.Total, score.PolicyVersion, score.VerificationStatus, changed, reasons));
        }
        return new(results, request.Page, request.PageSize, total, updated, skipped,
            request.ItemIds is null && (long)request.Page * request.PageSize < total);
    }

    public async Task<bool> ConfirmAsync(LibraryImportItem item, IReadOnlyList<string> fields,
        Guid reviewer, string? reason, CancellationToken ct)
    {
        var snapshot = Snapshot.Capture(item);
        ImportScoringPolicy.Confirm(item, fields, reviewer, reason);
        ImportScoringPolicy.Apply(item, await EvaluateAsync(item, ct));
        return await SaveAsync(item, snapshot, ct);
    }

    private async Task<bool> SaveAsync(LibraryImportItem item, Snapshot snapshot, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var id = item.Id;
        var status = snapshot.Status;
        var updatedAt = snapshot.UpdatedAtUtc;
        var attemptId = snapshot.AttemptId;
        var breakdown = snapshot.Breakdown;
        // Score-only CAS: a claim, edit, publication or concurrent assessment invalidates this snapshot.
        var update = db.Updateable(item)
            .UpdateColumns(row => new { row.AutoScore, row.AutoScoreBreakdownJson })
            .Where(row => row.Id == id && !row.IsDeleted && row.Status == status
                && row.UpdatedAtUtc == updatedAt && (row.LeaseUntilUtc == null || row.LeaseUntilUtc <= now));
        // Nullable Guid comparisons against a captured null may become '= NULL' in
        // SqlSugar. Separate predicates make the required IS NULL semantics explicit.
        update = attemptId.HasValue
            ? update.Where(row => row.AttemptId == attemptId.Value)
            : update.Where(row => !row.AttemptId.HasValue);
        update = breakdown is null
            ? update.Where(row => row.AutoScoreBreakdownJson == null)
            : update.Where(row => row.AutoScoreBreakdownJson == breakdown);
        return await update.ExecuteCommandAsync(ct) == 1;
    }

    private sealed record Snapshot(string Status, Guid? AttemptId, DateTime UpdatedAtUtc, string? Breakdown)
    {
        public static Snapshot Capture(LibraryImportItem item) =>
            new(item.Status, item.AttemptId, item.UpdatedAtUtc, item.AutoScoreBreakdownJson);
    }
}
