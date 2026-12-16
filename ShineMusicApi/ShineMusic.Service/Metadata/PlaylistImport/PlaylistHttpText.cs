using System.Text;
using System.Text.Json;

namespace ShineMusic.Service.PlaylistImport;

/// <summary>Bounded UTF-8 reads for public playlist responses, including nonstandard charset=utf8 headers.</summary>
internal static class PlaylistHttpText
{
    internal const int MaximumResponseBytes = 16 * 1024 * 1024;

    public static async Task<string> GetStringAsync(HttpClient client, string url, CancellationToken cancellationToken,
        int maximumBytes = MaximumResponseBytes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await ReadAsync(client, request, static async (stream, token) =>
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
                bufferSize: 4096, leaveOpen: true);
            return await reader.ReadToEndAsync(token);
        }, maximumBytes, cancellationToken);
    }

    public static async Task<JsonDocument> GetJsonAsync(HttpClient client, string url, CancellationToken cancellationToken,
        int maximumBytes = MaximumResponseBytes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await SendJsonAsync(client, request, cancellationToken, maximumBytes);
    }

    public static Task<JsonDocument> SendJsonAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken cancellationToken, int maximumBytes = MaximumResponseBytes) =>
        ReadAsync(client, request, static (stream, token) => JsonDocument.ParseAsync(stream, cancellationToken: token),
            maximumBytes, cancellationToken);

    private static async Task<T> ReadAsync<T>(HttpClient client, HttpRequestMessage request,
        Func<Stream, CancellationToken, Task<T>> read, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        // ResponseHeadersRead ends HttpClient's request timeout at the headers. Keep
        // the same timeout over the content read so a stalled body cannot wait forever.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (client.Timeout != Timeout.InfiniteTimeSpan) timeout.CancelAfter(client.Timeout);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maximumBytes) throw ResponseTooLarge();
            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var bounded = new BoundedReadStream(source, maximumBytes);
            return await read(bounded, timeout.Token);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw new PlaylistParseException("无法连接目标音乐平台，请稍后重试。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlaylistParseException("目标音乐平台响应超时，请稍后重试。");
        }
    }

    private static PlaylistParseException ResponseTooLarge() =>
        new("目标音乐平台返回的歌单数据过大，无法解析。");

    // Read at most one byte beyond the budget, even without Content-Length or when
    // the server understates it. The response owns the underlying stream.
    private sealed class BoundedReadStream(Stream source, int maximumBytes) : Stream
    {
        private long _read;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = source.Read(buffer[..ReadSize(buffer.Length)]);
            RecordRead(count);
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await source.ReadAsync(buffer[..ReadSize(buffer.Length)], cancellationToken);
            RecordRead(count);
            return count;
        }

        private int ReadSize(int requested) => (int)Math.Min(requested, maximumBytes - _read + 1);

        private void RecordRead(int count)
        {
            _read += count;
            if (_read > maximumBytes) throw ResponseTooLarge();
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
