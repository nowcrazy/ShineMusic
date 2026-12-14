using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;

namespace ShineMusic.Service;

/// <summary>所有导入元数据写入共用的只补空/人工保护规则。</summary>
public static class MetadataMerge
{
    public static List<MetadataFieldAuditDto> Audit(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<MetadataFieldAuditDto>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
    public static string[] List(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }
    public static bool Locked(LibraryImportItem item, string field) => Audit(item.MetadataAuditJson).Any(a => a.Field == field && a.ManualLocked);
    public static bool HasConflicts(LibraryImportItem item) => Audit(item.MetadataAuditJson).Any(a => a.CandidateJson is not null);

    // 描述性字段差异保留审计；仅身份相关的有效候选阻断自动发布。
    public static bool HasBlockingConflicts(LibraryImportItem item) => Audit(item.MetadataAuditJson)
        .Any(a => a.CandidateJson is not null
            && IsIdentityField(a.Field)
            && IsValidCandidateJson(a.CandidateJson)
            && (a.ManualLocked || !EquivalentToCurrent(item, a.Field, a.CandidateJson)));

    /// <summary>清理与当前实体值可证明等价的历史候选；不修改字段值或人工锁定的审计。</summary>
    /// <returns>是否清理了候选审计；重复调用不会再次修改。</returns>
    public static bool ReconcileEquivalentConflicts(LibraryImportItem item)
    {
        var rows = Audit(item.MetadataAuditJson);
        var changed = false;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row.ManualLocked || row.CandidateJson is null || !IsIdentityField(row.Field)
                || !IsValidCandidateJson(row.CandidateJson)
                || !EquivalentToCurrent(item, row.Field, row.CandidateJson)) continue;
            rows[index] = row with { CandidateJson = null, CandidateSource = null, Reason = null };
            changed = true;
        }
        if (changed) item.MetadataAuditJson = JsonSerializer.Serialize(rows);
        return changed;
    }

    private static bool IsIdentityField(string field) => field is "title" or "artists" or "album" or "albumArtists" or "isrc";

    private static bool EquivalentToCurrent(LibraryImportItem item, string field, string candidateJson)
    {
        // 历史 ValueJson 可能已过时，必须读取当前实体字段，不以旧审计值证明等价。
        var currentJson = field switch
        {
            "title" when !string.IsNullOrWhiteSpace(item.Title) => JsonSerializer.Serialize(item.Title),
            "artists" => item.ArtistsJson,
            "album" when !string.IsNullOrWhiteSpace(item.AlbumTitle) => JsonSerializer.Serialize(item.AlbumTitle),
            "albumArtists" => item.AlbumArtistsJson,
            "isrc" when !string.IsNullOrWhiteSpace(item.Isrc) => JsonSerializer.Serialize(item.Isrc),
            _ => null
        };
        return currentJson is not null && EquivalentValues(field, currentJson, candidateJson);
    }

    private static bool EquivalentValues(string field, string currentJson, string candidateJson)
    {
        try
        {
            using var current = JsonDocument.Parse(currentJson);
            using var candidate = JsonDocument.Parse(candidateJson);
            if (field == "album" && current.RootElement.ValueKind == JsonValueKind.String
                && candidate.RootElement.ValueKind == JsonValueKind.String)
                return IdentityMetadataText.AreEquivalent(current.RootElement.GetString()!, candidate.RootElement.GetString()!);
            return JsonElement.DeepEquals(current.RootElement, candidate.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsValidCandidateJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return IsValidElement(document.RootElement);
        }
        catch (JsonException) { return true; } // 未知历史格式保持人工审核。
    }

    private static bool IsValidElement(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => !value.GetString()!.Contains('\uFFFD'),
        JsonValueKind.Array => value.EnumerateArray().All(IsValidElement),
        _ => true
    };

    public static void RecordExisting(LibraryImportItem item, string field, object? value, string source, string? sourceId = null)
    {
        if (value is null) return;
        var rows = Audit(item.MetadataAuditJson);
        if (rows.Any(a => a.Field == field)) return;
        rows.Add(new(field, JsonSerializer.Serialize(value), source, sourceId, DateTime.UtcNow, false));
        item.MetadataAuditJson = JsonSerializer.Serialize(rows);
    }


    public static bool Fill<T>(LibraryImportItem item, string field, T current, T candidate, bool empty,
        Action<T> assign, string source, string? sourceId = null)
    {
        if (candidate is null || candidate is string text && string.IsNullOrWhiteSpace(text)
            || candidate is System.Collections.ICollection values && values.Count == 0) return false;
        var rows = Audit(item.MetadataAuditJson);
        var prior = rows.FirstOrDefault(a => a.Field == field);
        var value = JsonSerializer.Serialize(current);
        var proposed = JsonSerializer.Serialize(candidate);
        if (!IsValidCandidateJson(proposed)) return false;
        if (prior?.ManualLocked == true || !empty)
        {
            if (prior?.ManualLocked == true ? value != proposed : !EquivalentValues(field, value, proposed))
            {
                var conflict = (prior ?? new(field, value, "existing", null, DateTime.UtcNow, false)) with
                { CandidateJson = proposed, CandidateSource = source, Reason = prior?.ManualLocked == true ? "manual_locked" : "existing_value_conflict" };
                rows.RemoveAll(a => a.Field == field);
                rows.Add(conflict);
                item.MetadataAuditJson = JsonSerializer.Serialize(rows);
            }
            return false;
        }
        assign(candidate);
        rows.RemoveAll(a => a.Field == field);
        rows.Add(new(field, proposed, source, sourceId, DateTime.UtcNow, false));
        item.MetadataAuditJson = JsonSerializer.Serialize(rows);
        return true;
    }

    public static void Manual(LibraryImportItem item, string field, object? value)
    {
        var rows = Audit(item.MetadataAuditJson);
        rows.RemoveAll(a => a.Field == field);
        rows.Add(new(field, JsonSerializer.Serialize(value), "manual", null, DateTime.UtcNow, true));
        item.MetadataAuditJson = JsonSerializer.Serialize(rows);
    }

    public static void ApplyTags(LibraryImportItem item, ParsedAudioMetadata tags)
    {
        Fill(item, "title", item.Title, tags.Title, string.IsNullOrWhiteSpace(item.Title), v => item.Title = v, "embedded");
        Fill(item, "artists", List(item.ArtistsJson), tags.Artists.ToArray(), List(item.ArtistsJson).Length == 0, v => item.ArtistsJson = JsonSerializer.Serialize(v), "embedded");
        Fill(item, "album", item.AlbumTitle, tags.AlbumTitle, string.IsNullOrWhiteSpace(item.AlbumTitle), v => item.AlbumTitle = v, "embedded");
        Fill(item, "releaseYear", item.ReleaseYear, tags.ReleaseYear, item.ReleaseYear is null, v => item.ReleaseYear = v, "embedded");
        Fill(item, "trackNumber", item.TrackNumber, tags.TrackNumber, item.TrackNumber is null, v => item.TrackNumber = v, "embedded");
        Fill(item, "discNumber", item.DiscNumber, tags.DiscNumber, item.DiscNumber is null, v => item.DiscNumber = v, "embedded");
        Fill(item, "originalGenres", List(item.OriginalGenresJson), tags.Genres.ToArray(), List(item.OriginalGenresJson).Length == 0, v => item.OriginalGenresJson = JsonSerializer.Serialize(v), "embedded");
        Fill(item, "genres", List(item.GenresJson), tags.Genres.ToArray(), List(item.GenresJson).Length == 0, v => item.GenresJson = JsonSerializer.Serialize(v), "embedded");
        Fill(item, "albumArtists", List(item.AlbumArtistsJson), tags.AlbumArtists?.ToArray() ?? [], List(item.AlbumArtistsJson).Length == 0, v => item.AlbumArtistsJson = JsonSerializer.Serialize(v), "embedded");
        Fill(item, "isrc", item.Isrc, tags.Isrc, string.IsNullOrWhiteSpace(item.Isrc), v => item.Isrc = v, "embedded");
        Fill(item, "cover", item.ArtworkStorageKey, tags.ArtworkStorageKey, string.IsNullOrWhiteSpace(item.ArtworkStorageKey), v => item.ArtworkStorageKey = v, "embedded");
        Fill(item, "lyrics", item.Lyrics, tags.Lyrics, string.IsNullOrWhiteSpace(item.Lyrics), v => item.Lyrics = v, "embedded");
        ApplyFileNameFallback(item);
    }

    /// <summary>Use the uploaded display name, never the quarantine UUID, to fill absent identity tags.</summary>
    public static void ApplyFileNameFallback(LibraryImportItem item)
    {
        var name = Path.GetFileNameWithoutExtension(item.DisplayName.Replace('\\', '/').Split('/').Last()).Trim();
        var separator = name.IndexOf(" - ", StringComparison.Ordinal);
        if (separator <= 0 || separator + 3 >= name.Length) return;
        var artist = name[..separator].Trim();
        var title = name[(separator + 3)..].Trim();
        if (artist.Length == 0 || title.Length == 0) return;
        if (string.IsNullOrWhiteSpace(item.Title) && !Locked(item, "title"))
            Fill(item, "title", item.Title, title, true, value => item.Title = value, "filename");
        if (List(item.ArtistsJson).Length == 0 && !Locked(item, "artists"))
            Fill(item, "artists", Array.Empty<string>(), new[] { artist }, true,
                value => item.ArtistsJson = JsonSerializer.Serialize(value), "filename");
    }
}
