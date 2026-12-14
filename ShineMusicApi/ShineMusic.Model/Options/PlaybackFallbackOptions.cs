namespace ShineMusic.Model.Options;

/// <summary>独立匿名替代服务；缺省关闭，不继承网易账号或聚合源 Cookie。</summary>
public sealed class PlaybackFallbackOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "http://127.0.0.1:3010";
    public int TimeoutSeconds { get; set; } = 60;
    public string CacheDirectory { get; set; } = "data/source-playback";
    public long MaxCacheBytes { get; set; } = 512 * 1024 * 1024;
    public long MaxEntryBytes { get; set; } = 100 * 1024 * 1024;
    public int CacheMinutes { get; set; } = 60;

    public bool HasValidBaseUrl => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
}
