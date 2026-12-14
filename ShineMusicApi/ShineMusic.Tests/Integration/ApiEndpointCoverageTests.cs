using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShineMusic.Model.Entities;
using ShineMusic.Model.Options;
using ShineMusic.Service.SourceDownload;
using Swashbuckle.AspNetCore.Swagger;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class ApiEndpointCoverageTests : IClassFixture<ApiTestHost>
{
    private const int ExpectedOperationCount = 198;
    private static readonly Guid MissingId = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private readonly ApiTestHost _host;

    public ApiEndpointCoverageTests(ApiTestHost host) => _host = host;

    public static TheoryData<string, string, string> EveryOperation
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var operation in ApiRouteCatalog.Operations)
                data.Add(operation.Method, operation.Path, operation.RequiredRoles);
            return data;
        }
    }

    [Fact]
    public async Task Controller_route_manifest_matches_the_runtime_and_openapi_surfaces()
    {
        await _host.EnsureDefaultActorsAsync();
        var expected = ApiRouteCatalog.Operations.Select(operation => operation.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(ExpectedOperationCount, expected.Count);

        var swagger = _host.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var openApi = swagger.Paths
            .SelectMany(path =>
            {
                Assert.NotNull(path.Value.Operations);
                return path.Value.Operations.Select(operation =>
                    ApiRouteCatalog.Key(operation.Key.ToString().ToUpperInvariant(), path.Key));
            })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(ExpectedOperationCount, openApi.Count);
        Assert.True(expected.SetEquals(openApi), DescribeSetDifference("OpenAPI", expected, openApi));

        var runtime = _host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods
                .Select(method => ApiRouteCatalog.Key(method, ApiRouteCatalog.NormalizeRuntimePath(endpoint.RoutePattern.RawText)))
                ?? [])
            .Where(key => key.Contains(" /api/", StringComparison.OrdinalIgnoreCase) || key.EndsWith(" /health", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(expected.SetEquals(runtime), DescribeSetDifference("runtime endpoint data source", expected, runtime));
    }

    [Theory]
    [MemberData(nameof(EveryOperation))]
    public async Task Every_operation_exercises_its_auth_boundary_and_documented_http_contract(
        string method, string path, string requiredRoles)
    {
        await _host.EnsureDefaultActorsAsync();
        var operation = ApiRouteCatalog.Operations.Single(item =>
            item.Method.Equals(method, StringComparison.OrdinalIgnoreCase)
            && item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

        if (operation.RequiresAuthentication)
        {
            using var anonymous = await _host.Client.SendAsync(CreateRequest(operation, actor: null));
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            AssertJsonErrorWhenPresent(anonymous, method, path);

            if (operation.RequiresAdmin)
            {
                using var regularUser = await _host.Client.SendAsync(CreateRequest(operation, _host.UserSession));
                Assert.Equal(HttpStatusCode.Forbidden, regularUser.StatusCode);
                AssertJsonErrorWhenPresent(regularUser, method, path);
            }
        }

        var actor = operation.RequiresAuthentication ? _host.ActorFor(requiredRoles) : null;
        using var response = await _host.Client.SendAsync(CreateRequest(operation, actor));
        Assert.False((int)response.StatusCode >= 500,
            $"{method} {path} returned HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        AssertJsonErrorWhenPresent(response, method, path);
    }

    [Theory]
    [InlineData("GET", "/api/v1/admin/source-providers/netease/account")]
    [InlineData("POST", "/api/v1/admin/source-providers/netease/login/qr")]
    [InlineData("GET", "/api/v1/admin/source-providers/netease/login/qr/{key}")]
    [InlineData("DELETE", "/api/v1/admin/source-providers/netease/account")]
    public void Netease_account_routes_are_in_the_admin_route_catalog(string method, string path)
    {
        var operation = Assert.Single(ApiRouteCatalog.Operations, operation => operation.Method == method && operation.Path == path);

        Assert.True(operation.RequiresAuthentication);
        Assert.True(operation.RequiresAdmin);
        Assert.Equal(RoleNames.Admin, operation.RequiredRoles);
    }

    [Theory]
    [InlineData("POST", "/api/v1/admin/library/import-items/rematch-publish")]
    [InlineData("GET", "/api/v1/admin/catalog-mappings")]
    [InlineData("GET", "/api/v1/admin/catalog-mappings/historical-candidates")]
    [InlineData("POST", "/api/v1/admin/catalog-mappings/confirm")]
    [InlineData("POST", "/api/v1/admin/catalog-mappings/{mappingId}/revoke")]
    [InlineData("POST", "/api/v1/admin/tracks/backfill-metadata/preview")]
    [InlineData("POST", "/api/v1/admin/tracks/backfill-metadata/apply")]
    [InlineData("POST", "/api/v1/admin/tracks/backfill-metadata/rollback")]
    public void Catalog_and_import_maintenance_require_an_administrator(string method, string path)
    {
        var operation = Assert.Single(ApiRouteCatalog.Operations, operation => operation.Method == method && operation.Path == path);
        Assert.True(operation.RequiresAuthentication);
        Assert.True(operation.RequiresAdmin);
        Assert.Equal(RoleNames.Admin, operation.RequiredRoles);
    }

    [Fact]
    public async Task Netease_account_flow_uses_only_fixture_credentials_and_deterministic_upstream_responses()
    {
        await _host.EnsureDefaultActorsAsync();
        var actor = Assert.IsType<ApiSession>(_host.AdminSession);
        var credentials = Assert.IsType<InMemoryNeteaseCredentialStore>(_host.Services.GetRequiredService<INeteaseCredentialStore>());
        var options = _host.Services.GetRequiredService<IOptions<SourceDownloadOptions>>().Value.NeteaseEnhanced;
        var directory = Path.GetFullPath(options.CredentialDirectory);
        Assert.Equal(Path.Combine(_host.TemporaryRoot, "netease-credentials"), directory);
        const string accountPath = "/api/v1/admin/source-providers/netease/account";
        const string qrPath = "/api/v1/admin/source-providers/netease/login/qr";
        const string secret = "MUSIC_U=fixture-only-account-secret";
        await credentials.SaveCookieAsync(secret);
        try
        {
            using var accountRequest = new HttpRequestMessage(HttpMethod.Get, accountPath);
            accountRequest.As(actor);
            using var accountResponse = await _host.Client.SendAsync(accountRequest);
            Assert.Equal(HttpStatusCode.OK, accountResponse.StatusCode);
            var accountBody = await accountResponse.Content.ReadAsStringAsync();
            using var account = ApiResponseTestExtensions.ParseApiData(accountBody);
            Assert.True(account.RootElement.GetProperty("configured").GetBoolean());
            Assert.False(account.RootElement.GetProperty("authenticated").GetBoolean());

            using var createRequest = new HttpRequestMessage(HttpMethod.Post, qrPath);
            createRequest.As(actor);
            using var createResponse = await _host.Client.SendAsync(createRequest);
            Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
            var createBody = await createResponse.Content.ReadAsStringAsync();
            using var qr = ApiResponseTestExtensions.ParseApiData(createBody);
            var key = qr.RootElement.GetProperty("key").GetString();
            Assert.Equal(NeteaseApiHttpMessageHandler.QrKey, key);
            Assert.StartsWith("data:image/png;base64,", qr.RootElement.GetProperty("qrImage").GetString());

            using var pollRequest = new HttpRequestMessage(HttpMethod.Get, qrPath + "/" + key);
            pollRequest.As(actor);
            using var pollResponse = await _host.Client.SendAsync(pollRequest);
            Assert.Equal(HttpStatusCode.OK, pollResponse.StatusCode);
            var pollBody = await pollResponse.Content.ReadAsStringAsync();
            using var poll = ApiResponseTestExtensions.ParseApiData(pollBody);
            Assert.Equal("waiting", poll.RootElement.GetProperty("status").GetString());

            using var disconnectRequest = new HttpRequestMessage(HttpMethod.Delete, accountPath);
            disconnectRequest.As(actor);
            using var disconnectResponse = await _host.Client.SendAsync(disconnectRequest);
            Assert.True(disconnectResponse.IsSuccessStatusCode);
            Assert.Null(await credentials.GetCookieAsync());
            Assert.All(new[] { accountBody, createBody, pollBody }, body =>
            {
                Assert.DoesNotContain("cookie", body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("fixture-only-account-secret", body, StringComparison.Ordinal);
            });
            Assert.False(Directory.Exists(directory));
        }
        finally { await credentials.ClearAsync(); }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadGateway)]
    public async Task Netease_login_errors_preserve_the_public_status_contract_without_upstream_details(
        HttpStatusCode upstreamStatus, HttpStatusCode expectedStatus)
    {
        await _host.EnsureDefaultActorsAsync();
        _host.Netease.FailureStatus = upstreamStatus;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/source-providers/netease/login/qr");
            request.As(Assert.IsType<ApiSession>(_host.AdminSession));
            using var response = await _host.Client.SendAsync(request);

            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var body = await response.Content.ReadAsStringAsync();
            using var error = JsonDocument.Parse(body);
            Assert.Equal("source_unavailable", error.RootElement.GetProperty("error").GetProperty("code").GetString());
            Assert.DoesNotContain("upstream-secret", body, StringComparison.Ordinal);
            Assert.DoesNotContain("cookie", body, StringComparison.OrdinalIgnoreCase);
        }
        finally { _host.Netease.FailureStatus = null; }
    }

    private static HttpRequestMessage CreateRequest(ApiRouteOperation operation, ApiSession? actor)
    {
        var path = ApiRouteCatalog.MaterializePath(operation.Path);
        var query = operation.Path switch
        {
            "/api/v1/admin/source-downloads/search" => "?query=",
            "/api/v1/admin/mq/tasks" => "?queue=shinemusic.downloads&state=all&limit=10&page=1",
            "/api/v1/song-requests" => "?sort=createdAt&page=1&pageSize=10",
            _ when operation.Method is "GET" => "?page=1&pageSize=10&limit=10&sort=createdAt",
            _ => string.Empty
        };
        var request = new HttpRequestMessage(new HttpMethod(operation.Method), path + query);
        if (operation.Method is "POST" or "PUT" or "PATCH")
        {
            if (ApiRouteCatalog.IsUploadRoute(operation.Path))
                request.Content = new MultipartFormDataContent();
            else
                request.Content = JsonContent.Create(ApiRouteCatalog.ProbeBody(operation.Path));
        }
        if (actor is not null) request.As(actor);
        return request;
    }

    private static void AssertJsonErrorWhenPresent(HttpResponseMessage response, string method, string path)
    {
        if (method == "HEAD")
        {
            Assert.Empty(response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
            return;
        }
        if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
            return;
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            Assert.True(root.TryGetProperty("data", out var data), $"{method} {path} has no data field.");
            Assert.True(root.TryGetProperty("error", out var error), $"{method} {path} has no error field.");
            if (response.IsSuccessStatusCode) Assert.Equal(JsonValueKind.Null, error.ValueKind);
            else
            {
                Assert.Equal(JsonValueKind.Null, data.ValueKind);
                Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("code").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
                Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("traceId").GetString()));
            }
        }
        catch (JsonException exception)
        {
            Assert.Fail($"{method} {path} returned invalid JSON for {response.StatusCode}: {exception.Message}; body={body}");
        }
    }

    private static string DescribeSetDifference(string surface, HashSet<string> expected, HashSet<string> actual)
    {
        var missing = expected.Except(actual, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        var extra = actual.Except(expected, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        return $"{surface} route inventory differs. Missing: [{string.Join(", ", missing)}]. Extra: [{string.Join(", ", extra)}].";
    }
}

internal sealed record ApiRouteOperation(string Method, string Path, string RequiredRoles, bool RequiresAuthentication)
{
    public string Key => ApiRouteCatalog.Key(Method, Path);
    public bool RequiresAdmin => RequiredRoles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Contains(RoleNames.Admin, StringComparer.OrdinalIgnoreCase);
}

internal static class ApiRouteCatalog
{
    private static readonly Regex ParameterPattern = new(@"\{(?<name>[^}:?]+)(?::[^}?]+)?\??\}", RegexOptions.Compiled);

    public static IReadOnlyList<ApiRouteOperation> Operations { get; } = Build();

    public static string Key(string method, string path) => $"{method.ToUpperInvariant()} {NormalizeRuntimePath(path)}";

    public static string NormalizeRuntimePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var normalized = ParameterPattern.Replace(path, match => "{" + match.Groups["name"].Value + "}");
        normalized = "/" + normalized.TrimStart('~', '/');
        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }

    public static string MaterializePath(string path) => ParameterPattern.Replace(path, match =>
    {
        var name = match.Groups["name"].Value;
        return name.Equals("provider", StringComparison.OrdinalIgnoreCase)
            ? "missing-provider"
            : MissingIdText;
    });

    private const string MissingIdText = "77777777-7777-7777-7777-777777777777";

    public static bool IsUploadRoute(string path) => path.EndsWith("/uploads", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/v1/admin/library/imports", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/avatar", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/wallpaper", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/artwork", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/lyrics-file", StringComparison.OrdinalIgnoreCase);

    public static object ProbeBody(string path) => path switch
    {
        "/api/v1/auth/login" => new { email = "missing@example.test", password = "Definitely-Wrong-123!" },
        "/api/v1/auth/invitations/validate" => new { invitationToken = "invalid-api-coverage-token" },
        "/api/v1/auth/register" => new { invitationToken = "invalid-api-coverage-token", password = "Coverage-Password-123!", displayName = "Coverage" },
        "/api/v1/auth/refresh" => new { refreshToken = "invalid-api-coverage-refresh" },
        "/api/v1/auth/logout" => new { refreshToken = "" },
        "/api/v1/me/playlist-imports/parse" or "/api/v1/me/playlist-imports/queue" => new { url = "https://playlist.test/fixture" },
        "/api/v1/me/playlist-imports/import" => new { url = "https://playlist.test/fixture", name = "API coverage", downloadMissing = false },
        "/api/v1/song-requests" => new { title = "API coverage request", artistName = "Test artist", albumTitle = (string?)null, note = (string?)null },
        _ => new { }
    };

    public static HttpMethod ToOperationType(string method) => method.ToUpperInvariant() switch
    {
        "GET" => HttpMethod.Get,
        "POST" => HttpMethod.Post,
        "PUT" => HttpMethod.Put,
        "PATCH" => HttpMethod.Patch,
        "DELETE" => HttpMethod.Delete,
        "HEAD" => HttpMethod.Head,
        "OPTIONS" => HttpMethod.Options,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unsupported HTTP method in API route catalog.")
    };

    private static IReadOnlyList<ApiRouteOperation> Build()
    {
        var operations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<ApiRouteOperation>();
        var controllerTypes = typeof(Program).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(ControllerBase).IsAssignableFrom(type));
        foreach (var controller in controllerTypes)
        {
            var controllerRoutes = controller.GetCustomAttributes<RouteAttribute>(inherit: true)
                .Select(attribute => attribute.Template ?? string.Empty).ToArray();
            if (controllerRoutes.Length == 0) controllerRoutes = [string.Empty];
            var classAuth = controller.GetCustomAttributes(inherit: true).OfType<IAuthorizeData>().ToArray();
            var classAnonymous = controller.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any();

            foreach (var action in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var httpAttributes = action.GetCustomAttributes<HttpMethodAttribute>(inherit: true).ToArray();
                if (httpAttributes.Length == 0) continue;
                var methodAuth = action.GetCustomAttributes(inherit: true).OfType<IAuthorizeData>().ToArray();
                var anonymous = classAnonymous || action.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any();
                var authorizations = classAuth.Concat(methodAuth).ToArray();
                var requiresAuth = !anonymous && authorizations.Length > 0;
                var roles = string.Join(',', authorizations.SelectMany(attribute => (attribute.Roles ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));

                foreach (var attribute in httpAttributes)
                foreach (var method in attribute.HttpMethods)
                foreach (var controllerRoute in controllerRoutes)
                {
                    var actionTemplate = attribute.Template;
                    var route = actionTemplate?.StartsWith("~/", StringComparison.Ordinal) == true
                        ? actionTemplate[1..]
                        : actionTemplate?.StartsWith('/') == true
                            ? actionTemplate
                            : string.IsNullOrWhiteSpace(actionTemplate)
                                ? "/" + controllerRoute.Trim('/')
                                : string.IsNullOrWhiteSpace(controllerRoute)
                                    ? "/" + actionTemplate
                                    : "/" + controllerRoute.Trim('/') + "/" + actionTemplate.Trim('/');
                    var operation = new ApiRouteOperation(method.ToUpperInvariant(), NormalizeRuntimePath(route), roles, requiresAuth);
                    if (operations.Add(operation.Key)) results.Add(operation);
                }
            }
        }
        return results.OrderBy(operation => operation.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(operation => operation.Method, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
