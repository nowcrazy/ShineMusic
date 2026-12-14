using JamendoLossless;
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"])) builder.WebHost.UseUrls("http://127.0.0.1:5193");
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddSingleton<IJamendoService, JamendoService>();
var app = builder.Build();
app.UseExceptionHandler(); app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    if (context.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip)) { context.Response.StatusCode = 403; return; }
    await next(context);
});
app.MapGet("/", () => TypedResults.Content(HomePage.Html, "text/html; charset=utf-8"));
app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", source = "Jamendo", scope = "independent artist catalogue; FLAC availability varies" }));
app.MapGet("/search", async (string query, int? limit, IJamendoService service, CancellationToken cancellationToken) => TypedResults.Ok(await service.SearchAsync(query, limit ?? 10, cancellationToken)))
    .WithSummary("Search the official Jamendo track catalogue; availability is checked again on download.");
app.MapGet("/tracks/{trackId:long}", async (long trackId, IJamendoService service, CancellationToken cancellationToken) => TypedResults.Ok(await service.GetTrackAsync(trackId, cancellationToken)))
    .WithSummary("Read track identity, permissions and Creative Commons license.");
app.MapPost("/downloads", async (DownloadRequest request, IJamendoService service, CancellationToken cancellationToken) =>
{
    var result = await service.DownloadAsync(request.TrackId, cancellationToken);
    return TypedResults.Created(result.FileUrl, result);
}).WithSummary("Download only FLAC and fully validate it before publication.");
app.MapGet("/downloads/{id}/file", Microsoft.AspNetCore.Http.HttpResults.Results<Microsoft.AspNetCore.Http.HttpResults.PhysicalFileHttpResult, Microsoft.AspNetCore.Http.HttpResults.NotFound> (string id, IJamendoService service) =>
{
    var result = service.Find(id);
    return result is null ? TypedResults.NotFound() : TypedResults.PhysicalFile(service.FilePath(id), "audio/flac", result.Track.Id + ".flac", enableRangeProcessing: true);
});
try { app.Run(); }
catch (IOException)
{
    Console.Error.WriteLine("Jamendo service could not start. Check whether the configured port (default 5193) is already in use. Use the existing instance or choose another --urls address.");
    Environment.ExitCode = 1;
}
