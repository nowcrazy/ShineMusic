using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(L3aCollection.Name)]
public sealed class ClientAuditIntegrationTests(SessionRevocationFactory factory) : IClassFixture<SessionRevocationFactory>
{
    private const string DesktopBrowser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/130.0.0.0 Safari/537.36";
    private const string IphoneBrowser = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_6 like Mac OS X) AppleWebKit/605.1.15 Version/17.6 Mobile/15E148 Safari/604.1";

    [Theory]
    [InlineData("web-admin", "web", DesktopBrowser, "untrusted device override", "Chrome")]
    [InlineData("web-app", "web", IphoneBrowser, "untrusted device override", "iPhone")]
    [InlineData("app", "android", "native-shell", "Xiaomi 14 - Android 14", "Xiaomi 14")]
    [InlineData("app", "ios", "native-shell", "iPhone - iOS 17.6", "iOS 17.6")]
    [InlineData("app", "unknown", "native-shell", "", "unknown")]
    public async Task Login_attempt_persists_platform_and_device_as_separate_fields(
        string clientType, string platform, string agent, string device, string expectedDevice)
    {
        var login = $"client-{Guid.NewGuid():N}@example.test";
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            // Missing passwords are still audited, without relying on an existing account.
            Content = JsonContent.Create(new { email = login, password = "" })
        };
        request.Headers.Add("X-Client-Type", clientType);
        request.Headers.Add("X-Client-Platform", platform);
        request.Headers.Add("User-Agent", agent);
        if (device.Length > 0) request.Headers.Add("X-Device-Info", device);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var audit = await factory.Db.Queryable<LoginAuditEntry>().Where(entry => entry.Login == login).SingleAsync();
        Assert.NotNull(audit);
        Assert.Equal(platform, audit.ClientPlatform);
        Assert.Equal(clientType, audit.ClientType);
        Assert.Contains(expectedDevice, audit.DeviceInfo ?? "");
        Assert.Equal("failure", audit.Result);
        Assert.Equal(agent, audit.UserAgent);
        Assert.NotEmpty(audit.ClientIp);
        Assert.DoesNotContain("untrusted device override", audit.DeviceInfo ?? "");
    }

    [Fact]
    public async Task Long_native_descriptions_fit_the_existing_255_character_audit_column()
    {
        var login = $"client-long-{Guid.NewGuid():N}@example.test";
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email = login, password = "" })
        };
        request.Headers.Add("X-Client-Type", "app");
        request.Headers.Add("X-Client-Platform", "android");
        request.Headers.Add("X-Device-Info", new string('a', 400));
        request.Headers.Add("X-App-Version", new string('9', 40));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var audit = await factory.Db.Queryable<LoginAuditEntry>().Where(entry => entry.Login == login).SingleAsync();
        Assert.Equal("android", audit.ClientPlatform);
        Assert.InRange((audit.DeviceInfo ?? "").Length, 1, 255);
    }

    [Fact]
    public async Task Long_user_agents_are_bounded_for_storage_without_losing_browser_identification()
    {
        var login = $"client-long-ua-{Guid.NewGuid():N}@example.test";
        var agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) " + new string('x', 400) + " Chrome/130.0.0.0 Safari/537.36";
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { email = login, password = "" })
        };
        request.Headers.Add("X-Client-Type", "web-admin");
        request.Headers.TryAddWithoutValidation("User-Agent", agent);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var audit = await factory.Db.Queryable<LoginAuditEntry>().Where(entry => entry.Login == login).SingleAsync();
        Assert.Equal(agent[..255], audit.UserAgent);
        Assert.Equal("web", audit.ClientPlatform);
        Assert.Contains("Chrome 130", audit.DeviceInfo ?? "");
    }

    [Fact]
    public async Task Audit_endpoints_return_saved_platform_and_device_and_support_platform_search()
    {
        var admin = await factory.CreateUserAsync($"client-admin-{Guid.NewGuid():N}@example.test", "Admin-Password-123!");
        await factory.AddRoleAsync(admin.Id, RoleNames.Admin);
        var session = factory.AddSession(admin, [RoleNames.Admin]);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);

        var context = new DefaultHttpContext
        {
            TraceIdentifier = "audit-platform-test",
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", admin.Id.ToString())], "Test"))
        };
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.27");
        context.Request.Headers["X-Client-Type"] = "app";
        context.Request.Headers["X-Client-Platform"] = "android";
        context.Request.Headers["X-Device-Info"] = "Pixel 8 - Android 15";
        var resourceId = Guid.NewGuid();
        AdminAudit.Add(context, factory.Db, "client_test.inspected", "client_test", resourceId);
        var saved = await factory.Db.Queryable<AdminAuditEntry>()
            .Where(entry => entry.ResourceId == resourceId.ToString()).SingleAsync();
        Assert.Equal("android", saved.ClientPlatform);
        Assert.Equal("198.51.100.27", saved.ClientIp);
        Assert.Contains("Pixel 8", saved.DeviceInfo ?? "");

        using var operations = await client.GetAsync("/api/v1/admin/logs/operations?query=Android&page=1&pageSize=1000");
        Assert.Equal(HttpStatusCode.OK, operations.StatusCode);
        var operationPage = await operations.Content.ReadFromJsonAsync<PageResult<OperationAuditItem>>();
        Assert.NotNull(operationPage);
        var operation = Assert.Single(operationPage.Items, entry => entry.Id == saved.Id);
        Assert.Equal("android", operation.ClientPlatform);
        Assert.Contains("Pixel 8", operation.DeviceInfo ?? "");

        var loginId = Guid.NewGuid();
        await factory.Db.Insertable(new LoginAuditEntry
        {
            Id = loginId, Login = $"client-query-{loginId:N}@example.test", Result = "failure", Reason = "test",
            ClientIp = "203.0.113.42", ClientType = "app", ClientPlatform = "ios", DeviceInfo = "iPhone - iOS 17.6"
        }).ExecuteCommandAsync();
        using var logins = await client.GetAsync("/api/v1/admin/logs/login?query=iOS&page=1&pageSize=1000");
        Assert.Equal(HttpStatusCode.OK, logins.StatusCode);
        var loginPage = await logins.Content.ReadFromJsonAsync<PageResult<LoginAuditItem>>();
        Assert.NotNull(loginPage);
        var login = Assert.Single(loginPage.Items, entry => entry.Id == loginId);
        Assert.Equal("ios", login.ClientPlatform);
        Assert.Equal("iPhone - iOS 17.6", login.DeviceInfo);

        var legacy = new LoginAuditEntry
        {
            Login = $"client-legacy-{Guid.NewGuid():N}@example.test", Result = "failure", Reason = "test",
            ClientIp = "203.0.113.42", ClientType = "app", DeviceInfo = "legacy device"
        };
        await factory.Db.Insertable(legacy).ExecuteCommandAsync();
        using var legacyResponse = await client.GetAsync($"/api/v1/admin/logs/login?query={legacy.Login}&page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, legacyResponse.StatusCode);
        var legacyPage = await legacyResponse.Content.ReadFromJsonAsync<PageResult<LoginAuditItem>>();
        Assert.NotNull(legacyPage);
        Assert.Null(Assert.Single(legacyPage.Items).ClientPlatform);
    }
}
