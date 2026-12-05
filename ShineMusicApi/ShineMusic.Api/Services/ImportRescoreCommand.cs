using System.Text.Json;
using ShineMusic.Model.Contracts;
using ShineMusic.Service;

namespace ShineMusic.Api.Services;

/// <summary>Repeatable local score migration. Preview is the default; applies only score fields.</summary>
public sealed class ImportRescoreCommand(ImportScoringService scoring)
{
    public async Task ExecuteAsync(bool apply, bool includePublished, CancellationToken ct)
    {
        var processed = 0;
        var changed = 0;
        var updated = 0;
        var skipped = 0;
        var oldHundreds = 0;
        var newHundreds = 0;
        var matched = 0;
        var conflicts = 0;
        var minimum = 100;
        var maximum = 0;
        for (var page = 1; ; page++)
        {
            var result = await scoring.RescoreAsync(new(!apply, page, 100, includePublished), ct);
            processed += result.Items.Count;
            changed += result.Items.Count(item => item.Changed);
            updated += result.Updated;
            skipped += result.Skipped;
            oldHundreds += result.Items.Count(item => item.OldScore == 100);
            newHundreds += result.Items.Count(item => item.NewScore == 100);
            matched += result.Items.Count(item => item.VerificationStatus == "matched");
            conflicts += result.Items.Count(item => item.VerificationStatus == "conflict");
            foreach (var item in result.Items)
            {
                minimum = Math.Min(minimum, item.NewScore);
                maximum = Math.Max(maximum, item.NewScore);
            }
            if (!result.HasMore) break;
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode = apply ? "apply" : "preview", policyVersion = 2, includePublished,
            processed, changed, updated, skipped, oldHundreds, newHundreds, matched, conflicts,
            minimum = processed == 0 ? (int?)null : minimum,
            maximum = processed == 0 ? (int?)null : maximum
        }));
    }
}
