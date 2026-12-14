using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace ArchiveLossless.Middleware;

public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            ArgumentException => (400, "Invalid Archive identifier or file selection"),
            KeyNotFoundException => (404, "Public FLAC item or file not found"),
            InvalidDataException => (422, "File failed integrity or media validation"),
            TimeoutException => (504, "Download or verification timed out"),
            OperationCanceledException when !context.RequestAborted.IsCancellationRequested => (504, "Download or verification timed out"),
            HttpRequestException => (502, "Archive upstream request failed"),
            _ => (500, "Download service failed")
        };
        // Avoid logging exception messages, request bodies or upstream signed URLs.
        logger.LogWarning("Archive request failed: {ExceptionType}, HTTP {Status}", exception.GetType().Name, status);
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ProblemDetails { Status = status, Title = title }, cancellationToken);
        return true;
    }
}
