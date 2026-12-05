using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class MetadataMergeTests
{
    private static LibraryImportItem Item() => new() { DisplayName = "test.flac", SourceStorageKey = "test.flac", ContentHash = "hash" };

    [Fact]
    public void Manual_empty_values_are_not_refilled_and_conflict_is_visible()
    {
        var item = Item();
        MetadataMerge.Manual(item, "album", null);
        var filled = ImportMetadataEnricher.Apply(item, new(true, AlbumTitle: "候选专辑", ReleaseYear: 2003, ReleaseDate: "2003-07-31", ItunesTrackId: 42));
        Assert.Null(item.AlbumTitle);
        Assert.DoesNotContain("album", filled);
        var audit = Assert.Single(MetadataMerge.Audit(item.MetadataAuditJson), a => a.Field == "album");
        Assert.True(audit.ManualLocked);
        Assert.Equal("manual_locked", audit.Reason);
        Assert.Equal("itunes", audit.CandidateSource);
    }

    [Fact]
    public void Complete_date_and_original_genre_survive_with_source_id()
    {
        var item = Item();
        var fields = ImportMetadataEnricher.Apply(item, new(true, Genre: "Mandopop", ReleaseYear: 2003, ReleaseDate: "2003-07-31", ItunesTrackId: 42));
        Assert.Equal("2003-07-31", item.ReleaseDate);
        Assert.Equal(["Mandopop"], MetadataMerge.List(item.OriginalGenresJson));
        Assert.Contains("releaseDate", fields);
        Assert.Equal("42", MetadataMerge.Audit(item.MetadataAuditJson).Single(a => a.Field == "releaseDate").SourceId);
        Assert.Null(item.AlbumArtistsJson);
        Assert.Null(item.Isrc);
    }

    [Fact]
    public void Conflicting_year_does_not_create_inconsistent_complete_date()
    {
        var item = Item(); item.ReleaseYear = 2001;
        ImportMetadataEnricher.Apply(item, new(true, ReleaseYear: 2003, ReleaseDate: "2003-07-31"));
        Assert.Equal(2001, item.ReleaseYear);
        Assert.Null(item.ReleaseDate);
        Assert.Contains(MetadataMerge.Audit(item.MetadataAuditJson), a => a.Field == "releaseDate" && a.Reason == "existing_value_conflict");
    }

    [Fact]
    public void Embedded_metadata_preserves_album_artists_isrc_and_manual_title()
    {
        var item = Item(); item.Title = "人工标题";
        MetadataMerge.Manual(item, "title", item.Title);
        MetadataMerge.ApplyTags(item, new ParsedAudioMetadata("文件标题", ["艺人"], "专辑", 1, 1, 2003,
            ["Rock"], 100000, null, null, [], ["专辑艺人"], "USABC0300001"));
        Assert.Equal("人工标题", item.Title);
        Assert.Equal("USABC0300001", item.Isrc);
        Assert.Equal(["专辑艺人"], MetadataMerge.List(item.AlbumArtistsJson));
        Assert.Equal(["Rock"], MetadataMerge.List(item.OriginalGenresJson));
        Assert.Equal("embedded", MetadataMerge.Audit(item.MetadataAuditJson).Single(a => a.Field == "isrc").Source);
    }
    [Theory]
    [InlineData("cover", false)]
    [InlineData("releaseYear", false)]
    [InlineData("releaseDate", false)]
    [InlineData("title", true)]
    [InlineData("artists", true)]
    [InlineData("album", true)]
    [InlineData("isrc", true)]
    public void Only_identity_conflicts_block_automatic_publish(string field, bool blocking)
    {
        var item = Item();
        MetadataMerge.Fill(item, field, "current", "candidate", false, _ => { }, "provider");
        Assert.True(MetadataMerge.HasConflicts(item));
        Assert.Equal(blocking, MetadataMerge.HasBlockingConflicts(item));
    }

    [Fact]
    public void Corrupt_embedded_text_cannot_fill_or_conflict_with_provider_metadata()
    {
        var item = Item();
        item.Title = "身骑白马";
        MetadataMerge.ApplyTags(item, new ParsedAudioMetadata("\uFFFD标题", ["\uFFFD艺人"], "\uFFFD专辑", null, null, null,
            ["\uFFFD流派"], 100000, null, null, []));
        Assert.Equal("身骑白马", item.Title);
        Assert.Empty(MetadataMerge.List(item.ArtistsJson));
        Assert.Empty(MetadataMerge.List(item.GenresJson));
        Assert.False(MetadataMerge.HasConflicts(item));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.9)]
    [InlineData(1.0)]
    [InlineData(-1.0)]
    [InlineData(2.0)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.NaN)]
    public void Legacy_lyrics_confidence_cannot_upgrade_unverified_text_or_exceed_the_current_dimension_maximum(double confidence)
    {
        var item = Item();
        item.Lyrics = "歌词";
        var baseline = ShineMusic.Service.SourceDownload.SourceScoreCalculator.Calculate(item);
        item.LyricsConfidence = confidence;
        var score = ShineMusic.Service.SourceDownload.SourceScoreCalculator.Calculate(item);

        Assert.Equal(baseline.Lyrics.Score, score.Lyrics.Score);
        Assert.Equal("unverified", score.Lyrics.Status);
        Assert.Equal(new ShineMusic.Model.Options.ScoreWeightsOptions().Lyrics, score.Lyrics.MaxScore);
        Assert.InRange(score.Lyrics.Score, 0, score.Lyrics.MaxScore - 1);
        Assert.InRange(score.Total, 0, 100);
    }

    [Fact]
    public void Corrupt_genres_do_not_inflate_region_score()
    {
        var item = Item();
        item.GenresJson = "[\"\\uFFFDRock\"]";
        Assert.Equal(0, ShineMusic.Service.SourceDownload.SourceScoreCalculator.Calculate(item).Region.Score);
    }
    [Fact]
    public void Historical_corrupt_candidate_is_retained_but_does_not_block()
    {
        var item = Item();
        item.MetadataAuditJson = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new ShineMusic.Model.Contracts.MetadataFieldAuditDto("title", "\"身骑白马\"", "migu", null, DateTime.UtcNow, false,
                CandidateJson: System.Text.Json.JsonSerializer.Serialize("\uFFFD标题"), CandidateSource: "embedded")
        });
        Assert.True(MetadataMerge.HasConflicts(item));
        Assert.False(MetadataMerge.HasBlockingConflicts(item));
    }

    [Theory]
    [InlineData("In The Beginning", "In the Beginning")]
    [InlineData("memoirs for the brokenhearted, Pt. 2", "Memoirs for the Brokenhearted, Pt. 2")]
    [InlineData("Shang-Chi and the Legend of the Ten Rings: The Album", "Shang-Chi and The Legend of The Ten Rings: The Album")]
    [InlineData("Ｆｕｌｌｗｉｄｔｈ Ａｌｂｕｍ", "Fullwidth Album")]
    [InlineData("Caf\u00e9 Album", "Cafe\u0301 Album")]
    [InlineData("An\t Album\u3000Name", "an album name")]
    public void Equivalent_album_metadata_does_not_create_a_conflict(string current, string candidate)
    {
        var item = Item();
        item.AlbumTitle = current;
        MetadataMerge.RecordExisting(item, "album", current, "netease");

        var filled = MetadataMerge.Fill(item, "album", item.AlbumTitle, candidate, false,
            value => item.AlbumTitle = value, "itunes");

        Assert.False(filled);
        Assert.Equal(current, item.AlbumTitle);
        Assert.False(MetadataMerge.HasConflicts(item));
        Assert.False(MetadataMerge.HasBlockingConflicts(item));
    }

    [Theory]
    [InlineData("Album", "Album (Clean)")]
    [InlineData("Album (Clean)", "Album (Explicit)")]
    [InlineData("Album", "Album (Remastered)")]
    [InlineData("Album", "Album (Deluxe)")]
    [InlineData("Album, Vol. 1", "Album, Vol. 2")]
    [InlineData("Album", "Album!")]
    [InlineData("Album 1", "Album1")]
    [InlineData("A BC", "AB C")]
    public void Real_album_version_differences_remain_blocking(string current, string candidate)
    {
        var item = Item();
        item.AlbumTitle = current;

        Assert.False(MetadataMerge.Fill(item, "album", current, candidate, false,
            value => item.AlbumTitle = value, "itunes"));

        Assert.Equal(current, item.AlbumTitle);
        Assert.True(MetadataMerge.HasBlockingConflicts(item));
        Assert.False(MetadataMerge.ReconcileEquivalentConflicts(item));
        Assert.True(MetadataMerge.HasConflicts(item));
    }

    [Theory]
    [InlineData("Album 1", "Album1")]
    [InlineData("A BC", "AB C")]
    public void Historical_album_conflicts_preserve_word_boundaries(string current, string candidate)
    {
        var item = Item();
        item.AlbumTitle = current;
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { AlbumConflict(current, candidate) });

        Assert.True(MetadataMerge.HasBlockingConflicts(item));
        Assert.False(MetadataMerge.ReconcileEquivalentConflicts(item));
        Assert.True(MetadataMerge.HasConflicts(item));
    }

    [Fact]
    public void Historical_equivalent_album_candidate_is_reconciled_idempotently_without_changing_provenance()
    {
        var item = Item();
        item.AlbumTitle = "In The Beginning";
        var audit = AlbumConflict("In The Beginning", "In the Beginning");
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { audit });

        Assert.True(MetadataMerge.HasConflicts(item));
        Assert.False(MetadataMerge.HasBlockingConflicts(item));
        Assert.True(MetadataMerge.ReconcileEquivalentConflicts(item));

        var reconciled = Assert.Single(MetadataMerge.Audit(item.MetadataAuditJson));
        Assert.Equal(audit with { CandidateJson = null, CandidateSource = null, Reason = null }, reconciled);
        Assert.Equal("In The Beginning", item.AlbumTitle);
        Assert.False(MetadataMerge.HasConflicts(item));
        var unchangedJson = item.MetadataAuditJson;
        Assert.False(MetadataMerge.ReconcileEquivalentConflicts(item));
        Assert.Equal(unchangedJson, item.MetadataAuditJson);
    }

    [Fact]
    public void Historical_conflict_is_checked_against_current_value_instead_of_stale_audit()
    {
        var item = Item();
        item.AlbumTitle = "Actual Album";
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { AlbumConflict("Other Album", "ACTUAL ALBUM") });

        Assert.False(MetadataMerge.HasBlockingConflicts(item));
        Assert.True(MetadataMerge.ReconcileEquivalentConflicts(item));
        Assert.Equal("Actual Album", item.AlbumTitle);
    }

    [Fact]
    public void Matching_stale_audit_and_candidate_does_not_clear_a_conflict_with_the_current_value()
    {
        var item = Item();
        item.AlbumTitle = "Actual Album";
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { AlbumConflict("Other Album", "OTHER ALBUM") });

        Assert.True(MetadataMerge.HasBlockingConflicts(item));
        var unchangedJson = item.MetadataAuditJson;
        Assert.False(MetadataMerge.ReconcileEquivalentConflicts(item));
        Assert.Equal(unchangedJson, item.MetadataAuditJson);
    }

    [Fact]
    public void Missing_current_value_cannot_be_reconciled_using_a_historical_value()
    {
        var item = Item();
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { AlbumConflict("Album", "ALBUM") });

        Assert.True(MetadataMerge.HasBlockingConflicts(item));
        Assert.False(MetadataMerge.ReconcileEquivalentConflicts(item));
        Assert.Null(item.AlbumTitle);
    }

    [Fact]
    public void Manual_album_lock_and_its_candidate_remain_untouched_even_when_equivalent()
    {
        var item = Item();
        item.AlbumTitle = "In The Beginning";
        MetadataMerge.Manual(item, "album", item.AlbumTitle);
        Assert.False(MetadataMerge.Fill(item, "album", item.AlbumTitle, "In the Beginning", false,
            value => item.AlbumTitle = value, "itunes"));

        var audit = Assert.Single(MetadataMerge.Audit(item.MetadataAuditJson));
        Assert.True(audit.ManualLocked);
        Assert.Equal("manual_locked", audit.Reason);
        Assert.Equal("In The Beginning", item.AlbumTitle);
        Assert.True(MetadataMerge.HasBlockingConflicts(item));
        var unchangedJson = item.MetadataAuditJson;
        Assert.False(MetadataMerge.ReconcileEquivalentConflicts(item));
        Assert.Equal(unchangedJson, item.MetadataAuditJson);
    }

    [Fact]
    public void An_equivalent_new_observation_does_not_hide_an_existing_real_conflict()
    {
        var item = Item();
        item.AlbumTitle = "Album";
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { AlbumConflict("Album", "Album (Deluxe)") });
        var unchangedJson = item.MetadataAuditJson;

        MetadataMerge.Fill(item, "album", item.AlbumTitle, "ALBUM", false,
            value => item.AlbumTitle = value, "another-provider");

        Assert.Equal(unchangedJson, item.MetadataAuditJson);
        Assert.True(MetadataMerge.HasBlockingConflicts(item));
    }

    [Fact]
    public void A_malformed_historical_candidate_stays_blocking_and_is_not_reconciled()
    {
        var item = Item();
        item.AlbumTitle = "Album";
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { AlbumConflict("Album", "Album") with { CandidateJson = "legacy-value" } });

        Assert.True(MetadataMerge.HasBlockingConflicts(item));
        Assert.False(MetadataMerge.ReconcileEquivalentConflicts(item));
        Assert.True(MetadataMerge.HasConflicts(item));
    }

    [Fact]
    public void Reconciliation_does_not_apply_album_normalization_to_other_identity_fields()
    {
        var item = Item();
        item.Title = "Album";
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { AlbumConflict("Album", "ALBUM") with { Field = "title" } });

        Assert.True(MetadataMerge.HasBlockingConflicts(item));
        Assert.False(MetadataMerge.ReconcileEquivalentConflicts(item));
    }

    private static MetadataFieldAuditDto AlbumConflict(string current, string candidate) =>
        new("album", JsonSerializer.Serialize(current), "netease", "source-id", DateTime.UtcNow, false,
            CandidateJson: JsonSerializer.Serialize(candidate), CandidateSource: "itunes", Reason: "existing_value_conflict");


}
