using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using ShineMusic.Model.Contracts;

namespace ShineMusic.Service.SourceDownload;

/// <summary>管理员网易授权流程。临时二维码绑定操作者；长期 Cookie 仅交给加密存储。</summary>
public sealed class NeteaseEnhancedAccountService(
    NeteaseEnhancedApiClient client, INeteaseCredentialStore credentials,
    TimeProvider? timeProvider = null) : IDisposable
{
    private static readonly IReadOnlySet<int> QrCodes = new HashSet<int> { 800, 801, 802, 803 };
    private static readonly IReadOnlySet<int> StatusCodes = new HashSet<int> { 200, 301, 401, 403 };
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, QrSession> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _mutation = new(1, 1);

    public void Dispose() => _mutation.Dispose();

    public async Task<NeteaseAccountStatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        var cookie = await credentials.GetCookieAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(cookie)
            ? new(false, false, null, null, null, "尚未连接网易账号。")
            : await ReadAccountAsync(cookie, cancellationToken).ConfigureAwait(false);
    }

    public async Task<NeteaseQrLoginDto> CreateQrAsync(string actorId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorId);
        await _mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _clock.GetUtcNow();
            foreach (var pair in _sessions)
                if (pair.Value.ExpiresAt <= now || pair.Value.ActorId == actorId)
                    _sessions.TryRemove(pair.Key, out _);
            if (_sessions.Count >= 64)
                throw new SourceUnavailableException("当前登录请求较多，请稍后重试。");
            using var keyResponse = await client.RequestAsync("login/qr/key", new() { ["noCookie"] = true },
                cancellationToken, includeStoredCookie: false).ConfigureAwait(false);
            var key = Text(Property(keyResponse.RootElement, "data"), "unikey");
            if (string.IsNullOrWhiteSpace(key) || key.Length > 256
                || key.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '=' or '+')))
                throw ProtocolFailure();
            using var imageResponse = await client.RequestAsync("login/qr/create",
                new() { ["key"] = key, ["qrimg"] = true, ["noCookie"] = true },
                cancellationToken, includeStoredCookie: false).ConfigureAwait(false);
            var data = Property(imageResponse.RootElement, "data");
            var image = Text(data, "qrimg");
            var url = Text(data, "qrurl");
            if (image is null || image.Length > 131072 || !image.StartsWith("data:image/png;base64,", StringComparison.Ordinal)
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || !uri.Host.Equals("music.163.com", StringComparison.OrdinalIgnoreCase))
                throw ProtocolFailure();
            _sessions[key] = new(actorId, _clock.GetUtcNow().AddMinutes(3));
            return new(key, image, url!);
        }
        finally { _mutation.Release(); }
    }

    public async Task<NeteaseQrLoginStatusDto> CheckQrAsync(string actorId, string key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256
            || !_sessions.TryGetValue(key, out var session) || session.ActorId != actorId)
            return Expired();
        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _clock.GetUtcNow();
            if (session.ExpiresAt <= now || !_sessions.TryGetValue(key, out var active) || !ReferenceEquals(active, session))
            {
                _sessions.TryRemove(new KeyValuePair<string, QrSession>(key, session));
                return Expired();
            }
            if (session.Last.Status == "authorized" || session.NextPollAt > now)
                return session.Last;
            using var response = await client.RequestAsync("login/qr/check",
                new() { ["key"] = key, ["noCookie"] = true }, cancellationToken,
                includeStoredCookie: false, acceptedCodes: QrCodes).ConfigureAwait(false);
            session.NextPollAt = _clock.GetUtcNow().AddSeconds(2);
            var code = NeteaseEnhancedApiClient.Number(response.RootElement, "code");
            if (code == 800)
            {
                _sessions.TryRemove(new KeyValuePair<string, QrSession>(key, session));
                return Expired();
            }
            if (code == 803)
            {
                var cookie = Text(response.RootElement, "cookie");
                if (cookie is null || cookie.Length > 65536 || !HasLoginCookie(cookie))
                    throw ProtocolFailure();
                var account = await ReadAccountAsync(cookie, cancellationToken).ConfigureAwait(false);
                if (!account.Authenticated)
                    throw new SourceUnavailableException("网易授权未生效，请重新扫码登录。");
                await _mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // 断开连接或重新生成二维码后，旧的异步轮询不得重新写入 Cookie。
                    if (!_sessions.TryGetValue(key, out active) || !ReferenceEquals(active, session))
                        return Expired();
                    await credentials.SaveCookieAsync(cookie, cancellationToken).ConfigureAwait(false);
                    session.Last = new("authorized", "网易账号连接成功。");
                }
                finally { _mutation.Release(); }
                return session.Last;
            }
            session.Last = code == 802 ? new("pending", "已扫码，请在网易云音乐中确认登录。")
                : new("waiting", "请使用网易云音乐扫描二维码。");
            return session.Last;
        }
        finally { session.Gate.Release(); }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        await _mutation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 空值覆盖文件也屏蔽环境变量中的旧 Cookie；独立 Worker 下一次读取立即生效。
            await credentials.ClearAsync(cancellationToken).ConfigureAwait(false);
            _sessions.Clear();
        }
        finally { _mutation.Release(); }
    }

    private async Task<NeteaseAccountStatusDto> ReadAccountAsync(string cookie, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.RequestAsync("login/status", new() { ["cookie"] = cookie },
                cancellationToken, includeStoredCookie: false, acceptedCodes: StatusCodes).ConfigureAwait(false);
            var data = Property(response.RootElement, "data");
            if (NeteaseEnhancedApiClient.Number(data, "code") != 200
                || NeteaseEnhancedApiClient.Number(response.RootElement, "code") is 301 or 401 or 403)
                return DisconnectedStatus();
            var profile = Property(data, "profile");
            var account = Property(data, "account");
            var userId = Id(profile, "userId") ?? Id(account, "id");
            return userId is null ? DisconnectedStatus()
                : new(true, true, userId, Text(profile, "nickname"), Text(profile, "avatarUrl"), null);
        }
        catch (AudioUrlResolutionException exception) when (exception.StatusCode is HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden or HttpStatusCode.MovedPermanently)
        {
            return DisconnectedStatus();
        }
    }

    private static NeteaseAccountStatusDto DisconnectedStatus() =>
        new(true, false, null, null, null, "网易登录已失效，请重新扫码连接。");

    private static NeteaseQrLoginStatusDto Expired() => new("expired", "二维码已过期，请重新生成。");

    private static bool HasLoginCookie(string cookie) => cookie.Split(';').Any(part =>
        part.Trim().StartsWith("MUSIC_U=", StringComparison.Ordinal) && part.Trim().Length > "MUSIC_U=".Length);

    private static JsonElement Property(JsonElement element, string name) => NeteaseEnhancedApiClient.Property(element, name);

    private static string? Text(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? Id(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id) && id > 0
            ? id.ToString(CultureInfo.InvariantCulture) : null;
    }

    private static AudioUrlResolutionException ProtocolFailure() => new("resolver_invalid_response", "netease-enhanced", false);

    private sealed class QrSession(string actorId, DateTimeOffset expiresAt)
    {
        public string ActorId { get; } = actorId;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public DateTimeOffset NextPollAt { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public NeteaseQrLoginStatusDto Last { get; set; } = new("waiting", "请使用网易云音乐扫描二维码。");
    }
}
