using Microsoft.Extensions.Configuration;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class ScoreWeightsTests
{
    [Fact]
    public void Default_eight_weights_sum_to_one_hundred()
    {
        var weights = new ScoreWeightsOptions();
        Assert.Equal(20, weights.Title);
        Assert.Equal(20, weights.Artists);
        Assert.Equal(10, weights.Album);
        Assert.Equal(15, weights.Duration);
        Assert.Equal(10, weights.ReleaseYear);
        Assert.Equal(10, weights.Artwork);
        Assert.Equal(5, weights.Region);
        Assert.Equal(10, weights.Lyrics);
        Assert.Equal(100, weights.Total);
        Assert.True(weights.AllNonNegative);
    }

    [Fact]
    public void Config_section_binds_new_weights_and_policy_identity_changes_with_weight_configuration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SourceDownload:ScoreWeights:Title"] = "19",
            ["SourceDownload:ScoreWeights:Artists"] = "21",
            ["SourceDownload:ScoreWeights:Album"] = "10",
            ["SourceDownload:ScoreWeights:Duration"] = "15",
            ["SourceDownload:ScoreWeights:ReleaseYear"] = "10",
            ["SourceDownload:ScoreWeights:Artwork"] = "10",
            ["SourceDownload:ScoreWeights:Region"] = "5",
            ["SourceDownload:ScoreWeights:Lyrics"] = "10"
        }).Build();
        var options = new SourceDownloadOptions();
        configuration.GetSection(SourceDownloadOptions.SectionName).Bind(options);

        Assert.Equal(19, options.ScoreWeights.Title);
        Assert.Equal(21, options.ScoreWeights.Artists);
        Assert.Equal(10, options.ScoreWeights.ReleaseYear);
        Assert.Equal(10, options.ScoreWeights.Artwork);
        Assert.Equal(100, options.ScoreWeights.Total);
        Assert.NotEqual(SourceScoreCalculator.PolicyId(), SourceScoreCalculator.PolicyId(options.ScoreWeights));
    }

    [Fact]
    public void Old_six_weight_configuration_requires_explicit_migration()
    {
        var legacyWeights = new ScoreWeightsOptions { Title = 25, Artists = 20, Album = 15, Duration = 15, Region = 5, Lyrics = 20 };
        Assert.Equal(120, legacyWeights.Total);
        Assert.Throws<ArgumentException>(() => SourceScoreCalculator.Calculate(NewItem(), legacyWeights));
    }

    [Theory]
    [InlineData("year")]
    [InlineData("artwork")]
    public void New_dimensions_participate_in_nonnegative_validation(string field)
    {
        var weights = new ScoreWeightsOptions();
        if (field == "year") weights.ReleaseYear = -1;
        else weights.Artwork = -1;
        Assert.False(weights.AllNonNegative);
    }

    [Fact]
    public void Configured_weights_set_all_eight_maximums_and_snapshot()
    {
        var weights = new ScoreWeightsOptions { Title = 19, Artists = 21 };
        var result = SourceScoreCalculator.Calculate(NewItem(), weights);

        Assert.Equal(19, result.Title.MaxScore);
        Assert.Equal(21, result.Artists.MaxScore);
        Assert.Equal(10, result.Album.MaxScore);
        Assert.Equal(15, result.Duration.MaxScore);
        Assert.Equal(5, result.Region.MaxScore);
        Assert.Equal(10, result.Lyrics.MaxScore);
        Assert.Equal(10, result.ReleaseYear!.MaxScore);
        Assert.Equal(10, result.Artwork!.MaxScore);
        Assert.Equal(100, result.WeightsSnapshot!.Values.Sum());
    }

    private static LibraryImportItem NewItem() => new()
    {
        DisplayName = "test.flac", SourceStorageKey = "sourcedl/test.flac", ContentHash = "hash"
    };
}
