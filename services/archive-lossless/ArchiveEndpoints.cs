using Microsoft.AspNetCore.Http.HttpResults;

namespace ArchiveLossless;

public static class ArchiveEndpoints
{
    public static void MapArchiveDownloads(this WebApplication app)
    {
        app.MapGet("/", () => TypedResults.Content(HomePage.Html, "text/html; charset=utf-8"));
        app.MapGet("/search", async (string query, int? limit, IArchiveDownloadService service, CancellationToken cancellationToken) =>
            TypedResults.Ok(await service.SearchAsync(query, limit ?? 10, cancellationToken)))
            .WithName("SearchConcerts").WithSummary("Search public concert items by literal artist or text; results are concerts, not studio songs.");
        app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", source = "Internet Archive Live Music Archive", scope = "public live recordings; not studio catalogue" }))
            .WithName("ArchiveHealth").WithSummary("Check this local service; does not check the upstream.");
        app.MapGet("/items/{identifier}", async (string identifier, IArchiveDownloadService service, CancellationToken cancellationToken) =>
            TypedResults.Ok(await service.GetItemAsync(identifier, cancellationToken)))
            .WithName("GetArchiveItem").WithSummary("List original FLAC files in one public Live Music Archive item.");
        app.MapPost("/downloads", async (DownloadRequest request, IArchiveDownloadService service, CancellationToken cancellationToken) =>
        {
            var result = await service.DownloadAsync(request, cancellationToken);
            return TypedResults.Created(result.FileUrl, result);
        }).WithName("DownloadArchiveFlac").WithSummary("Download, hash, probe and fully decode a FLAC before making it available.");
        app.MapGet("/downloads/{id}/file", Results<PhysicalFileHttpResult, NotFound> (string id, IArchiveDownloadService service) =>
        {
            var result = service.Find(id);
            return result is null ? TypedResults.NotFound() : TypedResults.PhysicalFile(service.FilePath(id), "audio/flac", result.FileName, enableRangeProcessing: true);
        }).WithName("GetVerifiedFlac").WithSummary("Retrieve a verified FLAC; supports byte ranges.");
    }
}
