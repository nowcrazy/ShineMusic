using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using SqlSugar;
using ShineMusic.Tests.Infrastructure;
using Xunit;

namespace ShineMusic.Tests.Integration;

/// <summary>Exercises bilingual lyric relationships and review edits against a real SQL store.</summary>
public sealed class BilingualLyricsManagementTests : IDisposable
{
    private const string OriginalText = "[00:10]Hello\n[00:20]Stay with me";
    private const string TranslatedText = "[00:10]你好\n[00:20]留在我身边";
    private readonly Guid actor = Guid.NewGuid();
    private readonly IOptions<SongRequestFulfillmentOptions> fulfillment = Options.Create(new SongRequestFulfillmentOptions());
    private readonly PostgresTestDatabase database = new();
    private readonly SqlSugarClient db;

    public BilingualLyricsManagementTests()
    {
        db = database.CreateClient();
        db.CodeFirst.InitTables(
            typeof(Track), typeof(Lyric), typeof(AdminAuditEntry), typeof(LibraryImportBatch), typeof(LibraryImportItem));
    }

    [Fact]
    public async Task CreateAndReadTranslationRetainsSameTrackParentAndDefaultOriginal()
    {
        var track = Track();
        var management = Controller<LyricManagementController>();
        var original = Value<LyricDto>(await management.CreateLyric(track.Id,
            new("en", "lrc", OriginalText, true), db, default));
        var translation = Value<LyricDto>(await management.CreateLyric(track.Id,
            new(null, "lrc", TranslatedText, false, LyricRoles.Translation, original.Id), db, default));

        Assert.Equal("zh-CN", translation.Language);
        Assert.Equal(LyricRoles.Translation, translation.Role);
        Assert.Equal(original.Id, translation.TranslationOfLyricId);
        Assert.False(translation.IsDefault);
        var saved = db.Queryable<Lyric>().Single(row => row.Id == translation.Id);
        Assert.Equal(track.Id, saved.TrackId);
        Assert.Equal(LyricsSources.Manual, saved.Source);
        var publicController = Controller<LyricController>();
        var current = Value<LyricDto>(await publicController.GetTrackDefaultLyric(db, track.Id, default));
        Assert.Equal(original.Id, current.Id);
        var all = Value<List<LyricDto>>(await publicController.GetTrackLyrics(db, track.Id, default));
        Assert.Equal(2, all.Count);
        Assert.Equal(original.Id, all[0].Id);
        Assert.Equal(original.Id, Assert.Single(all, row => row.Role == LyricRoles.Translation).TranslationOfLyricId);
    }

    [Theory]
    [InlineData("cross-track")]
    [InlineData("translation-parent")]
    [InlineData("missing-parent")]
    [InlineData("default-translation")]
    [InlineData("original-with-parent")]
    public async Task CreationRejectsInvalidAssociationWithoutInsertingOrChangingDefault(string invalid)
    {
        var track = Track();
        var original = Original(track.Id);
        var elsewhere = Original(Track().Id);
        var existingTranslation = Translation(track.Id, original.Id);
        var parentId = invalid switch
        {
            "cross-track" => elsewhere.Id,
            "translation-parent" => existingTranslation.Id,
            "missing-parent" => (Guid?)null,
            _ => original.Id
        };
        var role = invalid == "original-with-parent" ? LyricRoles.Original : LyricRoles.Translation;
        var request = new CreateLyricRequest("zh-CN", "lrc", TranslatedText,
            invalid == "default-translation", role, parentId);

        Assert.Equal(400, Status(await Controller<LyricManagementController>().CreateLyric(track.Id, request, db, default)));
        Assert.Equal(3, db.Queryable<Lyric>().Count());
        Assert.True(db.Queryable<Lyric>().Single(row => row.Id == original.Id).IsDefault);
        Assert.Empty(db.Queryable<AdminAuditEntry>().ToList());
    }

    [Theory]
    [InlineData("self")]
    [InlineData("cross-track")]
    [InlineData("translation-parent")]
    [InlineData("default-translation")]
    public async Task TranslationUpdateRejectsInvalidAssociationWithoutMutatingContent(string invalid)
    {
        var track = Track();
        var original = Original(track.Id);
        var translation = Translation(track.Id, original.Id);
        var anotherTranslation = Translation(track.Id, original.Id);
        var elsewhere = Original(Track().Id);
        var parentId = invalid switch
        {
            "self" => translation.Id,
            "cross-track" => elsewhere.Id,
            "translation-parent" => anotherTranslation.Id,
            _ => original.Id
        };
        var request = new UpdateLyricRequest(null, null, "changed", invalid == "default-translation" ? true : null,
            LyricRoles.Translation, parentId);
        Assert.Equal(400, Status(await Controller<LyricManagementController>().UpdateLyric(translation.Id, request, db, default)));
        var saved = db.Queryable<Lyric>().Single(row => row.Id == translation.Id);
        Assert.Equal(TranslatedText, saved.Content);
        Assert.Equal(original.Id, saved.TranslationOfLyricId);
        Assert.False(saved.IsDefault);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultEndpointNeverPromotesAnOrphanTranslation(bool includeOriginal)
    {
        var track = Track();
        var orphan = new Lyric
        {
            TrackId = track.Id, Role = LyricRoles.Translation, Language = "zh-CN",
            Content = TranslatedText, IsDefault = true
        };
        db.Insertable(orphan).ExecuteCommand();
        var original = includeOriginal ? Original(track.Id, false) : null;
        var response = await Controller<LyricController>().GetTrackDefaultLyric(db, track.Id, default);
        if (original is null) Assert.Equal(404, Status(response));
        else Assert.Equal(original.Id, Value<LyricDto>(response).Id);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("format")]
    [InlineData("language")]
    public async Task EditingOriginalDetachesTranslationAndPreservesItsBodyForReview(string change)
    {
        var track = Track();
        var original = Original(track.Id);
        var translation = Translation(track.Id, original.Id);
        var request = new UpdateLyricRequest(change == "language" ? "ko" : null,
            change == "format" ? "plain" : null, change == "content" ? "[00:10]New original" : null, null);
        Assert.Equal(200, Status(await Controller<LyricManagementController>().UpdateLyric(original.Id, request, db, default)));
        var saved = db.Queryable<Lyric>().Single(row => row.Id == translation.Id);
        Assert.Null(saved.TranslationOfLyricId);
        Assert.Equal(TranslatedText, saved.Content);
        Assert.Equal(LyricRoles.Translation, saved.Role);
        Assert.False(saved.IsDefault);
    }

    [Fact]
    public async Task DeletingOriginalKeepsDetachedTranslationAndDoesNotExposeItAsDefault()
    {
        var track = Track();
        var original = Original(track.Id);
        var translation = Translation(track.Id, original.Id);
        Assert.Equal(204, Status(await Controller<LyricManagementController>().DeleteLyric(original.Id, db, default)));
        var saved = Assert.Single(db.Queryable<Lyric>().ToList());
        Assert.Equal(translation.Id, saved.Id);
        Assert.Equal(TranslatedText, saved.Content);
        Assert.Null(saved.TranslationOfLyricId);
        Assert.Equal(404, Status(await Controller<LyricController>().GetTrackDefaultLyric(db, track.Id, default)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultOnlySwitchPreservesPlatformProvenanceAndTranslationAssociation(bool makeDefault)
    {
        var track = Track();
        var original = Original(track.Id, !makeDefault);
        Original(track.Id, makeDefault);
        original.Source = "netease";
        original.ProviderId = "trusted-platform-id";
        original.Confidence = .87;
        db.Updateable(original).ExecuteCommand();
        var translation = Translation(track.Id, original.Id);

        Assert.Equal(200, Status(await Controller<LyricManagementController>().UpdateLyric(original.Id,
            new(null, null, null, makeDefault), db, default)));
        var saved = db.Queryable<Lyric>().Single(row => row.Id == original.Id);
        Assert.Equal(makeDefault, saved.IsDefault);
        Assert.Equal("netease", saved.Source);
        Assert.Equal("trusted-platform-id", saved.ProviderId);
        Assert.Equal(.87, saved.Confidence);
        Assert.Equal(OriginalText, saved.Content);
        Assert.Equal(original.Id, db.Queryable<Lyric>().Single(row => row.Id == translation.Id).TranslationOfLyricId);
    }

    [Fact]
    public async Task ImportReviewSavesAndClearsTranslationAndReturnsItThroughDto()
    {
        var item = ImportItem();
        var controller = Controller<LibraryImportController>();
        var response = await controller.UpdateItem(item.Id, Update(translation: TranslatedText), db, fulfillment, default);
        Assert.Equal(200, Status(response));
        var dto = Value<LibraryImportItemDto>(response);
        Assert.Equal(OriginalText, dto.Metadata.Lyrics);
        Assert.Equal(TranslatedText, dto.Metadata.TranslatedLyrics);
        Assert.Equal(LyricsSources.Manual, dto.Metadata.TranslationSource);
        var saved = db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
        Assert.Equal(TranslatedText, saved.TranslatedLyrics);
        Assert.True(MetadataMerge.Locked(saved, "translatedLyrics"));
        var fetched = Value<LibraryImportItemDto>(await controller.GetItem(item.Id, db, fulfillment, default));
        Assert.Equal(TranslatedText, fetched.Metadata.TranslatedLyrics);

        response = await controller.UpdateItem(item.Id, Update(translation: ""), db, fulfillment, default);
        Assert.Equal(200, Status(response));
        Assert.Null(Value<LibraryImportItemDto>(response).Metadata.TranslatedLyrics);
        saved = db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
        Assert.Null(saved.TranslatedLyrics);
        Assert.Null(saved.TranslationSource);
        Assert.Null(saved.TranslationProviderId);
        Assert.Equal(OriginalText, saved.Lyrics);
        Assert.True(MetadataMerge.Locked(saved, "translatedLyrics"));
        var lockedAudit = Assert.Single(MetadataMerge.Audit(saved.MetadataAuditJson), row => row.Field == "translatedLyrics");
        Assert.Equal("null", lockedAudit.ValueJson);
        Assert.Empty(ImportLyrics.ApplyMatch(saved, new LyricsMatch(OriginalText, "netease", 1, "123")
        {
            TranslatedContent = TranslatedText
        }));
        Assert.Null(saved.TranslatedLyrics);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[00:10]Another original")]
    public async Task ImportReviewChangingOriginalClearsStaleTranslation(string updatedOriginal)
    {
        var item = ImportItem();
        item.TranslatedLyrics = TranslatedText;
        item.TranslationSource = "netease";
        item.TranslationProviderId = "123";
        MetadataMerge.Manual(item, "translatedLyrics", TranslatedText);
        db.Updateable(item).ExecuteCommand();
        var response = await Controller<LibraryImportController>().UpdateItem(item.Id, Update(original: updatedOriginal), db, fulfillment, default);
        Assert.Equal(200, Status(response));
        var saved = db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
        Assert.Null(saved.TranslatedLyrics);
        Assert.Null(saved.TranslationSource);
        Assert.Null(saved.TranslationProviderId);
        Assert.Null(Value<LibraryImportItemDto>(response).Metadata.TranslatedLyrics);
        Assert.False(MetadataMerge.Locked(saved, "translatedLyrics"));
        Assert.True(MetadataMerge.Locked(saved, "lyrics"));
        if (!string.IsNullOrWhiteSpace(updatedOriginal))
        {
            Assert.Equal(new[] { "translatedLyrics" }, ImportLyrics.ApplyMatch(saved,
                new LyricsMatch(updatedOriginal, "netease", 1, "new-id") { TranslatedContent = "新原文的译文" }));
            Assert.Equal("新原文的译文", saved.TranslatedLyrics);
        }
    }

    [Fact]
    public async Task ImportReviewCanReplaceOriginalAndExplicitlyConfirmItsNewTranslationTogether()
    {
        var item = ImportItem();
        item.TranslatedLyrics = "旧译文";
        db.Updateable(item).ExecuteCommand();
        var response = await Controller<LibraryImportController>().UpdateItem(item.Id,
            Update("[00:10]New words", "[00:10]新歌词"), db, fulfillment, default);
        Assert.Equal(200, Status(response));
        var saved = db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id);
        Assert.Equal("[00:10]New words", saved.Lyrics);
        Assert.Equal("[00:10]新歌词", saved.TranslatedLyrics);
        Assert.Equal(LyricsSources.Manual, saved.TranslationSource);
    }

    [Fact]
    public async Task ImportReviewRejectsTranslationWithoutOriginal()
    {
        var item = ImportItem();
        item.Lyrics = null;
        db.Updateable(item).UpdateColumns(row => row.Lyrics).ExecuteCommand();
        Assert.Equal(400, Status(await Controller<LibraryImportController>().UpdateItem(item.Id,
            Update(translation: TranslatedText), db, fulfillment, default)));
        Assert.Null(db.Queryable<LibraryImportItem>().Single(row => row.Id == item.Id).TranslatedLyrics);
    }

    private Track Track()
    {
        var track = new Track { Title = "Song", PublishedAt = DateTimeOffset.UtcNow };
        db.Insertable(track).ExecuteCommand();
        return track;
    }

    private Lyric Original(Guid trackId, bool isDefault = true)
    {
        var lyric = new Lyric { TrackId = trackId, Language = "en", Content = OriginalText,
            Format = LyricFormats.Lrc, Role = LyricRoles.Original, IsDefault = isDefault };
        db.Insertable(lyric).ExecuteCommand();
        return lyric;
    }

    private Lyric Translation(Guid trackId, Guid parentId)
    {
        var lyric = new Lyric { TrackId = trackId, Language = "zh-CN", Content = TranslatedText,
            Format = LyricFormats.Lrc, Role = LyricRoles.Translation, TranslationOfLyricId = parentId };
        db.Insertable(lyric).ExecuteCommand();
        return lyric;
    }

    private LibraryImportItem ImportItem()
    {
        var batch = new LibraryImportBatch { CreatedByUserId = actor };
        db.Insertable(batch).ExecuteCommand();
        var item = new LibraryImportItem
        {
            BatchId = batch.Id, DisplayName = "song.mp3", SourceStorageKey = "song.mp3", ContentHash = Guid.NewGuid().ToString("N"),
            Title = "Song", ArtistsJson = "[\"Singer\"]", Lyrics = OriginalText, Status = LibraryImportItemStatuses.PendingReview
        };
        db.Insertable(item).ExecuteCommand();
        return item;
    }

    private T Controller<T>() where T : ControllerBase, new() => new()
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", actor.ToString()), new Claim(ClaimTypes.Role, "admin")], "test"))
            }
        }
    };

    private static UpdateImportItemRequest Update(string? original = null, string? translation = null) =>
        new(null, null, null, null, null, null, null, original, null, TranslatedLyrics: translation);

    private static T Value<T>(IResult response) => Assert.IsType<T>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
    private static int? Status(IResult response) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode;
    public void Dispose()
    {
        db.Dispose();
        database.Dispose();
    }
}
