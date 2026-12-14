using System.Net;

namespace ShineMusic.Service;

/// <summary>Serialize requests per source and reuse only completed, immutable provider responses.</summary>
internal sealed class MetadataRequestGate<T>(int intervalMs, int capacity = 100) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private readonly Dictionary<string, (DateTimeOffset Expiry, T Value)> _cache = new(StringComparer.Ordinal);
    private DateTimeOffset _next;
    private int _failures;

    internal async Task<T> GetAsync(string key, Func<CancellationToken, Task<T>> request, Func<T, int> lifetimeSeconds,
        CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_cache.TryGetValue(key, out var cached) && cached.Expiry > now) return cached.Value;
            var wait = _next - now;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
            _next = DateTimeOffset.UtcNow.AddMilliseconds(Math.Clamp(intervalMs, 0, 60_000));
            var result = await request(token);
            token.ThrowIfCancellationRequested();
            var ttl = lifetimeSeconds(result);
            if (ttl > 0)
            {
                _failures = 0;
                if (_cache.Count >= capacity) _cache.Remove(_cache.Keys.First());
                _cache[key] = (DateTimeOffset.UtcNow.AddSeconds(ttl), result);
            }
            else Failure();
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch
        {
            Failure();
            throw;
        }
        finally { _gate.Release(); }
    }

    private void Failure()
    {
        if (++_failures >= 3 && _next < DateTimeOffset.UtcNow.AddSeconds(30))
            _next = DateTimeOffset.UtcNow.AddSeconds(30);
    }

    internal void CheckResponse(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            var at = retry?.Date ?? DateTimeOffset.UtcNow.Add(retry?.Delta ?? TimeSpan.FromMinutes(1));
            if (at > _next) _next = at;
        }
        response.EnsureSuccessStatusCode();
    }

    public void Dispose() => _gate.Dispose();
}
