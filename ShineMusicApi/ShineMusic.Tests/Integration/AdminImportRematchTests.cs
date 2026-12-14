using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Tests.Acceptance;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class AdminImportRematchTests
{
    private const string Endpoint = "/api/v1/admin/library/import-items/rematch-publish";
    private const string Lyrics = "[00:00.00]Rematch fixture lyrics";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Background_retry_does_not_publish_local_uploads_even_with_complete_reviewed_metadata()
    {
        using var fixture = new SourceDownloadAcceptanceFixture();
        ImportPublicationRetryTests.InitializeCatalog(fixture);
        var item = await ImportPublicationRetryTests.SeedAsync(fixture);
        fixture.Db.Deleteable<ExternalDownloadTask>().Where(task => task.ImportItemId == item.Id).ExecuteCommand();
        item.SourceProvider = null;
        item.IsMetadataReviewed = true;
        item.AutoScore = 100;
        item.UpdatedAtUtc = DateTime.UtcNow.AddHours(-1);
        fixture.Db.Updateable(item).ExecuteCommand();

        await ImportPublicationRetryTests.Sweep(fixture).SweepAsync(default);

        var unchanged = fixture.Db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
        Assert.Equal(LibraryImportItemStatuses.PendingReview, unchanged.Status);
        Assert.Null(unchanged.PublishedTrackId);
        Assert.Equal(0, fixture.Db.Queryable<Track>().Count());
        Assert.True(File.Exists(Path.Combine(fixture.Root, item.SourceStorageKey)));
    }

    [Fact]
    public async Task Explicit_run_scans_beyond_one_page_and_isolates_failures_without_touching_excluded_items()
    {
        using var host = new ApiTestHost();
        await host.EnsureDefaultActorsAsync();
        using var app = host.WithWebHostBuilder(builder => builder
            .UseSetting("LibraryImport:AutoPublishThreshold", "80")
            .ConfigureTestServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory, EmptyMetadataClients>();
            // Only exercise the in-memory iTunes response. Real provider backoff would
            // make a multi-page test depend on network timing and the HTTP timeout.
            services.Configure<MetadataLookupOptions>(options =>
            {
                options.ProvidersEnabled = false;
                options.ItunesIntervalMilliseconds = 0;
            });
            // PublishAsync reads IConfiguration directly, so test the effective host setting.
            services.Configure<FfmpegOptions>(options =>
            {
                var ffmpeg = TestFfmpeg.Options();
                options.ExecutablePath = ffmpeg.ExecutablePath;
                options.ProbeExecutablePath = ffmpeg.ProbeExecutablePath;
            });
        }));
        using var client = app.CreateClient();
        Assert.Equal("80", app.Services.GetRequiredService<IConfiguration>()["LibraryImport:AutoPublishThreshold"]);
        var batch = new LibraryImportBatch { CreatedByUserId = Guid.NewGuid() };
        host.Db.Insertable(batch).ExecuteCommand();
        // Twenty-five failed candidates precede the valid row: an implementation that only
        // uses the current UI page (20 rows) never reaches the successful publication.
        var candidates = Enumerable.Range(0, 25).Select(index => Item(batch.Id, index)).ToList();
        var conflict = Item(batch.Id, 25);
        MetadataMerge.RecordExisting(conflict, "title", conflict.Title, "embedded");
        MetadataMerge.Fill(conflict, "title", conflict.Title, "Different recording", false,
            value => conflict.Title = value, "itunes", "different-track");
        candidates.Add(conflict);
        var valid = Item(batch.Id, 26);
        valid.AlbumTitle = "Fixture Album";
        valid.ReleaseYear = 2024;
        valid.ArtworkStorageKey = "fixture-artwork.png";
        candidates.Add(valid);
        var keyOnly = Item(batch.Id, 27);
        keyOnly.AlbumTitle = valid.AlbumTitle;
        keyOnly.ReleaseYear = valid.ReleaseYear;
        keyOnly.ArtworkStorageKey = "missing-fixture-artwork.jpg";
        candidates.Add(keyOnly);
        var below = Item(batch.Id, 28);
        below.AlbumTitle = valid.AlbumTitle;
        below.ReleaseYear = valid.ReleaseYear;
        below.ArtworkStorageKey = "below.png";
        candidates.Add(below);
        var excluded = new[]
        {
            Item(batch.Id, 30, LibraryImportItemStatuses.Published),
            Item(batch.Id, 31, LibraryImportItemStatuses.Rejected),
            Item(batch.Id, 32, LibraryImportItemStatuses.IdentityRejected),
            Item(batch.Id, 33, LibraryImportItemStatuses.Transcoding),
            Item(batch.Id, 34, LibraryImportItemStatuses.Uploaded),
            Item(batch.Id, 35, LibraryImportItemStatuses.ReadyToPublish),
            Item(batch.Id, 36), Item(batch.Id, 37), Item(batch.Id, 38), Item(batch.Id, 39)
        };
        excluded[6].IsUserUpload = true;
        excluded[7].IsDeleted = true;
        excluded[8].LeaseUntilUtc = DateTime.UtcNow.AddMinutes(10);
        excluded[8].WorkerId = "active-worker";
        excluded[8].AttemptId = Guid.NewGuid();
        excluded[9].PublishedTrackId = Guid.NewGuid();
        await WriteMediaAsync(host, valid);
        await WriteMediaAsync(host, keyOnly);
        await WriteMediaAsync(host, below);
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(Path.Combine(host.TemporaryRoot, "quarantine", valid.ArtworkStorageKey), png);
        await File.WriteAllBytesAsync(Path.Combine(host.TemporaryRoot, "quarantine", below.ArtworkStorageKey), png);
        var input = new TrackIdentity(valid.Title!, ["Fixture Artist"], valid.DurationMs, valid.AlbumTitle);
        MetadataMerge.RecordExisting(valid, "title", valid.Title, "embedded");
        MetadataMerge.RecordExisting(valid, "artists", input.Artists, "embedded");
        MetadataMerge.RecordExisting(valid, "album", valid.AlbumTitle, "embedded");
        MetadataMerge.RecordExisting(valid, "durationMs", valid.DurationMs, "ffprobe");
        Assert.True(ImportScoringPolicy.RecordMachineEvidence(valid, input,
            input with { DurationMs = valid.DurationMs + 250 }, "itunes", "55"));
        await WriteMediaAsync(host, conflict);
        // A present but corrupt file must fail validation independently of the missing files.
        await File.WriteAllTextAsync(Path.Combine(host.TemporaryRoot, "quarantine", candidates[0].SourceStorageKey), "not audio");
        host.Db.Insertable(candidates.Concat(excluded).ToList()).ExecuteCommand();

        using (var anonymous = await client.PostAsync(Endpoint, null))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var request = new HttpRequestMessage(HttpMethod.Post, Endpoint))
        {
            request.As(host.UserSession!);
            using var denied = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        Assert.Equal(0, host.Db.Queryable<Track>().Count());
        using var run = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        run.As(host.AdminSession!);
        using var response = await client.SendAsync(run);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var data = ApiResponseTestExtensions.ParseApiData(await response.Content.ReadAsStringAsync());
        var result = data.RootElement.Deserialize<BulkPublishResultDto>(JsonOptions)!;
        Assert.Equal(candidates.Count + 1, result.Total); // The active lease is reported as busy.
        Assert.Equal(1, result.Success);
        Assert.Equal(candidates.Select(item => item.Id).Append(excluded[8].Id).Order(), result.Items.Select(item => item.ItemId).Order());
        Assert.True(Assert.Single(result.Items, item => item.ItemId == valid.Id).Published);
        Assert.All(result.Items.Where(item => item.ItemId != valid.Id), item =>
        {
            Assert.False(item.Published);
            Assert.False(string.IsNullOrWhiteSpace(item.Error));
        });
        foreach (var item in excluded)
        {
            var saved = host.Db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
            Assert.Equal(item.Status, saved.Status);
            Assert.Equal(item.IsMetadataReviewed, saved.IsMetadataReviewed);
            Assert.Equal(item.AttemptId, saved.AttemptId);
            Assert.Equal(item.PublishedTrackId, saved.PublishedTrackId);
        }
        var published = host.Db.Queryable<LibraryImportItem>().Single(row => row.Id == valid.Id);
        Assert.Equal(LibraryImportItemStatuses.Published, published.Status);
        Assert.False(published.IsMetadataReviewed);
        Assert.Equal(valid.AlbumTitle, published.AlbumTitle);
        Assert.Equal(valid.ReleaseYear, published.ReleaseYear);
        Assert.Equal(valid.ArtworkStorageKey, published.ArtworkStorageKey);
        Assert.True(ImportScoringPolicy.HasCurrentMachineEvidence(published));
        Assert.Equal("core_metadata_missing", host.Db.Queryable<LibraryImportItem>()
            .Single(row => row.Id == keyOnly.Id).ErrorMessage);
        Assert.Equal("score_below_threshold", host.Db.Queryable<LibraryImportItem>()
            .Single(row => row.Id == below.Id).ErrorMessage);
        Assert.Null(ImportScoringPolicy.ReadEvidence(published));
        using (var score = JsonDocument.Parse(published.AutoScoreBreakdownJson!))
            Assert.Equal("matched", score.RootElement.GetProperty("verificationStatus").GetString());
        Assert.Single(host.Db.Queryable<Track>().ToList());
        var original = Assert.Single(host.Db.Queryable<MediaAsset>().Where(asset => asset.IsOriginal).ToList());
        var originalPath = Path.Combine(host.TemporaryRoot, "library", original.StorageKey);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(originalPath))).ToLowerInvariant(), original.ContentHash);
        using var audio = TagLib.File.Create(originalPath);
        Assert.Equal(Lyrics, audio.Tag.Lyrics);
    }

    private static LibraryImportItem Item(Guid batch, int index, string status = LibraryImportItemStatuses.PendingReview) => new()
    {
        BatchId = batch, DisplayName = $"Artist - Rematch {index}.mp3", Title = $"Rematch {index}",
        ArtistsJson = "[\"Fixture Artist\"]", SourceStorageKey = $"rematch-{index}.mp3",
        TranscodedStorageKey = $"rematch-{index}.mp3", ContentHash = $"unavailable-{index}",
        Status = status, TranscodeStatus = "succeeded", Codec = "mp3", Container = "mp3",
        DurationMs = 2038, BitrateKbps = 320, Lyrics = Lyrics, LyricsSource = "embedded",
        CreatedAtUtc = DateTime.UtcNow.AddDays(-2).AddMinutes(index),
        UpdatedAtUtc = DateTime.UtcNow.AddDays(-1), IsMetadataReviewed = false
    };

    private static async Task WriteMediaAsync(ApiTestHost host, LibraryImportItem item)
    {
        var path = Path.Combine(host.TemporaryRoot, "quarantine", item.SourceStorageKey);
        var start = new ProcessStartInfo(TestFfmpeg.Options().ExecutablePath) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i",
            "sine=frequency=440:duration=2", "-c:a", "libmp3lame", "-b:a", "320k", path })
            start.ArgumentList.Add(argument);
        using (var process = Process.Start(start)!)
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        using (var audio = TagLib.File.Create(path))
        {
            audio.Tag.Title = item.Title;
            audio.Tag.Performers = ["Fixture Artist"];
            audio.Tag.Album = item.AlbumTitle;
            audio.Tag.Lyrics = Lyrics;
            audio.Save();
        }
        var media = new FfmpegMediaService(Options.Create(TestFfmpeg.Options()), NullLogger<FfmpegMediaService>.Instance);
        var probe = await media.ProbeAsync(path, default);
        item.DurationMs = probe.DurationMs;
        item.SizeBytes = new FileInfo(path).Length;
        item.ContentHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))).ToLowerInvariant();
    }

    private sealed class EmptyMetadataClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new EmptyMetadataHandler());
    }

    private sealed class EmptyMetadataHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"resultCount\":0,\"results\":[]}", Encoding.UTF8, "application/json")
            });
    }
}
