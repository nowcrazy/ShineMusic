using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceProviders.Adapters;

/// <summary>将 api-enhanced 接入通用搜索、元数据和资源解析调度。</summary>
public sealed class NeteaseEnhancedProviderAdapter(
    NeteaseEnhancedSourceProvider source,
    IOptions<SourceDownloadOptions> options) : LegacySourceProviderAdapter(source, options)
{
    private static readonly ProviderCapabilityDescriptor[] Capabilities =
    [
        new(ProviderCapability.Search, ProviderStatus.Degraded, "通过本地 api-enhanced 请求；受上游网络与账号状态约束。"),
        new(ProviderCapability.Metadata, ProviderStatus.Degraded, "由网易歌曲详情接口读取，不宣称已核验所有元数据。"),
        new(ProviderCapability.Resolve, ProviderStatus.Degraded, "仅接受完整音频候选，实际质量由下载流水线核验。"),
        new(ProviderCapability.Download320, ProviderStatus.Degraded, "取决于单曲版权和账号权限。"),
        new(ProviderCapability.DownloadLossless, ProviderStatus.Degraded, "取决于单曲与账号权限，文件仍须实测。"),
    ];

    public override IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => Capabilities;

    public override async Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await foreach (var candidate in source.ResolveDownloadCandidatesLazilyAsync(
            request.ProviderTrackId, [request.PreferredQuality], cancellationToken).ConfigureAwait(false))
        {
            return new DownloadResult
            {
                Stage = DownloadStage.Resolved,
                ProviderName = source.Provider,
                ProviderTrackId = request.ProviderTrackId,
                DownloadUrl = candidate.DownloadUrl,
                Format = MapFormat(candidate.Container),
                Quality = MapQuality(candidate),
            };
        }
        return DownloadResult.Failed(source.Provider, request.ProviderTrackId, "source_unavailable", "没有完整音频资源。");
    }
}
