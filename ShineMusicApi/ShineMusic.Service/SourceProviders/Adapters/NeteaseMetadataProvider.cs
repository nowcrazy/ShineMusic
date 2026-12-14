using ShineMusic.Service.SourceDownload;
using ShineMusic.Service.SourceProviders.Abstractions;

namespace ShineMusic.Service.SourceProviders.Adapters;

/// <summary>网易曲目详情角色，不声明搜索或下载能力。</summary>
public sealed class NeteaseMetadataProvider(NeteaseEnhancedSourceProvider source) : IMusicMetadataProvider
{
    public string ProviderName => "netease-metadata";
    public string PolicyName => "netease";
    public string TrackIdNamespace => "netease";
    public bool IsConfigEnabled => source.IsEnabled;
    public string? ConfigDisabledReason => source.DisabledReason;
    public IReadOnlyList<ProviderCapabilityDescriptor> DeclaredCapabilities { get; } =
    [new(ProviderCapability.Metadata, ProviderStatus.Degraded, "由网易歌曲详情接口读取，不宣称已核验所有元数据。")];

    public async Task<MusicTrack?> GetTrackAsync(string trackId, CancellationToken cancellationToken = default)
    {
        var result = await source.GetTrackAsync(trackId, cancellationToken).ConfigureAwait(false);
        return result is null ? null : MusicTrack.From(result) with { ProviderName = ProviderName };
    }
}
