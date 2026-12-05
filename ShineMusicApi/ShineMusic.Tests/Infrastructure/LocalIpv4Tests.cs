using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using ShineMusic.Common;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class LocalIpv4Tests
{
    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20")]
    [InlineData("::ffff:192.168.1.20", "192.168.1.20")]
    [InlineData("10.20.30.40", "10.20.30.40")]
    [InlineData("172.16.1.2", "172.16.1.2")]
    [InlineData("172.31.255.254", "172.31.255.254")]
    public void Private_request_source_does_not_replace_the_client_report(string source, string expected)
    {
        var context = Request(source, "192.168.1.99");
        Assert.Equal("192.168.1.99", ClientIp.ResolveLocalIpv4(context));
        Assert.Equal(IPAddress.Parse(source), context.Connection.RemoteIpAddress);
        Assert.Equal($"内网 {expected}", ClientInfo.ResolveIp(context));
    }

    [Theory]
    [InlineData("100.110.31.122", "共享地址 100.110.31.122")]
    [InlineData("117.185.162.50", "117.185.162.50")]
    [InlineData("2606:4700:4700::1111", "2606:4700:4700::1111")]
    [InlineData("fd12:3456::1", "内网 fd12:3456::1")]
    [InlineData("127.0.0.1", "本机")]
    [InlineData(null, "-")]
    public void Local_report_coexists_with_public_ipv4_and_the_original_request_source(string? source, string expectedSource)
    {
        var context = Request(source, "192.168.1.20");
        var original = context.Connection.RemoteIpAddress;
        context.Request.Headers["X-Client-Public-IPv4"] = "117.185.162.50";
        Assert.Equal("192.168.1.20", ClientIp.ResolveLocalIpv4(context));
        Assert.Equal("117.185.162.50", ClientIp.ResolvePublicIpv4(context));
        Assert.Equal(expectedSource, ClientInfo.ResolveIp(context));
        Assert.Equal(original, context.Connection.RemoteIpAddress);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 192.168.1.20")]
    [InlineData("192.168.1.20 ")]
    [InlineData("192.168.1.20:443")]
    [InlineData("192.168.1.20, 192.168.1.21")]
    [InlineData("https://192.168.1.20")]
    [InlineData("192.168.20")]
    [InlineData("192.168.1.020")]
    [InlineData("0xc0.168.1.20")]
    [InlineData("3232235796")]
    [InlineData("192.168.1.256")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    [InlineData("0.0.0.0")]
    [InlineData("100.64.0.1")]
    [InlineData("100.110.31.122")]
    [InlineData("100.127.255.254")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.1.20")]
    [InlineData("172.15.255.254")]
    [InlineData("172.32.0.1")]
    [InlineData("192.167.1.20")]
    [InlineData("192.169.1.20")]
    [InlineData("117.185.162.50")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    public void Noncanonical_and_non_rfc1918_reports_are_ignored(string reported)
    {
        var context = Request("100.110.31.122", reported);
        Assert.Null(ClientIp.ResolveLocalIpv4(context));
        Assert.Equal("共享地址 100.110.31.122", ClientInfo.ResolveIp(context));
    }

    [Fact]
    public void Missing_or_multiple_local_reports_are_ignored()
    {
        var context = Request("100.110.31.122", null);
        Assert.Null(ClientIp.ResolveLocalIpv4(context));
        context.Request.Headers["X-Client-Local-IPv4"] = new StringValues(["192.168.1.20", "192.168.1.21"]);
        Assert.Null(ClientIp.ResolveLocalIpv4(context));
    }

    [Theory]
    [InlineData("192.168.1.20")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("10.20.30.40")]
    public void Private_remote_address_without_a_report_is_not_a_device_address(string source)
    {
        var context = Request(source, null);
        Assert.Null(ClientIp.ResolveLocalIpv4(context));
        context.Request.Headers["X-Client-Local-IPv4"] = "not-an-ip";
        Assert.Null(ClientIp.ResolveLocalIpv4(context));
    }

    private static DefaultHttpContext Request(string? source, string? reported)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = source is null ? null : IPAddress.Parse(source);
        if (reported is not null) context.Request.Headers["X-Client-Local-IPv4"] = reported;
        return context;
    }
}
