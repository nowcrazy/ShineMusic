using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ShineMusic.Common;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Service;
using ShineMusic.Tests.Infrastructure;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(L3aCollection.Name)]
public sealed class ClientNetworkAuditIntegrationTests(SessionRevocationFactory factory) : IClassFixture<SessionRevocationFactory>
{
    [Theory]
    [InlineData("valid", "success", null, "success", null, "192.168.1.20")]
    [InlineData("missing", "failed", "invalid_token", "success", null, "192.168.1.20")]
    [InlineData("expired", "failed", "invalid_token", "success", null, "192.168.1.20")]
    [InlineData("tampered", "failed", "invalid_token", "success", null, "192.168.1.20")]
    [InlineData("network_changed", "failed", "network_changed", "success", null, "192.168.1.20")]
    [InlineData("address_not_exposed", "success", null, "unavailable", "address_not_exposed", null)]
    [InlineData("client_reported", "success", null, "success", null, "192.168.1.20")]
    [InlineData("invalid_reported", "failed", "invalid_ip", "success", null, "192.168.1.20")]
    public async Task Both_audits_persist_and_return_independent_network_metadata(
        string tokenMode, string expectedStatus, string? expectedReason,
        string expectedLocalStatus, string? expectedLocalReason, string? expectedLocalIpv4)
    {
        using var client = factory.CreateClient();
        var admin = await factory.CreateUserAsync($"network-admin-{Guid.NewGuid():N}@example.test", "Admin-Password-123!");
        await factory.AddRoleAsync(admin.Id, RoleNames.Admin);
        var session = factory.AddSession(admin, [RoleNames.Admin]);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        var tokens = factory.Services.GetRequiredService<ClientNetworkProbeTokens>();
        var token = tokenMode switch
        {
            "missing" or "network_changed" or "client_reported" or "invalid_reported" => null,
            "expired" => new ClientNetworkProbeTokens(factory.Services.GetRequiredService<IDataProtectionProvider>(),
                new NetworkTestClock(DateTimeOffset.UtcNow.AddMinutes(-3))).Issue(IPAddress.Parse("2606:4700:4700::1111")),
            "tampered" => "tampered-token",
            _ => tokens.Issue(IPAddress.Parse("2606:4700:4700::1111"))
        };
        DateTime? serverAt = null;
        if (tokenMode is "valid" or "address_not_exposed") Assert.True(tokens.TryRead(token, out _, out serverAt));
        var reportedAt = DateTime.UtcNow.AddSeconds(-1);
        var localAt = reportedAt;
        var headers = new Dictionary<string, string>
        {
            ["X-Client-Direct-IP-Status"] = tokenMode == "network_changed" ? "failed" : "success",
            ["X-Client-Direct-IP-Checked-At"] = tokenMode is "client_reported" or "invalid_reported" ? reportedAt.ToString("O") : "2099-01-01T00:00:00Z",
            ["X-Client-Direct-IP-Reason"] = tokenMode == "network_changed" ? "network_changed" : "network_error",
            ["X-Client-Public-IPv4"] = "117.185.162.50",
            ["X-Client-Local-IP-Status"] = expectedLocalStatus,
            ["X-Client-Local-IP-Checked-At"] = localAt.ToString("O"),
            ["X-Client-Local-IP-Reason"] = expectedLocalReason ?? "network_error",
            ["X-Client-Local-IP-Source"] = tokenMode == "address_not_exposed" ? "webrtc" : "android_interface"
        };
        if (expectedLocalIpv4 is not null) headers["X-Client-Local-IPv4"] = expectedLocalIpv4;
        headers["X-Client-Local-IPv4s"] = "192.168.1.20,10.22.33.44,192.168.1.20";
        var expectedLocals = expectedLocalStatus == "success" ? new[] { "192.168.1.20", "10.22.33.44" } : Array.Empty<string>();
        if (tokenMode == "client_reported") headers["X-Client-Direct-IP"] = "138.19.245.253";
        if (tokenMode == "invalid_reported") headers["X-Client-Direct-IP"] = "192.168.1.20";
        if (token is not null) headers["X-Client-Direct-IP-Token"] = token;
        var loginName = $"network-login-{Guid.NewGuid():N}@example.test";
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { email = loginName, password = "" })));
        var response = await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.10.1");
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = "/api/v1/auth/login";
            context.Request.Host = new HostString("localhost");
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = body;
            foreach (var (key, value) in headers) context.Request.Headers[key] = value;
        });
        Assert.Equal(StatusCodes.Status400BadRequest, response.Response.StatusCode);
        var login = await factory.Db.Queryable<LoginAuditEntry>().Where(e => e.Login == loginName).SingleAsync();
        Assert.Equal("内网 192.168.10.1", login.ClientIp);
        Assert.Equal("117.185.162.50", login.PublicIpv4);
        var expectedDirectIp = tokenMode switch
        {
            "client_reported" => "138.19.245.253",
            "valid" or "address_not_exposed" => "2606:4700:4700::1111",
            _ => null
        };
        DateTime? expectedDirectAt = tokenMode == "client_reported" ? reportedAt : serverAt;
        Assert.Equal(expectedDirectIp, login.DirectIp);
        Assert.Equal(expectedStatus, login.DirectIpStatus);
        Assert.Equal(expectedReason, login.DirectIpReason);
        Assert.Equal(expectedDirectAt?.Ticks / 10, login.DirectIpCheckedAtUtc?.Ticks / 10);
        Assert.Equal(expectedLocalIpv4, login.LocalIpv4);
        Assert.Equal(expectedLocals, JsonSerializer.Deserialize<string[]>(login.LocalIpv4sJson!));
        Assert.Equal(expectedLocalStatus, login.LocalIpv4Status);
        Assert.Equal(localAt.Ticks / 10, login.LocalIpv4CheckedAtUtc!.Value.Ticks / 10);
        Assert.Equal(tokenMode == "address_not_exposed" ? "webrtc" : "android_interface", login.LocalIpv4Source);
        Assert.Equal(expectedLocalReason, login.LocalIpv4Reason);

        var operationContext = new DefaultHttpContext
        {
            RequestServices = factory.Services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", admin.Id.ToString())], "Test"))
        };
        operationContext.Connection.RemoteIpAddress = IPAddress.Parse("192.168.10.1");
        foreach (var (key, value) in headers) operationContext.Request.Headers[key] = value;
        var resourceId = Guid.NewGuid();
        AdminAudit.Add(operationContext, factory.Db, "network_test.inspected", "network_test", resourceId);
        var operation = await factory.Db.Queryable<AdminAuditEntry>().Where(e => e.ResourceId == resourceId.ToString()).SingleAsync();
        Assert.Equal(login.DirectIp, operation.DirectIp);
        Assert.Equal(login.DirectIpStatus, operation.DirectIpStatus);
        Assert.Equal(login.DirectIpCheckedAtUtc, operation.DirectIpCheckedAtUtc);
        Assert.Equal(login.DirectIpReason, operation.DirectIpReason);
        Assert.Equal(login.LocalIpv4, operation.LocalIpv4);
        Assert.Equal(login.LocalIpv4sJson, operation.LocalIpv4sJson);
        Assert.Equal(login.LocalIpv4Status, operation.LocalIpv4Status);
        Assert.Equal(login.LocalIpv4CheckedAtUtc, operation.LocalIpv4CheckedAtUtc);
        Assert.Equal(login.LocalIpv4Reason, operation.LocalIpv4Reason);
        Assert.Equal(login.LocalIpv4Source, operation.LocalIpv4Source);
        Assert.Equal(login.ClientIp, operation.ClientIp);

        var loginSearch = login.DirectIp ?? loginName;
        var loginPage = await client.GetFromJsonAsync<PageResult<LoginAuditItem>>(
            $"/api/v1/admin/logs/login?query={Uri.EscapeDataString(loginSearch)}&pageSize=1000");
        var loginItem = Assert.Single(Assert.IsType<PageResult<LoginAuditItem>>(loginPage).Items, e => e.Id == login.Id);
        Assert.Equal(login.DirectIp, loginItem.DirectIp);
        Assert.Equal(login.DirectIpStatus, loginItem.DirectIpStatus);
        Assert.Equal(login.DirectIpCheckedAtUtc, loginItem.DirectIpCheckedAtUtc);
        Assert.Equal(login.DirectIpReason, loginItem.DirectIpReason);
        Assert.Equal(login.LocalIpv4, loginItem.LocalIpv4);
        Assert.Equal(expectedLocals, loginItem.LocalIpv4s);
        Assert.Equal(login.LocalIpv4Status, loginItem.LocalIpv4Status);
        Assert.Equal(login.LocalIpv4CheckedAtUtc, loginItem.LocalIpv4CheckedAtUtc);
        Assert.Equal(login.LocalIpv4Reason, loginItem.LocalIpv4Reason);
        Assert.Equal(login.LocalIpv4Source, loginItem.LocalIpv4Source);
        var operationSearch = operation.DirectIp ?? resourceId.ToString();
        var operationPage = await client.GetFromJsonAsync<PageResult<OperationAuditItem>>(
            $"/api/v1/admin/logs/operations?query={Uri.EscapeDataString(operationSearch)}&pageSize=1000");
        var operationItem = Assert.Single(Assert.IsType<PageResult<OperationAuditItem>>(operationPage).Items, e => e.Id == operation.Id);
        Assert.Equal(operation.DirectIp, operationItem.DirectIp);
        Assert.Equal(operation.DirectIpStatus, operationItem.DirectIpStatus);
        Assert.Equal(operation.DirectIpCheckedAtUtc, operationItem.DirectIpCheckedAtUtc);
        Assert.Equal(operation.DirectIpReason, operationItem.DirectIpReason);
        Assert.Equal(operation.LocalIpv4, operationItem.LocalIpv4);
        Assert.Equal(expectedLocals, operationItem.LocalIpv4s);
        Assert.Equal(operation.LocalIpv4Status, operationItem.LocalIpv4Status);
        Assert.Equal(operation.LocalIpv4CheckedAtUtc, operationItem.LocalIpv4CheckedAtUtc);
        Assert.Equal(operation.LocalIpv4Reason, operationItem.LocalIpv4Reason);
        Assert.Equal(operation.LocalIpv4Source, operationItem.LocalIpv4Source);
        if (expectedLocals.Length > 1)
        {
            var candidateLoginPage = await client.GetFromJsonAsync<PageResult<LoginAuditItem>>(
                $"/api/v1/admin/logs/login?query={expectedLocals[1]}&pageSize=1000");
            Assert.Equal(expectedLocals, Assert.Single(candidateLoginPage!.Items, e => e.Id == login.Id).LocalIpv4s);
            var candidateOperationPage = await client.GetFromJsonAsync<PageResult<OperationAuditItem>>(
                $"/api/v1/admin/logs/operations?query={expectedLocals[1]}&pageSize=1000");
            Assert.Equal(expectedLocals, Assert.Single(candidateOperationPage!.Items, e => e.Id == operation.Id).LocalIpv4s);
        }
    }

    [Theory]
    [InlineData("10.3.4.5,192.168.2.6,10.3.4.5", null, null, "10.3.4.5|192.168.2.6", "success")]
    [InlineData("10.3.4.5,192.168.2.6", "172.16.1.2", "success", "10.3.4.5|192.168.2.6", "success")]
    [InlineData("10.3.4.5,100.64.0.1", "172.16.1.2", null, "172.16.1.2", "success")]
    [InlineData("10.3.4.5,100.64.0.1", null, "success", "", "failed")]
    [InlineData("10.3.4.5,192.168.2.6", "172.16.1.2", "failed", "", "failed")]
    public async Task List_protocol_flows_through_login_and_operation_audits(
        string list, string? legacyAddress, string? status, string expected, string expectedStatus)
    {
        using var client = factory.CreateClient();
        var admin = await factory.CreateUserAsync($"local-list-admin-{Guid.NewGuid():N}@example.test", "Admin-Password-123!");
        await factory.AddRoleAsync(admin.Id, RoleNames.Admin);
        var session = factory.AddSession(admin, [RoleNames.Admin]);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        var loginName = $"local-list-login-{Guid.NewGuid():N}@example.test";
        var headers = new Dictionary<string, string> { ["X-Client-Local-IPv4s"] = list };
        if (legacyAddress is not null) headers["X-Client-Local-IPv4"] = legacyAddress;
        if (status is not null) headers["X-Client-Local-IP-Status"] = status;
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { email = loginName, password = "" })));
        var response = await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("100.110.31.122");
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = "/api/v1/auth/login";
            context.Request.Host = new HostString("localhost");
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = body;
            foreach (var (key, value) in headers) context.Request.Headers[key] = value;
        });
        Assert.Equal(StatusCodes.Status400BadRequest, response.Response.StatusCode);
        var operationContext = new DefaultHttpContext
        {
            RequestServices = factory.Services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", admin.Id.ToString())], "Test"))
        };
        operationContext.Connection.RemoteIpAddress = IPAddress.Parse("100.110.31.122");
        foreach (var (key, value) in headers) operationContext.Request.Headers[key] = value;
        var resource = Guid.NewGuid();
        AdminAudit.Add(operationContext, factory.Db, "local_list.inspected", "local_list", resource);
        var login = await factory.Db.Queryable<LoginAuditEntry>().Where(e => e.Login == loginName).SingleAsync();
        var operation = await factory.Db.Queryable<AdminAuditEntry>().Where(e => e.ResourceId == resource.ToString()).SingleAsync();
        var expectedList = expected.Length == 0 ? Array.Empty<string>() : expected.Split('|');
        Assert.Equal(expectedList, JsonSerializer.Deserialize<string[]>(login.LocalIpv4sJson!));
        Assert.Equal(login.LocalIpv4sJson, operation.LocalIpv4sJson);
        Assert.Equal(expectedList.FirstOrDefault(), login.LocalIpv4);
        Assert.Equal(login.LocalIpv4, operation.LocalIpv4);
        Assert.Equal(expectedStatus, login.LocalIpv4Status);
        Assert.Equal(expectedStatus, operation.LocalIpv4Status);
        Assert.Equal("共享地址 100.110.31.122", login.ClientIp);
        Assert.Equal(login.ClientIp, operation.ClientIp);
        var loginPage = await client.GetFromJsonAsync<PageResult<LoginAuditItem>>(
            $"/api/v1/admin/logs/login?query={loginName}");
        var loginItem = Assert.Single(loginPage!.Items);
        Assert.Equal(expectedList, loginItem.LocalIpv4s);
        Assert.Equal(expectedList.FirstOrDefault(), loginItem.LocalIpv4);
        var operationPage = await client.GetFromJsonAsync<PageResult<OperationAuditItem>>(
            $"/api/v1/admin/logs/operations?query={resource}");
        var operationItem = Assert.Single(operationPage!.Items);
        Assert.Equal(expectedList, operationItem.LocalIpv4s);
        Assert.Equal(expectedList.FirstOrDefault(), operationItem.LocalIpv4);
    }

}
