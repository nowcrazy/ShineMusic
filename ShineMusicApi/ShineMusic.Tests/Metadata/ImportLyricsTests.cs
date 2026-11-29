using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class ImportLyricsTests
{
    private const string Original = "[00:10]Hello\n[00:20]Stay with me";
    private const string Translation = "[00:10]你好\n[00:20]留在我身边";

    [Fact]
    public void ApplyMatchFillsIndependentOriginalAndTranslationProvenance()
    {
        var item = Item();
        var filled = ImportLyrics.ApplyMatch(item, Match());
        Assert.Equal(new[] { "lyrics", "translatedLyrics" }, filled);
        Assert.Equal(Original, item.Lyrics);
        Assert.Equal("lrclib", item.LyricsSource);
        Assert.Equal(.9, item.LyricsConfidence);
        Assert.Equal("original-id", item.LyricsProviderId);
        Assert.Equal(Translation, item.TranslatedLyrics);
        Assert.Equal("netease", item.TranslationSource);
        Assert.Equal("translation-id", item.TranslationProviderId);
    }

    [Fact]
    public void FillingNewOriginalClearsAnyTranslationLeftFromAPreviousOriginal()
    {
        var item = Item();
        item.TranslatedLyrics = "旧原文的译文";
        item.TranslationSource = "old-source";
        item.TranslationProviderId = "old-id";
        var filled = ImportLyrics.ApplyMatch(item, new LyricsMatch(Original, "lrclib", .9, "new-id"));
        Assert.Equal(new[] { "lyrics" }, filled);
        Assert.Equal(Original, item.Lyrics);
        Assert.Null(item.TranslatedLyrics);
        Assert.Null(item.TranslationSource);
        Assert.Null(item.TranslationProviderId);
    }

    [Fact]
    public void ApplyMatchPreservesReviewedOriginalAndCanFillItsTranslation()
    {
        var item = Item();
        item.Lyrics = Original;
        item.LyricsSource = LyricsSources.Manual;
        item.LyricsConfidence = 1;
        MetadataMerge.Manual(item, "lyrics", Original);
        var audit = item.MetadataAuditJson;
        var filled = ImportLyrics.ApplyMatch(item, Match());
        Assert.Equal(new[] { "translatedLyrics" }, filled);
        Assert.Equal(Original, item.Lyrics);
        Assert.Equal(LyricsSources.Manual, item.LyricsSource);
        Assert.Equal(1, item.LyricsConfidence);
        Assert.Null(item.LyricsProviderId);
        Assert.Equal(Translation, item.TranslatedLyrics);
        Assert.Equal(audit, item.MetadataAuditJson);
    }

    [Fact]
    public void IntentionallyClearedAndLockedOriginalDoesNotReceiveAnyMatch()
    {
        var item = Item();
        MetadataMerge.Manual(item, "lyrics", null);
        Assert.Empty(ImportLyrics.ApplyMatch(item, Match()));
        Assert.Null(item.Lyrics);
        Assert.Null(item.TranslatedLyrics);
        Assert.Empty(ImportLyrics.CreateRecords(item, Guid.NewGuid()));
    }

    [Fact]
    public void IntentionallyClearedAndLockedTranslationIsNotRefilled()
    {
        var item = Item();
        item.Lyrics = Original;
        MetadataMerge.Manual(item, "translatedLyrics", null);
        Assert.Empty(ImportLyrics.ApplyMatch(item, Match()));
        Assert.Null(item.TranslatedLyrics);
        Assert.Null(item.TranslationSource);
    }

    [Fact]
    public void ExistingTranslationIsNeverOverwrittenByAutomaticMatch()
    {
        var item = Item();
        item.Lyrics = Original;
        item.TranslatedLyrics = "[00:10]人工修订的中文";
        item.TranslationSource = LyricsSources.Manual;
        var filled = ImportLyrics.ApplyMatch(item, Match());
        Assert.Empty(filled);
        Assert.Equal("[00:10]人工修订的中文", item.TranslatedLyrics);
        Assert.Equal(LyricsSources.Manual, item.TranslationSource);
        Assert.Null(item.TranslationProviderId);
    }

    [Theory]
    [InlineData("[00:10]Different words\n[00:20]Stay with me")]
    [InlineData("[00:15]Hello\n[00:25]Stay with me")]
    public void StaleOrDifferentOriginalCannotAcquireTranslation(string retained)
    {
        var item = Item();
        item.Lyrics = retained;
        Assert.Empty(ImportLyrics.ApplyMatch(item, Match()));
        Assert.Equal(retained, item.Lyrics);
        Assert.Null(item.TranslatedLyrics);
        Assert.Null(item.TranslationSource);
        Assert.Null(item.TranslationProviderId);
    }

    [Fact]
    public void MatchComparisonAcceptsLineEndingAndOuterWhitespaceDifferences()
    {
        var item = Item();
        item.Lyrics = "  " + Original.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n";
        Assert.Equal(new[] { "translatedLyrics" }, ImportLyrics.ApplyMatch(item, Match()));
        Assert.Equal(Translation, item.TranslatedLyrics);
    }

    [Fact]
    public void CreateRecordsKeepsBothOnSameTrackWithOnlyOriginalDefault()
    {
        var item = Item();
        ImportLyrics.ApplyMatch(item, Match());
        var trackId = Guid.NewGuid();
        var records = ImportLyrics.CreateRecords(item, trackId);
        var original = Assert.Single(records, lyric => lyric.Role == LyricRoles.Original);
        var translated = Assert.Single(records, lyric => lyric.Role == LyricRoles.Translation);
        Assert.NotEqual(original.Id, translated.Id);
        Assert.All(records, lyric => Assert.Equal(trackId, lyric.TrackId));
        Assert.True(original.IsDefault);
        Assert.False(translated.IsDefault);
        Assert.Null(original.TranslationOfLyricId);
        Assert.Equal(original.Id, translated.TranslationOfLyricId);
        Assert.Equal("zh-CN", translated.Language);
        Assert.Equal(LyricFormats.Lrc, original.Format);
        Assert.Equal(LyricFormats.Lrc, translated.Format);
        Assert.Equal(Original, original.Content);
        Assert.Equal(Translation, translated.Content);
        Assert.Equal("lrclib", original.Source);
        Assert.Equal("netease", translated.Source);
        Assert.Equal("original-id", original.ProviderId);
        Assert.Equal("translation-id", translated.ProviderId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void MissingOriginalNeverCreatesOrphanTranslation(string? original)
    {
        var item = Item();
        item.Lyrics = original;
        item.TranslatedLyrics = Translation;
        Assert.Empty(ImportLyrics.CreateRecords(item, Guid.NewGuid()));
    }

    [Fact]
    public void OriginalWithoutTranslationStillCreatesPlayableDefault()
    {
        var item = Item();
        item.Lyrics = "Hello\nStay with me";
        var original = Assert.Single(ImportLyrics.CreateRecords(item, Guid.NewGuid()));
        Assert.Equal(LyricRoles.Original, original.Role);
        Assert.Equal(LyricFormats.Plain, original.Format);
        Assert.True(original.IsDefault);
        Assert.Equal(LyricsSources.Manual, original.Source);
    }

    [Fact]
    public void ClearTranslationRemovesOldTranslationLockAndPreservesOriginalLock()
    {
        var item = Item();
        ImportLyrics.ApplyMatch(item, Match());
        MetadataMerge.Manual(item, "lyrics", Original);
        var originalAudit = item.MetadataAuditJson;
        MetadataMerge.Manual(item, "translatedLyrics", Translation);
        ImportLyrics.ClearTranslation(item);
        Assert.Null(item.TranslatedLyrics);
        Assert.Null(item.TranslationSource);
        Assert.Null(item.TranslationProviderId);
        Assert.Equal(Original, item.Lyrics);
        Assert.Equal("lrclib", item.LyricsSource);
        Assert.Equal("original-id", item.LyricsProviderId);
        Assert.True(MetadataMerge.Locked(item, "lyrics"));
        Assert.False(MetadataMerge.Locked(item, "translatedLyrics"));
        Assert.Equal(originalAudit, item.MetadataAuditJson);
        Assert.Single(ImportLyrics.CreateRecords(item, Guid.NewGuid()));
    }

    [Fact]
    public void NullMatchLeavesExistingFieldsUntouched()
    {
        var item = Item();
        ImportLyrics.ApplyMatch(item, Match());
        Assert.Empty(ImportLyrics.ApplyMatch(item, null));
        Assert.Equal(Original, item.Lyrics);
        Assert.Equal(Translation, item.TranslatedLyrics);
    }

    private static LibraryImportItem Item() => new()
    {
        DisplayName = "song.mp3",
        SourceStorageKey = "test/song.mp3",
        ContentHash = "test-hash"
    };

    private static LyricsMatch Match() => new(Original, "lrclib", .9, "original-id")
    {
        TranslatedContent = Translation,
        TranslationSource = "netease",
        TranslationProviderId = "translation-id"
    };
}
