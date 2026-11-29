using System.Text.Json;

namespace ShineMusic.Model.Domain;

/// <summary>Validates and reads user-defined, non-core music metadata stored as a JSON object.</summary>
public static class ExtensionMetadataDocument
{
    public const int MaxPropertyCount = 50;
    public const int MaxPropertyNameLength = 100;
    public const int MaxSerializedLength = 16_384;

    public static Dictionary<string, JsonElement> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)
                ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        }
    }

    public static bool IsValid(IReadOnlyDictionary<string, JsonElement>? metadata)
    {
        if (metadata is null) return true;
        if (metadata.Count > MaxPropertyCount || metadata.Any(entry =>
                string.IsNullOrWhiteSpace(entry.Key) || entry.Key != entry.Key.Trim() || entry.Key.Length > MaxPropertyNameLength ||
                entry.Value.ValueKind == JsonValueKind.Undefined))
            return false;

        try
        {
            return JsonSerializer.Serialize(metadata).Length <= MaxSerializedLength;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    public static string? Write(IReadOnlyDictionary<string, JsonElement>? metadata)
    {
        if (metadata is null || metadata.Count == 0) return null;
        return JsonSerializer.Serialize(metadata);
    }
}
