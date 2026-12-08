namespace ShineMusic.Model.Options;

/// <summary>仓库内 api-enhanced 源码服务的连接配置，与退役的 Netease 配置独立。</summary>
public sealed class NeteaseEnhancedOptions
{
    /// <summary>显式启用新实现；缺少配置时不访问外部服务。</summary>
    public bool Enabled { get; set; }

    /// <summary>源码服务地址。明文 HTTP 仅允许本机回环地址。</summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:3001";

    /// <summary>可选的平台 Cookie，只发送至配置的 API 服务，不发送到音频 CDN。</summary>
    public string Cookie { get; set; } = string.Empty;

    /// <summary>单次协议请求的超时；仍受搜索和任务总预算约束。</summary>
    public int TimeoutSeconds { get; set; } = 20;

    /// <summary>扫码登录态及加密密钥目录；相对路径按宿主内容根解析，API/Worker 必须共享。</summary>
    public string CredentialDirectory { get; set; } = "data/netease-enhanced";

    /// <summary>禁止凭据出现在 URL 中；远端 API 服务必须使用 HTTPS。</summary>
    public bool HasValidBaseUrl => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
        && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
}
