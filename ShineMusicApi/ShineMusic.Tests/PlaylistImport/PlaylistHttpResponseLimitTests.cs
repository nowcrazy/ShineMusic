using System.Net;
using System.Text;
using ShineMusic.Service.PlaylistImport;
using Xunit;

namespace ShineMusic.Tests.PlaylistImport;

public sealed class PlaylistHttpResponseLimitTests
{
    private const string Url = "https://music.163.com/playlist?id=19723756";

    [Fact]
    public async Task Oversized_content_length_is_rejected_before_reading_the_body()
    {
        var body = new GeneratedStream(1000);
        using var handler = new Handler(() => Response(body, contentLength: 1000));
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<PlaylistParseException>(() =>
            PlaylistHttpText.GetStringAsync(client, Url, default, maximumBytes: 128));

        Assert.Contains("过大", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, body.BytesRead);
        Assert.True(body.Disposed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Missing_or_understated_length_cannot_bypass_the_stream_budget(bool json, bool understatedLength)
    {
        var body = new GeneratedStream(1000);
        using var handler = new Handler(() => Response(body, understatedLength ? 1 : null));
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<PlaylistParseException>(async () =>
        {
            if (json)
            {
                using var document = await PlaylistHttpText.GetJsonAsync(client, Url, default, maximumBytes: 128);
            }
            else
                await PlaylistHttpText.GetStringAsync(client, Url, default, maximumBytes: 128);
        });

        Assert.Contains("过大", exception.Message, StringComparison.Ordinal);
        Assert.Equal(129, body.BytesRead);
        Assert.True(body.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_response_exactly_at_the_byte_budget_succeeds(bool json)
    {
        const string payload = "{\"name\":\"歌单\"}";
        var bytes = Encoding.UTF8.GetBytes(payload);
        using var handler = new Handler(() => Response(new ChunkedStream(bytes, 1)));
        using var client = new HttpClient(handler);

        if (json)
        {
            using var document = await PlaylistHttpText.GetJsonAsync(client, Url, default, bytes.Length);
            Assert.Equal("歌单", document.RootElement.GetProperty("name").GetString());
        }
        else
            Assert.Equal(payload, await PlaylistHttpText.GetStringAsync(client, Url, default, bytes.Length));
    }

    [Fact]
    public async Task Utf8_alias_and_multibyte_characters_split_across_reads_remain_supported()
    {
        const string payload = "中文歌单🎵";
        using var handler = new Handler(() =>
        {
            var response = Response(new ChunkedStream(Encoding.UTF8.GetBytes(payload), 1));
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=utf8");
            return response;
        });
        using var client = new HttpClient(handler);

        Assert.Equal(payload, await PlaylistHttpText.GetStringAsync(client, Url, default));
    }

    [Fact]
    public async Task Timeout_still_covers_a_stalled_body_after_headers_arrive()
    {
        var body = new StalledStream();
        using var handler = new Handler(() => Response(body));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(50) };

        var exception = await Assert.ThrowsAsync<PlaylistParseException>(() =>
            PlaylistHttpText.GetStringAsync(client, Url, default));

        Assert.Contains("超时", exception.Message, StringComparison.Ordinal);
        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task Caller_cancellation_during_body_read_is_not_reported_as_a_platform_timeout()
    {
        var body = new StalledStream();
        using var handler = new Handler(() => Response(body));
        using var client = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PlaylistHttpText.GetStringAsync(client, Url, cancellation.Token));

        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task Public_playlist_read_stops_at_the_default_limit_without_buffering_the_remaining_response()
    {
        var body = new GeneratedStream(32 * 1024 * 1024);
        using var handler = new Handler(() => Response(body));
        using var client = new HttpClient(handler);

        var exception = await Assert.ThrowsAsync<PlaylistParseException>(() =>
            PlaylistHttpText.GetStringAsync(client, Url, default));

        Assert.Contains("过大", exception.Message, StringComparison.Ordinal);
        Assert.Equal(16 * 1024 * 1024 + 1, body.BytesRead);
        Assert.True(body.Disposed);
    }

    private static HttpResponseMessage Response(Stream body, long? contentLength = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        if (contentLength.HasValue) response.Content.Headers.ContentLength = contentLength;
        return response;
    }

    private sealed class Handler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response());
    }

    private abstract class ReadOnlyStream : Stream
    {
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public abstract override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class GeneratedStream(int length) : ReadOnlyStream
    {
        public int BytesRead { get; private set; }
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, length - BytesRead);
            buffer[..count].Fill((byte)' ');
            BytesRead += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    private sealed class ChunkedStream(byte[] bytes, int chunkSize) : ReadOnlyStream
    {
        private int _offset;
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(Math.Min(buffer.Length, chunkSize), bytes.Length - _offset);
            bytes.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
    }

    private sealed class StalledStream : ReadOnlyStream
    {
        public override int Read(Span<byte> buffer) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
