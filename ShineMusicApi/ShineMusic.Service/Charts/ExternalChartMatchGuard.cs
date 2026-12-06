using System.Text;
using System.Text.RegularExpressions;
using ShineMusic.Model.Contracts;

namespace ShineMusic.Service.Charts;

/// <summary>External charts prefer an unavailable entry over playing a visibly different recording.</summary>
public static class ExternalChartMatchGuard
{
    public static TrackDto? SelectUnique(ExternalChartEntryDto entry, IEnumerable<TrackDto> candidates)
    {
        var eligible = candidates.Where(track => IsSameRecording(entry, track))
            .Select(track => (Track: track, Distance: entry.DurationMs.HasValue && track.DurationMs.HasValue
                ? Math.Abs(track.DurationMs.Value - entry.DurationMs.Value) : (long?)null))
            .Where(item => !entry.DurationMs.HasValue || item.Distance is < 5000)
            .OrderBy(item => item.Distance).ToArray();
        if (eligible.Length == 0) return null;
        // The importer chooses the first row for equal durations. An official chart
        // must not attach an arbitrary recording when equally plausible rows remain.
        if (eligible.Length > 1 && (!entry.DurationMs.HasValue || eligible[0].Distance == eligible[1].Distance)) return null;
        return eligible[0].Track;
    }

    public static bool IsSameRecording(ExternalChartEntryDto entry, TrackDto track)
    {
        if (Normalize(entry.Title) != Normalize(track.Title)) return false;
        var sourceArtists = entry.Artists.Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var localArtists = track.Artists.Select(artist => Normalize(artist.Name)).ToHashSet(StringComparer.Ordinal);
        if (!sourceArtists.SetEquals(localArtists)) return false;
        // The shared importer may fall back to a different album when no album matches.
        // Do not use that permissive fallback for an official chart's play button.
        if (!string.IsNullOrWhiteSpace(entry.AlbumTitle) && !string.IsNullOrWhiteSpace(track.Album?.Title)
            && Normalize(entry.AlbumTitle) != Normalize(track.Album.Title)) return false;
        return VersionTags(entry.Title + " " + entry.AlbumTitle).SetEquals(VersionTags(track.Title + " " + track.Album?.Title));
    }

    private static HashSet<string> VersionTags(string text)
    {
        string[] patterns = [@"\blive\b|现场|演唱会", @"\bremix\b|混音", @"\binstrumental\b|伴奏", @"\bacoustic\b|不插电",
            @"\bremaster(?:ed)?\b|重制", @"\bdemo\b", @"\bcover\b|翻唱", @"sped\s*up|加速", @"slowed|降速"];
        return patterns.Select((pattern, index) => (pattern, index)).Where(item => Regex.IsMatch(text, item.pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .Select(item => item.index.ToString()).ToHashSet(StringComparer.Ordinal);
    }
    private static string Normalize(string value) => Regex.Replace(value.Normalize(NormalizationForm.FormKC).Trim(), @"\s+", " ").ToLowerInvariant();
}
