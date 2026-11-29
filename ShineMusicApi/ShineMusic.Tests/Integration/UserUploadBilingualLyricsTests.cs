using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Tests.Acceptance;
using SqlSugar;
using ShineMusic.Tests.Infrastructure;
using Xunit;

namespace ShineMusic.Tests.Integration;

/// <summary>Private upload completion must persist the same bilingual pair that was reviewed or resolved.</summary>
public sealed class UserUploadBilingualLyricsTests : IDisposable
{
    private const string OriginalText = "[00:10.00]Hello\n[00:20.00]Stay with me";
    private readonly PostgresTestDatabase database = new();
    private readonly string root = Directory.CreateTempSubdirectory("shine-upload-bilingual-").FullName;
    private readonly SqlSugarClient db;
    private readonly UserLibraryWorkflowService workflow;

    public UserUploadBilingualLyricsTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(typeof(Track), typeof(MediaAsset), typeof(Artist), typeof(Album), typeof(Genre),
            typeof(Artwork), typeof(TrackArtist), typeof(TrackGenre), typeof(Lyric), typeof(UserLibraryItem),
            typeof(LibraryWorkflowReview), typeof(LibraryImportBatch), typeof(LibraryImportItem));
        var storage = Options.Create(new StorageOptions { LibraryRoot = Path.Combine(root, "library"), QuarantineRoot = Path.Combine(root, "quarantine") });
        var environment = new TestEnvironment { ContentRootPath = root };
        workflow = new(db, new LibraryStoragePaths(storage, environment), new QuarantineStoragePaths(storage, environment),
            Options.Create(new LibraryWorkflowOptions()), NullLogger<UserLibraryWorkflowService>.Instance);
    }

    [Theory]
    [InlineData(LyricFormats.Lrc, "[00:10.00]你好\n[00:20.00]留在我身边")]
    [InlineData(LyricFormats.Plain, "你好\n留在我身边")]
    public async Task CompletionPersistsOriginalAndLinkedTranslationForPrivatePlayerReadback(string format, string translatedText)
    {
        var owner = Guid.NewGuid();
        var batch = new LibraryImportBatch { CreatedByUserId = owner };
        db.Insertable(batch).ExecuteCommand();
        var attempt = Guid.NewGuid();
        var item = new LibraryImportItem
        {
            BatchId = batch.Id, DisplayName = "bilingual.flac", SourceStorageKey = "validated.flac", ContentHash = "pending",
            Title = "Bilingual upload", Container = "flac", Codec = "flac", IsUserUpload = true,
            Status = LibraryImportItemStatuses.ParsingMetadata, WorkerId = "bilingual-test", AttemptId = attempt,
            LeaseUntilUtc = DateTime.UtcNow.AddMinutes(5), Lyrics = OriginalText, LyricsSource = "lrclib",
            LyricsConfidence = .91, LyricsProviderId = "original-source-id", TranslatedLyrics = translatedText,
            TranslationSource = "netease", TranslationProviderId = "translated-source-id"
        };
        db.Insertable(item).ExecuteCommand();
        // CompleteUpload consumes a prevalidated original; no codec probe or external lyric network is needed here.
        var sourcePath = Path.Combine(root, "validated.flac");
        await File.WriteAllBytesAsync(sourcePath, Encoding.UTF8.GetBytes("validated audio fixture"));

        await workflow.CompleteUploadAsync(item, owner, sourcePath, attempt, default);

        var trackId = Assert.IsType<Guid>(item.PublishedTrackId);
        var savedItem = db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
        Assert.Equal(LibraryImportItemStatuses.Published, savedItem.Status);
        Assert.Equal(translatedText, savedItem.TranslatedLyrics);
        var savedTrack = db.Queryable<Track>().Single(row => row.Id == trackId);
        Assert.Equal(owner, savedTrack.OwnerUserId);
        Assert.Null(savedTrack.PublishedAt);
        var rows = db.Queryable<Lyric>().Where(row => row.TrackId == trackId).ToList();
        var original = Assert.Single(rows, row => row.Role == LyricRoles.Original);
        var translated = Assert.Single(rows, row => row.Role == LyricRoles.Translation);
        Assert.True(original.IsDefault);
        Assert.False(translated.IsDefault);
        Assert.Equal(OriginalText, original.Content);
        Assert.Equal("lrclib", original.Source);
        Assert.Equal("original-source-id", original.ProviderId);
        Assert.Equal(.91, original.Confidence);
        Assert.Equal(original.Id, translated.TranslationOfLyricId);
        Assert.Equal("zh-CN", translated.Language);
        Assert.Equal(format, translated.Format);
        Assert.Equal(translatedText, translated.Content);
        Assert.Equal("netease", translated.Source);
        Assert.Equal("translated-source-id", translated.ProviderId);

        var controller = new LyricController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", owner.ToString())], "test"))
            } }
        };
        var readback = Assert.IsType<List<LyricDto>>(Assert.IsAssignableFrom<IValueHttpResult>(
            await controller.GetTrackLyrics(db, trackId, default)).Value);
        Assert.Equal(2, readback.Count);
        Assert.Equal(original.Id, readback[0].Id);
        Assert.Equal(original.Id, Assert.Single(readback, row => row.Role == LyricRoles.Translation).TranslationOfLyricId);
        Assert.Equal(translatedText, Assert.Single(readback, row => row.Role == LyricRoles.Translation).Content);
        var defaultLyric = Assert.IsType<LyricDto>(Assert.IsAssignableFrom<IValueHttpResult>(
            await controller.GetTrackDefaultLyric(db, trackId, default)).Value);
        Assert.Equal(original.Id, defaultLyric.Id);

        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())], "test"));
        Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(await controller.GetTrackLyrics(db, trackId, default)).StatusCode);
    }

    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
        Directory.Delete(root, true);
}
}
