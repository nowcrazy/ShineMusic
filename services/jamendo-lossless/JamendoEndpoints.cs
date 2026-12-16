using Microsoft.AspNetCore.Http.HttpResults;

namespace JamendoLossless;

public static class JamendoEndpoints
{
    public static void MapJamendoDownloads(this WebApplication app)
    {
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
        app.MapGet("/downloads/{id}/file", Results<PhysicalFileHttpResult, NotFound> (string id, IJamendoService service) =>
        {
            var result = service.Find(id);
            return result is null ? TypedResults.NotFound() : TypedResults.PhysicalFile(service.FilePath(id), "audio/flac", result.Track.Id + ".flac", enableRangeProcessing: true);
        });
    }
}
