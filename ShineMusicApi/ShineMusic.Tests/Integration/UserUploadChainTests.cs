using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Services;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.Messaging;
using SqlSugar;
using Xunit;
using ShineMusic.Tests.Infrastructure;

namespace ShineMusic.Tests.Integration;

/// <summary>Real multipart, media processing, private library and HTTP Range delivery; isolated PostgreSQL/files only.</summary>
[Collection(L3aCollection.Name)]
public sealed class UserUploadChainTests
{
    public static IEnumerable<object?[]> Sources()
    {
        yield return [null, false];
        yield return [null, true];
        var directory = Environment.GetEnvironmentVariable("SHINEMUSIC_TEST_USER_AUDIO_DIR");
        if (!string.IsNullOrWhiteSpace(directory))
            foreach (var path in Directory.EnumerateFiles(directory, "*.flac").Order())
                yield return [Path.GetFullPath(path), false];
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task Upload_process_private_library_stream_and_reupload(string? sourcePath, bool appendTrailingData)
    {
        using var factory = new UserUploadChainFactory();
        var userId = Guid.NewGuid();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", userId.ToString());
        var source = sourcePath ?? Path.Combine(factory.Root, "generated.flac");
        if (sourcePath is null)
        {
            await GenerateAsync(source);
            if (appendTrailingData)
            {
                await using var tail = new FileStream(source, FileMode.Append, FileAccess.Write);
                await tail.WriteAsync(Encoding.ASCII.GetBytes("non-audio trailing data after complete FLAC frames"));
            }
        }
        var originalHash = System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(source));

        using var uploaded = await UploadAsync(client, source);
        Assert.Equal(HttpStatusCode.Accepted, uploaded.StatusCode);
        using var upload = ApiResponseTestExtensions.ParseApiData(await uploaded.Content.ReadAsStringAsync());
        var batchId = upload.RootElement.GetProperty("batchId").GetGuid();
        var itemId = Assert.Single(upload.RootElement.GetProperty("queued").EnumerateArray()).GetProperty("itemId").GetGuid();
        Assert.Contains(factory.Bus.Messages, message => message.Queue == QueueNames.Imports && message.Id == itemId);
        Assert.Equal(0, factory.Db.Queryable<Track>().Count());
        var staged = factory.Db.Queryable<LibraryImportItem>().Single(item => item.Id == itemId);
        var stagedPath = Path.Combine(factory.QuarantineRoot, staged.SourceStorageKey);
        Assert.Equal(originalHash, System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(stagedPath)));

        using (var queuedResponse = await client.GetAsync($"/api/v1/me/uploads/{batchId}"))
        {
            Assert.Equal(HttpStatusCode.OK, queuedResponse.StatusCode);
            using var queued = ApiResponseTestExtensions.ParseApiData(await queuedResponse.Content.ReadAsStringAsync());
            Assert.Equal("uploaded", Assert.Single(queued.RootElement.GetProperty("items").EnumerateArray()).GetProperty("status").GetString());
        }
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<LibraryImportJob>().ProcessAsync(itemId, CancellationToken.None);

        var processed = factory.Db.Queryable<LibraryImportItem>().Single(item => item.Id == itemId);
        Assert.True(processed.Status == LibraryImportItemStatuses.Published,
            $"Unexpected status {processed.Status}: {processed.ErrorCode} {processed.ErrorMessage}");
        Assert.Null(processed.ErrorCode);
        var trackId = Assert.IsType<Guid>(processed.PublishedTrackId);
        var track = factory.Db.Queryable<Track>().Single(row => row.Id == trackId);
        Assert.Equal(userId, track.OwnerUserId);
        Assert.Null(track.PublishedAt);

        using (var statusResponse = await client.GetAsync($"/api/v1/me/uploads/{batchId}"))
        {
            Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
            using var status = ApiResponseTestExtensions.ParseApiData(await statusResponse.Content.ReadAsStringAsync());
            var item = Assert.Single(status.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal("published", item.GetProperty("status").GetString());
            Assert.Equal(trackId, item.GetProperty("trackId").GetGuid());
        }
        using (var libraryResponse = await client.GetAsync("/api/v1/me/library"))
        {
            Assert.Equal(HttpStatusCode.OK, libraryResponse.StatusCode);
            using var library = ApiResponseTestExtensions.ParseApiData(await libraryResponse.Content.ReadAsStringAsync());
            var item = Assert.Single(library.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(trackId, item.GetProperty("trackId").GetGuid());
            Assert.False(item.GetProperty("isPublic").GetBoolean());
        }

        var asset = factory.Db.Queryable<MediaAsset>().Single(row => row.TrackId == trackId && row.IsPrimary);
        Assert.True(asset.IsOriginal);
        var mediaPath = Path.Combine(factory.LibraryRoot, asset.StorageKey);
        Assert.Equal(originalHash, System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(mediaPath)));
        await factory.Services.GetRequiredService<FfmpegMediaService>().ValidateCompleteAsync(mediaPath, CancellationToken.None);
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tracks/{trackId}/stream"))
        {
            request.Headers.Range = new RangeHeaderValue(0, 31);
            using var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal("audio/flac", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new FileInfo(mediaPath).Length, response.Content.Headers.ContentRange?.Length);
            Assert.Equal(32, bytes.Length);
            Assert.Equal("fLaC", Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Contains("private", response.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tracks/{trackId}/stream?format=aac"))
        {
            request.Headers.Range = new RangeHeaderValue(0, 31);
            using var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal("audio/mp4", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("ftyp", Encoding.ASCII.GetString(bytes, 4, 4));
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.EnumerateFiles(factory.TemporaryPlaybackRoot, "*.m4a").Any());
            // A rendition is transient; the retained original and its quality record are unchanged.
            Assert.Equal(1, factory.Db.Queryable<MediaAsset>().Count());
            Assert.Equal(originalHash, System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(mediaPath)));
        }

        using (var repeated = await UploadAsync(client, source))
        {
            Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
            using var repeat = ApiResponseTestExtensions.ParseApiData(await repeated.Content.ReadAsStringAsync());
            Assert.Equal(trackId, Assert.Single(repeat.RootElement.GetProperty("referenced").EnumerateArray()).GetProperty("trackId").GetGuid());
            Assert.Empty(repeat.RootElement.GetProperty("queued").EnumerateArray());
        }
        Assert.Equal(1, factory.Db.Queryable<Track>().Count());
        Assert.Equal(1, factory.Db.Queryable<MediaAsset>().Count());
        Assert.Equal(1, factory.Db.Queryable<UserLibraryItem>().Count());

        using var other = factory.CreateClient();
        other.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
        using var otherBatch = await other.GetAsync($"/api/v1/me/uploads/{batchId}");
        using var otherStream = await other.GetAsync($"/api/v1/tracks/{trackId}/stream");
        Assert.Equal(HttpStatusCode.NotFound, otherBatch.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherStream.StatusCode);
        Assert.Contains("private", otherStream.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no-store", otherStream.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(originalHash, System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(source)));
    }

    [Fact]
    public async Task Batch_upload_pairs_sidecars_and_retains_one_embedded_original_per_song()
    {
        using var factory = new UserUploadChainFactory();
        var userId = Guid.NewGuid();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", userId.ToString());
        var songs = new[]
        {
            (Artist: "刘诗诗", Title: "等你的季节", Lyrics: "[00:00.20]第一首歌词\n[00:00.80]保留时间轴"),
            (Artist: "郁可唯", Title: "茶汤", Lyrics: "[00:00.20]第二首歌词\n[00:00.80]不与第一首错配")
        };
        var source = Path.Combine(factory.Root, "batch-source.flac");
        await GenerateAsync(source);
        var sourceBytes = await File.ReadAllBytesAsync(source);
        using var form = new MultipartFormDataContent();
        // Deliberately mix the order: pairing must use names rather than adjacency.
        foreach (var song in songs.Reverse())
            form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(song.Lyrics)), "files", $"{song.Artist} - {song.Title}.lrc");
        foreach (var song in songs)
            form.Add(new ByteArrayContent(sourceBytes), "files", $"{song.Artist} - {song.Title}.flac");
        using var uploaded = await client.PostAsync("/api/v1/me/uploads", form);
        Assert.Equal(HttpStatusCode.Accepted, uploaded.StatusCode);
        using var upload = ApiResponseTestExtensions.ParseApiData(await uploaded.Content.ReadAsStringAsync());
        var queued = upload.RootElement.GetProperty("queued").EnumerateArray().ToArray();
        Assert.Equal(songs.Length, queued.Length);
        foreach (var entry in queued)
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<LibraryImportJob>()
                .ProcessAsync(entry.GetProperty("itemId").GetGuid(), CancellationToken.None);
        }

        foreach (var song in songs)
        {
            var processed = factory.Db.Queryable<LibraryImportItem>()
                .Single(item => item.DisplayName == $"{song.Artist} - {song.Title}.flac");
            Assert.True(processed.Status == LibraryImportItemStatuses.Published,
                $"Unexpected status {processed.Status}: {processed.ErrorCode} {processed.ErrorMessage}");
            Assert.Equal(song.Title, processed.Title);
            Assert.Equal(new[] { song.Artist }, MetadataMerge.List(processed.ArtistsJson));
            var trackId = Assert.IsType<Guid>(processed.PublishedTrackId);
            var track = factory.Db.Queryable<Track>().Single(row => row.Id == trackId);
            Assert.Equal(song.Title, track.Title);
            Assert.Equal(userId, track.OwnerUserId);
            var lyric = Assert.Single(factory.Db.Queryable<Lyric>().Where(row => row.TrackId == trackId).ToList());
            Assert.Equal(song.Lyrics, lyric.Content);
            Assert.Equal(LyricFormats.Lrc, lyric.Format);
            var asset = Assert.Single(factory.Db.Queryable<MediaAsset>().Where(row => row.TrackId == trackId).ToList());
            Assert.True(asset.IsOriginal);
            Assert.True(asset.IsPrimary);
            Assert.Equal("flac", asset.Codec);
            var storedPath = Path.Combine(factory.LibraryRoot, asset.StorageKey);
            using (var media = TagLib.File.Create(storedPath))
            {
                Assert.Equal(song.Title, media.Tag.Title);
                Assert.Equal(new[] { song.Artist }, media.Tag.Performers);
                Assert.Equal(song.Lyrics, media.Tag.Lyrics);
            }
            var storedBytes = await File.ReadAllBytesAsync(storedPath);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(storedBytes)).ToLowerInvariant();
            Assert.Equal(hash, asset.ContentHash);
            Assert.Equal(hash, processed.ContentHash);
            Assert.Equal(storedBytes.LongLength, processed.SizeBytes);
            await factory.Services.GetRequiredService<FfmpegMediaService>().ValidateCompleteAsync(storedPath, CancellationToken.None);
        }
        Assert.Equal(songs.Length, factory.Db.Queryable<Track>().Count());
        Assert.Equal(songs.Length, factory.Db.Queryable<MediaAsset>().Count());
        Assert.Equal(songs.Length, factory.Db.Queryable<UserLibraryItem>().Count());
        Assert.Empty(Directory.EnumerateFiles(factory.QuarantineRoot, "*.lrc", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(factory.LibraryRoot, "*.lrc", SearchOption.AllDirectories));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source));
    }

    [Fact]
    public async Task Reuploading_same_audio_with_sidecar_updates_existing_private_original_and_player_lyrics()
    {
        using var factory = new UserUploadChainFactory();
        using var client = factory.CreateClient();
        var userId = Guid.NewGuid();
        client.DefaultRequestHeaders.Add("X-Test-User", userId.ToString());
        var source = Path.Combine(factory.Root, "刘诗诗 - 等你的季节.flac");
        const string lyrics = "[00:00.20]后来补充的歌词\n[00:00.80]保留原曲与时间轴";
        await GenerateAsync(source);
        var sourceBytes = await File.ReadAllBytesAsync(source);
        Guid originalTrackId;
        Guid originalAssetId;
        string originalHash;
        using (var firstUpload = await UploadAsync(client, source))
        {
            Assert.Equal(HttpStatusCode.Accepted, firstUpload.StatusCode);
            using var first = ApiResponseTestExtensions.ParseApiData(await firstUpload.Content.ReadAsStringAsync());
            var itemId = Assert.Single(first.RootElement.GetProperty("queued").EnumerateArray()).GetProperty("itemId").GetGuid();
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<LibraryImportJob>().ProcessAsync(itemId, CancellationToken.None);
            var processed = factory.Db.Queryable<LibraryImportItem>().Single(item => item.Id == itemId);
            Assert.True(processed.Status == LibraryImportItemStatuses.Published,
                $"Unexpected first status {processed.Status}: {processed.ErrorCode} {processed.ErrorMessage}");
            originalTrackId = Assert.IsType<Guid>(processed.PublishedTrackId);
            var asset = factory.Db.Queryable<MediaAsset>().Single(row => row.TrackId == originalTrackId && row.IsPrimary);
            originalAssetId = asset.Id;
            originalHash = asset.ContentHash;
            Assert.Empty(factory.Db.Queryable<Lyric>().Where(row => row.TrackId == originalTrackId).ToList());
            using var original = TagLib.File.Create(Path.Combine(factory.LibraryRoot, asset.StorageKey));
            Assert.True(string.IsNullOrWhiteSpace(original.Tag.Lyrics));
        }

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(sourceBytes), "files", Path.GetFileName(source));
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(lyrics)), "files", "刘诗诗 - 等你的季节.lrc");
        using var repeated = await client.PostAsync("/api/v1/me/uploads", form);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        using var second = ApiResponseTestExtensions.ParseApiData(await repeated.Content.ReadAsStringAsync());
        // Identical audio bytes must still enter processing when a paired lyric was supplied.
        Assert.Empty(second.RootElement.GetProperty("referenced").EnumerateArray());
        var secondItemId = Assert.Single(second.RootElement.GetProperty("queued").EnumerateArray()).GetProperty("itemId").GetGuid();
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<LibraryImportJob>().ProcessAsync(secondItemId, CancellationToken.None);
        var updated = factory.Db.Queryable<LibraryImportItem>().Single(item => item.Id == secondItemId);
        Assert.True(updated.Status == LibraryImportItemStatuses.Published,
            $"Unexpected reupload status {updated.Status}: {updated.ErrorCode} {updated.ErrorMessage}");
        Assert.Equal(originalTrackId, updated.PublishedTrackId);
        Assert.Equal(LyricsSources.Sidecar, updated.LyricsSource);
        Assert.Equal(1, factory.Db.Queryable<Track>().Count());
        Assert.Equal(1, factory.Db.Queryable<UserLibraryItem>().Count());
        var activeAsset = Assert.Single(factory.Db.Queryable<MediaAsset>()
            .Where(row => row.TrackId == originalTrackId && row.IsPrimary && row.IsPublished).ToList());
        Assert.True(activeAsset.IsOriginal);
        Assert.NotEqual(originalAssetId, activeAsset.Id);
        Assert.NotEqual(originalHash, activeAsset.ContentHash);
        var retired = factory.Db.Queryable<MediaAsset>().Single(row => row.Id == originalAssetId);
        Assert.False(retired.IsPrimary);
        Assert.False(retired.IsPublished);
        var storedPath = Path.Combine(factory.LibraryRoot, activeAsset.StorageKey);
        using (var media = TagLib.File.Create(storedPath))
            Assert.Equal(lyrics, media.Tag.Lyrics);
        var storedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(storedPath))).ToLowerInvariant();
        Assert.Equal(storedHash, activeAsset.ContentHash);
        Assert.Equal(storedHash, updated.ContentHash);
        var savedLyrics = Assert.Single(factory.Db.Queryable<Lyric>().Where(row => row.TrackId == originalTrackId).ToList());
        Assert.Equal(lyrics, savedLyrics.Content);
        using var lyricResponse = await client.GetAsync($"/api/v1/tracks/{originalTrackId}/lyrics");
        Assert.Equal(HttpStatusCode.OK, lyricResponse.StatusCode);
        using var playerLyrics = ApiResponseTestExtensions.ParseApiData(await lyricResponse.Content.ReadAsStringAsync());
        Assert.Equal(lyrics, Assert.Single(playerLyrics.RootElement.EnumerateArray()).GetProperty("content").GetString());
        Assert.Empty(Directory.EnumerateFiles(factory.QuarantineRoot, "*.lrc", SearchOption.AllDirectories));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source));
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string source)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(source)), "files", Path.GetFileName(source));
        return await client.PostAsync("/api/v1/me/uploads", form);
    }

    private static async Task GenerateAsync(string path)
    {
        var start = new ProcessStartInfo(TestFfmpeg.Options().ExecutablePath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-nostdin", "-hide_banner", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=2", "-c:a", "flac", path })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
    }
}

public sealed class UserUploadChainFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _previousEnvironment = [];
    private readonly string _previousWorkingDirectory = Environment.CurrentDirectory;
    private readonly PostgresTestDatabase database = new();
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "shine-user-upload-chain-" + Guid.NewGuid().ToString("N"));
    public string LibraryRoot => Path.Combine(Root, "library");
    public string QuarantineRoot => Path.Combine(Root, "quarantine");
    public string TemporaryPlaybackRoot => Path.Combine(Root, "temporary-playback");
    public SqlSugarClient Db { get; }
    public UploadChainBus Bus { get; } = new();

    public UserUploadChainFactory()
    {
        foreach (var (key, value) in new[] {
            ("Auth__SigningKey", "Upload-Chain-Integration-Test-Key-0123456789-abcdef"),
            ("Worker__Mode", "none"), ("Redis__ConnectionString", ""), ("Features__UserUploads", "true") })
        {
            _previousEnvironment[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, value);
        }
        Environment.CurrentDirectory = ApiDirectory();
        Directory.CreateDirectory(Root);
        Db = database.CreateClient();
        Db.CodeFirst.InitTables(typeof(Track), typeof(Artist), typeof(Album), typeof(Genre), typeof(Artwork),
            typeof(TrackArtist), typeof(AlbumArtist), typeof(TrackGenre), typeof(Lyric), typeof(MediaAsset),
            typeof(UserLibraryItem), typeof(LibraryImportBatch), typeof(LibraryImportItem), typeof(ExternalDownloadTask),
            typeof(LibraryWorkflowReview), typeof(UserNotification), typeof(MessageOutboxEntry));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(ApiDirectory());
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IStartupBootstrap>();
            services.AddSingleton<IStartupBootstrap, NoopStartupBootstrap>();
            services.RemoveAll<IHostedService>();
            services.RemoveAll<ISqlSugarClient>();
            services.AddSingleton<ISqlSugarClient>(Db);
            services.RemoveAll<IRabbitMessageBus>();
            services.AddSingleton<IRabbitMessageBus>(Bus);
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory, OfflineUploadHttpFactory>();
            services.PostConfigure<StorageOptions>(options => { options.LibraryRoot = LibraryRoot; options.QuarantineRoot = QuarantineRoot; });
            services.PostConfigure<TemporaryPlaybackOptions>(options => options.CacheDirectory = TemporaryPlaybackRoot);
            services.PostConfigure<LyricsOptions>(options => options.AutoFetchEnabled = false);
            services.PostConfigure<FfmpegOptions>(options =>
            {
                var ffmpeg = TestFfmpeg.Options();
                options.ExecutablePath = ffmpeg.ExecutablePath;
                options.ProbeExecutablePath = ffmpeg.ProbeExecutablePath;
            });
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "UploadTest";
                options.DefaultChallengeScheme = "UploadTest";
            }).AddScheme<AuthenticationSchemeOptions, UploadTestAuthenticationHandler>("UploadTest", _ => { });
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        Db.Dispose();
        database.Dispose();
        Environment.CurrentDirectory = _previousWorkingDirectory;
        foreach (var (key, value) in _previousEnvironment) Environment.SetEnvironmentVariable(key, value);
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }

    private static string ApiDirectory() => TestProjectPaths.ApiDirectory();
}

public sealed class UploadChainBus : IRabbitMessageBus
{
    public List<(string Queue, Guid Id)> Messages { get; } = [];
    public Task PublishAsync(string queue, Guid id, CancellationToken cancellationToken = default)
    {
        Messages.Add((queue, id));
        return Task.CompletedTask;
    }
}

public sealed class OfflineUploadHttpFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new OfflineUploadHttpHandler());
    private sealed class OfflineUploadHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}

public sealed class UploadTestAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Guid.TryParse(Request.Headers["X-Test-User"].ToString(), out var userId))
            return Task.FromResult(AuthenticateResult.NoResult());
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString())], Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}
