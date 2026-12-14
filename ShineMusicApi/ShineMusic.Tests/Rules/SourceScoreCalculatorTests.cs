using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class SourceScoreCalculatorTests
{
    private static LibraryImportItem FullItem() => new()
    {
        DisplayName = "test.m4a", SourceStorageKey = "sourcedl/test.m4a", ContentHash = "hash",
        Title = "晴天", ArtistsJson = "[\"周杰伦\"]", AlbumTitle = "叶惠美", DurationMs = 269000,
        ReleaseYear = 2003, ArtworkStorageKey = "artwork/test.jpg", RegionCategory = "华语",
        Lyrics = "[00:01.00]歌词", LyricsSource = "embedded", LyricsConfidence = 1
    };

    private static IdentityDecision Match(LibraryImportItem item) => TrackIdentityMatcher.Evaluate(
        new("晴天", ["周杰伦"], 269000, "叶惠美"),
        new(item.Title ?? "", MetadataMerge.List(item.ArtistsJson), item.DurationMs, item.AlbumTitle));

    private static SourceScoreEvidence Confirmation(LibraryImportItem item) => new(
        new HashSet<string> { "title", "artists", "album", "duration", "releaseYear", "artwork", "lyrics" },
        SourceScoreCalculator.InputFingerprint(item));

    [Fact]
    public void Machine_evidence_is_replayed_only_for_the_same_recording_and_measured_file()
    {
        var item = FullItem();
        var original = new TrackIdentity(item.Title!, ["周杰伦"], item.DurationMs, item.AlbumTitle);
        MetadataMerge.RecordExisting(item, "title", item.Title, "embedded");
        MetadataMerge.RecordExisting(item, "artists", original.Artists, "embedded");
        MetadataMerge.RecordExisting(item, "album", item.AlbumTitle, "embedded");
        MetadataMerge.RecordExisting(item, "durationMs", item.DurationMs, "ffprobe");
        Assert.False(ImportScoringPolicy.RecordMachineEvidence(item, original,
            original with { Artists = ["周杰伦", "另一位"] }, "itunes", "1"));
        Assert.True(ImportScoringPolicy.RecordMachineEvidence(item, original,
            original with { DurationMs = item.DurationMs + 250 }, "itunes", "1"));
        var score = ImportScoringPolicy.Evaluate(item, null, null);
        Assert.Equal("matched", score.VerificationStatus);
        Assert.Contains("独立元数据证据", score.Title.Reason);
        Assert.DoesNotContain("管理员", score.Title.Reason);
        Assert.Contains("实际音频探测", score.Duration.Reason);
        ImportScoringPolicy.Apply(item, score);
        Assert.Null(ImportScoringPolicy.ReadEvidence(item));
        Assert.Equal(score.Total, ImportScoringPolicy.Evaluate(item, null, null).Total);
        item.ContentHash = "embedded-copy";
        Assert.Equal("unverified", ImportScoringPolicy.Evaluate(item, null, null).VerificationStatus);
        ImportScoringPolicy.RefreshEmbeddedEvidence(item, "hash");
        Assert.Equal("matched", ImportScoringPolicy.Evaluate(item, null, null).VerificationStatus);
        item.DurationMs++;
        Assert.Equal("unverified", ImportScoringPolicy.Evaluate(item, null, null).VerificationStatus);
        item.DurationMs--;
        item.Title += " (Live)";
        Assert.Equal("unverified", ImportScoringPolicy.Evaluate(item, null, null).VerificationStatus);
    }

    [Fact]
    public void Same_source_and_newly_filled_values_cannot_create_independent_confirmation()
    {
        var item = FullItem();
        var reference = new TrackIdentity(item.Title!, ["周杰伦"], item.DurationMs, item.AlbumTitle);
        MetadataMerge.RecordExisting(item, "title", item.Title, "itunes", "1");
        MetadataMerge.RecordExisting(item, "artists", reference.Artists, "itunes", "1");
        MetadataMerge.RecordExisting(item, "durationMs", item.DurationMs, "ffprobe");
        Assert.False(ImportScoringPolicy.RecordMachineEvidence(item, reference, reference, "itunes", "1"));
        Assert.False(ImportScoringPolicy.RecordMachineEvidence(item, reference with { Title = "" }, reference, "qq", "2"));
        Assert.Null(ImportScoringPolicy.ReadEvidence(item));
        Assert.Equal("unverified", ImportScoringPolicy.Evaluate(item, null, null).VerificationStatus);
    }

    [Fact]
    public void All_metadata_present_without_verification_receives_partial_points()
    {
        var result = SourceScoreCalculator.Calculate(FullItem());

        Assert.Equal(53, result.Total);
        Assert.Equal("unverified", result.VerificationStatus);
        Assert.Equal("unverified", result.Title.Status);
        Assert.Equal(2, result.PolicyVersion);
        Assert.Equal(100, result.WeightsSnapshot!.Values.Sum());
        Assert.NotNull(result.ScoredAt);
    }

    [Fact]
    public void Explicit_current_content_verification_can_earn_one_hundred()
    {
        var item = FullItem();
        var result = SourceScoreCalculator.Calculate(item, null, null, Confirmation(item));

        Assert.Equal(100, result.Total);
        Assert.Equal("matched", result.VerificationStatus);
        Assert.Equal(10, result.ReleaseYear!.Score);
        Assert.Equal(10, result.Artwork!.Score);
        Assert.Equal(result.Total, new[] { result.Title, result.Artists, result.Album, result.Duration,
            result.Region, result.Lyrics, result.ReleaseYear, result.Artwork }.Sum(value => value.Score));
    }

    [Fact]
    public void Task_prefill_compared_against_the_same_task_is_not_independent_verification()
    {
        var item = FullItem();
        item.SourceProvider = "netease";
        item.MetadataAuditJson = JsonSerializer.Serialize(new[]
        {
            Audit("title", item.Title, "netease", "123"), Audit("artists", MetadataMerge.List(item.ArtistsJson), "netease", "123"),
            Audit("album", item.AlbumTitle, "netease", "123"), Audit("durationMs", item.DurationMs, "netease", "123")
        });
        var task = new ExternalDownloadTask
        {
            Title = item.Title, ArtistsJson = item.ArtistsJson, AlbumTitle = item.AlbumTitle,
            DurationMs = item.DurationMs, ExpectedTitle = item.Title, ExpectedArtistsJson = item.ArtistsJson,
            ExpectedAlbumTitle = item.AlbumTitle, ExpectedDurationMs = item.DurationMs
        };
        var identity = SourceScoreCalculator.EvaluateTaskIdentity(item, task);
        var result = SourceScoreCalculator.Calculate(item, null, identity);

        Assert.Equal(IdentityVerdict.Matched, identity!.Verdict);
        Assert.Equal(10, result.Title.Score);
        Assert.Equal("unverified", result.Title.Status);
        Assert.Equal("unverified", result.VerificationStatus);
        Assert.True(result.Total < 100);
    }

    [Fact]
    public void Matching_audio_tags_and_measured_duration_provide_independent_evidence()
    {
        var item = FullItem();
        item.SourceProvider = "netease";
        item.MetadataAuditJson = JsonSerializer.Serialize(new[]
        {
            Audit("title", item.Title, "embedded"), Audit("artists", MetadataMerge.List(item.ArtistsJson), "embedded"),
            Audit("album", item.AlbumTitle, "embedded"), Audit("durationMs", item.DurationMs, "ffprobe"),
            Audit("releaseYear", item.ReleaseYear, "embedded"), Audit("cover", item.ArtworkStorageKey, "embedded")
        });
        item.LyricsSource = "lrclib";
        item.LyricsProviderId = "321";

        var result = SourceScoreCalculator.Calculate(item, null, Match(item));

        Assert.Equal(100, result.Total);
        Assert.Equal("matched", result.VerificationStatus);
        Assert.Equal(15, result.Duration.Score);
    }

    [Fact]
    public void Ordinary_manual_edit_and_review_flag_do_not_claim_explicit_verification()
    {
        var item = FullItem();
        item.IsMetadataReviewed = true;
        MetadataMerge.Manual(item, "title", item.Title);
        MetadataMerge.Manual(item, "artists", MetadataMerge.List(item.ArtistsJson));
        var result = SourceScoreCalculator.Calculate(item, null, Match(item));

        Assert.Equal(10, result.Title.Score);
        Assert.Equal(10, result.Artists.Score);
        Assert.Equal("unverified", result.VerificationStatus);
    }

    [Fact]
    public void Stale_audit_values_do_not_verify_current_metadata()
    {
        var item = FullItem();
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { Audit("title", "其他歌曲", "embedded") });

        Assert.Equal("unverified", SourceScoreCalculator.Calculate(item, null, Match(item)).Title.Status);
    }

    [Fact]
    public void Target_mismatch_cannot_be_offset_by_other_metadata_or_manual_confirmation()
    {
        var item = FullItem();
        item.AlbumTitle = "范特西";
        var score = SourceScoreCalculator.Calculate(item, null, Match(item), Confirmation(item));

        Assert.Equal(0, score.Album.Score);
        Assert.Equal("conflict", score.Album.Status);
        Assert.Equal("conflict", score.VerificationStatus);
        Assert.Equal(90, score.Total);
    }

    [Fact]
    public void Audit_conflict_earns_zero_and_is_reported()
    {
        var item = FullItem();
        item.MetadataAuditJson = JsonSerializer.Serialize(new[]
        {
            Audit("releaseYear", 2003, "embedded") with { CandidateJson = "2004", CandidateSource = "itunes" }
        });
        var result = SourceScoreCalculator.Calculate(item, null, null, Confirmation(item));

        Assert.Equal(0, result.ReleaseYear!.Score);
        Assert.Equal("conflict", result.ReleaseYear.Status);
        Assert.Equal("conflict", result.VerificationStatus);
    }

    [Theory]
    [InlineData(null, "missing")]
    [InlineData(0, "invalid")]
    [InlineData(-1, "invalid")]
    [InlineData(2300, "invalid")]
    public void Missing_or_invalid_release_year_cannot_earn_points(int? year, string status)
    {
        var item = FullItem();
        item.ReleaseYear = year;
        var result = SourceScoreCalculator.Calculate(item, null, null, Confirmation(item));

        Assert.Equal(0, result.ReleaseYear!.Score);
        Assert.Equal(status, result.ReleaseYear.Status);
        Assert.Equal(90, result.Total);
    }

    [Fact]
    public void Missing_artwork_deducts_its_dimension_even_when_every_other_field_is_verified()
    {
        var item = FullItem();
        item.ArtworkStorageKey = null;
        var result = SourceScoreCalculator.Calculate(item, null, null, Confirmation(item));

        Assert.Equal(90, result.Total);
        Assert.Equal("missing", result.Artwork!.Status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(269000)]
    public void Positive_duration_without_audio_probe_and_target_comparison_is_only_partial(long milliseconds)
    {
        var item = FullItem();
        item.DurationMs = milliseconds;
        Assert.Equal(8, SourceScoreCalculator.Calculate(item).Duration.Score);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(0.1)]
    [InlineData(2.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Legacy_lyrics_ranking_score_is_not_treated_as_correctness_probability(double ranking)
    {
        var item = FullItem();
        item.LyricsConfidence = ranking;

        Assert.Equal(5, SourceScoreCalculator.Calculate(item).Lyrics.Score);
    }

    [Fact]
    public void Embedded_lyrics_provenance_alone_does_not_verify_correspondence()
    {
        var item = FullItem();
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { Audit("lyrics", item.Lyrics, "embedded") });

        Assert.Equal(5, SourceScoreCalculator.Calculate(item).Lyrics.Score);
    }

    [Fact]
    public void Instrumental_without_lyrics_has_explicit_not_applicable_reason()
    {
        var item = FullItem();
        item.Lyrics = null;
        item.ExtensionMetadataJson = "{\"isInstrumental\":true}";
        var result = SourceScoreCalculator.Calculate(item);

        Assert.Equal(10, result.Lyrics.Score);
        Assert.Equal("not_applicable", result.Lyrics.Status);
    }

    [Fact]
    public void Numeric_song_title_is_valid_metadata()
    {
        var item = FullItem();
        item.Title = "100";

        Assert.Equal(20, SourceScoreCalculator.Calculate(item, null, null, Confirmation(item)).Title.Score);
    }

    [Theory]
    [InlineData("Not Instrumental")]
    [InlineData("无歌词的日子")]
    [InlineData("The Karaoke Song")]
    public void Ordinary_song_title_does_not_exempt_missing_lyrics(string title)
    {
        var item = FullItem();
        item.Title = title;
        item.Lyrics = null;

        Assert.Equal("missing", SourceScoreCalculator.Calculate(item).Lyrics.Status);
    }

    [Theory]
    [InlineData("歌曲 (Instrumental)")]
    [InlineData("歌曲（伴奏）")]
    [InlineData("歌曲 [karaoke]")]
    public void Explicit_version_marker_exempts_missing_lyrics(string title)
    {
        var item = FullItem();
        item.Title = title;
        item.Lyrics = null;

        Assert.Equal("not_applicable", SourceScoreCalculator.Calculate(item).Lyrics.Status);
    }

    [Fact]
    public void Manual_verification_is_invalidated_by_any_scoring_input_edit()
    {
        var item = FullItem();
        var proof = Confirmation(item);
        Assert.Equal(100, SourceScoreCalculator.Calculate(item, null, null, proof).Total);
        item.Title = "修改后的歌名";

        Assert.Equal(53, SourceScoreCalculator.Calculate(item, null, null, proof).Total);
    }

    [Fact]
    public void Current_score_requires_matching_algorithm_weights_inputs_and_persisted_total()
    {
        var item = FullItem();
        var result = SourceScoreCalculator.Calculate(item);
        item.AutoScore = result.Total;
        item.AutoScoreBreakdownJson = result.ToBreakdownJson();
        Assert.True(SourceScoreCalculator.IsCurrent(item));
        var customWeights = new ScoreWeightsOptions { Title = 19, Artists = 21 };
        Assert.False(SourceScoreCalculator.IsCurrent(item, customWeights));
        item.ReleaseYear = 2004;
        Assert.False(SourceScoreCalculator.IsCurrent(item));
        item.ReleaseYear = 2003;
        item.AutoScore = 100;
        Assert.False(SourceScoreCalculator.IsCurrent(item));
    }

    [Fact]
    public void Fingerprint_excludes_processing_and_scoring_outputs()
    {
        var item = FullItem();
        var initial = SourceScoreCalculator.InputFingerprint(item);
        item.AutoScore = 99;
        item.AutoScoreBreakdownJson = "{}";
        item.UpdatedAtUtc = DateTime.UtcNow.AddHours(1);
        item.IsMetadataReviewed = true;

        Assert.Equal(initial, SourceScoreCalculator.InputFingerprint(item));
    }

    [Fact]
    public void Audit_observation_time_does_not_invalidate_same_evidence()
    {
        var item = FullItem();
        var evidence = Audit("title", item.Title, "embedded");
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { evidence });
        var initial = SourceScoreCalculator.InputFingerprint(item);
        item.MetadataAuditJson = JsonSerializer.Serialize(new[] { evidence with { ObservedAtUtc = evidence.ObservedAtUtc.AddHours(1) } });

        Assert.Equal(initial, SourceScoreCalculator.InputFingerprint(item));
    }

    [Fact]
    public void Legacy_score_is_not_current_and_rescore_preserves_publication_verification()
    {
        var item = FullItem();
        item.AutoScore = 100;
        item.AutoScoreBreakdownJson = "{\"total\":100,\"verification\":{\"complete\":true},\"publishedScore\":{\"total\":100},\"reviewEvidence\":{\"fields\":[\"title\"]}}";
        Assert.False(SourceScoreCalculator.IsCurrent(item));
        var result = SourceScoreCalculator.Calculate(item);
        using var json = JsonDocument.Parse(result.ToBreakdownJson(item.AutoScoreBreakdownJson));

        Assert.True(json.RootElement.GetProperty("verification").GetProperty("complete").GetBoolean());
        Assert.Equal(100, json.RootElement.GetProperty("publishedScore").GetProperty("total").GetInt32());
        Assert.Equal("title", json.RootElement.GetProperty("reviewEvidence").GetProperty("fields")[0].GetString());
        Assert.Equal(2, json.RootElement.GetProperty("policyVersion").GetInt32());
    }

    private static MetadataFieldAuditDto Audit(string field, object? value, string source, string? sourceId = null) =>
        new(field, JsonSerializer.Serialize(value), source, sourceId, DateTime.UtcNow, false);
}
