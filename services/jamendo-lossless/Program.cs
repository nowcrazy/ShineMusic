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
app.MapJamendoDownloads();
try { app.Run(); }
catch (IOException)
{
    Console.Error.WriteLine("Jamendo service could not start. Check whether the configured port (default 5193) is already in use. Use the existing instance or choose another --urls address.");
    Environment.ExitCode = 1;
}
