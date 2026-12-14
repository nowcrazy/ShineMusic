using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;

namespace ShineMusic.Service.SourceDownload;

/// <summary>单项资料分数与可追溯核验状态；分数不是正确率。</summary>
public sealed record SourceScoreDimension(int Score, int MaxScore, string Reason, string Status = "unverified");

/// <summary>明确人工核验绑定到当时输入，编辑评分输入后证据失效。</summary>
public sealed record SourceScoreEvidence(IReadOnlySet<string> VerifiedFields, string InputFingerprint);

/// <summary>版本化的资料与匹配评分，音频交付验证单独保存。</summary>
public sealed record SourceScoreResult(
    int Total,
    SourceScoreDimension Title,
    SourceScoreDimension Artists,
    SourceScoreDimension Album,
    SourceScoreDimension Duration,
    SourceScoreDimension Region,
    SourceScoreDimension Lyrics,
    SourceScoreDimension? ReleaseYear = null,
    SourceScoreDimension? Artwork = null,
    int PolicyVersion = 1,
    string? PolicyId = null,
    string VerificationStatus = "unverified",
    DateTime? ScoredAt = null,
    string? InputFingerprint = null,
    IReadOnlyDictionary<string, int>? WeightsSnapshot = null)
{
    private static readonly JsonSerializerOptions BreakdownJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>只替换评分字段，保留发布验证、人工核验与其他历史审计。</summary>
    public string ToBreakdownJson(string? existingJson = null)
    {
        JsonObject? result = null;
        if (!string.IsNullOrWhiteSpace(existingJson))
            try { result = JsonNode.Parse(existingJson) as JsonObject; }
            catch (JsonException) { }
        result ??= new JsonObject();
        var current = JsonSerializer.SerializeToNode(this, BreakdownJsonOptions)!.AsObject();
        foreach (var field in current) result[field.Key] = field.Value?.DeepClone();
        return result.ToJsonString(BreakdownJsonOptions);
    }
}

/// <summary>纯规则评分器：有值仅获部分分数，独立证据或明确人工核验才能获得核验满分。</summary>
public static class SourceScoreCalculator
{
    public const int CurrentPolicyVersion = 2;
    private static readonly JsonSerializerOptions FingerprintJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly HashSet<string> MetadataProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "itunes", "netease", "migu", "qq", "kugou", "kuwo", "qishui", "qianqian", "lrclib", "audius", "jamendo"
    };

    /// <summary>按任务原始目标快照比对，字段一致本身不代表获得独立证据。</summary>
    public static IdentityDecision? EvaluateTaskIdentity(LibraryImportItem item, ExternalDownloadTask? task)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (task is null) return null;
        var title = task.ExpectedTitle ?? task.Title;
        var artists = DeserializeList(task.ExpectedArtistsJson ?? task.ArtistsJson);
        if (string.IsNullOrWhiteSpace(title) || artists.Count == 0) return null;
        var duration = task.ExpectedTitle is not null ? task.ExpectedDurationMs : task.DurationMs;
        var expected = new TrackIdentity(title, artists, duration, task.ExpectedAlbumTitle ?? task.AlbumTitle);
        var candidate = new TrackIdentity(item.Title ?? string.Empty,
            DeserializeList(item.ArtistsJson), item.DurationMs, item.AlbumTitle);
        return TrackIdentityMatcher.Evaluate(expected, candidate);
    }

    /// <summary>算法与实际权重共同标识策略，调整权重会让旧评分失效。</summary>
    public static string PolicyId(ScoreWeightsOptions? weights = null) =>
        $"metadata-v{CurrentPolicyVersion}:{Hash(JsonSerializer.Serialize(Snapshot(weights ?? new()), FingerprintJsonOptions))}";

    /// <summary>仅包含实体输入和证据，不包含评分、处理时间或任务查询。</summary>
    public static string InputFingerprint(LibraryImportItem item, IdentityDecision? identity = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Hash(JsonSerializer.Serialize(new
        {
            item.Title, item.ArtistsJson, item.AlbumTitle, item.DurationMs, item.ReleaseYear,
            item.ArtworkStorageKey, item.RegionCategory, item.Lyrics, item.LyricsSource, item.LyricsProviderId,
            item.SourceProvider, item.ContentHash, item.SourceStorageKey, item.TranscodedStorageKey,
            audit = MetadataMerge.Audit(item.MetadataAuditJson)
                .OrderBy(row => row.Field, StringComparer.Ordinal).ThenBy(row => row.Source, StringComparer.Ordinal)
                .Select(row => new { row.Field, row.ValueJson, row.Source, row.SourceId, row.ManualLocked, row.CandidateJson, row.CandidateSource, row.Reason }),
            instrumental = IsExplicitInstrumental(item)
        }, FingerprintJsonOptions));
    }

    /// <summary>版本、权重和实体输入均一致时，持久化评分才可参与自动发布。</summary>
    public static bool IsCurrent(LibraryImportItem item, ScoreWeightsOptions? weights = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.AutoScoreBreakdownJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(item.AutoScoreBreakdownJson);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("policyVersion", out var version) && version.TryGetInt32(out var number) && number == CurrentPolicyVersion
                && root.TryGetProperty("policyId", out var policy) && policy.ValueKind == JsonValueKind.String && policy.GetString() == PolicyId(weights)
                && root.TryGetProperty("inputFingerprint", out var fingerprint) && fingerprint.ValueKind == JsonValueKind.String
                && fingerprint.GetString() == InputFingerprint(item)
                && root.TryGetProperty("total", out var total) && total.TryGetInt32(out var value) && item.AutoScore == value;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public static SourceScoreResult Calculate(LibraryImportItem item) => Calculate(item, null, null);
    public static SourceScoreResult Calculate(LibraryImportItem item, ScoreWeightsOptions? weights) => Calculate(item, weights, null);

    public static SourceScoreResult Calculate(
        LibraryImportItem item, ScoreWeightsOptions? weights, IdentityDecision? identity, SourceScoreEvidence? evidence = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var effective = weights ?? new ScoreWeightsOptions();
        if (!effective.AllNonNegative || effective.Total != 100)
            throw new ArgumentException("Eight score weights must be non-negative and sum to 100.", nameof(weights));
        var fingerprint = InputFingerprint(item);
        var audit = MetadataMerge.Audit(item.MetadataAuditJson);
        bool Confirmed(string field) => evidence?.InputFingerprint == fingerprint && evidence.VerifiedFields.Contains(field);
        bool Independent(string field) => AuditEvidence(item, audit, field, independent: true);
        var title = IdentityField(item, audit, "title", "曲名", IsValidText(item.Title), string.IsNullOrWhiteSpace(item.Title), effective.Title,
            identity?.Title, Independent("title"), Confirmed("title"));
        var artistNames = DeserializeList(item.ArtistsJson);
        var artists = IdentityField(item, audit, "artists", "艺人", artistNames.Count > 0, artistNames.Count == 0, effective.Artists,
            identity?.Artists, Independent("artists"), Confirmed("artists"));
        var album = IdentityField(item, audit, "album", "专辑", IsValidText(item.AlbumTitle), string.IsNullOrWhiteSpace(item.AlbumTitle), effective.Album,
            identity?.Album, Independent("album"), Confirmed("album"));
        var duration = IdentityField(item, audit, "durationMs", "时长", item.DurationMs is > 0, item.DurationMs is null, effective.Duration,
            identity?.Duration, AuditEvidence(item, audit, "durationMs", independent: false, measured: true), Confirmed("duration"));
        var year = DescriptiveField(item, audit, "releaseYear", "发行年", item.ReleaseYear is >= 1800 and <= 2200,
            item.ReleaseYear is null, effective.ReleaseYear, Confirmed("releaseYear"));
        var artwork = DescriptiveField(item, audit, "cover", "封面", IsValidText(item.ArtworkStorageKey),
            string.IsNullOrWhiteSpace(item.ArtworkStorageKey), effective.Artwork, Confirmed("artwork"));
        var region = item.RegionCategory?.Trim() is "华语" or "欧美" or "日韩" or "其他"
            ? Full(effective.Region, "地区分类有效")
            : Empty(effective.Region, string.IsNullOrWhiteSpace(item.RegionCategory), "地区分类");
        var lyrics = ScoreLyrics(item, audit, effective.Lyrics, Confirmed("lyrics"));
        SourceScoreDimension[] all = [title, artists, album, duration, year, artwork, region, lyrics];
        var status = all.Any(value => value.Status == "conflict") || MetadataMerge.HasBlockingConflicts(item)
            || identity?.Verdict == IdentityVerdict.Rejected ? "conflict"
            : new[] { title, artists, album, duration }.All(value => value.Status == "matched") ? "matched" : "unverified";
        return new(all.Sum(value => value.Score), title, artists, album, duration, region, lyrics,
            year, artwork, CurrentPolicyVersion, PolicyId(effective), status, DateTime.UtcNow, fingerprint, Snapshot(effective));
    }

    private static SourceScoreDimension IdentityField(LibraryImportItem item, List<MetadataFieldAuditDto> audit,
        string field, string label, bool valid, bool missing, int max, IdentityFieldDecision? match, bool independent, bool confirmed)
    {
        if (!valid) return Empty(max, missing, label);
        if (HasConflict(item, audit, field) || match?.Status == IdentityFieldMatchStatus.Mismatched)
            return new(0, max, $"{label}与目标或其他有效来源存在冲突，请核对", "conflict");
        if (confirmed) return Full(max, $"{label}已由管理员针对当前内容明确核验");
        if (match?.Status == IdentityFieldMatchStatus.Matched && independent)
            return Full(max, $"{label}与目标一致，且有{(field == "durationMs" ? "实际音频探测" : "独立元数据")}证据");
        return Partial(max, match?.Status == IdentityFieldMatchStatus.Matched
            ? $"{label}与目标记录一致，但缺少独立核验证据"
            : match?.Status == IdentityFieldMatchStatus.Ambiguous ? $"{label}比对存在歧义，待核验"
            : $"{label}已有值，尚未核验与目标歌曲是否一致");
    }

    private static SourceScoreDimension DescriptiveField(LibraryImportItem item, List<MetadataFieldAuditDto> audit,
        string field, string label, bool valid, bool missing, int max, bool confirmed)
    {
        if (!valid) return Empty(max, missing, label);
        if (HasConflict(item, audit, field)) return new(0, max, $"{label}存在来源冲突，请核对", "conflict");
        return confirmed || AuditEvidence(item, audit, field, independent: false)
            ? Full(max, $"{label}有效，且有可追溯来源或明确人工核验")
            : Partial(max, $"{label}已有值，缺少可追溯核验证据");
    }

    private static SourceScoreDimension ScoreLyrics(LibraryImportItem item, List<MetadataFieldAuditDto> audit, int max, bool confirmed)
    {
        if (string.IsNullOrWhiteSpace(item.Lyrics))
            return IsExplicitInstrumental(item)
                ? new(max, max, "明确标记为纯音乐或伴奏，歌词不适用", "not_applicable")
                : Empty(max, true, "歌词");
        if (!IsValidText(item.Lyrics)) return Empty(max, false, "歌词");
        if (HasConflict(item, audit, "lyrics")) return new(0, max, "歌词存在来源冲突，请核对", "conflict");
        var tracedMatch = !string.IsNullOrWhiteSpace(item.LyricsProviderId) && MetadataProviders.Contains(item.LyricsSource ?? "");
        var tracedAudit = audit.Any(row => row.Field == "lyrics" && row.CandidateJson is null
            && MetadataProviders.Contains(row.Source) && !string.IsNullOrWhiteSpace(row.SourceId)
            && MatchesCurrent(item, "lyrics", row.ValueJson));
        return confirmed || tracedMatch || tracedAudit
            ? Full(max, "歌词具有可追溯匹配记录或明确人工核验")
            : Partial(max, "已有歌词文本，尚未核验与歌曲的对应关系；排序分不作为正确率");
    }

    internal static bool AuditEvidence(LibraryImportItem item, List<MetadataFieldAuditDto> audit, string field,
        bool independent, bool measured = false, string? comparedSource = null) =>
        audit.Any(row => row.Field == field && row.CandidateJson is null && MatchesCurrent(item, field, row.ValueJson)
            && (measured ? row.Source == "ffprobe"
                : row.Source == "embedded" || MetadataProviders.Contains(row.Source) && !string.IsNullOrWhiteSpace(row.SourceId)
                    && !string.Equals(row.Source, comparedSource, StringComparison.OrdinalIgnoreCase)
                    && (!independent || !string.Equals(row.Source, item.SourceProvider, StringComparison.OrdinalIgnoreCase))));

    private static bool HasConflict(LibraryImportItem item, List<MetadataFieldAuditDto> audit, string field) =>
        audit.Any(row => row.Field == field && row.CandidateJson is not null
            && !row.CandidateJson.Contains('�') && !MatchesCurrent(item, field, row.CandidateJson));

    private static bool MatchesCurrent(LibraryImportItem item, string field, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var candidate = JsonDocument.Parse(json);
            var element = candidate.RootElement;
            return field switch
            {
                "title" => TextMatches(element, item.Title),
                "album" => TextMatches(element, item.AlbumTitle),
                "cover" => element.ValueKind == JsonValueKind.String && element.GetString() == item.ArtworkStorageKey,
                "lyrics" => element.ValueKind == JsonValueKind.String && element.GetString() == item.Lyrics,
                "releaseYear" => element.TryGetInt32(out var year) && year == item.ReleaseYear,
                "durationMs" => element.TryGetInt64(out var duration) && duration == item.DurationMs,
                "artists" => element.ValueKind == JsonValueKind.Array && element.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String)
                    && element.EnumerateArray().Select(value => value.GetString()!).SequenceEqual(DeserializeList(item.ArtistsJson), StringComparer.OrdinalIgnoreCase),
                _ => false
            };
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool TextMatches(JsonElement value, string? current) => value.ValueKind == JsonValueKind.String
        && current is not null && IdentityMetadataText.AreEquivalent(current, value.GetString()!);

    private static SourceScoreDimension Full(int max, string reason) => new(max, max, reason, "matched");
    private static SourceScoreDimension Partial(int max, string reason) => new(max == 0 ? 0
        : Math.Min(max - 1, (int)Math.Round(max / 2d, MidpointRounding.AwayFromZero)), max, reason, "unverified");
    private static SourceScoreDimension Empty(int max, bool missing, string label) => new(0, max,
        $"{label}{(missing ? "缺失" : "无效或超出合理范围")}", missing ? "missing" : "invalid");

    private static Dictionary<string, int> Snapshot(ScoreWeightsOptions weights) => new()
    {
        ["title"] = weights.Title, ["artists"] = weights.Artists, ["album"] = weights.Album,
        ["duration"] = weights.Duration, ["releaseYear"] = weights.ReleaseYear, ["artwork"] = weights.Artwork,
        ["region"] = weights.Region, ["lyrics"] = weights.Lyrics
    };

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsExplicitInstrumental(LibraryImportItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.ExtensionMetadataJson))
            try
            {
                using var document = JsonDocument.Parse(item.ExtensionMetadataJson);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.EnumerateObject().Any(property => property.Name.Equals("isInstrumental", StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.True)) return true;
            }
            catch (JsonException) { }
        string[] markers = ["instrumental", "karaoke", "伴奏", "纯音乐", "纯伴奏", "无歌词"];
        if (DeserializeList(item.GenresJson).Any(label => markers.Contains(label, StringComparer.OrdinalIgnoreCase))) return true;
        var title = item.Title ?? string.Empty;
        // 仅承认明确的版本标记；“Not Instrumental”等普通歌名不构成无歌词声明。
        return markers.Any(marker => title.EndsWith($"({marker})", StringComparison.OrdinalIgnoreCase)
            || title.EndsWith($"（{marker}）", StringComparison.OrdinalIgnoreCase)
            || title.EndsWith($"[{marker}]", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('�');

    private static List<string> DeserializeList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return (JsonSerializer.Deserialize<List<string>>(json) ?? []).Where(IsValidText).Select(value => value.Trim()).ToList(); }
        catch (JsonException) { return []; }
    }
}
