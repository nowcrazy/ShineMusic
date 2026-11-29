using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using ShineMusic.Api.Extensions;
using ShineMusic.Common;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class PublicIpv4Tests
{
    [Theory]
    [InlineData("117.185.162.50")]
    [InlineData("::ffff:117.185.162.50")]
    public void Public_request_source_takes_precedence_over_reported_address(string source)
    {
        var context = Request(source, "183.179.231.71");

        Assert.Equal("117.185.162.50", ClientIp.ResolvePublicIpv4(context));
        Assert.Equal(IPAddress.Parse(source), context.Connection.RemoteIpAddress);
        Assert.Equal("117.185.162.50", ClientInfo.ResolveIp(context));
    }

    [Theory]
    [InlineData("100.110.31.122", "共享地址 100.110.31.122")]
    [InlineData("192.168.1.2", "内网 192.168.1.2")]
    [InlineData("127.0.0.1", "本机")]
    [InlineData("2606:4700:4700::1111", "2606:4700:4700::1111")]
    [InlineData(null, "-")]
    public void Reported_ipv4_is_separate_from_the_unchanged_request_source(string? source, string expectedSource)
    {
        var context = Request(source, "117.185.162.50");
        var original = context.Connection.RemoteIpAddress;

        Assert.Equal("117.185.162.50", ClientIp.ResolvePublicIpv4(context));
        Assert.Equal(expectedSource, ClientInfo.ResolveIp(context));
        Assert.Equal(original, context.Connection.RemoteIpAddress);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 117.185.162.50")]
    [InlineData("117.185.162.50 ")]
    [InlineData("117.185.162.50:443")]
    [InlineData("117.185.162.50, 183.179.231.71")]
    [InlineData("https://117.185.162.50")]
    [InlineData("117.185.162")]
    [InlineData("117.185.162.050")]
    [InlineData("0x75.185.162.50")]
    [InlineData("1975091762")]
    [InlineData("256.185.162.50")]
    [InlineData("::ffff:117.185.162.50")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("0.1.2.3")]
    [InlineData("10.20.30.40")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.1.2")]
    [InlineData("172.16.1.2")]
    [InlineData("172.31.255.254")]
    [InlineData("192.0.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("192.168.1.2")]
    [InlineData("198.18.0.1")]
    [InlineData("198.19.255.254")]
    [InlineData("198.51.100.27")]
    [InlineData("203.0.113.42")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.254")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    public void Noncanonical_nonpublic_or_non_ipv4_reports_are_ignored(string reported)
    {
        var context = Request("100.110.31.122", reported);

        Assert.Null(ClientIp.ResolvePublicIpv4(context));
        Assert.Equal("共享地址 100.110.31.122", ClientInfo.ResolveIp(context));
    }

    [Theory]
    [InlineData("100.63.255.254")]
    [InlineData("100.128.0.1")]
    [InlineData("172.15.255.254")]
    [InlineData("172.32.0.1")]
    public void Public_ranges_adjacent_to_private_and_shared_ranges_remain_usable(string reported)
    {
        Assert.Equal(reported, ClientIp.ResolvePublicIpv4(Request("100.110.31.122", reported)));
    }

    [Fact]
    public void Missing_or_multiple_report_values_are_ignored()
    {
        var context = Request("100.110.31.122", null);
        Assert.Null(ClientIp.ResolvePublicIpv4(context));

        context.Request.Headers["X-Client-Public-IPv4"] = new StringValues(["117.185.162.50", "183.179.231.71"]);
        Assert.Null(ClientIp.ResolvePublicIpv4(context));
    }

    [Fact]
    public async Task Changing_reported_public_and_local_ipv4_cannot_reset_the_source_ip_rate_limit()
    {
        using var host = await new HostBuilder().ConfigureWebHost(builder => builder.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddShineMusicCrossCutting(new ConfigurationBuilder().Build());
            })
            .Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers["X-Test-Source"].ToString());
                    return next(context);
                });
                app.UseRouting();
                app.UseRateLimiter();
                app.UseEndpoints(endpoints => endpoints.MapGet("/test-limit", (HttpContext context) =>
                    ClientIp.ResolvePublicIpv4(context) ?? "missing").RequireRateLimiting("play-events"));
            })).StartAsync();
        using var client = host.GetTestClient();
        for (var index = 1; index <= 121; index++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/test-limit");
            request.Headers.Add("X-Test-Source", "100.110.31.122");
            request.Headers.Add("X-Client-Public-IPv4", $"8.8.8.{index}");
            request.Headers.Add("X-Client-Local-IPv4", $"192.168.1.{index}");
            using var response = await client.SendAsync(request);
            Assert.Equal(index <= 120 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        using var differentSource = new HttpRequestMessage(HttpMethod.Get, "/test-limit");
        differentSource.Headers.Add("X-Test-Source", "100.110.31.123");
        differentSource.Headers.Add("X-Client-Public-IPv4", "8.8.8.121");
        differentSource.Headers.Add("X-Client-Local-IPv4", "192.168.1.121");
        using var differentResponse = await client.SendAsync(differentSource);
        Assert.Equal(HttpStatusCode.OK, differentResponse.StatusCode);
    }

    private static DefaultHttpContext Request(string? source, string? reported)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = source is null ? null : IPAddress.Parse(source);
        if (reported is not null) context.Request.Headers["X-Client-Public-IPv4"] = reported;
        return context;
    }
}
