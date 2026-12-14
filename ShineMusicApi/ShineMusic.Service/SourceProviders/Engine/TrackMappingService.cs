using ShineMusic.Model.Contracts;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceProviders.Engine;

/// <summary>单个目标编号空间的同曲匹配诊断，不包含凭据或音频地址。</summary>
public sealed record TrackMappingDiagnostic(string Namespace, string Code);

/// <summary>已经确认身份的目标搜索结果；编号仍属于返回结果的真实搜索角色。</summary>
public sealed record TrackMappingResult(
    IReadOnlyList<SourceSearchResult> Matches,
    IReadOnlyList<TrackMappingDiagnostic> Diagnostics);

/// <summary>通过独立搜索角色确认跨平台歌曲编号，不调用下载或资源解析接口。</summary>
public sealed class TrackMappingService(ISearchAggregator search)
{
    /// <summary>有界搜索目标编号空间，仅接受双向身份确认且目标编号唯一的结果。</summary>
    public async Task<TrackMappingResult> FindAsync(
        TrackIdentity expected,
        IReadOnlyCollection<string> targetNamespaces,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(targetNamespaces);
        cancellationToken.ThrowIfCancellationRequested();
        var namespaces = targetNamespaces.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        if (string.IsNullOrWhiteSpace(expected.Title)
            || !expected.Artists.Any(artist => !string.IsNullOrWhiteSpace(artist)) || expected.DurationMs is not > 0)
            return new([], namespaces.Select(value => new TrackMappingDiagnostic(value, "mapping_insufficient_identity")).ToArray());

        var allRoles = search.Providers.Where(descriptor => descriptor.ConfigEnabled && descriptor.SearchEnabled
                && descriptor.Declares(ProviderCapability.Search)
                && namespaces.Contains(IdNamespace(descriptor), StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(descriptor => descriptor.Priority)
            .DistinctBy(descriptor => descriptor.ProviderName, StringComparer.OrdinalIgnoreCase).ToArray();
        var roles = allRoles.Take(10).ToArray();
        var incomplete = allRoles.Skip(10).Select(IdNamespace).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        // A single orchestrator call keeps its configured concurrency limit shared across catalogues.
        var aggregate = SearchTargetsAsync(expected, roles.Where(role => !incomplete.Contains(IdNamespace(role))).ToArray(), deadline.Token);
        var calls = namespaces.Select(value => incomplete.Contains(value)
            ? Task.FromResult(new TrackMappingResult([], [new(value, "mapping_search_unavailable")]))
            : FindNamespaceAsync(expected, value,
            roles.Where(role => string.Equals(IdNamespace(role), value, StringComparison.OrdinalIgnoreCase)).ToArray(),
            aggregate, deadline.Token, cancellationToken));
        var results = await Task.WhenAll(calls).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(results.SelectMany(result => result.Matches).ToArray(),
            results.SelectMany(result => result.Diagnostics).ToArray());
    }

    /// <summary>共享编号空间直接路由，否则通过独立搜索取得目标平台编号后再交给下载角色。</summary>
    public async Task<IReadOnlyList<SourceSearchItemDto>> ResolveDownloadsAsync(
        SourceSearchItemDto selected, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(selected);
        token.ThrowIfCancellationRequested();
        var direct = search.RouteDownloadCandidates(selected);
        if (direct.Count > 0) return direct;
        var targetNamespaces = search.Providers.Where(descriptor => descriptor.ConfigEnabled && descriptor.DownloadEnabled
                && descriptor.Declares(ProviderCapability.Resolve))
            .OrderByDescending(descriptor => descriptor.Priority).Select(IdNamespace)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = await FindAsync(new TrackIdentity(selected.Title, selected.Artists, selected.DurationMs, selected.AlbumTitle),
            targetNamespaces, token).ConfigureAwait(false);
        return result.Matches.SelectMany(search.RouteDownloadCandidates)
            .Select(candidate => new SourceSearchItemDto(candidate.Provider, candidate.ProviderTrackId, candidate.Title,
                candidate.Artists, candidate.AlbumTitle, candidate.DurationMs, candidate.Genres, candidate.CoverUrl,
                candidate.SourcePageUrl, candidate.License, candidate.Quality, candidate.IsLosslessAvailable, candidate.ReleaseYear))
            .DistinctBy(candidate => (candidate.Provider.ToUpperInvariant(), candidate.ProviderTrackId)).ToArray();
    }

    private async Task<AggregateSearchResult> SearchTargetsAsync(
        TrackIdentity expected, IReadOnlyList<ProviderDescriptor> roles, CancellationToken token)
    {
        if (roles.Count == 0) return new([]);
        var query = $"{expected.Title} {expected.Artists.First(artist => !string.IsNullOrWhiteSpace(artist))}";
        return await search.SearchAsync(query, roles.Select(role => role.ProviderName).ToArray(), 10, token).ConfigureAwait(false);
    }

    private static async Task<TrackMappingResult> FindNamespaceAsync(
        TrackIdentity expected, string idNamespace, IReadOnlyList<ProviderDescriptor> roles,
        Task<AggregateSearchResult> aggregateTask, CancellationToken deadline, CancellationToken callerToken)
    {
        TrackMappingResult Empty(string code) => new([], [new(idNamespace, code)]);
        if (roles.Count == 0) return Empty("mapping_search_unavailable");
        try
        {
            var aggregate = await aggregateTask.WaitAsync(deadline).ConfigureAwait(false);
            callerToken.ThrowIfCancellationRequested();
            var outcomes = aggregate.Outcomes.Where(outcome => roles.Any(role =>
                string.Equals(role.ProviderName, outcome.ProviderName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(IdNamespace(role), idNamespace, StringComparison.OrdinalIgnoreCase))).ToArray();
            var confirmed = new List<SourceSearchResult>();
            var identityAmbiguous = false;
            foreach (var outcome in outcomes.Where(outcome => outcome.ErrorCode is null))
            {
                foreach (var candidate in outcome.Results.Take(10))
                {
                    if (!string.Equals(candidate.Provider, outcome.ProviderName, StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrWhiteSpace(candidate.ProviderTrackId)) continue;
                    var decision = SourceDownloadService.EvaluateFallback(expected,
                        new TrackIdentity(candidate.Title, candidate.Artists, candidate.DurationMs, candidate.AlbumTitle));
                    if (decision.Verdict == IdentityVerdict.Matched) confirmed.Add(candidate);
                    else if (decision.Verdict == IdentityVerdict.Ambiguous) identityAmbiguous = true;
                }
            }
            var distinct = confirmed.DistinctBy(candidate => candidate.ProviderTrackId, StringComparer.Ordinal).ToArray();
            if (distinct.Length > 1) return Empty("mapping_ambiguous");
            // An unfinished source may hide another matching ID; do not resolve an ambiguous catalogue by timing.
            if (outcomes.Length != roles.Count || outcomes.Any(outcome => outcome.ErrorCode is not null))
            {
                var timedOut = outcomes.Any(outcome => outcome.ErrorCode is ProviderOrchestrator.ErrorProviderTimeout
                    or ProviderOrchestrator.ErrorBudgetExhausted or ProviderOrchestrator.ErrorCancelled);
                return Empty(timedOut ? "mapping_timeout" : "mapping_search_unavailable");
            }
            return distinct.Length == 1
                ? new(distinct, [new(idNamespace, "mapping_matched")])
                : Empty(identityAmbiguous ? "mapping_ambiguous" : "mapping_no_match");
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return Empty("mapping_timeout");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception) when (!callerToken.IsCancellationRequested)
        {
            return Empty("mapping_search_unavailable");
        }
    }

    private static string IdNamespace(ProviderDescriptor descriptor) =>
        string.IsNullOrWhiteSpace(descriptor.TrackIdNamespace) ? descriptor.ProviderName : descriptor.TrackIdNamespace.Trim();
}
