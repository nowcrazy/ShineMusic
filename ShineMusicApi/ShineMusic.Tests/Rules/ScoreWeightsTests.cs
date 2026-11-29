using Microsoft.Extensions.Configuration;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class ScoreWeightsTests
{
    private static LibraryImportItem FullItem() => new()
    {
        DisplayName = "test.flac",
        SourceStorageKey = "sourcedl/test.flac",
        ContentHash = "hash",
        Title = "晴天",
        ArtistsJson = "[\"周杰伦\"]",
        AlbumTitle = "叶惠美",
        DurationMs = 269000,
        Lyrics = "lyrics",
        LyricsConfidence = 1.0,
        RegionCategory = "华语",
    };

    [Fact]
    public void Default_weights_sum_to_one_hundred()
    {
        var weights = new ScoreWeightsOptions();
        Assert.Equal(25, weights.Title);
        Assert.Equal(20, weights.Artists);
        Assert.Equal(15, weights.Album);
        Assert.Equal(15, weights.Duration);
        Assert.Equal(5, weights.Region);
        Assert.Equal(20, weights.Lyrics);
        Assert.Equal(100, weights.Total);
        Assert.True(weights.AllNonNegative);
    }

    [Fact]
    public void Config_section_binds_each_weight_independently()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SourceDownload:ScoreWeights:Title"] = "25",
                ["SourceDownload:ScoreWeights:Artists"] = "20",
                ["SourceDownload:ScoreWeights:Album"] = "15",
                ["SourceDownload:ScoreWeights:Duration"] = "15",
                ["SourceDownload:ScoreWeights:Region"] = "5",
                ["SourceDownload:ScoreWeights:Lyrics"] = "20",
            })
            .Build();
        var options = new SourceDownloadOptions();
        configuration.GetSection(SourceDownloadOptions.SectionName).Bind(options);

        Assert.Equal(25, options.ScoreWeights.Title);
        Assert.Equal(20, options.ScoreWeights.Artists);
        Assert.Equal(15, options.ScoreWeights.Album);
        Assert.Equal(15, options.ScoreWeights.Duration);
        Assert.Equal(5, options.ScoreWeights.Region);
        Assert.Equal(20, options.ScoreWeights.Lyrics);
        Assert.Equal(100, options.ScoreWeights.Total);
    }

    [Fact]
    public void Configured_weights_set_the_dimension_maximums()
    {
        var weights = new ScoreWeightsOptions();
        var result = SourceScoreCalculator.Calculate(FullItem(), weights);

        Assert.Equal(25, result.Title.MaxScore);
        Assert.Equal(20, result.Artists.MaxScore);
        Assert.Equal(15, result.Album.MaxScore);
        Assert.Equal(15, result.Duration.MaxScore);
        Assert.Equal(5, result.Region.MaxScore);
        Assert.Equal(20, result.Lyrics.MaxScore);
        Assert.Equal(100, result.Total);
    }
}
