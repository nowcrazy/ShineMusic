using System.Diagnostics;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceProviders.Adapters;

/// <summary>波点独立目录的 V2 适配；解析成功不代表完整音频通过校验。</summary>
public sealed class BodianProvider : LegacySourceProviderAdapter
{
    private static readonly IReadOnlyList<ProviderCapabilityDescriptor> Capabilities =
    [
        new(ProviderCapability.Search, ProviderStatus.Degraded, "固定目录搜索；每首歌须进行身份校验。"),
        new(ProviderCapability.Metadata, ProviderStatus.Degraded, "按平台原生 ID 独立获取详情；不可用时保持缺失。"),
        new(ProviderCapability.Resolve, ProviderStatus.Degraded, "仅解析原始 MP3 候选；需要完整下载实测。"),
        new(ProviderCapability.Download320, ProviderStatus.Unknown, "320K 请求不证明实际音质，下载后由质量闸门实测。"),
        new(ProviderCapability.DownloadLossless, ProviderStatus.Unknown, "未实现或验证无损候选。"),
    ];

    /// <summary>复用同一独立平台实例及现有框架配置。</summary>
    public BodianProvider(IMusicSourceProvider legacy, IOptions<SourceDownloadOptions> options)
        : base(legacy, options)
    {
        if (!string.Equals(legacy.Provider, "bodian", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("BodianProvider requires the bodian source.", nameof(legacy));
    }

    /// <inheritdoc />
    public override IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => Capabilities;

    /// <inheritdoc />
    public override async Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var timer = Stopwatch.StartNew();
        try
        {
            var candidate = await Legacy.ResolveDownloadAsync(request.ProviderTrackId, cancellationToken).ConfigureAwait(false);
            return new DownloadResult
            {
                Stage = DownloadStage.Resolved,
                ProviderName = ProviderName,
                ProviderTrackId = request.ProviderTrackId,
                DownloadUrl = candidate.DownloadUrl,
                Format = MapFormat(candidate.Container),
                Quality = MapQuality(candidate),
                FileSize = 0,
                ElapsedMs = timer.ElapsedMilliseconds,
            };
        }
        catch (SourceUnavailableException)
        {
            return DownloadResult.Failed(ProviderName, request.ProviderTrackId, "bodian_resource_unavailable",
                "波点未返回可用候选；未执行完整音频验证。", timer.ElapsedMilliseconds);
        }
    }
}
