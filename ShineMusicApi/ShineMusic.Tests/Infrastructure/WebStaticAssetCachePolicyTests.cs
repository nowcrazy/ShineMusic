using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using ShineMusic.Api.Extensions;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class WebStaticAssetCachePolicyTests : IAsyncLifetime, IAsyncDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "ShineMusic-web-cache-" + Guid.NewGuid().ToString("N"));
    private readonly PhysicalFileProvider files;
    private WebApplication application = null!;
    private HttpClient client = null!;
    private bool disposed;

    public WebStaticAssetCachePolicyTests()
    {
        Directory.CreateDirectory(Path.Combine(directory, "assets"));
        File.WriteAllText(Path.Combine(directory, "index.html"), "<!doctype html><title>Web shell</title>");
        File.WriteAllText(Path.Combine(directory, "assets", "page-abc12345.js"), "export default {};");
        File.WriteAllText(Path.Combine(directory, "robots.txt"), "User-agent: *");
        files = new PhysicalFileProvider(directory);
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ContentRootPath = directory,
            ApplicationName = typeof(WebStaticAssetCachePolicyTests).Assembly.FullName
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        application = builder.Build();
        application.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        application.UseStaticFiles(CreateOptions());
        application.MapWhen(context => !context.Request.Path.StartsWithSegments("/api")
            && !context.Request.Path.StartsWithSegments("/swagger")
            && !context.Request.Path.StartsWithSegments("/health"), spa =>
            {
                spa.UseRouting();
                spa.UseEndpoints(endpoints => endpoints.MapFallbackToFile("index.html", CreateOptions()));
            });
        await application.StartAsync();
        client = application.GetTestClient();
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/source-download")]
    [InlineData("/playlists?tab=mine")]
    public async Task Direct_default_and_fallback_entry_documents_are_not_cached(string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Web shell", await response.Content.ReadAsStringAsync());
        var cache = Assert.IsType<System.Net.Http.Headers.CacheControlHeaderValue>(response.Headers.CacheControl);
        Assert.True(cache.NoStore);
        Assert.True(cache.NoCache);
        Assert.True(cache.MustRevalidate);
        Assert.Contains(response.Headers.Pragma, value => value.Name == "no-cache");
    }

    [Theory]
    [InlineData("/assets/page-abc12345.js")]
    [InlineData("/robots.txt")]
    public async Task Other_existing_assets_keep_their_existing_cache_policy(string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.Headers.CacheControl);
        Assert.Empty(response.Headers.Pragma);
    }

    [Theory]
    [InlineData("/api/missing")]
    [InlineData("/health/missing")]
    [InlineData("/swagger/missing")]
    [InlineData("/assets/missing.js")]
    public async Task Missing_api_paths_and_chunks_are_not_replaced_with_the_shell(string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("Web shell", await response.Content.ReadAsStringAsync());
        Assert.Null(response.Headers.CacheControl);
    }

    private StaticFileOptions CreateOptions() => new()
    {
        FileProvider = files,
        OnPrepareResponse = WebStaticAssetCachePolicy.Apply
    };

    public async Task DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        client?.Dispose();
        if (application is not null) await application.DisposeAsync();
        files.Dispose();
        Directory.Delete(directory, recursive: true);
    }

    ValueTask IAsyncDisposable.DisposeAsync() => new(DisposeAsync());
}
