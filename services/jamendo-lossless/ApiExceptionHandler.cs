using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
namespace JamendoLossless;
public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception error, CancellationToken cancellationToken)
    {
        var (status, title) = error switch
        {
            ArgumentException => (400, "Invalid query or track ID"),
            KeyNotFoundException => (404, "Downloadable public track not found"),
            InvalidDataException => (422, "FLAC integrity, permission or media verification failed"),
            OperationCanceledException when !context.RequestAborted.IsCancellationRequested => (504, "Download timed out"),
            HttpRequestException => (502, "Jamendo upstream request failed"),
            _ => (500, "Download service failed")
        };
        logger.LogWarning("Jamendo request failed: {Type}, HTTP {Status}", error.GetType().Name, status);
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ProblemDetails { Status = status, Title = title }, cancellationToken);
        return true;
    }
}
