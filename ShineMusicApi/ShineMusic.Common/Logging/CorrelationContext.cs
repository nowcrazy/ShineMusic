// 请求日志上下文：把同一次请求的 TraceId、IP、平台和设备传播到业务/SQL/异常等日志。
// 由外层 RequestClientContextMiddleware 建立并在请求结束时还原，避免并发请求串号。

namespace ShineMusic.Common.Logging;

/// <summary>基于 AsyncLocal 传播的请求日志上下文；无请求的后台任务不设置客户端信息。</summary>
public static class CorrelationContext
{
    private static readonly AsyncLocal<string?> TraceId = new();
    private static readonly AsyncLocal<string?> ClientIp = new();
    private static readonly AsyncLocal<RequestClientInfo?> ClientInfo = new();
    private static readonly AsyncLocal<RequestLifetime?> Lifetime = new();

    /// <summary>当前执行流关联的 TraceId；无 HTTP 请求上下文时为 null。</summary>
    public static string? CurrentTraceId
    {
        get => Lifetime.Value?.IsActive is false ? null : TraceId.Value;
        set
        {
            // 后台代码可以建立自己的关联号，但不能同时重新激活已结束请求的访客信息。
            if (Lifetime.Value?.IsActive is false)
            {
                Lifetime.Value = null;
                ClientIp.Value = null;
                ClientInfo.Value = null;
            }
            TraceId.Value = value;
        }
    }

    /// <summary>当前请求已由可信代理中间件处理的源地址；请求外为 null。</summary>
    public static string? CurrentClientIp
    {
        get => Lifetime.Value?.IsActive is false ? null : ClientIp.Value;
        set => ClientIp.Value = value;
    }

    /// <summary>当前请求统一识别的平台及设备描述；请求外为 null。</summary>
    public static RequestClientInfo? CurrentClientInfo
    {
        get => Lifetime.Value?.IsActive is false ? null : ClientInfo.Value;
        set => ClientInfo.Value = value;
    }

    /// <summary>建立请求上下文；释放后恢复原值，支持外层异常处理及独立中间件使用。</summary>
    public static IDisposable BeginRequest(HttpContext context)
    {
        var client = ClientMetadata.Resolve(context);
        var ip = ShineMusic.Common.ClientIp.Resolve(context);
        // OperationLogging 在生产管道中复用外层作用域，独立使用时才建立自己的生命周期。
        return CurrentTraceId == context.TraceIdentifier && CurrentClientIp == ip && CurrentClientInfo == client
            ? NullScope.Instance
            : new RequestScope(context.TraceIdentifier, ip, client);
    }

    // 限制来自客户端的日志值为单行，阻止设备描述伪造日志行或上下文分隔符。
    internal static string SanitizeValue(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return "-";
        var length = Math.Min(value.Length, maxLength);
        var characters = new char[length];
        for (var index = 0; index < length; index++)
        {
            var character = value[index];
            characters[index] = char.IsControl(character) || character is '\u2028' or '\u2029' or '[' or ']' or '|'
                ? ' '
                : character;
        }
        var sanitized = new string(characters).Trim();
        return sanitized.Length == 0 ? "-" : sanitized;
    }

    private sealed class RequestScope : IDisposable
    {
        private readonly string? _previousTraceId = CurrentTraceId;
        private readonly string? _previousClientIp = CurrentClientIp;
        private readonly RequestClientInfo? _previousClientInfo = CurrentClientInfo;
        private readonly RequestLifetime? _previousLifetime = Lifetime.Value;
        private readonly RequestLifetime _lifetime = new();
        private bool _disposed;

        public RequestScope(string traceId, string ip, RequestClientInfo client)
        {
            Lifetime.Value = _lifetime;
            CurrentTraceId = traceId;
            CurrentClientIp = ip;
            CurrentClientInfo = client;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // 请求内启动但未等待的任务会捕获 AsyncLocal；结束标记防止其之后沿用旧访客信息。
            _lifetime.End();
            Lifetime.Value = _previousLifetime;
            CurrentTraceId = _previousTraceId;
            CurrentClientIp = _previousClientIp;
            CurrentClientInfo = _previousClientInfo;
        }
    }

    private sealed class RequestLifetime
    {
        private int _active = 1;
        public bool IsActive => Volatile.Read(ref _active) == 1;
        public void End() => Volatile.Write(ref _active, 0);
    }
}
