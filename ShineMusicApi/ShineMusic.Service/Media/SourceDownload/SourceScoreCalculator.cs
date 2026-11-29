// 职责：导入曲目的信息完整度与目标身份匹配评分。
// 歌曲名、歌手、专辑、时长是身份核心；地区与歌词补足曲库信息完整度。

using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;

namespace ShineMusic.Service.SourceDownload;

/// <summary>单个维度的评分明细。</summary>
public sealed record SourceScoreDimension(int Score, int MaxScore, string Reason);

/// <summary>评分结果：总分 + 六个元数据维度。</summary>
public sealed record SourceScoreResult(
    int Total,
    SourceScoreDimension Title,
    SourceScoreDimension Artists,
    SourceScoreDimension Album,
    SourceScoreDimension Duration,
    SourceScoreDimension Region,
    SourceScoreDimension Lyrics)
{
    private static readonly JsonSerializerOptions BreakdownJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>序列化为分项明细 JSON（存 AutoScoreBreakdownJson）。</summary>
    public string ToBreakdownJson() => JsonSerializer.Serialize(new
    {
        total = Total,
        title = Title,
        artists = Artists,
        album = Album,
        duration = Duration,
        region = Region,
        lyrics = Lyrics
    }, BreakdownJsonOptions);
}

/// <summary>导入评分器：目标身份已知时按逐字段匹配结果评分，否则按有效字段完整度评分。</summary>
public static class SourceScoreCalculator
{
    /// <summary>按关联音源任务保留的目标快照比对导入曲目的歌曲名、歌手、专辑和时长。</summary>
    public static IdentityDecision? EvaluateTaskIdentity(LibraryImportItem item, ExternalDownloadTask? task)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (task is null) return null;
        var title = task.ExpectedTitle ?? task.Title;
        var artists = DeserializeList(task.ExpectedArtistsJson ?? task.ArtistsJson);
        if (string.IsNullOrWhiteSpace(title) || artists.Count == 0) return null;
        var duration = task.ExpectedTitle is not null ? task.ExpectedDurationMs : task.DurationMs;
        var album = task.ExpectedAlbumTitle ?? task.AlbumTitle;
        var expected = new TrackIdentity(title, artists, duration, album);
        var candidate = new TrackIdentity(item.Title ?? string.Empty,
            DeserializeList(item.ArtistsJson), item.DurationMs, item.AlbumTitle);
        return TrackIdentityMatcher.Evaluate(expected, candidate);
    }

    public static SourceScoreResult Calculate(LibraryImportItem item)
        => Calculate(item, weights: null, identity: null);

    public static SourceScoreResult Calculate(LibraryImportItem item, ScoreWeightsOptions? weights)
        => Calculate(item, weights, identity: null);

    public static SourceScoreResult Calculate(
        LibraryImportItem item, ScoreWeightsOptions? weights, IdentityDecision? identity)
    {
        ArgumentNullException.ThrowIfNull(item);
        var effective = weights ?? new ScoreWeightsOptions();
        var title = ScoreField(item.Title, effective.Title, identity?.Title, "title");
        var artists = ScoreField(DeserializeList(item.ArtistsJson).Count > 0, effective.Artists, identity?.Artists, "artist");
        var album = ScoreField(IsValidText(item.AlbumTitle), effective.Album, identity?.Album, "album");
        var duration = ScoreField(item.DurationMs is > 0, effective.Duration, identity?.Duration, "duration");
        var region = ScoreField(IsValidRegion(item.RegionCategory), effective.Region, match: null, "region");
        var lyrics = ScoreLyrics(item, effective.Lyrics);
        return new SourceScoreResult(
            title.Score + artists.Score + album.Score + duration.Score + region.Score + lyrics.Score,
            title, artists, album, duration, region, lyrics);
    }

    private static SourceScoreDimension ScoreField(
        string? value, int max, IdentityFieldDecision? match, string fieldName) =>
        ScoreField(IsValidText(value), max, match, fieldName);

    private static SourceScoreDimension ScoreField(
        bool present, int max, IdentityFieldDecision? match, string fieldName)
    {
        if (match is null || match.Status == IdentityFieldMatchStatus.NotCompared)
            return present
                ? new SourceScoreDimension(max, max, $"{fieldName} metadata available")
                : new SourceScoreDimension(0, max, $"{fieldName} metadata missing or invalid");

        return match.Status switch
        {
            IdentityFieldMatchStatus.Matched => new SourceScoreDimension(max, max, match.Reason),
            IdentityFieldMatchStatus.Ambiguous => new SourceScoreDimension(
                (int)Math.Round(max / 2d, MidpointRounding.AwayFromZero), max, match.Reason),
            IdentityFieldMatchStatus.Mismatched => new SourceScoreDimension(0, max, match.Reason),
            IdentityFieldMatchStatus.Missing => new SourceScoreDimension(0, max, match.Reason),
            _ => new SourceScoreDimension(0, max, $"{fieldName} could not be compared"),
        };
    }

    private static SourceScoreDimension ScoreLyrics(LibraryImportItem item, int max)
    {
        if (string.IsNullOrWhiteSpace(item.Lyrics))
            return IsExplicitInstrumental(item)
                ? new SourceScoreDimension(max, max, "lyrics not applicable: explicitly marked instrumental/accompaniment")
                : new SourceScoreDimension(0, max, "lyrics missing");
        if (item.LyricsConfidence is not > 0 || !double.IsFinite(item.LyricsConfidence.Value))
            return new SourceScoreDimension(0, max, "no valid lyrics confidence");
        var confidence = Math.Clamp(item.LyricsConfidence.Value, 0, 1);
        var score = (int)Math.Round(confidence * max, MidpointRounding.AwayFromZero);
        return new SourceScoreDimension(score, max, $"lyrics confidence {confidence:0.##} × {max}");
    }

    private static bool IsExplicitInstrumental(LibraryImportItem item)
    {
        if (HasExplicitInstrumentalFlag(item.ExtensionMetadataJson)) return true;
        var labels = DeserializeList(item.GenresJson).Append(item.Title ?? string.Empty);
        string[] markers = ["instrumental", "karaoke", "伴奏", "纯音乐", "纯伴奏", "无歌词"];
        return labels.Any(label => markers.Any(marker => label.Contains(marker, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool HasExplicitInstrumentalFlag(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.EnumerateObject().Any(property =>
                    string.Equals(property.Name, "isInstrumental", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.True);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsValidRegion(string? value) => value?.Trim() is "华语" or "欧美" or "日韩" or "其他";

    private static bool IsValidText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.Contains('\uFFFD');

    private static List<string> DeserializeList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? [])
                .Where(IsValidText).Select(value => value.Trim()).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
