using System.Net.Http.Headers;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShineMusic.Api.Services;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service;
using ShineMusic.Service.Messaging;
using ShineMusic.Tests.Infrastructure;
using ShineMusic.Service.PlaylistImport;
using ShineMusic.Service.SourceDownload;
using SqlSugar;
using Xunit;

namespace ShineMusic.Tests.Integration;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ApiIntegrationCollection
{
    public const string Name = "API integration with isolated PostgreSQL schema";
}

/// <summary>Real API pipeline backed by one isolated shinemusic_test schema and temporary media roots.</summary>
public sealed class ApiTestHost : WebApplicationFactory<Program>
{
    private const string SigningKey = "Api-Endpoint-Integration-Test-SigningKey-0123456789-abcdef";
    private readonly PostgresTestDatabase _database = new();
    private readonly Dictionary<string, string?> _previousEnvironment = [];
    private readonly string _previousWorkingDirectory = Environment.CurrentDirectory;
    private readonly string _temporaryRoot = Path.Combine(Path.GetTempPath(), "shinemusic-api-test-" + Guid.NewGuid().ToString("N"));
    private readonly TokenService _tokenService = new(Options.Create(new AuthOptions
    {
        SigningKey = SigningKey,
        Issuer = "ShineMusic",
        Audience = "ShineMusic.Client",
        AccessTokenMinutes = 15,
        RefreshTokenDays = 30
    }));

    public SqlSugarClient Db { get; }
    public RecordingRabbitMessageBus Rabbit { get; } = new();
    public TestPlaylistParser PlaylistParser { get; } = new();
    internal NeteaseApiHttpMessageHandler Netease { get; } = new();
    public HttpClient Client { get; }
    public string TemporaryRoot => _temporaryRoot;
    public ApiSession? UserSession { get; private set; }
    public ApiSession? AdminSession { get; private set; }

    public ApiTestHost()
    {
        Directory.CreateDirectory(Path.Combine(_temporaryRoot, "library"));
        Directory.CreateDirectory(Path.Combine(_temporaryRoot, "quarantine"));
        var values = new (string Key, string Value)[]
        {
            ("Auth__SigningKey", SigningKey),
            ("Worker__Mode", "none"),
            ("Database__ConnectionString", _database.ConnectionString),
            ("Redis__ConnectionString", ""),
            ("Storage__LibraryRoot", Path.Combine(_temporaryRoot, "library")),
            ("Storage__QuarantineRoot", Path.Combine(_temporaryRoot, "quarantine")),
            ("TemporaryPlayback__CacheDirectory", Path.Combine(_temporaryRoot, "temporary-playback")),
            ("SourceDownload__NeteaseEnhanced__Enabled", "true"),
            ("SourceDownload__NeteaseEnhanced__BaseUrl", "https://netease-api.integration.test"),
            ("SourceDownload__NeteaseEnhanced__Cookie", ""),
            ("SourceDownload__NeteaseEnhanced__CredentialDirectory", Path.Combine(_temporaryRoot, "netease-credentials")),
            ("Features__SourceDownload", "true"),
            ("Features__UserCollections", "true"),
            ("Features__SongRequests", "true"),
            ("Features__EditorialCollections", "true")
        };
        foreach (var (key, value) in values)
        {
            _previousEnvironment[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, value);
        }

        try
        {
            Environment.CurrentDirectory = ApiDirectory();
            Client = CreateClient();
            // Program's production startup initializer creates the schema and seeds roles in this schema only.
            Db = _database.CreateClient();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(ApiDirectory());
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureTestServices(services =>
        {
            // Workers and outbound broker/playlist calls are kept inside deterministic test doubles.
            services.RemoveAll<IHostedService>();
            services.RemoveAll<IRabbitMessageBus>();
            services.AddSingleton<IRabbitMessageBus>(Rabbit);
            services.RemoveAll<IPlaylistParser>();
            services.AddSingleton<IPlaylistParser>(PlaylistParser);
            services.RemoveAll<INeteaseCredentialStore>();
            services.AddSingleton<INeteaseCredentialStore, InMemoryNeteaseCredentialStore>();
            services.AddHttpClient(NeteaseEnhancedSourceProvider.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Netease);
            services.AddHttpClient(MessageQueueStatusService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StaticJsonHttpMessageHandler("[]"));
        });
    }

    public async Task<(ApplicationUser User, ApiSession Session)> CreateUserAsync(
        string email, string password, params string[] extraRoles)
    {
        var user = new ApplicationUser
        {
            Email = email,
            UserName = email,
            DisplayName = email,
            EmailConfirmed = true
        };
        var userService = new UserService(Db);
        var created = await userService.CreateAsync(user, password);
        if (!created.Succeeded)
            throw new InvalidOperationException(string.Join("; ", created.Errors.Select(error => error.Description)));

        var roles = new[] { RoleNames.User }.Concat(extraRoles).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var role in roles)
        {
            await userService.EnsureRoleAsync(role);
            var result = await userService.AddToRoleAsync(user.Id, role);
            if (!result.Succeeded)
                throw new InvalidOperationException(string.Join("; ", result.Errors.Select(error => error.Description)));
        }

        return (user, AddSession(user, roles));
    }

    public Task EnsureDefaultActorsAsync() => _defaultActors ??= InitializeDefaultActorsAsync();

    private Task? _defaultActors;

    private async Task InitializeDefaultActorsAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var user = await CreateUserAsync($"api-user-{suffix}@example.test", "Api-User-Password-123!");
        var admin = await CreateUserAsync($"api-admin-{suffix}@example.test", "Api-Admin-Password-123!", RoleNames.Admin);
        UserSession = user.Session;
        AdminSession = admin.Session;
    }

    public ApiSession ActorFor(string roles) =>
        roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(RoleNames.Admin, StringComparer.OrdinalIgnoreCase)
            ? AdminSession ?? throw new InvalidOperationException("Test admin session has not been initialized.")
            : UserSession ?? throw new InvalidOperationException("Test user session has not been initialized.");

    public ApiSession AddSession(ApplicationUser user, string[] roles)
    {
        var sessionId = Guid.NewGuid();
        var refresh = TokenService.CreateRefreshToken();
        var access = _tokenService.CreateAccessToken(user, roles, sessionId);
        Db.Insertable(new RefreshToken
        {
            UserId = user.Id,
            SessionId = sessionId,
            TokenHash = refresh.Hash,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = _tokenService.GetRefreshTokenExpiry()
        }).ExecuteCommand();
        return new ApiSession(sessionId, access.Token, refresh.Token);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { Client.Dispose(); } catch { }
            try { Db.Dispose(); } catch { }
            foreach (var (key, value) in _previousEnvironment)
                Environment.SetEnvironmentVariable(key, value);
            Environment.CurrentDirectory = _previousWorkingDirectory;
            try { Directory.Delete(_temporaryRoot, recursive: true); } catch { }
            _database.Dispose();
        }
        base.Dispose(disposing);
    }

    private static string ApiDirectory() => TestProjectPaths.ApiDirectory();
}

public sealed record ApiSession(Guid SessionId, string AccessToken, string RefreshToken);

public sealed class RecordingRabbitMessageBus : IRabbitMessageBus
{
    private readonly List<(string Queue, Guid Id)> _published = [];
    public IReadOnlyList<(string Queue, Guid Id)> Published => _published;

    public Task PublishAsync(string queue, Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _published.Add((queue, id));
        return Task.CompletedTask;
    }
}

internal static class ApiTestAuthentication
{
    public static void As(this HttpRequestMessage request, ApiSession session) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
}

public sealed class TestPlaylistParser : IPlaylistParser
{
    public string Platform => "test";
    public ParsedPlaylist Result { get; set; } = new("API test playlist", null, null,
        [new ParsedPlaylistTrack("API Test Track", ["API Test Artist"], null, 180_000, "track-1", "https://playlist.test/track/1")]);

    public bool CanHandle(string url) => Uri.TryCreate(url, UriKind.Absolute, out var parsed)
        && parsed.Host.EndsWith("playlist.test", StringComparison.OrdinalIgnoreCase);

    public Task<ParsedPlaylist> ParseAsync(string url, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanHandle(url)) throw new InvalidOperationException("The deterministic test parser only accepts playlist.test URLs.");
        return Task.FromResult(Result);
    }
}

internal sealed class StaticJsonHttpMessageHandler(string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        });
    }
}

internal sealed class InMemoryNeteaseCredentialStore : INeteaseCredentialStore
{
    private readonly object _gate = new();
    private string? _cookie;

    public Task<string?> GetCookieAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult(_cookie);
    }

    public Task SaveCookieAsync(string cookie, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) _cookie = cookie;
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) _cookie = null;
        return Task.CompletedTask;
    }
}

internal sealed class NeteaseApiHttpMessageHandler : HttpMessageHandler
{
    internal const string QrKey = "integration-qr-key";
    internal HttpStatusCode? FailureStatus { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FailureStatus is { } failureStatus)
            return Task.FromResult(new HttpResponseMessage(failureStatus)
            {
                Content = new StringContent("{\"cookie\":\"upstream-secret\"}", System.Text.Encoding.UTF8, "application/json")
            });
        var path = request.RequestUri?.AbsolutePath;
        var json = path switch
        {
            "/cloudsearch" => """{"code":200,"result":{"songs":[],"songCount":0}}""",
            "/song/detail" => """{"code":200,"songs":[]}""",
            "/song/url/v1" => """{"code":200,"data":[]}""",
            "/song/download/url/v1" => """{"code":200,"data":{"id":1,"code":-105,"url":null}}""",
            "/login/qr/key" => """{"code":200,"data":{"unikey":"integration-qr-key"}}""",
            "/login/qr/create" => """{"code":200,"data":{"qrimg":"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+k6V0AAAAASUVORK5CYII=","qrurl":"https://music.163.com/login?codekey=integration-qr-key"}}""",
            "/login/qr/check" => """{"code":801}""",
            "/login/status" => """{"data":{"code":200,"profile":null,"account":null}}""",
            _ => throw new InvalidOperationException($"Unexpected Netease API request in an integration test: {path}")
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        });
    }
}
