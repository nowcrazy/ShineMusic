using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceProviders.Adapters;

/// <summary>网易关键词搜索角色，不声明元数据或下载能力。</summary>
public sealed class NeteaseSearchProvider(
    NeteaseEnhancedSourceProvider source,
    IOptions<SourceDownloadOptions> options) : IMusicSearchProvider
{
    public string ProviderName => "netease-search";
    public string PolicyName => "netease";
    public string TrackIdNamespace => "netease";
    public bool IsConfigEnabled => source.IsEnabled;
    public string? ConfigDisabledReason => source.DisabledReason;
    public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities { get; } =
    [new(ProviderCapability.Search, ProviderStatus.Degraded, "通过本地 api-enhanced 搜索；受上游网络约束。")];

    public async Task<IReadOnlyList<MusicTrack>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(options.Value.ProviderFramework.Search.MaxResultsPerProvider, 1, 50);
        var results = await source.SearchAsync(keyword, limit, cancellationToken).ConfigureAwait(false);
        return results.Select(result => MusicTrack.From(result) with { ProviderName = ProviderName }).ToArray();
    }
}
