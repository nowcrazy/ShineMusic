namespace ShineMusic.Service.SourceDownload;

/// <summary>独立于下载权限通道的在线播放资源解析。</summary>
public interface ISourcePlaybackProvider
{
    Task<SourceDownloadInfo> ResolvePlaybackAsync(string providerTrackId, CancellationToken cancellationToken);
}
