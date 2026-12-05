using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ShineMusic.Api.Controllers;
using ShineMusic.Api.Extensions;
using ShineMusic.Common;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class ClientNetworkProbeEndpointTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task Disabled_or_missing_configuration_never_issues_a_token(string? enabled)
    {
        using var host = await Start(enabled);
        using var client = host.GetTestClient();
        using var response = await client.GetAsync("/api/client-network/probe");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("token", await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData("8.8.8.8", "8.8.8.8")]
    [InlineData("::ffff:8.8.8.8", "8.8.8.8")]
    [InlineData("2606:4700:4700::1111", "2606:4700:4700::1111")]
    public async Task Anonymous_probe_returns_only_protected_token_for_the_middleware_verified_source(string ip, string expected)
    {
        using var host = await Start("true");
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/client-network/probe");
        request.Headers.Add("X-Test-Peer", "127.0.0.1");
        request.Headers.Add("X-Forwarded-For", ip);
        request.Headers.Add("Cookie", "secret=must-not-echo");
        request.Headers.Add("X-Client-Public-IPv4", "1.1.1.1");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(body.EnumerateObject());
        var token = body.GetProperty("token").GetString();
        Assert.DoesNotContain("must-not-echo", token!);
        Assert.True(host.Services.GetRequiredService<ClientNetworkProbeTokens>().TryRead(token, out var actual, out var timestamp));
        Assert.Equal(expected, actual);
        Assert.NotNull(timestamp);
    }

    [Fact]
    public async Task Untrusted_forwarding_and_client_address_headers_do_not_override_the_peer()
    {
        using var host = await Start("true");
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/client-network/probe");
        request.Headers.Add("X-Test-Peer", "8.8.8.8");
        request.Headers.Add("X-Forwarded-For", "1.1.1.1");
        request.Headers.Add("X-Client-Public-IPv4", "1.0.0.1");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(host.Services.GetRequiredService<ClientNetworkProbeTokens>().TryRead(body.GetProperty("token").GetString(), out var ip, out _));
        Assert.Equal("8.8.8.8", ip);
    }

    [Fact]
    public async Task Private_source_cannot_obtain_a_token_using_a_public_report()
    {
        using var host = await Start("true");
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/client-network/probe");
        request.Headers.Add("X-Test-Peer", "192.168.1.2");
        request.Headers.Add("X-Client-Public-IPv4", "8.8.8.8");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("token", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Probe_is_limited_by_source_even_when_reports_change()
    {
        using var host = await Start("true");
        using var client = host.GetTestClient();
        for (var index = 1; index <= 31; index++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/client-network/probe");
            request.Headers.Add("X-Client-Public-IPv4", $"1.1.1.{index}");
            using var response = await client.SendAsync(request);
            Assert.Equal(index <= 30 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, response.StatusCode);
        }
    }

    [Fact]
    public async Task Probe_uses_existing_origin_allowlist_without_credentials()
    {
        using var host = await Start("true");
        using var client = host.GetTestClient();
        foreach (var origin in new[] { "https://music.example", "https://untrusted.example" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/client-network/probe");
            request.Headers.Add("Origin", origin);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(origin == "https://music.example", response.Headers.Contains("Access-Control-Allow-Origin"));
            Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        }
    }

    private static Task<IHost> Start(string? enabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ClientNetworkProbe:Enabled"] = enabled, ["Cors:AllowedOrigins:0"] = "https://music.example" }).Build();
        return new HostBuilder().ConfigureWebHost(builder => builder.UseTestServer()
            .ConfigureServices((webContext, services) =>
            {
                services.AddSingleton<IConfiguration>(configuration);
                services.AddShineMusicCrossCutting(configuration);
                services.AddShineMusicCors(configuration, webContext.HostingEnvironment);
                services.AddControllers().AddApplicationPart(typeof(ClientNetworkController).Assembly)
                    .ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new ProbeControllerFeatureProvider()));
            })
            .Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Parse(
                        context.Request.Headers["X-Test-Peer"].FirstOrDefault() ?? "8.8.8.8");
                    return next(context);
                });
                app.UseForwardedHeaders();
                app.UseRouting();
                app.UseCors("Client");
                app.UseRateLimiter();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).StartAsync();
    }

    // This host supplies only the probe's services. Do not discover unrelated API controllers,
    // whose service parameters require the full application's dependency registrations.
    private sealed class ProbeControllerFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.Where(type => type.AsType() != typeof(ClientNetworkController)).ToArray())
                feature.Controllers.Remove(controller);
        }
    }
}
