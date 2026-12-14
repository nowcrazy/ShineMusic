using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Rules;

public sealed class CatalogKeyTests
{
    [Theory]
    [InlineData("12345678901234", "mid")]
    [InlineData("1234567890", "track_id")]
    [InlineData("123456789012", "track_id")]
    [InlineData("123456789012345", "track_id")]
    [InlineData("song-mid", "mid")]
    public void QQ_identifier_kind_preserves_provider_id_conventions(string id, string expectedType)
    {
        Assert.Equal(expectedType, CatalogKey.Create("qq", id)!.IdentifierType);
    }

    [Fact]
    public void Explicit_identifier_kind_takes_precedence_over_length()
    {
        Assert.Equal("track_id", CatalogKey.Create("qq", "12345678901234", "track_id")!.IdentifierType);
    }
}
