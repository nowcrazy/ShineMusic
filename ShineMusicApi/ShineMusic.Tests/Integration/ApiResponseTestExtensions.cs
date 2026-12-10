using System.Text.Json;
using Xunit;

namespace ShineMusic.Tests.Integration;

internal static class ApiResponseTestExtensions
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<T?> ReadApiDataAsync<T>(this HttpContent content)
    {
        using var document = JsonDocument.Parse(await content.ReadAsStringAsync());
        return Data(document.RootElement).Deserialize<T>(JsonOptions);
    }

    public static async Task<T?> GetApiDataAsync<T>(this HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadApiDataAsync<T>();
    }

    public static JsonDocument ParseApiData(string json)
    {
        using var document = JsonDocument.Parse(json);
        return JsonDocument.Parse(Data(document.RootElement).GetRawText());
    }

    private static JsonElement Data(JsonElement root)
    {
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.True(root.TryGetProperty("data", out var data), "API response must contain data.");
        Assert.True(root.TryGetProperty("error", out var error), "API response must contain error.");
        Assert.Equal(JsonValueKind.Null, error.ValueKind);
        return data;
    }
}
