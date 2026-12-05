using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ShineMusic.Model.Contracts;
using ShineMusic.Model.Entities;
using ShineMusic.Repository.Data;
using ShineMusic.Service;
using ShineMusic.Tests.Infrastructure;
using Xunit;

namespace ShineMusic.Tests.Integration;

[Collection(L3aCollection.Name)]
public sealed class PublicIpv4AuditIntegrationTests(SessionRevocationFactory factory) : IClassFixture<SessionRevocationFactory>
{
    [Theory]
    [InlineData("100.110.31.122", "192.168.1.20", "192.168.1.20", "共享地址 100.110.31.122")]
    [InlineData("192.168.1.21", "192.168.1.20", "192.168.1.20", "内网 192.168.1.21")]
    [InlineData("::ffff:192.168.1.21", "192.168.1.20", "192.168.1.20", "内网 192.168.1.21")]
    [InlineData("100.110.31.122", "100.110.31.123", null, "共享地址 100.110.31.122")]
    [InlineData("100.110.31.122", "192.168.1.020", null, "共享地址 100.110.31.122")]
    [InlineData("100.110.31.122", null, null, "共享地址 100.110.31.122")]
    [InlineData("192.168.1.21", null, null, "内网 192.168.1.21")]
    public async Task Login_audit_can_store_public_local_and_source_addresses_together(
        string source, string? localReport, string? expectedLocal, string expectedSource)
    {
        using var client = factory.CreateClient();
        var login = $"local-ip-{Guid.NewGuid():N}@example.test";
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { email = login, password = "" })));
        var result = await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(source);
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = "/api/v1/auth/login";
            context.Request.Host = new HostString("localhost");
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = body;
            context.Request.Headers["X-Client-Public-IPv4"] = "117.185.162.50";
            if (localReport is not null) context.Request.Headers["X-Client-Local-IPv4"] = localReport;
        });

        Assert.Equal(StatusCodes.Status400BadRequest, result.Response.StatusCode);
        var audit = await factory.Db.Queryable<LoginAuditEntry>().Where(entry => entry.Login == login).SingleAsync();
        Assert.Equal("117.185.162.50", audit.PublicIpv4);
        Assert.Equal(expectedLocal, audit.LocalIpv4);
        Assert.Equal(expectedLocal is null ? Array.Empty<string>() : new[] { expectedLocal },
            JsonSerializer.Deserialize<string[]>(audit.LocalIpv4sJson!));
        Assert.Equal(expectedSource, audit.ClientIp);
    }

    [Theory]
    [InlineData("100.110.31.122", "117.185.162.50", "117.185.162.50", "共享地址 100.110.31.122")]
    [InlineData("2606:4700:4700::1111", "117.185.162.50", "117.185.162.50", "2606:4700:4700::1111")]
    [InlineData("117.185.162.50", "183.179.231.71", "117.185.162.50", "117.185.162.50")]
    [InlineData("100.110.31.122", "192.168.1.2", null, "共享地址 100.110.31.122")]
    [InlineData("100.110.31.122", null, null, "共享地址 100.110.31.122")]
    public async Task Login_audit_persists_public_ipv4_without_replacing_the_request_source(
        string source, string? reported, string? expected, string expectedSource)
    {
        using var client = factory.CreateClient(); // Ensure the production pipeline is initialized.
        var login = $"public-ip-{Guid.NewGuid():N}@example.test";
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { email = login, password = "" })));
        var result = await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(source);
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = "/api/v1/auth/login";
            context.Request.Host = new HostString("localhost");
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
            context.Request.Body = body;
            if (reported is not null) context.Request.Headers["X-Client-Public-IPv4"] = reported;
        });

        Assert.Equal(StatusCodes.Status400BadRequest, result.Response.StatusCode);
        var audit = await factory.Db.Queryable<LoginAuditEntry>().Where(entry => entry.Login == login).SingleAsync();
        Assert.Equal(expected, audit.PublicIpv4);
        Assert.Equal(expectedSource, audit.ClientIp);
    }

    [Fact]
    public async Task Both_audit_endpoints_search_and_return_saved_public_and_source_addresses()
    {
        var admin = await factory.CreateUserAsync($"public-ip-admin-{Guid.NewGuid():N}@example.test", "Admin-Password-123!");
        await factory.AddRoleAsync(admin.Id, RoleNames.Admin);
        var session = factory.AddSession(admin, [RoleNames.Admin]);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", admin.Id.ToString())], "Test"))
        };
        context.Connection.RemoteIpAddress = IPAddress.Parse("100.110.31.122");
        context.Request.Headers["X-Client-Public-IPv4"] = "117.185.162.50";
        context.Request.Headers["X-Client-Local-IPv4"] = "192.168.1.20";
        var resourceId = Guid.NewGuid();
        AdminAudit.Add(context, factory.Db, "public_ip_test.inspected", "public_ip_test", resourceId);
        var saved = await factory.Db.Queryable<AdminAuditEntry>()
            .Where(entry => entry.ResourceId == resourceId.ToString()).SingleAsync();
        Assert.Equal("117.185.162.50", saved.PublicIpv4);
        Assert.Equal("192.168.1.20", saved.LocalIpv4);
        Assert.Equal("共享地址 100.110.31.122", saved.ClientIp);
        foreach (var keyword in new[] { "117.185.162.50", "192.168.1.20", "100.110.31.122" })
        {
            using var response = await client.GetAsync($"/api/v1/admin/logs/operations?query={keyword}&pageSize=1000");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadFromJsonAsync<PageResult<OperationAuditItem>>();
            var item = Assert.Single(Assert.IsType<PageResult<OperationAuditItem>>(page).Items, row => row.Id == saved.Id);
            Assert.Equal(saved.PublicIpv4, item.PublicIpv4);
            Assert.Equal(saved.LocalIpv4, item.LocalIpv4);
            Assert.Equal(saved.ClientIp, item.Ip);
            Assert.Equal(new[] { "192.168.1.20" }, item.LocalIpv4s);
        }

        var login = new LoginAuditEntry
        {
            Login = $"public-ip-search-{Guid.NewGuid():N}@example.test", Result = "failure", Reason = "test",
            ClientIp = "共享地址 100.110.31.122", PublicIpv4 = "117.185.162.50", LocalIpv4 = "192.168.1.20"
        };
        await factory.Db.Insertable(login).ExecuteCommandAsync();
        foreach (var keyword in new[] { "117.185.162.50", "192.168.1.20", "100.110.31.122" })
        {
            using var response = await client.GetAsync($"/api/v1/admin/logs/login?query={keyword}&pageSize=1000");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await response.Content.ReadFromJsonAsync<PageResult<LoginAuditItem>>();
            var item = Assert.Single(Assert.IsType<PageResult<LoginAuditItem>>(page).Items, row => row.Id == login.Id);
            Assert.Equal(login.PublicIpv4, item.PublicIpv4);
            Assert.Equal(login.LocalIpv4, item.LocalIpv4);
            Assert.Equal(new[] { "192.168.1.20" }, item.LocalIpv4s);
            Assert.Equal(login.ClientIp, item.Ip);
        }

        var legacy = new LoginAuditEntry
        {
            Login = $"public-ip-legacy-{Guid.NewGuid():N}@example.test", Result = "failure", Reason = "test",
            ClientIp = "共享地址 100.110.31.122"
        };
        await factory.Db.Insertable(legacy).ExecuteCommandAsync();
        using var legacyResponse = await client.GetAsync($"/api/v1/admin/logs/login?query={legacy.Login}");
        var legacyPage = await legacyResponse.Content.ReadFromJsonAsync<PageResult<LoginAuditItem>>();
        Assert.Null(Assert.Single(Assert.IsType<PageResult<LoginAuditItem>>(legacyPage).Items).PublicIpv4);
        Assert.Null(Assert.Single(legacyPage.Items).LocalIpv4);
        var legacyItem = Assert.Single(legacyPage.Items);
        Assert.Empty(legacyItem.LocalIpv4s);
        Assert.Null(legacyItem.DirectIp);
        Assert.Null(legacyItem.DirectIpStatus);
        Assert.Null(legacyItem.DirectIpCheckedAtUtc);
        Assert.Null(legacyItem.DirectIpReason);
        Assert.Null(legacyItem.LocalIpv4Status);
        Assert.Null(legacyItem.LocalIpv4CheckedAtUtc);
        Assert.Null(legacyItem.LocalIpv4Reason);
        Assert.Null(legacyItem.LocalIpv4Source);
        foreach (var single in new string?[] { "172.20.1.2", null })
        {
            var legacyOperation = new AdminAuditEntry
            {
                Action = "legacy.local", ResourceType = "legacy", ResourceId = Guid.NewGuid().ToString(),
                TraceId = "legacy", LocalIpv4 = single, LocalIpv4sJson = null
            };
            await factory.Db.Insertable(legacyOperation).ExecuteCommandAsync();
            var operationPage = await client.GetFromJsonAsync<PageResult<OperationAuditItem>>(
                $"/api/v1/admin/logs/operations?query={legacyOperation.ResourceId}");
            var operationItem = Assert.Single(operationPage!.Items);
            Assert.Equal(single is null ? Array.Empty<string>() : new[] { single }, operationItem.LocalIpv4s);
        }
    }

    [Fact]
    public void Existing_audit_tables_gain_nullable_ipv4_columns_without_changing_saved_source_addresses()
    {
        using var database = new PostgresTestDatabase();
        using var db = database.CreateClient();
        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);
        var login = new LoginAuditEntry { Login = "legacy-ip", Result = "failure", Reason = "test", ClientIp = "共享地址 100.110.31.122" };
        db.Insertable(login).ExecuteCommand();
        var operation = new AdminAuditEntry
        {
            Action = "legacy.test", ResourceType = "legacy", ResourceId = "legacy", TraceId = "legacy",
            ClientIp = "共享地址 100.110.31.122"
        };
        db.Insertable(operation).ExecuteCommand();
        db.Ado.ExecuteCommand("ALTER TABLE login_audit_entries DROP COLUMN public_ipv4");
        db.Ado.ExecuteCommand("ALTER TABLE admin_audit_entries DROP COLUMN public_ipv4");
        db.Ado.ExecuteCommand("ALTER TABLE login_audit_entries DROP COLUMN local_ipv4");
        db.Ado.ExecuteCommand("ALTER TABLE admin_audit_entries DROP COLUMN local_ipv4");
        var networkColumns = new[] { "direct_ip", "direct_ip_status", "direct_ip_checked_at_utc", "direct_ip_reason",
            "local_ipv4s_json",
            "local_ipv4_status", "local_ipv4_checked_at_utc", "local_ipv4_reason", "local_ipv4_source" };
        foreach (var table in new[] { "login_audit_entries", "admin_audit_entries" })
            foreach (var column in networkColumns)
                db.Ado.ExecuteCommand($"ALTER TABLE {table} DROP COLUMN {column}");

        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);
        SqlSugarSchemaBootstrap.Initialize(db, NullLogger.Instance);

        var saved = db.Queryable<LoginAuditEntry>().InSingle(login.Id);
        Assert.Equal(login.ClientIp, saved.ClientIp);
        Assert.Null(saved.PublicIpv4);
        Assert.Null(saved.LocalIpv4);
        Assert.Null(saved.LocalIpv4sJson);
        var savedOperation = db.Queryable<AdminAuditEntry>().InSingle(operation.Id);
        Assert.Equal(operation.ClientIp, savedOperation.ClientIp);
        Assert.Null(savedOperation.PublicIpv4);
        Assert.Null(savedOperation.LocalIpv4);
        Assert.Null(savedOperation.LocalIpv4sJson);
        Assert.Null(saved.DirectIpStatus);
        Assert.Null(saved.DirectIp);
        Assert.Null(saved.DirectIpCheckedAtUtc);
        Assert.Null(saved.LocalIpv4Status);
        Assert.Null(savedOperation.DirectIpStatus);
        Assert.Null(savedOperation.DirectIp);
        Assert.Null(savedOperation.LocalIpv4Status);
        foreach (var table in new[] { "login_audit_entries", "admin_audit_entries" })
        {
            foreach (var name in networkColumns)
            {
                var column = Assert.Single(db.DbMaintenance.GetColumnInfosByTableName(table, false), info => info.DbColumnName == name);
                Assert.True(column.IsNullable);
                if (name == "local_ipv4s_json") Assert.Equal("text", column.DataType);
            }
            foreach (var name in new[] { "public_ipv4", "local_ipv4" })
            {
                var column = Assert.Single(db.DbMaintenance.GetColumnInfosByTableName(table, false), info => info.DbColumnName == name);
                Assert.True(column.IsNullable);
                Assert.Equal(15, column.Length);
            }
        }
    }
}
