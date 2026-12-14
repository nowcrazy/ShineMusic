using System.Text.Json;
using System.Text.Json.Nodes;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using System.Security.Cryptography;

namespace ShineMusic.Service;

/// <summary>Shared score persistence, explicit review evidence and automatic metadata admission.</summary>
public static class ImportScoringPolicy
{
    public static readonly string[] ReviewableFields =
        ["title", "artists", "album", "duration", "releaseYear", "artwork", "region", "lyrics"];

    public static SourceScoreResult Evaluate(LibraryImportItem item, ScoreWeightsOptions? weights,
        IdentityDecision? identity)
        => SourceScoreCalculator.Calculate(item, weights, identity ?? CurrentMachineEvidence(item)?.Decision, ReadEvidence(item));

    public static SourceScoreEvidence? ReadEvidence(LibraryImportItem item)
    {
        try
        {
            var root = ParseObject(item.AutoScoreBreakdownJson);
            var fingerprint = SourceScoreCalculator.InputFingerprint(item);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            if (root["reviewEvidence"] is JsonObject review
                && review["inputFingerprint"]?.GetValue<string>() == fingerprint
                && review["fields"] is JsonArray reviewed)
                foreach (var field in reviewed.Select(value => value?.GetValue<string>())
                             .Where(value => value is not null && ReviewableFields.Contains(value, StringComparer.Ordinal)))
                    fields.Add(field!);
            // Machine identity evidence is supplied separately as an IdentityDecision. Do not
            // merge it into the explicit-review evidence set, whose score reasons state that
            // an administrator verified the current content.
            return fields.Count == 0 ? null : new SourceScoreEvidence(fields, fingerprint);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    // Only pre-existing independent identity evidence may be scored. Lyrics, artwork, paths
    // and other optional fields can change during enrichment without changing the recording.
    private sealed record MachineEvidence(int PolicyVersion, TrackIdentity Original, TrackIdentity Reference,
        string Source, string SourceId, string ContentHash, string InputFingerprint, IdentityDecision Decision,
        IReadOnlyList<string> DecisionFields);

    private static readonly JsonSerializerOptions MachineJson = new(JsonSerializerDefaults.Web);

    public static bool HasCurrentMachineEvidence(LibraryImportItem item) => CurrentMachineEvidence(item) is not null;

    private static string RecordingFingerprint(LibraryImportItem item) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            item.Title, item.ArtistsJson, item.DurationMs, item.SourceProvider
        })));

    private static MachineEvidence? CurrentMachineEvidence(LibraryImportItem item, string? priorHash = null)
    {
        try
        {
            var stored = ParseObject(item.AutoScoreBreakdownJson)["machineEvidence"]?.Deserialize<MachineEvidence>(MachineJson);
            if (stored is null || stored.PolicyVersion != SourceScoreCalculator.CurrentPolicyVersion
                || stored.InputFingerprint != RecordingFingerprint(item)
                || stored.ContentHash != (priorHash ?? item.ContentHash)) return null;
            // Recompute the comparison rather than trusting a cached verdict or a list of fields.
            return VerifyRecording(item, stored.Original, stored.Reference, stored.Source, stored.SourceId);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static MachineEvidence? VerifyRecording(LibraryImportItem item, TrackIdentity? original,
        TrackIdentity? reference, string source, string sourceId)
    {
        if (original?.Artists is null || reference?.Artists is null
            || string.IsNullOrWhiteSpace(item.ContentHash) || string.IsNullOrWhiteSpace(source)
            || string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(original.Title)
            || original.Title != item.Title || item.DurationMs != original.DurationMs
            || !MetadataMerge.List(item.ArtistsJson).SequenceEqual(original.Artists, StringComparer.Ordinal))
            return null;
        var audit = MetadataMerge.Audit(item.MetadataAuditJson);
        bool Independent(string field) => SourceScoreCalculator.AuditEvidence(item, audit, field,
            independent: true, comparedSource: source);
        if (!Independent("title") || !Independent("artists")
            || !SourceScoreCalculator.AuditEvidence(item, audit, "durationMs", independent: false, measured: true))
            return null;
        var decision = TrackIdentityMatcher.EvaluateRecording(original, reference);
        if (decision.Verdict != IdentityVerdict.Matched) return null;
        var fields = new List<string> { "title", "artists", "duration" };
        if (!string.IsNullOrWhiteSpace(item.AlbumTitle) && !string.IsNullOrWhiteSpace(reference.AlbumTitle))
        {
            var release = TrackIdentityMatcher.Evaluate(
                original with { AlbumTitle = item.AlbumTitle }, reference).Album;
            if (release?.Status == IdentityFieldMatchStatus.Mismatched)
                decision = decision with { Album = release };
            else if (release?.Status == IdentityFieldMatchStatus.Matched && Independent("album"))
            {
                decision = decision with { Album = release };
                fields.Add("album");
            }
        }
        return new(SourceScoreCalculator.CurrentPolicyVersion, original, reference, source, sourceId,
            item.ContentHash, RecordingFingerprint(item), decision, fields);
    }

    /// <summary>Record an independently checked file identity, separate from explicit administrator review.</summary>
    public static bool RecordMachineEvidence(LibraryImportItem item, TrackIdentity original,
        TrackIdentity reference, string source, string sourceId)
    {
        if (HasCurrentMachineEvidence(item)) return false;
        var verified = VerifyRecording(item, original, reference, source, sourceId);
        if (verified is null) return false;
        var root = ParseObject(item.AutoScoreBreakdownJson);
        root["machineEvidence"] = JsonSerializer.SerializeToNode(verified, MachineJson);
        item.AutoScoreBreakdownJson = root.ToJsonString();
        return true;
    }

    /// <summary>Only a trusted lyrics-only tag rewrite may carry evidence across file hashes.</summary>
    public static void RefreshEmbeddedEvidence(LibraryImportItem item, string previousHash)
    {
        if (string.IsNullOrWhiteSpace(previousHash) || CurrentMachineEvidence(item, previousHash) is not { } verified) return;
        var root = ParseObject(item.AutoScoreBreakdownJson);
        root["machineEvidence"] = JsonSerializer.SerializeToNode(verified, MachineJson);
        item.AutoScoreBreakdownJson = root.ToJsonString();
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
