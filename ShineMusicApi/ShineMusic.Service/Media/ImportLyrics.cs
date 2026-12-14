using System.Text.Json;
using System.Text.RegularExpressions;
using ShineMusic.Model.Entities;

namespace ShineMusic.Service;

/// <summary>Preserves reviewed originals and keeps translations tied to the exact imported original.</summary>
public static class ImportLyrics
{
    public static void ClearTranslation(LibraryImportItem item)
    {
        item.TranslatedLyrics = null;
        item.TranslationSource = null;
        item.TranslationProviderId = null;
        var audit = MetadataMerge.Audit(item.MetadataAuditJson);
        if (audit.RemoveAll(row => row.Field == "translatedLyrics") > 0)
            item.MetadataAuditJson = JsonSerializer.Serialize(audit);
    }

    public static IReadOnlyList<string> ApplyMatch(LibraryImportItem item, LyricsMatch? match)
    {
        var filled = new List<string>();
        if (match is null) return filled;
        if (string.IsNullOrWhiteSpace(item.Lyrics) && !MetadataMerge.Locked(item, "lyrics"))
        {
            ClearTranslation(item);
            item.Lyrics = match.Content;
            item.LyricsSource = match.Source;
            item.LyricsConfidence = match.Confidence;
            item.LyricsProviderId = match.ProviderId;
            filled.Add("lyrics");
        }
        // The resolver receives the retained original as EmbeddedLyrics. A defensive equality
        // check also prevents a stale or alternate match from attaching a translation to it.
        if (!string.IsNullOrWhiteSpace(item.Lyrics) &&
            SameOriginal(item.Lyrics, match.Content) &&
            string.IsNullOrWhiteSpace(item.TranslatedLyrics) && !MetadataMerge.Locked(item, "translatedLyrics") &&
            !string.IsNullOrWhiteSpace(match.TranslatedContent))
        {
            item.TranslatedLyrics = match.TranslatedContent;
            item.TranslationSource = match.TranslationSource ?? match.Source;
            item.TranslationProviderId = match.TranslationProviderId ?? match.ProviderId;
            filled.Add("translatedLyrics");
        }
        return filled;
    }

    public static List<Lyric> CreateRecords(LibraryImportItem item, Guid trackId)
    {
        if (string.IsNullOrWhiteSpace(item.Lyrics)) return [];
        var original = new Lyric
        {
            TrackId = trackId,
            Role = LyricRoles.Original,
            Format = Format(item.Lyrics),
            Content = item.Lyrics,
            IsDefault = true,
            Source = item.LyricsSource ?? LyricsSources.Manual,
            Confidence = item.LyricsConfidence,
            ProviderId = item.LyricsProviderId
        };
        var result = new List<Lyric> { original };
        if (!string.IsNullOrWhiteSpace(item.TranslatedLyrics))
            result.Add(new Lyric
            {
                TrackId = trackId,
                Role = LyricRoles.Translation,
                TranslationOfLyricId = original.Id,
                Language = "zh-CN",
                Format = Format(item.TranslatedLyrics),
                Content = item.TranslatedLyrics,
                IsDefault = false,
                Source = item.TranslationSource ?? LyricsSources.Manual,
                ProviderId = item.TranslationProviderId
            });
        return result;
    }

    internal static bool SameOriginal(string left, string right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.Ordinal);

    private static string Normalize(string content) => content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
    private static string Format(string content) => Regex.IsMatch(content, @"\[\d+:[0-5]\d(?:[.:]\d{1,3})?\]")
        ? LyricFormats.Lrc : LyricFormats.Plain;
}
