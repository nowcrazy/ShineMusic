using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Acceptance;

[Collection("Source download database acceptance")]
public sealed class ImportPublicationRetryTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Permanent_conflict_is_persisted_once_and_not_repeated_by_the_sweep()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        InitializeCatalog(f);
        var item = await SeedAsync(f);
        SetAlbumConflict(item, "Album (Deluxe)");
        await f.Db.Updateable(item).ExecuteCommandAsync();

        await Sweep(f).SweepAsync(default);
        var failed = Reload(f, item.Id);
        Assert.Equal(LibraryImportItemStatuses.PendingReview, failed.Status);
        Assert.Equal(ImportPublicationRetryPolicy.ReviewRequiredCode, failed.ErrorCode);
        Assert.Equal(1, ImportPublicationRetryPolicy.Read(failed)!.Attempts);
        Assert.Equal("identity_metadata_conflict", ImportPublicationRetryPolicy.Read(failed)!.Reason);
        Assert.Null(ImportPublicationRetryPolicy.Read(failed)!.NextRetryAtUtc);
        var failedAt = failed.UpdatedAtUtc;

        await Sweep(f).SweepAsync(default);
        var unchanged = Reload(f, item.Id);
        Assert.Equal(failedAt, unchanged.UpdatedAtUtc);
        Assert.Equal(1, ImportPublicationRetryPolicy.Read(unchanged)!.Attempts);
        Assert.Equal(0, f.Db.Queryable<Track>().Count());
    }

    [Theory]
    [InlineData("In The Beginning", "In the Beginning")]
    [InlineData("memoirs for the brokenhearted, Pt. 2", "Memoirs for the Brokenhearted, Pt. 2")]
    [InlineData("Shang-Chi and the Legend of the Ten Rings: The Album", "Shang-Chi and The Legend of The Ten Rings: The Album")]
    public async Task Historical_case_only_conflict_is_reconciled_and_published_without_changing_the_album(string current, string candidate)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        InitializeCatalog(f);
        var item = await SeedAsync(f);
        item.AlbumTitle = current;
        item.ErrorMessage = "identity_metadata_conflict";
        SetAlbumConflict(item, candidate);
        await f.Db.Updateable(item).ExecuteCommandAsync();
        f.Db.CodeFirst.InitTables<UserPlaylist, UserPlaylistTrack, UserPlaylistPendingTrack>();
        var playlist = new UserPlaylist { UserId = Guid.Empty, Name = "case-conflict-recovery" };
        var task = f.Db.Queryable<ExternalDownloadTask>().Single(row => row.ImportItemId == item.Id);
        task.ExpectedAlbumTitle = candidate;
        await f.Db.Updateable(task).ExecuteCommandAsync();
        var pending = new UserPlaylistPendingTrack
        {
            PlaylistId = playlist.Id, Title = item.Title!, ArtistsJson = item.ArtistsJson,
            AlbumTitle = candidate, DurationMs = checked((int?)task.ExpectedDurationMs), SourcePlatform = "test", Status = "downloading",
            DownloadTaskId = task.Id, SortOrder = 7
        };
        await f.Db.Insertable(playlist).ExecuteCommandAsync();
        await f.Db.Insertable(pending).ExecuteCommandAsync();
        var settlement = PlaylistBatchTestData.Service(f, new ParsedPlaylist("case-conflict-recovery", null, null, []));

        // Download completion alone must not publish or add a playlist link.
        await settlement.ResolvePendingAsync(playlist.Id, default);
        Assert.Equal(ExternalDownloadTaskStatuses.Completed, f.Reload(task.Id).Status);
        Assert.Equal(LibraryImportItemStatuses.PendingReview, Reload(f, item.Id).Status);
        Assert.Equal("needs_review", f.Db.Queryable<UserPlaylistPendingTrack>().Single(row => row.Id == pending.Id).Status);
        Assert.Equal(0, f.Db.Queryable<UserPlaylistTrack>().Count());

        await Sweep(f).SweepAsync(default);

        var published = Reload(f, item.Id);
        Assert.Equal(LibraryImportItemStatuses.Published, published.Status);
        Assert.NotNull(published.PublishedTrackId);
        Assert.Equal(current, published.AlbumTitle);
        Assert.Null(Assert.Single(MetadataMerge.Audit(published.MetadataAuditJson), row => row.Field == "album").CandidateJson);
        Assert.Null(published.ErrorCode);
        Assert.Null(published.ErrorMessage);
        Assert.Null(ImportPublicationRetryPolicy.Read(published));
        Assert.Equal(1, f.Db.Queryable<Track>().Count());
        Assert.Equal(0, f.Db.Queryable<UserPlaylistTrack>().Count());

        // Publication and playlist association are separate durable outcomes.
        await settlement.ResolvePendingAsync(playlist.Id, default);
        await settlement.ResolvePendingAsync(playlist.Id, default);
        var linked = Assert.Single(f.Db.Queryable<UserPlaylistTrack>().ToList());
        Assert.Equal(published.PublishedTrackId, linked.TrackId);
        Assert.Equal(playlist.Id, linked.PlaylistId);
        Assert.Equal(7, linked.SortOrder);
        Assert.Equal(0, f.Db.Queryable<UserPlaylistPendingTrack>().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_new_and_reused_publications_clear_retry_state_in_the_original_fenced_write(bool reuse)
    {
        using var f = new SourceDownloadAcceptanceFixture();
        InitializeCatalog(f);
        var item = await SeedAsync(f);
        item.Isrc = "USABC2600001";
        item.Status = LibraryImportItemStatuses.ReadyToPublish;
        item.IsMetadataReviewed = true;
        item.ExtensionMetadataJson = """{"mood":"calm"}""";
        ImportPublicationRetryPolicy.RecordFailure(item, new(ImportPublishErrorKind.Internal, "temporary"), DateTime.UtcNow);
        await f.Db.Updateable(item).ExecuteCommandAsync();
        Guid? reusedId = null;
        if (reuse)
        {
            var track = new Track { Title = item.Title!, Isrc = item.Isrc, DurationMs = item.DurationMs, PublishedAt = DateTimeOffset.UtcNow };
            var artist = new Artist { Name = "Artist" };
            await f.Db.Insertable(track).ExecuteCommandAsync();
            await f.Db.Insertable(artist).ExecuteCommandAsync();
            await f.Db.Insertable(new TrackArtist { TrackId = track.Id, ArtistId = artist.Id }).ExecuteCommandAsync();
            await f.Db.Insertable(new MediaAsset
            {
                TrackId = track.Id, StorageKey = "existing.mp3", ContentHash = "existing",
                Codec = "mp3", Container = "mp3", BitrateKbps = 320, IsPublished = true, IsPrimary = true, IsOriginal = true
            }).ExecuteCommandAsync();
            await File.WriteAllBytesAsync(Path.Combine(f.Root, "existing.mp3"), new byte[4096]);
            reusedId = track.Id;
        }
        var publisher = Publisher(f);

        var result = await publisher.PublishAsync(item, new ImportPublishContext(Guid.Empty, "manual-retry-cleanup", false), false, null, default);

        Assert.True(result.Succeeded, result.Error?.Message);
        var published = Reload(f, item.Id);
        Assert.Equal(LibraryImportItemStatuses.Published, published.Status);
        Assert.Null(ImportPublicationRetryPolicy.Read(published));
        Assert.Null(published.ErrorCode);
        Assert.Null(published.ErrorMessage);
        Assert.Equal("{\"mood\":\"calm\"}", published.ExtensionMetadataJson);
        Assert.Equal(1, f.Db.Queryable<Track>().Count());
        if (reuse) Assert.Equal(reusedId, result.TrackId);
        else Assert.Equal("{\"mood\":\"calm\"}", f.Db.Queryable<Track>().Single(row => row.Id == result.TrackId).ExtensionMetadataJson);
    }

    [Fact]
    public async Task Transient_database_failure_rolls_back_and_stops_after_the_publication_retry_limit()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        InitializeCatalog(f);
        var item = await SeedAsync(f);
        f.Db.Aop.OnLogExecuting = (sql, _) =>
        {
            if (sql.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("\"tracks\"", StringComparison.OrdinalIgnoreCase))
                throw new IOException("simulated temporary storage failure");
        };
        try
        {
            for (var attempt = 1; attempt <= ImportPublicationRetryPolicy.MaxAttempts; attempt++)
            {
                if (attempt > 1)
                {
                    var due = Reload(f, item.Id);
                    var state = ImportPublicationRetryPolicy.Read(due)!;
                    var metadata = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(due.ExtensionMetadataJson!)!;
                    metadata[ImportPublicationRetryPolicy.MetadataKey] = JsonSerializer.SerializeToElement(
                        state with { NextRetryAtUtc = DateTime.UtcNow.AddMinutes(-1) }, JsonOptions);
                    due.ExtensionMetadataJson = JsonSerializer.Serialize(metadata);
                    due.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(-10);
                    await f.Db.Updateable(due).ExecuteCommandAsync();
                }
                await Sweep(f).SweepAsync(default);
                var failed = Reload(f, item.Id);
                var retry = ImportPublicationRetryPolicy.Read(failed)!;
                Assert.Equal(attempt, retry.Attempts);
                Assert.Equal(0, failed.ProcessingRetryCount);
                Assert.Null(failed.PublishedTrackId);
                Assert.Equal(LibraryImportItemStatuses.PendingReview, failed.Status);
                Assert.Equal(0, f.Db.Queryable<Track>().Count());
                Assert.Equal(0, f.Db.Queryable<MediaAsset>().Count());
                if (attempt < ImportPublicationRetryPolicy.MaxAttempts)
                    Assert.True(retry.NextRetryAtUtc > DateTime.UtcNow);
                else
                {
                    Assert.Null(retry.NextRetryAtUtc);
                    Assert.Equal(ImportPublicationRetryPolicy.ExhaustedCode, failed.ErrorCode);
                }
            }
        }
        finally { f.Db.Aop.OnLogExecuting = null; }
        await Sweep(f).SweepAsync(default);
        Assert.Equal(ImportPublicationRetryPolicy.MaxAttempts, ImportPublicationRetryPolicy.Read(Reload(f, item.Id))!.Attempts);
    }

    [Fact]
    public async Task Deferred_retries_do_not_starve_a_due_item_beyond_the_first_scan_page()
    {
        using var f = new SourceDownloadAcceptanceFixture();
        InitializeCatalog(f);
        var target = await SeedAsync(f);
        var now = DateTime.UtcNow;
        var deferred = Enumerable.Range(0, 105).Select(index =>
        {
            var item = NewItem(target.BatchId, $"deferred-{index}");
            item.UpdatedAtUtc = now.AddMinutes(-30);
            var error = new ImportPublishError(ImportPublishErrorKind.Internal, "temporary");
            ImportPublicationRetryPolicy.RecordFailure(item, error, now.AddMinutes(-7));
            ImportPublicationRetryPolicy.RecordFailure(item, error, now.AddMinutes(-6));
            return item;
        }).ToList();
        await f.Db.Insertable(deferred).ExecuteCommandAsync();

        await Sweep(f).SweepAsync(default);

        Assert.Equal(LibraryImportItemStatuses.Published, Reload(f, target.Id).Status);
        Assert.Equal(105, f.Db.Queryable<LibraryImportItem>().Count(row => row.ErrorCode == ImportPublicationRetryPolicy.ScheduledCode));
        Assert.All(f.Db.Queryable<LibraryImportItem>().Where(row => row.Id != target.Id).ToList(),
            row => Assert.Equal(2, ImportPublicationRetryPolicy.Read(row)!.Attempts));
    }

    private static void SetAlbumConflict(LibraryImportItem item, string candidate)
    {
        var audit = MetadataMerge.Audit(item.MetadataAuditJson);
        audit.RemoveAll(row => row.Field == "album");
        audit.Add(new MetadataFieldAuditDto("album", JsonSerializer.Serialize(item.AlbumTitle), "embedded", null, DateTime.UtcNow, false)
        {
            CandidateJson = JsonSerializer.Serialize(candidate), CandidateSource = "itunes", Reason = "existing_value_conflict"
        });
        item.MetadataAuditJson = JsonSerializer.Serialize(audit);
    }

    private static LibraryImportItem Reload(SourceDownloadAcceptanceFixture f, Guid id) =>
        f.Db.Queryable<LibraryImportItem>().Single(row => row.Id == id);

    private static LibraryImportItem NewItem(Guid batchId, string name) => new()
    {
        BatchId = batchId, DisplayName = name + ".mp3", SourceStorageKey = name + ".mp3",
        TranscodedStorageKey = name + ".mp3", ContentHash = name, Title = name, ArtistsJson = "[\"Artist\"]",
        AlbumTitle = "Album", DurationMs = 2038, Codec = "mp3", Container = "mp3", BitrateKbps = 320,
        SourceProvider = "netease", ReleaseYear = 2026, ArtworkStorageKey = name + ".png",
        RegionCategory = "欧美", Lyrics = "[00:00.00]Publication recovery fixture",
        TranscodeStatus = "succeeded", TranscodeBitrateKbps = 320, AutoScore = 100,
        Status = LibraryImportItemStatuses.PendingReview, UpdatedAtUtc = DateTime.UtcNow.AddMinutes(-10)
    };

    internal static async Task<LibraryImportItem> SeedAsync(SourceDownloadAcceptanceFixture f, int durationSeconds = 2)
    {
        var batch = new LibraryImportBatch { CreatedByUserId = Guid.NewGuid() };
        await f.Db.Insertable(batch).ExecuteCommandAsync();
        var item = NewItem(batch.Id, "publication-" + Guid.NewGuid().ToString("N"));
        var sourcePath = Path.Combine(f.Root, item.SourceStorageKey);
        var start = new ProcessStartInfo(TestFfmpeg.Options().ExecutablePath)
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var argument in new[] { "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i",
            $"sine=frequency=440:duration={durationSeconds}", "-c:a", "libmp3lame", "-b:a", "320k", sourcePath })
            start.ArgumentList.Add(argument);
        using (var process = Process.Start(start)!)
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        var probe = await Media().ProbeAsync(sourcePath, default);
        item.DurationMs = probe.DurationMs;
        item.BitrateKbps = probe.BitrateKbps;
        await File.WriteAllBytesAsync(Path.Combine(f.Root, item.ArtworkStorageKey!), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/a9sAAAAASUVORK5CYII="));
        MetadataMerge.RecordExisting(item, "title", item.Title, "embedded");
        MetadataMerge.RecordExisting(item, "artists", MetadataMerge.List(item.ArtistsJson), "embedded");
        MetadataMerge.RecordExisting(item, "album", item.AlbumTitle, "embedded");
        MetadataMerge.RecordExisting(item, "durationMs", item.DurationMs, "ffprobe");
        MetadataMerge.RecordExisting(item, "releaseYear", item.ReleaseYear, "embedded");
        MetadataMerge.RecordExisting(item, "cover", item.ArtworkStorageKey, "embedded");
        MetadataMerge.RecordExisting(item, "lyrics", item.Lyrics, "embedded");
        var task = new ExternalDownloadTask
        {
            SourceProvider = item.SourceProvider!, ProviderTrackId = item.Id.ToString("N"),
            Status = ExternalDownloadTaskStatuses.Completed, ImportItemId = item.Id,
            ExpectedTitle = item.Title, ExpectedArtistsJson = item.ArtistsJson,
            ExpectedAlbumTitle = item.AlbumTitle, ExpectedDurationMs = item.DurationMs
        };
        // Retry scenarios start from explicitly verified material. An old numeric 100
        // alone must not satisfy the V2 publication admission conditions.
        ImportScoringPolicy.Confirm(item, ImportScoringPolicy.ReviewableFields, Guid.NewGuid(), "已核对重试测试资料及实际音频");
        ImportScoringPolicy.Apply(item, ImportScoringPolicy.Evaluate(item, f.Options.ScoreWeights,
            SourceScoreCalculator.EvaluateTaskIdentity(item, task)));
        await f.Db.Insertable(item).ExecuteCommandAsync();
        await f.Db.Insertable(task).ExecuteCommandAsync();
        return item;
    }

    internal static LibraryStoragePaths Paths(SourceDownloadAcceptanceFixture f) => new(
        Options.Create(new StorageOptions { LibraryRoot = f.Root }), new TestEnvironment { ContentRootPath = f.Root });

    internal static LibraryImportRetrySweepJob Sweep(SourceDownloadAcceptanceFixture f, FfmpegOptions? mediaOptions = null)
    {
        var publisher = Publisher(f, mediaOptions);
        return new(f.Db, f.Bus, publisher, Options.Create(f.Options),
            Options.Create(new LibraryImportOptions { AutoPublishEnabled = true, AutoPublishThreshold = 90 }),
            NullLogger<LibraryImportRetrySweepJob>.Instance,
            new StorageGovernanceService(Paths(f), NullLogger<StorageGovernanceService>.Instance), f.Lease());
    }

    private static FfmpegMediaService Media(FfmpegOptions? options = null) => new(Options.Create(options ?? TestFfmpeg.Options()), NullLogger<FfmpegMediaService>.Instance);

    internal static ImportPublishService Publisher(SourceDownloadAcceptanceFixture f, FfmpegOptions? mediaOptions = null) => new(
        f.Db, Options.Create(new SongRequestFulfillmentOptions()), f.Storage,
        Paths(f), NullLogger<ImportPublishService>.Instance, Media(mediaOptions), new ConfigurationBuilder().Build());

    internal static void InitializeCatalog(SourceDownloadAcceptanceFixture f) => f.Db.CodeFirst.InitTables(
        typeof(Track), typeof(Artwork), typeof(Artist), typeof(TrackArtist), typeof(Album), typeof(AlbumArtist),
        typeof(Genre), typeof(TrackGenre), typeof(Lyric), typeof(AdminAuditEntry), typeof(UserLibraryItem), typeof(LibraryWorkflowReview));
}
