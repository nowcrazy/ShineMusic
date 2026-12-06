using ShineMusic.Model.Contracts;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class SourceDownloadDiagnosticsTests
{
    [Fact]
    public void No_resolved_candidates_is_not_reported_as_preview_audio()
    {
        var failure = SourceDownloadDiagnostics.Exhausted(new(), null, null);
        Assert.Equal("resolution_no_candidates", failure.ReasonCode);
        Assert.Equal("resolve", failure.Stage);
        Assert.DoesNotContain("试听", failure.Message);
        Assert.DoesNotContain("占位", failure.Message);
    }

    [Fact]
    public void Candidates_filtered_before_download_report_quality_policy()
    {
        var failure = SourceDownloadDiagnostics.Exhausted(new(ResolvedCandidates: 2, QualityFilteredCandidates: 2), null, null);
        Assert.Equal("quality_policy_filtered", failure.ReasonCode);
        Assert.Equal("candidate_filter", failure.Stage);
        Assert.DoesNotContain("试听", failure.Message);
    }

    [Fact]
    public void Actual_audio_rejection_preserves_its_specific_reason()
    {
        var failure = SourceDownloadDiagnostics.Exhausted(new(ResolvedCandidates: 1, DownloadAttempts: 1, AudioRejectedCandidates: 1),
            "下载文件仅 11s，判定为试听片段/占位音频。", "preview_fragment");
        Assert.Equal("audio_validation", failure.Stage);
        Assert.Equal("preview_fragment", failure.ReasonCode);
        Assert.Contains("11s", failure.Message);
    }

    [Theory]
    [InlineData("Ｔｈｅ　Ａｌｂｕｍ", "the album", true)]
    [InlineData("The Album", "THE\tALBUM", true)]
    [InlineData("The Album", "The Album (Deluxe)", false)]
    [InlineData("The Album (Clean)", "The Album (Explicit)", false)]
    [InlineData("The Album", "The-Album", false)]
    public void Playlist_and_task_creation_share_the_same_strict_album_identity(string expectedAlbum, string actualAlbum, bool matches)
    {
        var expected = new TrackIdentity("Song", ["Artist"], 180000, expectedAlbum);
        var candidate = new SourceSearchItemDto("migu", "id", "Song", ["Artist"], actualAlbum, 180000,
            [], null, null, null, SourceQualities.High, false);
        var track = new ParsedPlaylistTrack("Song", ["Artist"], expectedAlbum, 180000, null, null);
        var result = new SourceSearchResult("migu", "id", "Song", ["Artist"], actualAlbum, 180000,
            [], null, null, null, SourceQualities.High, false);
        Assert.Equal(matches, SourceDownloadService.MatchesFallback(expected, candidate));
        Assert.Equal(matches, PlaylistImportService.EvaluateDownloadCandidate(track, result).Verdict == IdentityVerdict.Matched);
    }

    [Theory]
    [InlineData("Song (Live)")]
    [InlineData("Song (Remix)")]
    [InlineData("Song (Remastered)")]
    public void Fallback_normalization_does_not_remove_recording_version_protection(string actualTitle)
    {
        var candidate = new SourceSearchItemDto("migu", "id", actualTitle, ["Artist"], "Album", 180000,
            [], null, null, null, SourceQualities.High, false);
        Assert.False(SourceDownloadService.MatchesFallback(new("Song", ["Artist"], 180000, "Album"), candidate));
    }
    [Theory]
    [InlineData(null, "Album", true)]
    [InlineData(null, null, true)]
    [InlineData("Album", "Album", true)]
    [InlineData("Album", null, false)]
    [InlineData("Album", "Other Album", false)]
    public void Fallback_only_requires_the_album_supplied_by_the_original_request(string? expectedAlbum, string? actualAlbum, bool matches)
    {
        var expected = new TrackIdentity("Song", ["Artist"], 180000, expectedAlbum);
        var candidate = new SourceSearchItemDto("migu", "id", "Song", ["Artist"], actualAlbum, 180000,
            [], null, null, null, SourceQualities.High, false);

        Assert.Equal(matches, SourceDownloadService.MatchesFallback(expected, candidate));
    }

    [Fact]
    public void Missing_expected_album_does_not_relax_fallback_artist_or_version_checks()
    {
        var expected = new TrackIdentity("Song", ["Artist"], 180000);
        foreach (var candidate in new[]
        {
            new SourceSearchItemDto("migu", "id", "Song", ["Other Artist"], "Album", 180000,
                [], null, null, null, SourceQualities.High, false),
            new SourceSearchItemDto("migu", "id", "Song (Live)", ["Artist"], "Album", 180000,
                [], null, null, null, SourceQualities.High, false)
        })
            Assert.False(SourceDownloadService.MatchesFallback(expected, candidate));
    }
}
