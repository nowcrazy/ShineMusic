using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ShineMusic.Service.Lyrics;

/// <summary>Pairs a platform translation only after verifying its original text and timestamps.</summary>
internal static class LyricsTranslation
{
    private sealed record Line(long? TimeMs, string Text);
    private static readonly Regex Timestamp = new(@"\[(\d+):([0-5]\d)(?:[.:](\d{1,3}))?\]", RegexOptions.CultureInvariant);

    public static string? Pair(LyricsQuery query, string retainedOriginal, string platformOriginal,
        string translation, string source, string? id)
    {
        // Translation diagnostics must not make a usable original look invalid.
        var validationQuery = query with { Diagnostics = [] };
        if (!LyricsValidation.ValidateContent(validationQuery, source, id, translation))
        {
            foreach (var diagnostic in validationQuery.Diagnostics)
                query.Diagnostics.Add(diagnostic with { Reason = "translation_" + diagnostic.Reason });
            return null;
        }
        var bareTranslation = Regex.Replace(translation, @"\[[^\]\r\n]*\]", "").Trim();
        if (!Regex.IsMatch(bareTranslation, @"[\u3400-\u9fff]", RegexOptions.CultureInvariant) ||
            Regex.IsMatch(bareTranslation, @"^(暂无翻译|暂时没有翻译|暂无中文翻译|翻译暂缺|无翻译|未翻译|no translation)[。.!\s]*$", RegexOptions.IgnoreCase))
            return Reject(query, source, id, "translation_unavailable");
        if (!LyricsValidation.ValidateContent(query with { Diagnostics = [] }, source, id, retainedOriginal))
            return Reject(query, source, id, "translation_original_invalid");

        var retained = Parse(retainedOriginal);
        var original = Parse(platformOriginal);
        var translated = Parse(translation);
        if (retained.Count == 0 || retained.Count != original.Count ||
            retained.Where((line, index) => Normalize(line.Text) != Normalize(original[index].Text)).Any())
            return Reject(query, source, id, "translation_original_mismatch");
        // Equal words alone cannot establish that two recordings share an intro, outro or live timing.
        if (retained.Where((line, index) => line.TimeMs is long time && original[index].TimeMs is long other && Math.Abs(time - other) > 1000).Any())
            return Reject(query, source, id, "translation_original_timeline_mismatch");
        if (Normalize(bareTranslation) == Normalize(string.Join('\n', original.Select(line => line.Text))))
            return Reject(query, source, id, "translation_identical_to_original");
        if (translated.Count == 0)
            return Reject(query, source, id, "translation_unavailable");
        // A partially timed translation has no reliable ordering for its untimed fragments.
        if (translated.Any(line => line.TimeMs is null) && translated.Any(line => line.TimeMs is not null))
            return Reject(query, source, id, "translation_timeline_missing");
        // Verified text is still useful for reading when either side has no full time axis.
        // Return plain text so clients cannot mistake line counts for synchronized pairs.
        if (translated.All(line => line.TimeMs is null) || original.Any(line => line.TimeMs is null) || retained.Any(line => line.TimeMs is null))
        {
            if (!query.Diagnostics.Any(diagnostic => diagnostic.Source == source && diagnostic.CandidateId == id && diagnostic.Reason == "translation_plain_text"))
                query.Diagnostics.Add(new(source, id, "translation_plain_text"));
            return string.Join('\n', translated.Select(line => line.Text));
        }

        // Several original lines may share one playback node (duets or split sentences).
        // Ambiguity is between different timestamps, never between lines of the same node.
        var originalNodes = original.Select((line, index) => new { TimeMs = line.TimeMs!.Value, Index = index })
            .GroupBy(line => line.TimeMs)
            .Select(group => new { TimeMs = group.Key, Index = group.First().Index, Indices = group.Select(line => line.Index).ToArray() })
            .ToArray();
        if (originalNodes.Any(node => node.Indices.Select(index => retained[index].TimeMs).Distinct().Count() != 1))
            return Reject(query, source, id, "translation_original_timeline_mismatch");
        var paired = new SortedDictionary<int, List<string>>();
        foreach (var translatedNode in translated.GroupBy(line => line.TimeMs!.Value))
        {
            var candidates = originalNodes.Select(node => new { node.Index, Difference = Math.Abs(node.TimeMs - translatedNode.Key) })
                .Where(candidate => candidate.Difference <= 350)
                .OrderBy(candidate => candidate.Difference).Take(2).ToArray();
            if (candidates.Length == 0 || candidates.Length == 2 && candidates[0].Difference == candidates[1].Difference)
                return Reject(query, source, id, "translation_timeline_mismatch");
            if (!paired.TryGetValue(candidates[0].Index, out var texts))
            {
                texts = [];
                paired.Add(candidates[0].Index, texts);
            }
            texts.AddRange(translatedNode.Select(line => line.Text));
        }
        if (paired.Count == 0)
            return Reject(query, source, id, "translation_unavailable");

        // Preserve the trusted local time axis after verifying both originals and translation stamps.
        return string.Join('\n', paired.SelectMany(pair => pair.Value.Select(text =>
            Stamp(retained[pair.Key].TimeMs!.Value) + text)));
    }

    private static string? Reject(LyricsQuery query, string source, string? id, string reason)
    {
        LyricsValidation.Reject(query, source, id, reason);
        return null;
    }

    private static List<Line> Parse(string content)
    {
        var offsets = Regex.Matches(content, @"\[offset:([+-]?\d+)\]", RegexOptions.IgnoreCase);
        long offsetMs = 0;
        if (offsets.Count > 0 && !long.TryParse(offsets[^1].Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out offsetMs))
            return [];
        var result = new List<Line>();
        foreach (var raw in content.Split('\n'))
        {
            var text = Regex.Replace(raw, @"\[[^\]\r\n]*\]", "").Trim();
            if (text.Length == 0) continue;
            var stamps = Timestamp.Matches(raw);
            if (stamps.Count == 0)
                result.Add(new(null, text));
            foreach (Match stamp in stamps)
            {
                if (!long.TryParse(stamp.Groups[1].Value, CultureInfo.InvariantCulture, out var minutes) || minutes > 1000000)
                    return [];
                var seconds = long.Parse(stamp.Groups[2].Value, CultureInfo.InvariantCulture);
                var fraction = stamp.Groups[3].Success ? int.Parse(stamp.Groups[3].Value.PadRight(3, '0'), CultureInfo.InvariantCulture) : 0;
                var baseMs = minutes * 60000 + seconds * 1000 + fraction;
                if (offsetMs > long.MaxValue - baseMs || offsetMs < -baseMs)
                    return [];
                result.Add(new(baseMs + offsetMs, text));
            }
        }
        return result.OrderBy(line => line.TimeMs ?? long.MaxValue).ToList();
    }

    private static string Normalize(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static string Stamp(long milliseconds) => string.Create(CultureInfo.InvariantCulture,
        $"[{milliseconds / 60000:00}:{milliseconds / 1000 % 60:00}.{milliseconds % 1000:000}]");
}
