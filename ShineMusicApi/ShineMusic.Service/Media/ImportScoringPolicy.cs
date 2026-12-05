using System.Text.Json;
using System.Text.Json.Nodes;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;

namespace ShineMusic.Service;

/// <summary>Shared score persistence, explicit review evidence and automatic metadata admission.</summary>
public static class ImportScoringPolicy
{
    public static readonly string[] ReviewableFields =
        ["title", "artists", "album", "duration", "releaseYear", "artwork", "region", "lyrics"];

    public static SourceScoreResult Evaluate(LibraryImportItem item, ScoreWeightsOptions? weights,
        IdentityDecision? identity)
        => SourceScoreCalculator.Calculate(item, weights, identity, ReadEvidence(item));

    public static SourceScoreEvidence? ReadEvidence(LibraryImportItem item)
    {
        try
        {
            var root = JsonNode.Parse(item.AutoScoreBreakdownJson ?? "{}") as JsonObject;
            if (root?["reviewEvidence"] is not JsonObject review
                || review["inputFingerprint"]?.GetValue<string>() is not { } fingerprint
                || review["fields"] is not JsonArray fields) return null;
            var names = fields.Select(field => field?.GetValue<string>())
                .Where(field => field is not null && ReviewableFields.Contains(field, StringComparer.Ordinal))
                .Select(field => field!).ToArray();
            return new SourceScoreEvidence(names.ToHashSet(StringComparer.Ordinal), fingerprint);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public static void Confirm(LibraryImportItem item, IReadOnlyList<string> fields, Guid reviewer, string? reason)
    {
        ArchivePublished(item);
        var root = ParseObject(item.AutoScoreBreakdownJson);
        var current = SourceScoreCalculator.InputFingerprint(item);
        var prior = ReadEvidence(item);
        var confirmed = prior?.InputFingerprint == current
            ? prior.VerifiedFields.Concat(fields).Distinct(StringComparer.Ordinal).ToArray()
            : fields.Distinct(StringComparer.Ordinal).ToArray();
        root["reviewEvidence"] = JsonSerializer.SerializeToNode(new
        {
            inputFingerprint = current, fields = confirmed, reviewedBy = reviewer,
            reviewedAt = DateTime.UtcNow, reason
        });
        item.AutoScoreBreakdownJson = root.ToJsonString();
    }

    /// <summary>Keep the original publication assessment and delivery verification when refreshing a score.</summary>
    public static void Apply(LibraryImportItem item, SourceScoreResult score)
    {
        ArchivePublished(item);
        var prior = ParseObject(item.AutoScoreBreakdownJson);
        item.AutoScore = score.Total;
        item.AutoScoreBreakdownJson = score.ToBreakdownJson(prior.ToJsonString());
    }

    private static void ArchivePublished(LibraryImportItem item)
    {
        var prior = ParseObject(item.AutoScoreBreakdownJson);
        if (item.Status == LibraryImportItemStatuses.Published && prior["publishedScore"] is null)
        {
            var original = prior.DeepClone() as JsonObject ?? new JsonObject();
            prior["publishedScore"] = new JsonObject
            {
                ["total"] = item.AutoScore,
                ["breakdown"] = original
            };
            item.AutoScoreBreakdownJson = prior.ToJsonString();
        }
    }

    public static string? AutomaticRejectionReason(LibraryImportItem item, SourceScoreResult score)
    {
        if (MetadataMerge.HasBlockingConflicts(item) || score.VerificationStatus == "conflict")
            return "identity_metadata_conflict";
        if (string.IsNullOrWhiteSpace(item.Title) || MetadataMerge.List(item.ArtistsJson).All(string.IsNullOrWhiteSpace)
            || string.IsNullOrWhiteSpace(item.AlbumTitle) || item.ReleaseYear is null or < 1800 or > 2200
            || string.IsNullOrWhiteSpace(item.ArtworkStorageKey))
            return "core_metadata_missing";
        return score.VerificationStatus == "matched" ? null : "identity_unverified";
    }

    private static JsonObject ParseObject(string? json)
    {
        try { return JsonNode.Parse(json ?? "{}") as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }
}
