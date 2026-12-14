using Microsoft.Extensions.Options;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceProviders.Adapters;

/// <summary>网易资源解析与下载角色；搜索和元数据由独立实现提供。</summary>
public sealed class NeteaseEnhancedProviderAdapter : IMusicDownloadProvider, ILazySourceDownloadProvider, ISourcePlaybackProvider
{
    private readonly NeteaseEnhancedSourceProvider source;

    public NeteaseEnhancedProviderAdapter(NeteaseEnhancedSourceProvider source, IOptions<SourceDownloadOptions> options)
    {
        this.source = source ?? throw new ArgumentNullException(nameof(source));
        ArgumentNullException.ThrowIfNull(options);
    }

    public string ProviderName => "netease";

    public Task<SourceDownloadInfo> ResolvePlaybackAsync(string providerTrackId, CancellationToken cancellationToken) =>
        source.ResolvePlaybackAsync(providerTrackId, cancellationToken);
    public string PolicyName => "netease";
    public string TrackIdNamespace => "netease";
    public bool IsConfigEnabled => source.IsEnabled;
    public string? ConfigDisabledReason => source.DisabledReason;

    private static readonly ProviderCapabilityDescriptor[] Capabilities =
    [
        new(ProviderCapability.Resolve, ProviderStatus.Degraded, "仅接受完整音频候选，实际质量由下载流水线核验。"),
        new(ProviderCapability.Download320, ProviderStatus.Degraded, "取决于单曲版权和账号权限。"),
        new(ProviderCapability.DownloadLossless, ProviderStatus.Degraded, "取决于单曲与账号权限，文件仍须实测。"),
    ];

    public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities => Capabilities;

    public async Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellationToken = default)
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
                Candidate = candidate,
                Format = MapFormat(candidate.Container),
                Quality = MapQuality(candidate),
            };
        }
        return DownloadResult.Failed(source.Provider, request.ProviderTrackId, "source_unavailable", "没有完整音频资源。");
    }

    public IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyAsync(
        string providerTrackId, IReadOnlyList<AudioQualityLevel> qualityChain, CancellationToken cancellationToken) =>
        source.ResolveDownloadCandidatesLazilyAsync(providerTrackId, qualityChain, cancellationToken);

    public IAsyncEnumerable<SourceDownloadInfo> ResolveDownloadCandidatesLazilyWithDiagnosticsAsync(
        string providerTrackId, IReadOnlyList<AudioQualityLevel> qualityChain,
        Action<AudioUrlResolveDiagnostic> diagnostic, CancellationToken cancellationToken) =>
        ((ILazySourceDownloadProvider)source).ResolveDownloadCandidatesLazilyWithDiagnosticsAsync(providerTrackId, qualityChain, diagnostic, cancellationToken);

    public Task<SourceDownloadInfo?> RefreshDownloadAsync(
        string providerTrackId, SourceDownloadInfo previous, CancellationToken cancellationToken) =>
        source.RefreshDownloadAsync(providerTrackId, previous, cancellationToken);

    private static AudioFormat MapFormat(string? container) =>
        container?.Trim().TrimStart('.').ToLowerInvariant() switch
        {
            "flac" => AudioFormat.Flac,
            "mp3" => AudioFormat.Mp3,
            "m4a" or "aac" or "mp4" => AudioFormat.M4a,
            "ogg" or "oga" => AudioFormat.Ogg,
            "wav" => AudioFormat.Wav,
            "alac" or "m4a_alac" => AudioFormat.Alac,
            _ => AudioFormat.Unknown,
        };

    private static AudioQualityLevel MapQuality(SourceDownloadInfo info) =>
        info.IsLossless ? AudioQualityLevel.Lossless
            : info.BitrateKbps is >= 320 ? AudioQualityLevel.High320K
            : info.BitrateKbps is > 0 ? AudioQualityLevel.Below320K
            : info.Quality switch
            {
                SourceQualities.Lossless => AudioQualityLevel.Lossless,
                SourceQualities.High => AudioQualityLevel.High320K,
                SourceQualities.Standard => AudioQualityLevel.Below320K,
                _ => AudioQualityLevel.Unknown,
            };
}
