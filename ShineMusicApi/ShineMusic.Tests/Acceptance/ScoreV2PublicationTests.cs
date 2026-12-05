using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class ScoreV2PublicationTests
{
    [Fact]
    public async Task Fresh_audio_duration_invalidates_prior_review_and_is_rescored_before_publication()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(fixture);
        var item = await ImportPublicationRetryTests.SeedAsync(fixture, durationSeconds: 250);
        var measured = item.DurationMs;
        item.DurationMs = 269000;
        var audit = MetadataMerge.Audit(item.MetadataAuditJson);
        audit.RemoveAll(row => row.Field == "durationMs");
        audit.Add(new MetadataFieldAuditDto("durationMs", "269000", "ffprobe", null, DateTime.UtcNow, false));
        item.MetadataAuditJson = JsonSerializer.Serialize(audit);
        var task = fixture.Db.Queryable<ExternalDownloadTask>().Single(row => row.ImportItemId == item.Id);
        task.ExpectedDurationMs = 269000;
        await fixture.Db.Updateable(task).ExecuteCommandAsync();
        Confirm(item, task, fixture);
        Assert.Equal(100, item.AutoScore);
        using var oldScore = JsonDocument.Parse(item.AutoScoreBreakdownJson!);
        var previousReview = oldScore.RootElement.GetProperty("reviewEvidence").GetProperty("inputFingerprint").GetString();
        await MakeReady(fixture, item);

        var result = await ImportPublicationRetryTests.Publisher(fixture).PublishAsync(item,
            new(Guid.Empty, "score-v2-measured-duration", true), false, null, default);

        Assert.False(result.Succeeded);
        Assert.Equal("identity_unverified", result.Error!.Code);
        var saved = Reload(fixture, item.Id);
        Assert.Equal(measured, saved.DurationMs);
        Assert.True(saved.AutoScore < 100);
        Assert.True(SourceScoreCalculator.IsCurrent(saved));
        using var current = JsonDocument.Parse(saved.AutoScoreBreakdownJson!);
        Assert.NotEqual(previousReview, current.RootElement.GetProperty("inputFingerprint").GetString());
        Assert.Equal("unverified", current.RootElement.GetProperty("duration").GetProperty("status").GetString());
        Assert.Equal(0, fixture.Db.Queryable<Track>().Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_one_hundred_with_no_independent_evidence_cannot_bypass_source_or_library_threshold(bool source)
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(fixture);
        var item = await ImportPublicationRetryTests.SeedAsync(fixture);
        if (!source) item.SourceProvider = null;
        item.MetadataAuditJson = null;
        item.AutoScore = 100;
        item.AutoScoreBreakdownJson = "{\"total\":100}";
        await MakeReady(fixture, item);

        var result = await ImportPublicationRetryTests.Publisher(fixture).PublishAsync(item,
            new(Guid.Empty, "score-v2-old-one-hundred", true), false, null, default);

        Assert.False(result.Succeeded);
        Assert.Equal("identity_unverified", result.Error!.Code);
        var saved = Reload(fixture, item.Id);
        Assert.Equal(53, saved.AutoScore);
        Assert.True(SourceScoreCalculator.IsCurrent(saved));
        Assert.Equal(0, fixture.Db.Queryable<Track>().Count());
    }

    [Fact]
    public async Task Verified_metadata_cannot_publish_an_audio_preview_fragment()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(fixture);
        var item = await ImportPublicationRetryTests.SeedAsync(fixture);
        item.DurationMs = 269000;
        var task = fixture.Db.Queryable<ExternalDownloadTask>().Single(row => row.ImportItemId == item.Id);
        task.ExpectedDurationMs = 269000;
        await fixture.Db.Updateable(task).ExecuteCommandAsync();
        Confirm(item, task, fixture);
        await MakeReady(fixture, item);

        var result = await ImportPublicationRetryTests.Publisher(fixture).PublishAsync(item,
            new(Guid.Empty, "score-v2-audio-preview", true), false, null, default);

        Assert.False(result.Succeeded);
        Assert.Equal("preview_fragment", result.Error!.Message);
        Assert.Equal(0, fixture.Db.Queryable<Track>().Count());
    }

    [Fact]
    public async Task Explicit_manual_publication_keeps_the_unverified_score_visible_without_becoming_automatic()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(fixture);
        var item = await ImportPublicationRetryTests.SeedAsync(fixture);
        item.SourceProvider = null;
        item.MetadataAuditJson = null;
        item.AutoScoreBreakdownJson = "{\"total\":100}";
        await MakeReady(fixture, item);

        var result = await ImportPublicationRetryTests.Publisher(fixture).PublishAsync(item,
            new(Guid.NewGuid(), "score-v2-explicit-manual", false), false, null, default);

        Assert.True(result.Succeeded, result.Error?.Message);
        var saved = Reload(fixture, item.Id);
        Assert.Equal(LibraryImportItemStatuses.Published, saved.Status);
        Assert.Equal(53, saved.AutoScore);
        using var document = JsonDocument.Parse(saved.AutoScoreBreakdownJson!);
        Assert.Equal("unverified", document.RootElement.GetProperty("verificationStatus").GetString());
        Assert.Equal(1, fixture.Db.Queryable<Track>().Count());
    }

    private static async Task MakeReady(SourceDownloadAcceptanceFixture fixture, LibraryImportItem item)
    {
        item.Status = LibraryImportItemStatuses.ReadyToPublish;
        item.IsMetadataReviewed = true;
        await fixture.Db.Updateable(item).ExecuteCommandAsync();
    }

    private static void Confirm(LibraryImportItem item, ExternalDownloadTask task, SourceDownloadAcceptanceFixture fixture)
    {
        ImportScoringPolicy.Confirm(item, ImportScoringPolicy.ReviewableFields, Guid.NewGuid(), "已核对当前资料");
        ImportScoringPolicy.Apply(item, ImportScoringPolicy.Evaluate(item, fixture.Options.ScoreWeights,
            SourceScoreCalculator.EvaluateTaskIdentity(item, task)));
    }

    private static LibraryImportItem Reload(SourceDownloadAcceptanceFixture fixture, Guid id) =>
        fixture.Db.Queryable<LibraryImportItem>().Single(row => row.Id == id);
}
