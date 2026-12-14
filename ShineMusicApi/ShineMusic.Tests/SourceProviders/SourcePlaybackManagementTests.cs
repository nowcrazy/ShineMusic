using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Controllers;
using ShineMusic.Model.Options;
using ShineMusic.Model.Ports;
using ShineMusic.Service.SourceDownload;
using Xunit;

namespace ShineMusic.Tests.SourceProviders;

public sealed class SourcePlaybackManagementTests
{
    private const string StatusPath = "/api/v1/admin/source-playback/status";
    private const string CachePath = "/api/v1/admin/source-playback/cache";

    [Theory]
    [InlineData("GET", StatusPath, null, 401)]
    [InlineData("DELETE", CachePath, null, 401)]
    [InlineData("GET", StatusPath, "user", 403)]
    [InlineData("DELETE", CachePath, "user", 403)]
    public async Task Non_admin_requests_are_rejected_without_touching_cached_audio(
        string method, string path, string? role, int expectedStatus)
    {
        await using var host = await Harness.StartAsync();
        var file = await host.SeedAsync();
        using var response = await host.SendAsync(method, path, role);
        Assert.Equal(expectedStatus, (int)response.StatusCode);
        Assert.True(File.Exists(file.Path));
        Assert.Equal(1, host.Cache.GetStatus().Entries);
    }

    [Fact]
    public async Task Admin_can_read_and_clear_real_cache_without_exposing_resource_details()
    {
        await using var host = await Harness.StartAsync();
        var file = await host.SeedAsync();
        using (var status = await host.SendAsync("GET", StatusPath, "admin"))
            await AssertStatusAsync(status, host, entries: 1, bytes: 4);
        using (var clear = await host.SendAsync("DELETE", CachePath, "admin"))
            await AssertStatusAsync(clear, host, entries: 0, bytes: 0);
        Assert.False(File.Exists(file.Path));
        using var after = await host.SendAsync("GET", StatusPath, "admin");
        await AssertStatusAsync(after, host, entries: 0, bytes: 0);
    }

    [Theory]
    [InlineData("GET", StatusPath)]
    [InlineData("DELETE", CachePath)]
    public async Task Disabled_feature_hides_management_and_preserves_cached_audio(string method, string path)
    {
        await using var host = await Harness.StartAsync(featureEnabled: false);
        var file = await host.SeedAsync();
        using var response = await host.SendAsync(method, path, "admin");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(File.Exists(file.Path));
        Assert.Equal(1, host.Cache.GetStatus().Entries);
    }

    private static async Task AssertStatusAsync(HttpResponseMessage response, Harness host, int entries, int bytes)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(host.Root, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".cache", body, StringComparison.OrdinalIgnoreCase);
        using var json = JsonDocument.Parse(body);
        var data = json.RootElement;
        Assert.Equal(new[] { "cache", "enabled", "sources", "verification" },
            data.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.True(data.GetProperty("enabled").GetBoolean());
        Assert.Equal(new[] { "migu", "kugou" }, data.GetProperty("sources").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("identity-duration-codec-full-decode", data.GetProperty("verification").GetString());
        var cache = data.GetProperty("cache");
        Assert.Equal(new[] { "bytes", "entries", "maxBytes" },
            cache.EnumerateObject().Select(property => property.Name).Order().ToArray());
        Assert.Equal(entries, cache.GetProperty("entries").GetInt32());
        Assert.Equal(bytes, cache.GetProperty("bytes").GetInt64());
        Assert.Equal(1024, cache.GetProperty("maxBytes").GetInt64());
    }

    private sealed class Harness(WebApplication app, string root) : IAsyncDisposable
    {
        public string Root { get; } = root;
        public VerifiedPlaybackCache Cache => app.Services.GetRequiredService<VerifiedPlaybackCache>();
        private readonly HttpClient _client = app.GetTestClient();

        public static async Task<Harness> StartAsync(bool featureEnabled = true)
        {
            var root = Path.Combine(Path.GetTempPath(), "playback-management-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                { EnvironmentName = "Testing", ContentRootPath = root });
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.Configure<FeatureOptions>(options => options.SourceDownload = featureEnabled);
            builder.Services.Configure<SourceDownloadOptions>(options =>
            {
                options.PlaybackFallback.Enabled = true;
                options.PlaybackFallback.CacheDirectory = "cache";
                options.PlaybackFallback.MaxCacheBytes = 1024;
                options.PlaybackFallback.MaxEntryBytes = 1024;
            });
            builder.Services.AddSingleton<IHttpClientFactory, AudioFactory>();
            builder.Services.AddSingleton<IMediaTranscoder, Media>();
            builder.Services.AddSingleton<VerifiedPlaybackCache>();
            builder.Services.AddSingleton<PlaybackFallbackService>();
            builder.Services.AddControllers().AddApplicationPart(typeof(SourcePlaybackManagementController).Assembly)
                .ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new ManagementOnly()));
            builder.Services.AddAuthentication("PlaybackManagementTest")
                .AddScheme<AuthenticationSchemeOptions, TestAuthentication>("PlaybackManagementTest", _ => { });
            builder.Services.AddAuthorization();
            var app = builder.Build();
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync();
            return new Harness(app, root);
        }

        public Task<VerifiedPlaybackFile> SeedAsync() => Cache.GetAsync("private-resource-id",
            new SourceDownloadInfo("https://media.example/private-song.mp3", "mp3", false, 128, "standard"),
            200000, CancellationToken.None);

        public Task<HttpResponseMessage> SendAsync(string method, string path, string? role)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (role is not null) request.Headers.Add("X-Playback-Test-Role", role);
            return SendAndDisposeAsync(request);
        }

        private async Task<HttpResponseMessage> SendAndDisposeAsync(HttpRequestMessage request)
        {
            using (request) return await _client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await app.DisposeAsync();
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class ManagementOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.Where(type => type.AsType() != typeof(SourcePlaybackManagementController)).ToArray())
                feature.Controllers.Remove(controller);
        }
    }

    private sealed class AudioFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(PublicAudioHttpTransport.DownloadHttpClientName, name);
            return new HttpClient(new AudioHandler());
        }
        private sealed class AudioHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) });
        }
    }

    private sealed class Media : IMediaTranscoder
    {
        public Task<MediaProbe> ProbeAsync(string sourcePath, CancellationToken cancellationToken) =>
            Task.FromResult(new MediaProbe("mp3", "mp3", 128, 200000, "mp3"));
        public Task TranscodeToAacAsync(string sourcePath, string destinationPath, int bitrateKbps, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Playback-Test-Role"].ToString();
            if (role is not ("admin" or "user")) return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
