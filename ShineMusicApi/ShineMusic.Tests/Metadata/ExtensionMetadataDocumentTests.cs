using System.Text.Json;
using ShineMusic.Model.Domain;
using Xunit;

namespace ShineMusic.Tests.Metadata;

public sealed class ExtensionMetadataDocumentTests
{
    [Fact]
    public void WriteAndRead_PreserveArbitraryNestedValues()
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"mood":"calm","year":1999,"tags":["live","acoustic"],"source":{"name":"manual"}}""")!;

        var json = ExtensionMetadataDocument.Write(values);
        var result = ExtensionMetadataDocument.Read(json);

        Assert.Equal("calm", result["mood"].GetString());
        Assert.Equal(1999, result["year"].GetInt32());
        Assert.Equal(2, result["tags"].GetArrayLength());
        Assert.Equal("manual", result["source"].GetProperty("name").GetString());
    }

    [Fact]
    public void EmptyDocument_IsRepresentedAsNoExtensionMetadata()
    {
        Assert.Null(ExtensionMetadataDocument.Write(new Dictionary<string, JsonElement>()));
        Assert.Empty(ExtensionMetadataDocument.Read(null));
    }

    [Fact]
    public void IsValid_EnforcesFieldNameCountAndDocumentSizeLimits()
    {
        var tooManyFields = Enumerable.Range(0, ExtensionMetadataDocument.MaxPropertyCount + 1)
            .ToDictionary(index => $"field{index}", index => JsonSerializer.SerializeToElement(index));
        var oversizedValue = new Dictionary<string, JsonElement>
        {
            ["description"] = JsonSerializer.SerializeToElement(new string('x', ExtensionMetadataDocument.MaxSerializedLength))
        };
        var invalidName = new Dictionary<string, JsonElement>
        {
            [" field "] = JsonSerializer.SerializeToElement("value")
        };

        Assert.False(ExtensionMetadataDocument.IsValid(tooManyFields));
        Assert.False(ExtensionMetadataDocument.IsValid(oversizedValue));
        Assert.False(ExtensionMetadataDocument.IsValid(invalidName));
        Assert.True(ExtensionMetadataDocument.IsValid(ExtensionMetadataDocument.Read("""{"mood":"calm"}""")));
    }
}
