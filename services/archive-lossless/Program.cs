using ArchiveLossless;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://127.0.0.1:5192");
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ArchiveLossless.Middleware.ApiExceptionHandler>();
builder.Services.AddSingleton<IArchiveDownloadService, ArchiveDownloadService>();
var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
// This local utility has no remote authentication. Keep its listener on loopback.
app.Use(async (context, next) =>
{
    if (context.Connection.RemoteIpAddress is not { } address || !System.Net.IPAddress.IsLoopback(address))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next(context);
});
app.MapArchiveDownloads();
app.Run();
