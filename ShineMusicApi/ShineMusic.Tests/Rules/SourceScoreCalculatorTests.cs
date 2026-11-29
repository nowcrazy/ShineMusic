using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class SourceScoreCalculatorTests
{
    private static LibraryImportItem NewItem() => new()
    {
        DisplayName = "test.m4a",
        SourceStorageKey = "sourcedl/test.m4a",
        ContentHash = "hash"
    };

    [Fact]
    public void Six_complete_metadata_dimensions_score_one_hundred()
    {
        var item = NewItem();
        item.Title = "歌曲";
        item.Lyrics = "[00:01]歌词";
        item.LyricsConfidence = 1;
        item.ArtistsJson = "[\"歌手\"]";
        item.AlbumTitle = "专辑";
        item.DurationMs = 180_000;
        item.RegionCategory = "华语";

        var result = SourceScoreCalculator.Calculate(item);

        Assert.Equal(100, result.Total);
        Assert.Equal(25, result.Title.MaxScore);
        Assert.Equal(20, result.Artists.MaxScore);
        Assert.Equal(15, result.Album.MaxScore);
        Assert.Equal(15, result.Duration.MaxScore);
        Assert.Equal(5, result.Region.MaxScore);
        Assert.Equal(20, result.Lyrics.MaxScore);
        Assert.Contains("\"total\":100", result.ToBreakdownJson());
    }

    [Fact]
    public void Lyrics_requires_text_and_scales_confidence_to_twenty_points()
    {
        var item = NewItem();
        item.Lyrics = "lyrics";
        item.LyricsConfidence = 0.5;
        Assert.Equal(10, SourceScoreCalculator.Calculate(item).Lyrics.Score);

        item.Lyrics = null;
        Assert.Equal(0, SourceScoreCalculator.Calculate(item).Lyrics.Score);
    }

    [Theory]
    [InlineData(2.0, 20)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(double.NaN, 0)]
    public void Lyrics_confidence_is_clamped_and_invalid_values_do_not_score(double confidence, int expected)
    {
        var item = NewItem();
        item.Lyrics = "lyrics";
        item.LyricsConfidence = confidence;
        Assert.Equal(expected, SourceScoreCalculator.Calculate(item).Lyrics.Score);
    }

    [Fact]
    public void Title_artists_album_duration_and_region_are_independent_presence_checks()
    {
        var item = NewItem();
        item.Title = "歌曲";
        item.ArtistsJson = "[\"歌手\"]";
        item.AlbumTitle = "专辑";
        item.DurationMs = 1;
        item.RegionCategory = "日韩";

        var result = SourceScoreCalculator.Calculate(item);

        Assert.Equal(25, result.Title.Score);
        Assert.Equal(20, result.Artists.Score);
        Assert.Equal(15, result.Album.Score);
        Assert.Equal(15, result.Duration.Score);
        Assert.Equal(5, result.Region.Score);
    }

    [Fact]
    public void Expected_identity_scores_title_artist_album_and_duration_by_actual_match()
    {
        var item = NewItem();
        item.Title = "晴天";
        item.ArtistsJson = "[\"周杰伦\"]";
        item.AlbumTitle = "叶惠美";
        item.DurationMs = 269_000;
        var expected = new TrackIdentity("晴天", ["周杰伦"], 269_000, "叶惠美");
        var matched = TrackIdentityMatcher.Evaluate(expected,
            new TrackIdentity(item.Title, ["周杰伦"], item.DurationMs, item.AlbumTitle));

        Assert.Equal(75, SourceScoreCalculator.Calculate(item, null, matched).Total);

        item.AlbumTitle = "范特西";
        var mismatch = TrackIdentityMatcher.Evaluate(expected,
            new TrackIdentity(item.Title, ["周杰伦"], item.DurationMs, item.AlbumTitle));
        var score = SourceScoreCalculator.Calculate(item, null, mismatch);

        Assert.Equal(0, score.Album.Score);
        Assert.Equal(25, score.Title.Score);
        Assert.Equal(20, score.Artists.Score);
        Assert.Equal(15, score.Duration.Score);
        Assert.Equal(60, score.Total);
        Assert.Equal(IdentityVerdict.Rejected, mismatch.Verdict);
    }

    [Fact]
    public void Bitrate_and_genre_do_not_affect_information_score()
    {
        var item = NewItem();
        item.Codec = "mp3";
        item.BitrateKbps = 64;
        item.Title = "标题";
        item.GenresJson = "[\"Pop\"]";

        var first = SourceScoreCalculator.Calculate(item);
        item.BitrateKbps = 320;
        item.GenresJson = "[\"Rock\"]";
        var second = SourceScoreCalculator.Calculate(item);

        Assert.Equal(first.Total, second.Total);
        Assert.Equal(25, first.Total);
    }

    [Fact]
    public void Missing_lyrics_are_exempt_for_explicit_instrumental_or_accompaniment()
    {
        var item = NewItem();
        item.Title = "歌曲 (Instrumental)";
        Assert.Equal(20, SourceScoreCalculator.Calculate(item).Lyrics.Score);

        item.Title = "歌曲";
        item.ExtensionMetadataJson = "{\"isInstrumental\":true}";
        Assert.Equal(20, SourceScoreCalculator.Calculate(item).Lyrics.Score);
    }

    [Fact]
    public void Configured_weights_apply_to_each_dimension_and_sum_to_one_hundred()
    {
        var weights = new ScoreWeightsOptions();
        var item = NewItem();
        item.Title = "歌曲";
        item.Lyrics = "lyrics";
        item.LyricsConfidence = 1;
        item.ArtistsJson = "[\"歌手\"]";
        item.AlbumTitle = "专辑";
        item.DurationMs = 200_000;
        item.RegionCategory = "欧美";

        var result = SourceScoreCalculator.Calculate(item, weights);

        Assert.Equal(100, weights.Total);
        Assert.Equal(100, result.Total);
        Assert.Equal(25, result.Title.MaxScore);
        Assert.Equal(20, result.Artists.MaxScore);
        Assert.Equal(15, result.Album.MaxScore);
        Assert.Equal(15, result.Duration.MaxScore);
        Assert.Equal(5, result.Region.MaxScore);
        Assert.Equal(20, result.Lyrics.MaxScore);
    }
}
