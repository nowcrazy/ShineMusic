using Microsoft.Extensions.Logging;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceProviders.Engine;

/// <summary>生产链路的能力入口：元数据与下载独立调度，共用能力准入和健康记录。</summary>
public sealed class ProviderAccessService(
    ProviderRegistry registry,
    ProviderOrchestrator orchestrator,
    ProviderHealthTracker health,
    ILogger<ProviderAccessService> logger,
    ISearchAggregator? searchAggregator = null)
{
    private sealed record MetadataLookup(MusicTrack? Track);

    /// <summary>兼容旧构造调用；旧接口集合不参与能力发现或下载准入。</summary>
    public ProviderAccessService(
        ProviderRegistry registry,
        ProviderOrchestrator orchestrator,
        ProviderHealthTracker health,
        IEnumerable<IMusicSourceProvider> legacyProviders,
        ILogger<ProviderAccessService> logger,
        ISearchAggregator? searchAggregator = null)
        : this(registry, orchestrator, health, logger, searchAggregator)
    {
        ArgumentNullException.ThrowIfNull(legacyProviders);
    }

    /// <summary>是否配置了音频资源解析/下载能力，不受临时熔断影响。</summary>
    public bool IsDownloadConfigured(string providerName) =>
        registry.IsConfigured(providerName, ProviderCapability.Resolve);

    /// <summary>下载执行时重新检查开关、能力、健康，防止排队后关闭的源继续下载。</summary>
    public IMusicDownloadProvider RequireDownloadProvider(string providerName) =>
        registry.Find<IMusicDownloadProvider>(providerName, ProviderCapability.Resolve)
        ?? throw new SourceUnavailableException($"音源 '{providerName}' 的下载能力未启用、未实现或已熔断。");

    /// <summary>
    /// 按原曲编号所属命名空间查找独立元数据源；只有身份明确匹配才可补充任务快照。
    /// 不同命名空间的编号不能互用，未注册的来源也不猜测其编号归属。
    /// </summary>
    public async Task<SourceSearchResult?> GetMetadataForIdentityAsync(
        string providerName, string trackId, TrackIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return await GetMetadataForIdentityCoreAsync(providerName, trackId, identity, deadline.Token)
                .WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Metadata identity lookup timed out for {Provider}", providerName);
            return null;
        }
    }

    private async Task<SourceSearchResult?> GetMetadataForIdentityCoreAsync(
        string providerName, string trackId, TrackIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        cancellationToken.ThrowIfCancellationRequested();
        var source = registry.List().FirstOrDefault(descriptor =>
            string.Equals(descriptor.ProviderName, providerName, StringComparison.OrdinalIgnoreCase));
        if (source is null)
            return null;

        foreach (var provider in registry.Resolve<IMusicMetadataProvider>(ProviderCapability.Metadata))
        {
            var idNamespace = string.IsNullOrWhiteSpace(provider.TrackIdNamespace)
                ? provider.ProviderName : provider.TrackIdNamespace.Trim();
            if (!string.Equals(source.TrackIdNamespace, idNamespace, StringComparison.OrdinalIgnoreCase))
                continue;

            var result = await GetMetadataResultAsync(provider.ProviderName, trackId, cancellationToken)
                .ConfigureAwait(false);
            if (result.Value is not { } candidate)
                continue;

            var decision = SourceDownloadService.EvaluateFallback(identity, MusicTrack.From(candidate).Identity);
            if (candidate.ProviderTrackId == trackId && decision.Verdict == IdentityVerdict.Matched)
                return candidate;

            logger.LogDebug("Metadata identity not confirmed for {Provider}: {ReasonCode}",
                provider.ProviderName, decision.ReasonCode);
        }

        // Other catalogues require their own search result ID before their metadata role may be called.
        var metadataProviders = registry.Resolve<IMusicMetadataProvider>(ProviderCapability.Metadata);
        var namespaces = metadataProviders.Select(provider => string.IsNullOrWhiteSpace(provider.TrackIdNamespace)
                ? provider.ProviderName : provider.TrackIdNamespace.Trim())
            .Where(idNamespace => !string.Equals(source.TrackIdNamespace, idNamespace, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        if (namespaces.Length == 0) return null;
        using var mappingBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        mappingBudget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var search = searchAggregator ?? new SearchAggregator(orchestrator, registry, []);
            var mapped = await new TrackMappingService(search).FindAsync(identity, namespaces, mappingBudget.Token);
            foreach (var match in mapped.Matches)
            {
                var matchNamespace = registry.List().First(item => string.Equals(item.ProviderName, match.Provider,
                    StringComparison.OrdinalIgnoreCase)).TrackIdNamespace;
                foreach (var provider in metadataProviders.Where(provider => string.Equals(matchNamespace,
                    string.IsNullOrWhiteSpace(provider.TrackIdNamespace) ? provider.ProviderName : provider.TrackIdNamespace.Trim(),
                    StringComparison.OrdinalIgnoreCase)).Take(3))
                {
                    var result = await GetMetadataResultAsync(provider.ProviderName, match.ProviderTrackId, mappingBudget.Token);
                    if (result.Value is { } detail && detail.ProviderTrackId == match.ProviderTrackId
                        && SourceDownloadService.EvaluateFallback(identity, MusicTrack.From(detail).Identity).Verdict == IdentityVerdict.Matched)
                        return detail;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Cross-catalogue metadata mapping timed out for {Provider}", providerName);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    /// <summary>按 ID 读取元数据；禁用、失败或不存在时返回 null，可由调用方使用已有快照。</summary>
    public async Task<SourceSearchResult?> GetMetadataAsync(
        string providerName, string trackId, CancellationToken cancellationToken)
        => (await GetMetadataResultAsync(providerName, trackId, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>
    /// 按 ID 读取元数据并保留调用结果，以区分曲目不存在与音源不可用、超时或失败。
    /// 指定源不提供元数据时，允许同编号命名空间的独立实现承接；已有元数据能力的源保持原调用语义。
    /// </summary>
    public async Task<ProviderCallResult<SourceSearchResult>> GetMetadataResultAsync(
        string providerName, string trackId, CancellationToken cancellationToken)
    {
        var source = registry.List().FirstOrDefault(descriptor =>
            string.Equals(descriptor.ProviderName, providerName, StringComparison.OrdinalIgnoreCase));
        var metadataProviderName = providerName;
        if (source is not null && !source.Capabilities.Any(capability => capability.Capability == ProviderCapability.Metadata)
            && registry.Find(providerName) is not IMusicMetadataProvider)
        {
            metadataProviderName = registry.Resolve<IMusicMetadataProvider>(ProviderCapability.Metadata)
                .FirstOrDefault(provider => string.Equals(source.TrackIdNamespace,
                    string.IsNullOrWhiteSpace(provider.TrackIdNamespace) ? provider.ProviderName : provider.TrackIdNamespace.Trim(),
                    StringComparison.OrdinalIgnoreCase))?.ProviderName ?? providerName;
        }

        var result = await orchestrator.InvokeAsync<IMusicMetadataProvider, MetadataLookup>(
            metadataProviderName,
            async (provider, token) => new MetadataLookup(await provider.GetTrackAsync(trackId, token).ConfigureAwait(false)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Success)
            logger.LogDebug("Metadata lookup skipped/failed for {Provider}: {ErrorCode}", providerName, result.ErrorCode);
        return new ProviderCallResult<SourceSearchResult>
        {
            ProviderName = result.ProviderName,
            Success = result.Success,
            Value = result.Value?.Track?.ToLegacy(),
            ErrorCode = result.ErrorCode,
            ErrorMessage = result.ErrorMessage,
            ElapsedMs = result.ElapsedMs,
        };
    }

    /// <summary>成功指音频下载及质量校验通过，不将 DB/MQ 移交失败误计为音源故障。</summary>
    public void RecordDownloadSuccess(string providerName, TimeSpan elapsed) =>
        health.RecordSuccess(providerName, elapsed);

    /// <summary>仅真实下载尝试参与健康统计；调用方排除取消、策略禁用与移交失败。</summary>
    public void RecordDownloadFailure(string providerName, string errorCode, TimeSpan elapsed) =>
        health.RecordFailure(providerName, errorCode, elapsed);
}
