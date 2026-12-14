using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.Integration;

/// <summary>Both directions use real multipart requests, FFmpeg, publication and playback.
/// Playlist parsing and the initial downloaded file are deterministic local fixtures.</summary>
[Collection(ApiIntegrationCollection.Name)]
public sealed class LocalCatalogRoundTripTests
{
    private const string Imports = "/api/v1/admin/library/import-items";
    private const string Playlists = "/api/v1/me/playlist-imports";
    private const string Url = "https://playlist.test/local-catalog";
    private const string Song = "Round Trip Song";
    private const string ArtistName = "Round Trip Artist";
    private const string AlbumName = "Round Trip Album";
    private const string Original = "[00:00.00]Round trip";
    private const string Translation = "[00:00.00]往返";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Second_entry_reuses_verified_track_without_external_http_or_a_second_download(bool playlistFirst)
    {
        using var host = new ApiTestHost();
        await host.EnsureDefaultActorsAsync();
        var outbound = new CountedClients();
        var parser = new CountedParser();
        using var app = host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(outbound);
            services.RemoveAll<IPlaylistParser>();
            services.AddSingleton<IPlaylistParser>(parser);
            services.Configure<FfmpegOptions>(options =>
            {
                var ffmpeg = TestFfmpeg.Options();
                options.ExecutablePath = ffmpeg.ExecutablePath;
                options.ProbeExecutablePath = ffmpeg.ProbeExecutablePath;
            });
            // Give the fixture an explicit review step in both directions.
            services.Configure<SourceDownloadOptions>(options => options.AutoPublishEnabled = false);
        }));
        using var client = app.CreateClient();
        var admin = host.AdminSession!;
        var user = host.UserSession!;
        var firstAudio = await AudioAsync(host, "320k", complete: true);
        Guid firstId;
        Guid? playlistId = null;
        if (playlistFirst)
        {
            var imported = await SendAsync<PlaylistImportResponse>(client, user, HttpMethod.Post,
                $"{Playlists}/import", new { url = Url, downloadMissing = true });
            Assert.Equal(1, imported.Pending);
            playlistId = imported.PlaylistId;
            firstId = await StageDownloadedFileAsync(host, imported.PlaylistId, firstAudio);
        }
        else
        {
            firstId = await UploadAsync(client, admin, firstAudio);
        }

        await SendAsync<LibraryImportItemDto>(client, admin, HttpMethod.Patch, $"{Imports}/{firstId}",
            new
            {
                releaseDate = "2024-01-01", releaseYear = 2024, trackNumber = 1, discNumber = 1,
                regionCategory = "欧美", genres = new[] { "Pop" }, originalGenres = new[] { "Pop" },
                albumArtists = new[] { ArtistName }
            });
        var first = await ProcessAsync(host, app.Services, firstId);
        Assert.Equal(Original, first.Lyrics);
        Assert.NotNull(first.ArtworkStorageKey);
        await SendAsync<LibraryImportItemDto>(client, admin, HttpMethod.Patch, $"{Imports}/{firstId}",
            new { translatedLyrics = Translation, regionCategory = "欧美" });
        var published = await SendAsync<PublishImportItemResultDto>(client, admin, HttpMethod.Post,
            $"{Imports}/{firstId}/publish?forceFulfill=false");
        var trackId = published.TrackId;
        Assert.Equal(trackId, Assert.Single(host.Db.Queryable<Track>().ToList()).Id);
        var initialTasks = host.Db.Queryable<ExternalDownloadTask>().Count();
        Assert.Equal(playlistFirst ? 1 : 0, initialTasks);
        // Only the second entry, subsequent settlement and playback are required to be offline.
        outbound.Requests.Clear();
        if (playlistFirst)
        {
            using (var scope = app.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<PlaylistImportService>()
                    .ResolvePendingAsync(playlistId!.Value, default);
            Assert.Equal(trackId, Assert.Single(host.Db.Queryable<UserPlaylistTrack>().ToList()).TrackId);
            var secondAudio = await AudioAsync(host, "256k", complete: false);
            var secondId = await UploadAsync(client, admin, secondAudio);
            var second = await ProcessAsync(host, app.Services, secondId);
            Assert.NotEqual(first.ContentHash, second.ContentHash);
            Assert.Equal(2024, second.ReleaseYear);
            Assert.NotNull(second.ArtworkStorageKey);
            Assert.Equal(Original, second.Lyrics);
            Assert.Equal(Translation, second.TranslatedLyrics);
            Assert.True(ImportScoringPolicy.HasCurrentMachineEvidence(second));
            // Check an alternative original on the detached item only. Its translation cannot
            // be borrowed from a different lyric even when the recording is identical.
            using (var scope = app.Services.CreateScope())
            {
                second.Lyrics = "[00:00.00]Alternate text";
                ImportLyrics.ClearTranslation(second);
                await ImportCatalog.FillMissingMetadataAsync(host.Db, second, null,
                    scope.ServiceProvider.GetRequiredService<LibraryStoragePaths>(),
                    scope.ServiceProvider.GetRequiredService<QuarantineStoragePaths>(), null, default);
                Assert.Null(second.TranslatedLyrics);
            }
            Assert.Empty(outbound.Requests);
            await SendAsync<EnrichImportItemResultDto>(client, admin, HttpMethod.Post, $"{Imports}/{secondId}/enrich");
            Assert.Empty(outbound.Requests);
            var rematch = await SendAsync<BulkPublishResultDto>(client, admin, HttpMethod.Post, $"{Imports}/rematch-publish");
            var row = Assert.Single(rematch.Items);
            Assert.Equal(secondId, row.ItemId);
            Assert.True(row.Published, row.Error);
            Assert.Equal(trackId, row.TrackId);
            Assert.Equal(trackId, host.Db.Queryable<LibraryImportItem>().Single(item => item.Id == secondId).PublishedTrackId);
        }
        else
        {
            var preview = await SendAsync<PlaylistImportParseResponse>(client, user, HttpMethod.Post,
                $"{Playlists}/parse", new { url = Url });
            Assert.Equal(trackId, Assert.Single(preview.Tracks).MatchedTrackId);
            Assert.Empty(host.Db.Queryable<UserPlaylist>().ToList());
            var queued = await SendAsync<PlaylistDownloadQueueResponse>(client, user, HttpMethod.Post,
                $"{Playlists}/queue", new { url = Url });
            Assert.Equal(1, queued.Matched);
            Assert.Equal(0, queued.Queued);
            Assert.Empty(host.Db.Queryable<UserPlaylist>().ToList());
            var imported = await SendAsync<PlaylistImportResponse>(client, user, HttpMethod.Post,
                $"{Playlists}/import", new { url = Url, downloadMissing = true });
            Assert.Equal(1, imported.Matched);
            Assert.Equal(0, imported.Pending);
            Assert.Equal(trackId, Assert.Single(host.Db.Queryable<UserPlaylistTrack>().ToList()).TrackId);
            // The admin duplicate rule applies to the whole batch even if one file is new.
            var asset = Assert.Single(host.Db.Queryable<MediaAsset>().Where(a => a.IsOriginal).ToList());
            var bytes = await File.ReadAllBytesAsync(Path.Combine(host.TemporaryRoot, "library", asset.StorageKey));
            using var duplicate = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/library/imports")
            {
                Content = new MultipartFormDataContent
                {
                    { new ByteArrayContent(bytes), "files", "duplicate.mp3" },
                    { new ByteArrayContent(await AudioAsync(host, "256k", complete: false)), "files", "new.mp3" }
                }
            };
            duplicate.As(admin);
            using var rejected = await client.SendAsync(duplicate);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            Assert.Single(host.Db.Queryable<LibraryImportItem>().ToList());
        }
        Assert.Equal(trackId, Assert.Single(host.Db.Queryable<Track>().ToList()).Id);
        Assert.Equal(initialTasks, host.Db.Queryable<ExternalDownloadTask>().Count());
        Assert.Empty(host.Db.Queryable<UserPlaylistPendingTrack>().ToList());
        Assert.Empty(host.Db.Queryable<PlaylistDownloadQueueItem>().ToList());
        using var play = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tracks/{trackId}/stream");
        play.As(user);
        using var streamed = await client.SendAsync(play);
        Assert.Equal(HttpStatusCode.OK, streamed.StatusCode);
        Assert.NotEmpty(await streamed.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, parser.Calls);
        Assert.Empty(outbound.Requests);
    }

    private static async Task<Guid> UploadAsync(HttpClient client, ApiSession actor, byte[] bytes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/library/imports")
        {
            Content = new MultipartFormDataContent { { new ByteArrayContent(bytes), "files", "fixture.mp3" } }
        };
        request.As(actor);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var batch = await response.Content.ReadApiDataAsync<LibraryImportBatchDto>();
        return Assert.Single(batch!.Items).Id;
    }

    private static async Task<LibraryImportItem> ProcessAsync(ApiTestHost host, IServiceProvider services, Guid id)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<LibraryImportJob>().ProcessAsync(id, default);
        var saved = host.Db.Queryable<LibraryImportItem>().Single(item => item.Id == id);
        Assert.True(saved.Status == LibraryImportItemStatuses.PendingReview,
            $"Unexpected import status {saved.Status} {saved.ErrorCode} {saved.ErrorMessage}");
        Assert.Null(saved.PublishedTrackId);
        return saved;
    }

    // Substitute only the transport handoff. The downloaded bytes still go through
    // the real import worker, review, publish and playlist settlement.
    private static async Task<Guid> StageDownloadedFileAsync(ApiTestHost host, Guid playlistId, byte[] bytes)
    {
        var playlist = host.Db.Queryable<UserPlaylist>().Single(row => row.Id == playlistId);
        var pending = host.Db.Queryable<UserPlaylistPendingTrack>().Single(row => row.PlaylistId == playlistId);
        var batch = new LibraryImportBatch { CreatedByUserId = playlist.UserId, Status = LibraryImportStatuses.Queued };
        var item = new LibraryImportItem
        {
            BatchId = batch.Id, DisplayName = "fixture.mp3", SourceStorageKey = "fixture.mp3",
            Status = LibraryImportItemStatuses.Uploaded, SourceProvider = "netease", SizeBytes = bytes.Length,
            ContentHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            ReleaseDate = "2024-01-01", ReleaseYear = 2024, TrackNumber = 1, DiscNumber = 1,
            RegionCategory = "欧美", GenresJson = "[\"Pop\"]", OriginalGenresJson = "[\"Pop\"]",
            AlbumArtistsJson = "[\"Round Trip Artist\"]"
        };
        var task = new ExternalDownloadTask
        {
            CreatedByUserId = playlist.UserId, ImportItemId = item.Id, Status = ExternalDownloadTaskStatuses.ImportQueued,
            SourceProvider = item.SourceProvider, ProviderTrackId = "101", Title = Song, AlbumTitle = AlbumName,
            ArtistsJson = pending.ArtistsJson, DurationMs = pending.DurationMs,
            OriginalPlatform = pending.SourcePlatform, OriginalTrackId = pending.SourceTrackId,
            ExpectedTitle = pending.Title, ExpectedAlbumTitle = pending.AlbumTitle,
            ExpectedArtistsJson = pending.ArtistsJson, ExpectedDurationMs = pending.DurationMs
        };
        await File.WriteAllBytesAsync(Path.Combine(host.TemporaryRoot, "quarantine", item.SourceStorageKey), bytes);
        host.Db.Insertable(batch).ExecuteCommand();
        host.Db.Insertable(item).ExecuteCommand();
        host.Db.Insertable(task).ExecuteCommand();
        pending.DownloadTaskId = task.Id;
        pending.Status = "downloading";
        host.Db.Updateable(pending).ExecuteCommand();
        return item.Id;
    }

    private static async Task<byte[]> AudioAsync(ApiTestHost host, string bitrate, bool complete)
    {
        var path = Path.Combine(host.TemporaryRoot, $"{bitrate}.mp3");
        var start = new ProcessStartInfo(TestFfmpeg.Options().ExecutablePath) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i",
            "sine=frequency=440:duration=3", "-c:a", "libmp3lame", "-b:a", bitrate, path })
            start.ArgumentList.Add(argument);
        using (var process = Process.Start(start)!)
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        using (var audio = TagLib.File.Create(path))
        {
            audio.Tag.Title = Song;
            audio.Tag.Performers = [ArtistName];
            audio.Tag.Album = AlbumName;
            audio.Tag.Track = 1;
            audio.Tag.Disc = 1;
            audio.Tag.Genres = ["Pop"];
            audio.Tag.AlbumArtists = [ArtistName];
            if (complete)
            {
                audio.Tag.Year = 2024;
                audio.Tag.Lyrics = Original;
                var cover = Path.Combine(host.TemporaryRoot, "fixture.png");
                await File.WriteAllBytesAsync(cover, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/a9sAAAAASUVORK5CYII="));
                audio.Tag.Pictures = [new TagLib.Picture(cover)];
            }
            audio.Save();
        }
        return await File.ReadAllBytesAsync(path);
    }

    private static async Task<T> SendAsync<T>(HttpClient client, ApiSession actor, HttpMethod method,
        string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.As(actor);
        using var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"{url} returned {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadApiDataAsync<T>())!;
    }

    private sealed class CountedParser : IPlaylistParser
    {
        public int Calls { get; private set; }
        public string Platform => "test";
        public bool CanHandle(string url) => url == Url;
        public Task<ParsedPlaylist> ParseAsync(string url, CancellationToken cancellationToken)
        {
            Assert.Equal(Url, url);
            Calls++;
            return Task.FromResult(new ParsedPlaylist("Fixture", null, null,
                [new ParsedPlaylistTrack(Song, [ArtistName], AlbumName, 3000, "501", null)]));
        }
    }

    private sealed class CountedClients : IHttpClientFactory
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public HttpClient CreateClient(string name) => new(new Handler(name, Requests));

        private sealed class Handler(string name, ConcurrentQueue<string> requests) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                requests.Enqueue($"{name} {request.RequestUri?.AbsolutePath}");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
        }
    }
}
