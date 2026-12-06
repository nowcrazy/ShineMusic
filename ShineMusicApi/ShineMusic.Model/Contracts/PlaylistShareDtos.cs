namespace ShineMusic.Model.Contracts;

/// <summary>本人歌单的稳定分享入口；客户端以当前系统公开地址拼接 SharePath。</summary>
/// <param name="PlaylistId">原歌单标识。</param>
/// <param name="ShareToken">由服务端生成的随机分享标识。</param>
/// <param name="SharePath">Web 分享路径，固定为 /share/playlist/&lt;token&gt;。</param>
public sealed record PlaylistShareDto(Guid PlaylistId, string ShareToken, string SharePath);
