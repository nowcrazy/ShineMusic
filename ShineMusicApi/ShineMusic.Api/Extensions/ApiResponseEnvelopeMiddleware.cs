using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Contracts;

namespace ShineMusic.Api.Extensions;

/// <summary>Normalizes business JSON while forwarding file and binary responses without buffering.</summary>
public sealed class ApiResponseEnvelopeMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        // Swagger and static assets have their own wire formats.
        if (context.Request.Path.StartsWithSegments("/swagger"))
        {
            await next(context);
            return;
        }

        var original = context.Features.Get<IHttpResponseBodyFeature>()!;
        using var body = new EnvelopeBodyFeature(context, original);
        context.Features.Set<IHttpResponseBodyFeature>(body);
        try
        {
            await next(context);
            await body.FinishAsync();
        }
        finally
        {
            context.Features.Set(original);
        }
    }

    internal static ApiErrorDetail ErrorForStatus(HttpContext context, string? message = null) => new(
        context.Response.StatusCode switch
        {
            400 => ErrorCodes.ValidationError,
            401 => ErrorCodes.AuthenticationRequired,
            403 => ErrorCodes.PermissionDenied,
            404 or 405 => ErrorCodes.ResourceNotFound,
            406 or 415 => ErrorCodes.UnsupportedMediaFormat,
            409 => ErrorCodes.ResourceConflict,
            413 => ErrorCodes.PayloadTooLarge,
            429 => ErrorCodes.RateLimited,
            _ => ErrorCodes.InternalError
        },
        message ?? $"Request failed (HTTP {context.Response.StatusCode}).",
        context.TraceIdentifier);

    private sealed class EnvelopeBodyFeature(HttpContext context, IHttpResponseBodyFeature inner)
        : IHttpResponseBodyFeature, IDisposable
    {
        private readonly EnvelopeStream _stream = new(context, inner.Stream);
        private PipeWriter? _writer;
        public Stream Stream => _stream;
        public PipeWriter Writer => _writer ??= PipeWriter.Create(_stream, new StreamPipeWriterOptions(leaveOpen: true));
        public void DisableBuffering() => inner.DisableBuffering();

        public Task StartAsync(CancellationToken cancellationToken = default) =>
            _stream.ShouldHoldBody ? Task.CompletedTask : inner.StartAsync(cancellationToken);

        public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        {
            // SendFile can serve JSON downloads too; files always retain their original representation.
            _stream.IsFile = true;
            if (!_stream.HasNoBody)
                await inner.SendFileAsync(path, offset, count, cancellationToken);
        }

        public async Task CompleteAsync()
        {
            if (_writer is not null) await _writer.FlushAsync(context.RequestAborted);
        }

        public async Task FinishAsync()
        {
            await CompleteAsync();
            var response = context.Response;
            if (_stream.HasNoBody || _stream.IsFile || response.HasStarted) return;

            var hasJson = _stream.Json.Length > 0;
            if (!hasJson && (response.StatusCode < 400 || response.ContentLength is > 0
                || !string.IsNullOrEmpty(response.ContentType))) return;

            var options = context.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                .Value.SerializerOptions;
            // JsonElement borrows the buffered response. Keep its document alive
            // through serialization instead of cloning another complete JSON body.
            using var document = hasJson
                ? JsonDocument.Parse(_stream.Json.GetBuffer().AsMemory(0, (int)_stream.Json.Length))
                : null;
            object envelope;
            if (hasJson)
            {
                var root = document!.RootElement;
                if (response.StatusCode >= 400)
                {
                    var error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var detail)
                        && detail.ValueKind == JsonValueKind.Object
                        ? detail.Deserialize<ApiErrorDetail>(options) : null;
                    envelope = new ApiErrorResponse(error ?? ErrorForStatus(context, ErrorMessage(root)));
                }
                else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out _)
                    && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Null)
                {
                    envelope = root;
                }
                else
                {
                    envelope = new ApiResponse<JsonElement>(root, null);
                }
            }
            else
            {
                envelope = new ApiErrorResponse(ErrorForStatus(context));
            }

            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength = null;
            await JsonSerializer.SerializeAsync(inner.Stream, envelope, envelope.GetType(), options, context.RequestAborted);
        }

        private static string? ErrorMessage(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "message", "detail", "title" })
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            return null;
        }

        public void Dispose() => _stream.Json.Dispose();
    }

    private sealed class EnvelopeStream(HttpContext context, Stream inner) : Stream
    {
        public MemoryStream Json { get; } = new();
        public bool IsFile { get; set; }
        public bool HasNoBody => HttpMethods.IsHead(context.Request.Method)
            || context.Response.StatusCode is >= 100 and < 200 or 204 or 304;
        private bool IsJson
        {
            get
            {
                if (IsFile || context.Response.Headers.ContainsKey("Content-Disposition")
                    || context.Response.Headers.ContainsKey("Content-Range")) return false;
                var contentType = context.Response.ContentType?.Split(';', 2)[0].Trim();
                return string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase)
                    || contentType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true;
            }
        }
        public bool ShouldHoldBody => HasNoBody || IsJson;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { if (!ShouldHoldBody) inner.Flush(); }
        public override Task FlushAsync(CancellationToken cancellationToken) =>
            ShouldHoldBody ? Task.CompletedTask : inner.FlushAsync(cancellationToken);
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (HasNoBody) return;
            (IsJson ? Json : inner).Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (HasNoBody) return;
            (IsJson ? Json : inner).Write(buffer);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            HasNoBody ? Task.CompletedTask : (IsJson ? Json : inner).WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            HasNoBody ? ValueTask.CompletedTask : (IsJson ? Json : inner).WriteAsync(buffer, cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
