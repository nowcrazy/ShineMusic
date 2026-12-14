using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Repository.Data;
using ShineMusic.Service;

namespace ShineMusic.Api.Application;

/// <summary>Builds a safe, per-request diagnosis for administrator import enrichment.</summary>
internal static class ImportDiagnosis
{
    internal sealed record ImportDiagnosisSnapshot(int? Score, string? AuditJson)
    {
        public static ImportDiagnosisSnapshot Capture(LibraryImportItem item) => new(item.AutoScore, item.MetadataAuditJson);
    }

    internal static IReadOnlyList<string> MissingDiagnosisFields(LibraryImportItem item,
        QuarantineStoragePaths storagePaths, bool includeLyrics)
    {
        var fields = new List<string>();
        if (string.IsNullOrWhiteSpace(item.Title)) fields.Add("title");
        if (MetadataMerge.List(item.ArtistsJson).All(string.IsNullOrWhiteSpace)) fields.Add("artists");
        if (string.IsNullOrWhiteSpace(item.AlbumTitle)) fields.Add("album");
        if (item.ReleaseYear is null or < 1800 or > 2200) fields.Add("releaseYear");
        if (item.TrackNumber is null or <= 0) fields.Add("trackNumber");
        if (item.DiscNumber is null or <= 0) fields.Add("discNumber");
        if (MetadataMerge.List(item.OriginalGenresJson).Length == 0) fields.Add("originalGenres");
        if (string.IsNullOrWhiteSpace(item.ArtworkStorageKey)
            || !storagePaths.TryResolve(item.ArtworkStorageKey, out var path)
            || !ArtworkFetcher.IsReadableImage(path)) fields.Add("cover");
        if (includeLyrics && string.IsNullOrWhiteSpace(item.Lyrics)) fields.Add("lyrics");
        if (includeLyrics && string.IsNullOrWhiteSpace(item.TranslatedLyrics)) fields.Add("translatedLyrics");
        return fields;
    }

    internal static ImportDiagnosisDto BuildDiagnosis(ImportDiagnosisSnapshot before, LibraryImportItem item,
        LocalCatalogResult? local, IReadOnlyList<string> filled, IReadOnlyList<string> missing,
        IReadOnlyList<string> skipped, ExternalDownloadTask? sourceTask, string action, bool published, string? error)
    {
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        foreach (var audit in MetadataMerge.Audit(item.MetadataAuditJson).Except(MetadataMerge.Audit(before.AuditJson)))
        {
            if (audit.Field is "providerMetadataDiagnostics" or "itunesDiagnostics")
            {
                ReadDiagnostic(audit, sources, candidates);
                continue;
            }
            if (filled.Contains(audit.Field, StringComparer.Ordinal) && !string.IsNullOrWhiteSpace(audit.Source))
                sources.Add(audit.Source);
        }
        if (filled.Contains("lyrics")) Add(sources, item.LyricsSource);
        if (filled.Contains("translatedLyrics")) Add(sources, item.TranslationSource);
        Add(sources, sourceTask?.SourceProvider);
        if (local is not null)
            candidates.AddRange((local.CandidateTrackIds ?? []).Select(id => id.ToString("D")));

        var skippedResults = skipped.ToList();
        if (!string.IsNullOrWhiteSpace(error)) skippedResults.Add(error);
        var resultAction = published ? "published"
            : !string.IsNullOrWhiteSpace(error) ? "failed"
            : filled.Count == 0 ? "skipped" : action;
        return new ImportDiagnosisDto(LocalReason(local), local?.AudioStatus ?? "unknown",
            filled.Distinct(StringComparer.Ordinal).ToArray(), missing.Distinct(StringComparer.Ordinal).ToArray(),
            skippedResults.Distinct(StringComparer.Ordinal).ToArray(),
            sources.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            candidates.Distinct(StringComparer.Ordinal).ToArray(), before.Score, item.AutoScore, resultAction);
    }

    private static string LocalReason(LocalCatalogResult? local)
    {
        if (local is null) return "no_match";
        if (local.Ambiguous) return "ambiguous";
        if (local.Matched && local.ExactHash) return "hash";
        if (local.Matched && local.VerifiedMapping) return "mapping";
        if (local.Matched) return "identity";
        return local.Reason == "identity_conflict" ? "identity_conflict" : "no_match";
    }

    private static void ReadDiagnostic(MetadataFieldAuditDto audit, HashSet<string> sources, List<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(audit.ValueJson)) return;
        try
        {
            using var document = JsonDocument.Parse(audit.ValueJson);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in document.RootElement.EnumerateArray())
                {
                    var provider = Text(row, "source");
                    Add(sources, provider);
                    var id = Text(row, "id");
                    var album = Text(row, "AlbumTitle") ?? Text(row, "albumTitle");
                    if (!string.IsNullOrWhiteSpace(id))
                        candidates.Add(string.IsNullOrWhiteSpace(album) ? $"{provider}:{id}" : $"{provider}:{id} · {album}");
                }
            }
            else if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = document.RootElement;
                Add(sources, Text(root, "source"));
                if (root.TryGetProperty("Candidates", out var rows) && rows.ValueKind == JsonValueKind.Array)
                    candidates.AddRange(rows.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.String ? row.GetString() : null)
                        .OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value)));
            }
        }
        catch (JsonException) { }
    }

    private static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static void Add(HashSet<string> values, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) values.Add(value);
    }
}
