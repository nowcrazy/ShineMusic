using System.Text.Json;
using ShineMusic.Service;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class TrackIdentityRegressionTests
{
    [Theory]
    [InlineData("谁 (Live版)", "廖俊涛", 254428)]
    [InlineData("开往早晨的午夜（烟嗓）", "烟(许佳豪)", 168116)]
    [InlineData("飞 (完整版) (翻自 王恩信Est / 二胖u)", "大神慧", 198086)]
    [InlineData("爱", "黄丽玲", 252995)]
    [InlineData("画 (Live Piano Session II)", "G.E.M.邓紫棋", 168739)]
    [InlineData("圆", "AGA", 249000)]
    public void SameRecording_ShortNamesAreValid(string title, string artist, long duration)
    {
        var identity = new TrackIdentity(title, [artist], duration);
        Assert.Equal(IdentityVerdict.Matched, TrackIdentityMatcher.Evaluate(identity, identity).Verdict);
    }

    [Theory]
    [InlineData("爱", "甲", "爱", "乙", 200000)]
    [InlineData("", "甲", "", "甲", 200000)]
    [InlineData("爱", "甲", "爱 (Live)", "甲", 200000)]
    [InlineData("爱情陷阱", "谭咏麟", "爱情陷阱(Special Club Mix)", "谭咏麟", 200000)]
    [InlineData("Stronger", "Inez", "Stronger (Jody Den Broeder Club Mix)", "Inez", 200000)]
    [InlineData("感谢你曾来过", "周思涵", "感谢你曾来过 (变速版)", "周思涵", 200000)]
    [InlineData("爱", "甲", "爱", "甲", 210000)]
    [InlineData("爱", "甲", "爱", "甲", 0)]
    [InlineData("爱", "烟(许佳豪)", "爱", "烟(其他人)", 200000)]
    [InlineData("爱", "烟(许佳豪)", "爱", "烟", 200000)]
    public void ShortNames_DoNotBypassIdentity(string title, string artist, string candidateTitle, string candidateArtist, long candidateDuration)
    {
        Assert.NotEqual(IdentityVerdict.Matched, TrackIdentityMatcher.Evaluate(
            new(title, [artist], 200000), new(candidateTitle, [candidateArtist], candidateDuration)).Verdict);
    }

    [Fact]
    public void ArtistWidthAndWhitespace_AreNormalizedWithoutDroppingParentheses()
    {
        Assert.Equal(IdentityVerdict.Matched, TrackIdentityMatcher.Evaluate(
            new("爱", ["烟（许佳豪）"], 200000), new("爱", [" 烟(许佳豪) "], 200000)).Verdict);
    }

    [Fact]
    public void Recording_match_requires_complete_artists_version_and_measured_duration_independently_of_release()
    {
        var original = new TrackIdentity("Song", ["A", "B"], 200000, "Original");
        Assert.Equal(IdentityVerdict.Matched, TrackIdentityMatcher.EvaluateRecording(original,
            original with { AlbumTitle = "Compilation", Artists = ["B", "A"] }).Verdict);
        foreach (var other in new[]
        {
            original with { Artists = ["A"] }, original with { Artists = ["A", "C"] },
            original with { DurationMs = null }, original with { Title = "Song (Inst.)" },
            original with { Title = "Song - Live" }, original with { Title = "Song (Remastered)" },
            original with { Title = "Song (Cover)" }
        })
            Assert.NotEqual(IdentityVerdict.Matched, TrackIdentityMatcher.EvaluateRecording(original, other).Verdict);
    }

    [Fact]
    public void ExpectedAlbumMustMatchWhenAvailable()
    {
        var expected = new TrackIdentity("晴天", ["周杰伦"], 269000, "叶惠美");

        Assert.Equal(IdentityVerdict.Matched, TrackIdentityMatcher.Evaluate(expected,
            new TrackIdentity("晴天", ["周杰伦"], 269000, " 叶惠美 ")).Verdict);
        Assert.Equal(TrackIdentityMatcher.ReasonAlbumMismatch, TrackIdentityMatcher.Evaluate(expected,
            new TrackIdentity("晴天", ["周杰伦"], 269000, "范特西")).ReasonCode);
        Assert.Equal(IdentityVerdict.Ambiguous, TrackIdentityMatcher.Evaluate(expected,
            new TrackIdentity("晴天", ["周杰伦"], 269000)).Verdict);
    }

    [Theory]
    [InlineData("In The Beginning", "In the Beginning", true)]
    [InlineData("memoirs for the brokenhearted, Pt. 2", "Memoirs for the Brokenhearted, Pt. 2", true)]
    [InlineData("Shang-Chi and the Legend of the Ten Rings: The Album", "Shang-Chi and The Legend of The Ten Rings: The Album", true)]
    [InlineData("  Caf\u00e9 Album  ", "Cafe\u0301 Album", true)]
    [InlineData("An\t Album\u3000Name", "an album name", true)]
    [InlineData("Album 1", "Album1", false)]
    [InlineData("A BC", "AB C", false)]
    [InlineData("Album", "Album (Clean)", false)]
    [InlineData("Album (Clean)", "Album (Explicit)", false)]
    [InlineData("Album", "Album (Remaster)", false)]
    [InlineData("Album", "Album (Deluxe)", false)]
    public void Album_identity_and_metadata_merge_use_the_same_conservative_equivalence(string expectedAlbum, string candidateAlbum, bool equivalent)
    {
        var report = TrackIdentityMatcher.Evaluate(new("Song", ["Artist"], 200000, expectedAlbum),
            new("Song", ["Artist"], 200000, candidateAlbum));

        Assert.Equal(equivalent, IdentityMetadataText.AreEquivalent(expectedAlbum, candidateAlbum));
        Assert.Equal(equivalent, report.Verdict == IdentityVerdict.Matched);
        if (!equivalent) Assert.Equal(TrackIdentityMatcher.ReasonAlbumMismatch, report.ReasonCode);
    }
    [Fact]
    public void All216OriginalPlaylistIdentities_MatchThemselves()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "playlist-900025217.json")));
        var tracks = document.RootElement.GetProperty("results")[0].GetProperty("orderedTracks").Deserialize<ParsedPlaylistTrack[]>()!;
        Assert.Equal(216, tracks.Length);
        foreach (var track in tracks)
        {
            var identity = new TrackIdentity(track.Title, track.Artists, track.DurationMs, track.AlbumTitle);
            Assert.Equal(IdentityVerdict.Matched, TrackIdentityMatcher.Evaluate(identity, identity).Verdict);
        }
    }

}
