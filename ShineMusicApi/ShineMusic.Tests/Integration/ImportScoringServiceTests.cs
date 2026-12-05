using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Tests.Infrastructure;
using SqlSugar;
using Xunit;
using Xunit.Abstractions;

namespace ShineMusic.Tests.Integration;

/// <summary>Exercises score migration and review fencing against actual PostgreSQL rows.</summary>
public sealed class ImportScoringServiceTests : IDisposable
{
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;
    private readonly ImportScoringService service;

    public ImportScoringServiceTests(ITestOutputHelper output)
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(LibraryImportBatch), typeof(LibraryImportItem), typeof(ExternalDownloadTask));
        service = new ImportScoringService(db, Options.Create(new SourceDownloadOptions()));
        db.Aop.OnLogExecuting = (sql, parameters) =>
        {
            AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);
            if (!sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)) return;
            output.WriteLine(sql);
            foreach (var parameter in parameters)
                output.WriteLine($"{parameter.ParameterName}: {parameter.Value?.GetType().Name} = " +
                    (parameter.Value is DateTime timestamp ? timestamp.ToString("O") : parameter.Value?.ToString()));
        };
    }

    [Fact]
    public async Task DryRunPreviewsNewScoreWithoutWritingAnyItemOrWorkflowField()
    {
        var item = Seed();
        var before = Read(item.Id);

        var result = await service.RescoreAsync(new(DryRun: true), default);

        Assert.Equal(1, result.Total);
        Assert.Equal(0, result.Updated);
        Assert.Equal(0, result.Skipped);
        var preview = Assert.Single(result.Items);
        Assert.Equal(100, preview.OldScore);
        Assert.True(preview.NewScore < 100);
        Assert.Equal(2, preview.PolicyVersion);
        Assert.True(preview.Changed);
        Assert.NotEmpty(preview.Reasons);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(Read(item.Id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyingScoreOnlyChangesAssessmentAndPreservesDeliveryAndPublishedAudit(bool published)
    {
        var item = Seed(published: published);
        var before = Read(item.Id);
        using var oldJson = JsonDocument.Parse(before.AutoScoreBreakdownJson!);

        var result = await service.RescoreAsync(new(DryRun: false, IncludePublished: published), default);

        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Skipped);
        var after = Read(item.Id);
        Assert.True(SourceScoreCalculator.IsCurrent(after));
        Assert.True(after.AutoScore < 100);
        using var json = JsonDocument.Parse(after.AutoScoreBreakdownJson!);
        Assert.True(JsonElement.DeepEquals(oldJson.RootElement.GetProperty("verification"), json.RootElement.GetProperty("verification")));
        Assert.True(json.RootElement.GetProperty("auditMarker").GetProperty("preserved").GetBoolean());
        if (published)
        {
            var original = json.RootElement.GetProperty("publishedScore");
            Assert.Equal(100, original.GetProperty("total").GetInt32());
            Assert.True(JsonElement.DeepEquals(oldJson.RootElement, original.GetProperty("breakdown")));
            Assert.Equal(before.PublishedTrackId, after.PublishedTrackId);
        }
        before.AutoScore = after.AutoScore;
        before.AutoScoreBreakdownJson = after.AutoScoreBreakdownJson;
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(after));
        Assert.Equal(LibraryImportStatuses.CompletedWithErrors, db.Queryable<LibraryImportBatch>().Single(row => row.Id == item.BatchId).Status);

        var repeated = await service.RescoreAsync(new(DryRun: false, IncludePublished: published), default);
        Assert.Equal(0, repeated.Updated);
        Assert.False(Assert.Single(repeated.Items).Changed);
        Assert.Equal(after.AutoScoreBreakdownJson, Read(item.Id).AutoScoreBreakdownJson);
    }

    [Fact]
    public async Task ActiveLeaseIsSkippedWithoutChangingStoredScoreOrReviewState()
    {
        var item = Seed();
        var attemptId = Guid.NewGuid();
        db.Updateable<LibraryImportItem>().SetColumns(row => row.LeaseUntilUtc == DateTime.UtcNow.AddMinutes(5))
            .SetColumns(row => row.AttemptId == attemptId).SetColumns(row => row.WorkerId == "active-worker")
            .Where(row => row.Id == item.Id).ExecuteCommand();
        var before = Read(item.Id);

        var result = await service.RescoreAsync(new(DryRun: false), default);

        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Skipped);
        Assert.Contains(Assert.Single(result.Items).Reasons, message => message.Contains("正在处理", StringComparison.Ordinal));
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(Read(item.Id)));
    }

    [Fact]
    public async Task ExplicitReviewCanReachFullScoreAndMetadataChangesInvalidateTheReviewEvidence()
    {
        var item = Read(Seed().Id);
        var reviewer = Guid.NewGuid();

        Assert.True(await service.ConfirmAsync(item, ImportScoringPolicy.ReviewableFields, reviewer, "已试听并核对来源资料", default));

        var confirmed = Read(item.Id);
        Assert.Equal(100, confirmed.AutoScore);
        using (var json = JsonDocument.Parse(confirmed.AutoScoreBreakdownJson!))
        {
            Assert.Equal("matched", json.RootElement.GetProperty("verificationStatus").GetString());
            Assert.Equal(reviewer, json.RootElement.GetProperty("reviewEvidence").GetProperty("reviewedBy").GetGuid());
        }
        Assert.False(confirmed.IsMetadataReviewed);
        Assert.Equal(LibraryImportItemStatuses.PendingReview, confirmed.Status);

        db.Updateable<LibraryImportItem>().SetColumns(row => row.Title == "Changed recording")
            .SetColumns(row => row.UpdatedAtUtc == confirmed.UpdatedAtUtc.AddSeconds(1)).Where(row => row.Id == item.Id).ExecuteCommand();
        var result = await service.RescoreAsync(new(DryRun: false), default);

        Assert.Equal(1, result.Updated);
        var changed = Read(item.Id);
        Assert.True(changed.AutoScore < 100);
        using var changedJson = JsonDocument.Parse(changed.AutoScoreBreakdownJson!);
        Assert.Equal("unverified", changedJson.RootElement.GetProperty("verificationStatus").GetString());
        Assert.NotEqual(changedJson.RootElement.GetProperty("inputFingerprint").GetString(),
            changedJson.RootElement.GetProperty("reviewEvidence").GetProperty("inputFingerprint").GetString());
    }

    [Fact]
    public async Task ConfirmationOfAnOldSnapshotCannotOverwriteAnAdministratorEdit()
    {
        var stale = Read(Seed().Id);
        db.Updateable<LibraryImportItem>().SetColumns(row => row.Title == "Administrator corrected title")
            .SetColumns(row => row.UpdatedAtUtc == stale.UpdatedAtUtc.AddSeconds(1)).Where(row => row.Id == stale.Id).ExecuteCommand();
        var edited = Read(stale.Id);

        var saved = await service.ConfirmAsync(stale, ImportScoringPolicy.ReviewableFields, Guid.NewGuid(), null, default);

        Assert.False(saved);
        Assert.Equal(JsonSerializer.Serialize(edited), JsonSerializer.Serialize(Read(stale.Id)));
    }

    [Fact]
    public async Task ConfirmingPublishedMetadataPreservesTheOriginalReviewEvidenceAndPublicationAssessment()
    {
        var item = Read(Seed(published: true).Id);
        var originalReviewer = Guid.NewGuid();
        var newReviewer = Guid.NewGuid();
        var original = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.AutoScoreBreakdownJson!)!;
        original["reviewEvidence"] = JsonSerializer.SerializeToElement(new
        {
            inputFingerprint = SourceScoreCalculator.InputFingerprint(item), fields = new[] { "title" },
            reviewedBy = originalReviewer, reviewedAt = DateTime.UtcNow.AddDays(-1), reason = "Original publication review"
        });
        var originalJson = JsonSerializer.Serialize(original);
        db.Updateable<LibraryImportItem>().SetColumns(row => row.AutoScoreBreakdownJson == originalJson)
            .Where(row => row.Id == item.Id).ExecuteCommand();
        item = Read(item.Id);

        Assert.True(await service.ConfirmAsync(item, ImportScoringPolicy.ReviewableFields, newReviewer, "Current assessment", default));

        var after = Read(item.Id);
        using var document = JsonDocument.Parse(after.AutoScoreBreakdownJson!);
        var root = document.RootElement;
        Assert.Equal(newReviewer, root.GetProperty("reviewEvidence").GetProperty("reviewedBy").GetGuid());
        Assert.Equal(originalReviewer, root.GetProperty("publishedScore").GetProperty("breakdown")
            .GetProperty("reviewEvidence").GetProperty("reviewedBy").GetGuid());
        Assert.Equal(LibraryImportItemStatuses.Published, after.Status);
        Assert.Equal(item.PublishedTrackId, after.PublishedTrackId);
    }

    [Fact]
    public async Task VerificationEndpointRejectsUnseenMetadataAndRequiresTheDisplayedUpdateTime()
    {
        var item = Read(Seed().Id);
        var controller = new ImportScoringController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())], "test"))
                }
            }
        };
        var fulfillment = Options.Create(new SongRequestFulfillmentOptions());
        var missingTimestamp = await controller.Verify(item.Id, new(ImportScoringPolicy.ReviewableFields), service, fulfillment, default);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(missingTimestamp).StatusCode);
        var staleTimestamp = await controller.Verify(item.Id,
            new(ImportScoringPolicy.ReviewableFields, ExpectedUpdatedAt: item.UpdatedAtUtc.AddSeconds(-1)), service, fulfillment, default);
        Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeHttpResult>(staleTimestamp).StatusCode);
        Assert.Equal(item.AutoScoreBreakdownJson, Read(item.Id).AutoScoreBreakdownJson);

        var valid = await controller.Verify(item.Id,
            new(ImportScoringPolicy.ReviewableFields, ExpectedUpdatedAt: item.UpdatedAtUtc), service, fulfillment, default);
        Assert.Equal(200, Assert.IsAssignableFrom<IStatusCodeHttpResult>(valid).StatusCode);
        Assert.Equal(100, Read(item.Id).AutoScore);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("claim")]
    public async Task RescoreWriteIsFencedAgainstConcurrentEditsAndWorkerClaims(string change)
    {
        var item = Seed();
        var before = Read(item.Id);
        var interleaved = false;
        using var competing = database.CreateClient();
        db.Aop.OnLogExecuting = (sql, _) =>
        {
            AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);
            if (interleaved || !sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || !sql.Contains("library_import_items", StringComparison.OrdinalIgnoreCase)) return;
            interleaved = true;
            if (change == "edit")
                competing.Updateable<LibraryImportItem>().SetColumns(row => row.Title == "Concurrent edit")
                    .SetColumns(row => row.UpdatedAtUtc == before.UpdatedAtUtc.AddSeconds(1)).Where(row => row.Id == item.Id).ExecuteCommand();
            else
            {
                var attemptId = Guid.NewGuid();
                competing.Updateable<LibraryImportItem>().SetColumns(row => row.AttemptId == attemptId)
                    .SetColumns(row => row.LeaseUntilUtc == DateTime.UtcNow.AddMinutes(5)).SetColumns(row => row.WorkerId == "new-worker")
                    .Where(row => row.Id == item.Id).ExecuteCommand();
            }
        };

        var result = await service.RescoreAsync(new(DryRun: false), default);

        Assert.True(interleaved);
        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Skipped);
        var after = Read(item.Id);
        Assert.Equal(before.AutoScore, after.AutoScore);
        Assert.Equal(before.AutoScoreBreakdownJson, after.AutoScoreBreakdownJson);
        Assert.Equal(change == "edit" ? "Concurrent edit" : before.Title, after.Title);
        Assert.Equal(before.IsMetadataReviewed, after.IsMetadataReviewed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{\"reviewEvidence\":{\"inputFingerprint\":1,\"fields\":[{}]}}")]
    public async Task DamagedHistoricalJsonIsRecomputedWithoutPromotingUnverifiedInformation(string? malformed)
    {
        var item = Seed();
        db.Updateable<LibraryImportItem>().SetColumns(row => row.AutoScoreBreakdownJson == malformed)
            .Where(row => row.Id == item.Id).ExecuteCommand();

        var result = await service.RescoreAsync(new(DryRun: false), default);

        Assert.Equal(1, result.Updated);
        var after = Read(item.Id);
        Assert.True(SourceScoreCalculator.IsCurrent(after));
        Assert.True(after.AutoScore < 100);
        Assert.Equal("unverified", Assert.Single(result.Items).VerificationStatus);
        Assert.False(after.IsMetadataReviewed);
    }

    [Fact]
    public async Task StablePagesCanBeResumedAfterEarlierPagesAreApplied()
    {
        for (var index = 1; index <= 5; index++) Seed(id: Guid.Parse($"00000000-0000-0000-0000-{index:000000000000}"));
        var published = Seed(published: true);
        var seen = new HashSet<Guid>();

        for (var page = 1; page <= 3; page++)
        {
            var result = await service.RescoreAsync(new(DryRun: false, Page: page, PageSize: 2), default);
            Assert.Equal(5, result.Total);
            Assert.Equal(page < 3, result.HasMore);
            Assert.Equal(page < 3 ? 2 : 1, result.Updated);
            foreach (var row in result.Items) Assert.True(seen.Add(row.Id));
        }

        Assert.Equal(5, seen.Count);
        Assert.DoesNotContain(published.Id, seen);
        Assert.Equal(100, Read(published.Id).AutoScore);
        Assert.All(db.Queryable<LibraryImportItem>().Where(row => row.Status != LibraryImportItemStatuses.Published).ToList(),
            row => Assert.True(SourceScoreCalculator.IsCurrent(row)));
    }

    [Fact]
    public async Task ApplyingAnExplicitPreviewSelectionDoesNotRescoreRowsThatMoveIntoThePage()
    {
        for (var index = 2; index <= 4; index++) Seed(id: Guid.Parse($"00000000-0000-0000-0000-{index:000000000000}"));
        var preview = await service.RescoreAsync(new(DryRun: true, PageSize: 2), default);
        var selectedIds = preview.Items.Select(item => item.Id).ToArray();
        var newcomer = Seed(id: Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var untouched = db.Queryable<LibraryImportItem>().ToList()
            .Where(item => !selectedIds.Contains(item.Id)).ToDictionary(item => item.Id, item => item.AutoScoreBreakdownJson);

        var applied = await service.RescoreAsync(new(DryRun: false, PageSize: 2, ItemIds: selectedIds), default);

        Assert.Equal(2, applied.Total);
        Assert.Equal(2, applied.Updated);
        Assert.False(applied.HasMore);
        Assert.True(selectedIds.ToHashSet().SetEquals(applied.Items.Select(item => item.Id)));
        Assert.Equal(100, Read(newcomer.Id).AutoScore);
        foreach (var (id, json) in untouched) Assert.Equal(json, Read(id).AutoScoreBreakdownJson);
    }

    [Fact]
    public async Task EmptyExplicitSelectionDoesNotFallBackToApplyingEveryImportItem()
    {
        var item = Read(Seed().Id);

        var result = await service.RescoreAsync(new(DryRun: false, ItemIds: []), default);

        Assert.Equal(0, result.Total);
        Assert.Equal(0, result.Updated);
        Assert.Empty(result.Items);
        Assert.Equal(item.AutoScoreBreakdownJson, Read(item.Id).AutoScoreBreakdownJson);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("source")]
    [InlineData("playback")]
    public async Task ReplacingPreviouslyReviewedAudioInvalidatesTheScoreAndExplicitReview(string replaced)
    {
        var item = Read(Seed().Id);
        Assert.True(await service.ConfirmAsync(item, ImportScoringPolicy.ReviewableFields, Guid.NewGuid(), "试听已核验", default));
        var confirmed = Read(item.Id);
        Assert.True(SourceScoreCalculator.IsCurrent(confirmed));
        var originalFingerprint = SourceScoreCalculator.InputFingerprint(confirmed);
        switch (replaced)
        {
            case "hash": confirmed.ContentHash = "replacement-audio-hash"; break;
            case "source": confirmed.SourceStorageKey = "replacement/original.mp3"; break;
            case "playback": confirmed.TranscodedStorageKey = "replacement/playback.m4a"; break;
        }
        db.Updateable(confirmed).UpdateColumns(row => new { row.ContentHash, row.SourceStorageKey, row.TranscodedStorageKey }).ExecuteCommand();
        var replacement = Read(item.Id);

        Assert.NotEqual(originalFingerprint, SourceScoreCalculator.InputFingerprint(replacement));
        Assert.False(SourceScoreCalculator.IsCurrent(replacement));
        var reevaluated = await service.EvaluateAsync(replacement, default);
        Assert.True(reevaluated.Total < 100);
        Assert.Equal("unverified", reevaluated.VerificationStatus);
        Assert.Equal("unverified", reevaluated.Duration.Status);
        Assert.Equal(100, replacement.AutoScore);
    }

    private LibraryImportItem Seed(bool published = false, Guid? id = null)
    {
        var batch = new LibraryImportBatch { CreatedByUserId = Guid.NewGuid(), Status = LibraryImportStatuses.CompletedWithErrors };
        db.Insertable(batch).ExecuteCommand();
        var item = new LibraryImportItem
        {
            Id = id ?? Guid.NewGuid(), BatchId = batch.Id, DisplayName = "100.mp3", SourceStorageKey = "100.mp3",
            ContentHash = Guid.NewGuid().ToString("N"), Title = "100", ArtistsJson = "[\"Ella Mai\"]", AlbumTitle = "100",
            DurationMs = 234000, ReleaseYear = 2026, ArtworkStorageKey = "artwork/100.jpg", RegionCategory = "欧美",
            Lyrics = "Lyrics text", LyricsConfidence = 1, TranscodeStatus = "succeeded", TranscodedStorageKey = "playback/100.m4a",
            Status = published ? LibraryImportItemStatuses.Published : LibraryImportItemStatuses.PendingReview,
            PublishedTrackId = published ? Guid.NewGuid() : null, IsMetadataReviewed = false, AutoScore = 100,
            AutoScoreBreakdownJson = """
                {"total":100,"verification":{"reason":"delivery_contract_ok","accepted":true,"primaryStorageKey":"original/private.mp3"},
                 "auditMarker":{"preserved":true}}
                """
        };
        db.Insertable(item).ExecuteCommand();
        return item;
    }

    private LibraryImportItem Read(Guid id) => db.Queryable<LibraryImportItem>().Single(row => row.Id == id);

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
