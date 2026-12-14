using System.Text.Json;
using ShineMusic.Model.Entities;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;
using ShineMusic.Service.SourceProviders.Engine;

namespace ShineMusic.Service;

/// <summary>Resolve search and metadata roles separately. Never use a search hit as its own verification.</summary>
public sealed class ProviderMetadataEnricher(ISearchAggregator search, ProviderAccessService access,
    IOptions<MetadataLookupOptions>? options = null) : IDisposable
{
    private readonly MetadataRequestGate<AggregateSearchResult> _searches = new(options?.Value.ProviderIntervalMilliseconds ?? 250);
    private readonly MetadataRequestGate<SourceSearchResult?> _details = new(options?.Value.ProviderIntervalMilliseconds ?? 250);

    internal static bool NeedsRelease(LibraryImportItem item) =>
        (string.IsNullOrWhiteSpace(item.AlbumTitle) && !MetadataMerge.Locked(item, "album"))
        || (item.ReleaseYear is null && !MetadataMerge.Locked(item, "releaseYear"));

    public async Task<IReadOnlyList<string>> EnrichAsync(LibraryImportItem item, CancellationToken token,
        string? trustedProvider = null, string? trustedTrackId = null) =>
        (await EnrichReleaseAsync(item, trustedProvider, trustedTrackId, token)).Fields;

    internal async Task<(IReadOnlyList<string> Fields, bool Ambiguous)> EnrichReleaseAsync(
        LibraryImportItem item, string? trustedProvider, string? trustedTrackId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var artists = MetadataMerge.List(item.ArtistsJson);
        if (string.IsNullOrWhiteSpace(item.Title) || artists.All(string.IsNullOrWhiteSpace)
            || item.DurationMs is not > 0 || !NeedsRelease(item)) return ([], false);

        var identity = new TrackIdentity(item.Title, artists, item.DurationMs, item.AlbumTitle);
        var diagnostics = new List<object>();
        var descriptors = search.Providers;
        string Catalogue(string provider) => descriptors.FirstOrDefault(p =>
            p.ProviderName.Equals(provider, StringComparison.OrdinalIgnoreCase))?.TrackIdNamespace ?? provider;
        var metadataNamespaces = descriptors.Where(p => p.ConfigEnabled && p.MetadataEnabled && p.Declares(ProviderCapability.Metadata))
            .Select(p => Catalogue(p.ProviderName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = descriptors.Where(p => p.ConfigEnabled && p.SearchEnabled && p.Declares(ProviderCapability.Search)
                && metadataNamespaces.Contains(Catalogue(p.ProviderName)))
            .OrderByDescending(p => p.ProviderName == "netease").ThenByDescending(p => p.Priority)
            .Take(3).Select(p => p.ProviderName).ToArray();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var targets = new List<(string Source, string Id, SourceSearchResult? Candidate)>();
        var confirmed = new List<SourceSearchResult>();
        (IReadOnlyList<string>, bool) Conflict()
        {
            item.WarningsJson = JsonSerializer.Serialize(MetadataMerge.List(item.WarningsJson).Append("metadata_ambiguous").Distinct());
            return ([], true);
        }
        try
        {
            if (!string.IsNullOrWhiteSpace(trustedProvider) && !string.IsNullOrWhiteSpace(trustedTrackId))
                targets.Add((trustedProvider, trustedTrackId, null));
            else if (names.Length > 0)
            {
                var term = $"{identity.Title} {artists[0]}";
                var results = await _searches.GetAsync(JsonSerializer.Serialize(new { term, names }),
                    t => search.SearchAsync(term, names, 5, t), result =>
                        result.Outcomes.Any(o => o.ErrorCode is not null) ? 0 : result.AllResults.Count > 0 ? 300 : 30, ct);
                foreach (var outcome in results.Outcomes)
                    diagnostics.Add(new { source = outcome.ProviderName, reason = outcome.ErrorCode ?? "search_completed", count = outcome.Results.Count });
                var candidates = results.AllResults.Where(c => Matches(item, c)).ToArray();
                if (Ambiguous(candidates))
                {
                    diagnostics.AddRange(candidates.Select(c => new { source = c.Provider, id = c.ProviderTrackId,
                        reason = "metadata_ambiguous", c.AlbumTitle, c.ReleaseYear }));
                    return Conflict();
                }
                foreach (var c in candidates.DistinctBy(c => (Catalogue(c.Provider), c.ProviderTrackId)).Take(3))
                    targets.Add((c.Provider, c.ProviderTrackId, c));
            }
            foreach (var target in targets)
            {
                var detail = await _details.GetAsync(JsonSerializer.Serialize(new { target.Source, target.Id }),
                    t => access.GetMetadataForIdentityAsync(target.Source, target.Id, identity, t),
                    r => r is null ? 0 : 300, ct);
                if (detail is null)
                {
                    diagnostics.Add(new { source = target.Source, id = target.Id, reason = "metadata_not_found_or_unavailable" });
                    continue;
                }
                if (detail.ProviderTrackId != target.Id || !Matches(item, detail)
                    || target.Candidate is { } candidate && (Ambiguous([candidate, detail])
                        || TrackIdentityMatcher.EvaluateRecording(Identity(candidate), Identity(detail)).Verdict != IdentityVerdict.Matched))
                {
                    diagnostics.Add(new { source = target.Source, id = target.Id, reason = "detail_unconfirmed", detail.Title, detail.AlbumTitle });
                    return Conflict();
                }
                confirmed.Add(detail);
                diagnostics.Add(new { source = detail.Provider, id = detail.ProviderTrackId, reason = "identity_album_confirmed", detail.AlbumTitle, detail.ReleaseYear });
            }
            if (Ambiguous(confirmed)) return Conflict();
            if (confirmed.Count == 0) return ([], false);
            var chosen = confirmed.OrderByDescending(c => c.ReleaseYear is >= 1800 and <= 2200).First();
            var filled = Apply(item, chosen);
            if (!ImportScoringPolicy.HasCurrentMachineEvidence(item))
                ImportScoringPolicy.RecordMachineEvidence(item, identity, Identity(chosen), Catalogue(chosen.Provider), chosen.ProviderTrackId);
            return (filled, false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            item.WarningsJson = JsonSerializer.Serialize(MetadataMerge.List(item.WarningsJson).Append("provider_metadata_timeout").Distinct());
            diagnostics.Add(new { reason = "provider_metadata_timeout" });
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            diagnostics.Add(new { reason = "provider_metadata_unavailable" });
        }
        finally
        {
            var audit = MetadataMerge.Audit(item.MetadataAuditJson);
            audit.RemoveAll(row => row.Field == "providerMetadataDiagnostics");
            audit.Add(new("providerMetadataDiagnostics", JsonSerializer.Serialize(diagnostics), "provider-metadata", null, DateTime.UtcNow, false));
            item.MetadataAuditJson = JsonSerializer.Serialize(audit);
        }
        token.ThrowIfCancellationRequested();
        return ([], false);
    }

    private static string Album(string? text) => string.Concat((text ?? "").Normalize(System.Text.NormalizationForm.FormKC)
        .Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();

    private static TrackIdentity Identity(SourceSearchResult candidate) =>
        new(candidate.Title, candidate.Artists, candidate.DurationMs, candidate.AlbumTitle);

    private static bool Ambiguous(IReadOnlyList<SourceSearchResult> candidates) =>
        candidates.Select(c => Album(c.AlbumTitle)).Distinct().Skip(1).Any()
        || candidates.Where(c => c.ReleaseYear.HasValue).Select(c => c.ReleaseYear).Distinct().Skip(1).Any()
        || candidates.GroupBy(c => c.Provider).Any(group => group.Select(c => c.ProviderTrackId).Distinct().Skip(1).Any());

    internal static bool Matches(LibraryImportItem item, SourceSearchResult candidate) =>
        (string.IsNullOrWhiteSpace(item.AlbumTitle) || !string.IsNullOrWhiteSpace(candidate.AlbumTitle)
            && Album(item.AlbumTitle) == Album(candidate.AlbumTitle))
        && TrackIdentityMatcher.EvaluateRecording(new(item.Title ?? "", MetadataMerge.List(item.ArtistsJson), item.DurationMs),
            Identity(candidate)).Verdict == IdentityVerdict.Matched;

    public void Dispose()
    {
        _searches.Dispose();
        _details.Dispose();
    }

    internal static IReadOnlyList<string> Apply(LibraryImportItem item, SourceSearchResult candidate, bool year = true, bool genres = true)
    {
        if (!Matches(item, candidate)) return [];
        var fields = new List<string>();
        if (!MetadataMerge.Locked(item, "album") && string.IsNullOrWhiteSpace(item.AlbumTitle)
            && !string.IsNullOrWhiteSpace(candidate.AlbumTitle)
            && MetadataMerge.Fill(item, "album", item.AlbumTitle, candidate.AlbumTitle, true,
                value => item.AlbumTitle = value, candidate.Provider, candidate.ProviderTrackId)) fields.Add("album");
        if (year && !MetadataMerge.Locked(item, "releaseYear") && candidate.ReleaseYear is >= 1800 and <= 2200
            && (item.ReleaseDate is null || item.ReleaseDate.StartsWith(candidate.ReleaseYear.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)))
            if (MetadataMerge.Fill(item, "releaseYear", item.ReleaseYear, candidate.ReleaseYear, item.ReleaseYear is null,
                value => item.ReleaseYear = value, candidate.Provider, candidate.ProviderTrackId)) fields.Add("releaseYear");
        if (genres && !MetadataMerge.Locked(item, "originalGenres"))
            if (MetadataMerge.Fill(item, "originalGenres", MetadataMerge.List(item.OriginalGenresJson), candidate.Genres.ToArray(),
                MetadataMerge.List(item.OriginalGenresJson).Length == 0, value => item.OriginalGenresJson = JsonSerializer.Serialize(value),
                candidate.Provider, candidate.ProviderTrackId)) fields.Add("originalGenres");
        return fields;
    }
}
