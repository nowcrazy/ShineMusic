using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using ShineMusic.Common;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class ClientNetworkAuditTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("8.8.8.8", "8.8.8.8")]
    [InlineData("::ffff:8.8.8.8", "8.8.8.8")]
    [InlineData("2606:4700:4700::1111", "2606:4700:4700::1111")]
    public void Protected_token_supplies_address_and_server_time_only(string ip, string expected)
    {
        var clock = new NetworkTestClock(Now);
        using var services = Services(clock);
        var tokens = services.GetRequiredService<ClientNetworkProbeTokens>();
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "success";
        context.Request.Headers["X-Client-Direct-IP-Token"] = tokens.Issue(IPAddress.Parse(ip));
        context.Request.Headers["X-Client-Direct-IP-Checked-At"] = "2099-01-01T00:00:00Z";
        context.Request.Headers["X-Client-Public-IPv4"] = "1.1.1.1";
        clock.UtcNow = Now.AddSeconds(119);
        var details = ClientNetworkAudit.Resolve(context);
        Assert.Equal(expected, details.DirectIp);
        Assert.Equal("success", details.DirectIpStatus);
        Assert.Equal(Now.UtcDateTime, details.DirectIpCheckedAtUtc);
        Assert.Null(details.DirectIpReason);
        Assert.Equal("内网 192.168.10.1", ClientIp.Resolve(context));
    }

    [Theory]
    [InlineData("192.168.1.2")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("198.51.100.1")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002:0808:0808::1")]
    [InlineData("ff02::1")]
    public void Probe_does_not_issue_tokens_for_nonpublic_addresses(string ip)
    {
        using var services = Services(new NetworkTestClock(Now));
        Assert.Null(services.GetRequiredService<ClientNetworkProbeTokens>().Issue(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("138.19.245.253")]
    [InlineData("171.83.76.235")]
    public void Client_reported_public_egress_is_saved_as_auxiliary_direct_ip(string ip)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "success";
        context.Request.Headers["X-Client-Direct-IP"] = ip;
        context.Request.Headers["X-Client-Direct-IP-Checked-At"] = Now.ToString("O");

        var details = ClientNetworkAudit.Resolve(context);

        Assert.Equal(ip, details.DirectIp);
        Assert.Equal("success", details.DirectIpStatus);
        Assert.Equal(Now.UtcDateTime, details.DirectIpCheckedAtUtc);
        Assert.Null(details.DirectIpReason);
        Assert.Equal("内网 192.168.10.1", ClientIp.Resolve(context));
    }

    [Theory]
    [InlineData("100.110.31.122")]
    [InlineData("192.168.1.10")]
    [InlineData("8.008.8.8")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("224.0.0.1")]
    [InlineData("not-an-ip")]
    public void Client_reported_direct_ip_rejects_shared_private_and_invalid_values(string ip)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "success";
        context.Request.Headers["X-Client-Direct-IP"] = ip;
        context.Request.Headers["X-Client-Direct-IP-Checked-At"] = Now.ToString("O");

        var details = ClientNetworkAudit.Resolve(context);

        Assert.Null(details.DirectIp);
        Assert.Equal("failed", details.DirectIpStatus);
        Assert.Equal("invalid_ip", details.DirectIpReason);
        Assert.Null(details.DirectIpCheckedAtUtc);
    }
    [Fact]
    public void Client_reported_direct_ip_rejects_multiple_header_values()
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "success";
        context.Request.Headers["X-Client-Direct-IP"] = new StringValues(["8.8.8.8", "1.1.1.1"]);
        context.Request.Headers["X-Client-Direct-IP-Checked-At"] = Now.ToString("O");

        var details = ClientNetworkAudit.Resolve(context);

        Assert.Null(details.DirectIp);
        Assert.Equal("failed", details.DirectIpStatus);
        Assert.Equal("invalid_ip", details.DirectIpReason);
        Assert.Null(details.DirectIpCheckedAtUtc);
    }


    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("8.8.8.8")]
    [InlineData("forged-token")]
    public void Success_without_valid_token_fails_without_ip_or_time(string? token)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "success";
        if (token is not null) context.Request.Headers["X-Client-Direct-IP-Token"] = token;
        context.Request.Headers["X-Client-Public-IPv4"] = "8.8.8.8";
        var details = ClientNetworkAudit.Resolve(context);
        Assert.Equal("failed", details.DirectIpStatus);
        Assert.Equal("invalid_token", details.DirectIpReason);
        Assert.Null(details.DirectIp);
        Assert.Null(details.DirectIpCheckedAtUtc);
    }

    [Theory]
    [InlineData(121)]
    [InlineData(-1)]
    public void Expired_or_future_tokens_are_rejected(int ageSeconds)
    {
        var clock = new NetworkTestClock(Now);
        using var services = Services(clock);
        var token = services.GetRequiredService<ClientNetworkProbeTokens>().Issue(IPAddress.Parse("8.8.8.8"));
        clock.UtcNow = Now.AddSeconds(ageSeconds);
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "success";
        context.Request.Headers["X-Client-Direct-IP-Token"] = token;
        var details = ClientNetworkAudit.Resolve(context);
        Assert.Equal("failed", details.DirectIpStatus);
        Assert.Equal("invalid_token", details.DirectIpReason);
        Assert.Null(details.DirectIp);
        Assert.Null(details.DirectIpCheckedAtUtc);
    }

    [Fact]
    public void Different_protection_keys_or_multiple_token_headers_cannot_supply_an_address()
    {
        using var first = Services(new NetworkTestClock(Now));
        using var second = Services(new NetworkTestClock(Now));
        var token = first.GetRequiredService<ClientNetworkProbeTokens>().Issue(IPAddress.Parse("8.8.8.8"));
        Assert.False(second.GetRequiredService<ClientNetworkProbeTokens>().TryRead(token, out _, out _));
        var context = Request(first);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "success";
        context.Request.Headers["X-Client-Direct-IP-Token"] = new StringValues([token!, token!]);
        Assert.Equal("invalid_token", ClientNetworkAudit.Resolve(context).DirectIpReason);
        context.Request.Headers["X-Client-Direct-IP-Token"] = token![..^8] + "tampered";
        Assert.Equal("invalid_token", ClientNetworkAudit.Resolve(context).DirectIpReason);
    }

    [Theory]
    [InlineData("not_configured", false)]
    [InlineData("not_detected", false)]
    [InlineData("unsupported", true)]
    [InlineData("unavailable", true)]
    [InlineData("timeout", true)]
    [InlineData("failed", true)]
    public void Failure_states_do_not_infer_an_ip_and_unattempted_states_have_no_time(string status, bool hasTime)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        foreach (var prefix in new[] { "X-Client-Direct-IP", "X-Client-Local-IP" })
        {
            context.Request.Headers[prefix + "-Status"] = status;
            context.Request.Headers[prefix + "-Checked-At"] = Now.ToString("O");
            context.Request.Headers[prefix + "-Reason"] = "network_error";
        }
        context.Request.Headers["X-Client-Local-IPv4"] = "192.168.1.5";
        context.Request.Headers["X-Client-Local-IPv4s"] = "10.1.2.3,192.168.1.5";
        var details = ClientNetworkAudit.Resolve(context);
        Assert.Equal(status, details.DirectIpStatus);
        Assert.Equal(status, details.LocalIpv4Status);
        Assert.Equal(hasTime ? Now.UtcDateTime : (DateTime?)null, details.DirectIpCheckedAtUtc);
        Assert.Equal(hasTime ? Now.UtcDateTime : (DateTime?)null, details.LocalIpv4CheckedAtUtc);
        Assert.Equal("network_error", details.DirectIpReason);
        Assert.Null(details.DirectIp);
        Assert.Null(details.LocalIpv4);
        Assert.Empty(details.LocalIpv4s!);
    }

    [Theory]
    [InlineData("2026-01-01T11:54:59Z")]
    [InlineData("2026-01-01T12:00:31Z")]
    [InlineData("2026-01-01T12:00:00")]
    [InlineData("2026-01-01T13:00:00+01:00")]
    [InlineData("2026-01-01")]
    [InlineData(" 2026-01-01T12:00:00Z")]
    [InlineData("2026-01-01T12:00:00Z\n")]
    [InlineData("invalid")]
    public void Client_timestamps_outside_the_strict_utc_window_are_discarded(string timestamp)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "timeout";
        context.Request.Headers["X-Client-Direct-IP-Checked-At"] = timestamp;
        context.Request.Headers["X-Client-Local-IP-Status"] = "failed";
        context.Request.Headers["X-Client-Local-IP-Checked-At"] = timestamp;
        Assert.Null(ClientNetworkAudit.Resolve(context).DirectIpCheckedAtUtc);
        Assert.Null(ClientNetworkAudit.Resolve(context).LocalIpv4CheckedAtUtc);
    }

    [Theory]
    [InlineData("192.168.1.4", null, null, "success", "client_reported")]
    [InlineData("10.2.3.4", "success", "android_interface", "success", "android_interface")]
    [InlineData("172.16.0.2", "success", "webrtc", "success", "webrtc")]
    [InlineData("8.8.8.8", "success", "webrtc", "failed", "webrtc")]
    [InlineData("192.168.1.004", "success", "webrtc", "failed", "webrtc")]
    [InlineData(null, "success", "webrtc", "failed", "webrtc")]
    [InlineData(null, null, null, null, null)]
    public void Local_status_validates_reports_and_never_falls_back_to_remote_ip(
        string? ip, string? status, string? source, string? expectedStatus, string? expectedSource)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        if (ip is not null) context.Request.Headers["X-Client-Local-IPv4"] = ip;
        if (status is not null) context.Request.Headers["X-Client-Local-IP-Status"] = status;
        if (source is not null) context.Request.Headers["X-Client-Local-IP-Source"] = source;
        var details = ClientNetworkAudit.Resolve(context);
        Assert.Equal(expectedStatus, details.LocalIpv4Status);
        Assert.Equal(expectedSource, details.LocalIpv4Source);
        Assert.Equal(expectedStatus == "success" ? ip : null, details.LocalIpv4);
        Assert.Null(details.DirectIp);
        Assert.Null(details.DirectIpStatus);
        Assert.Null(details.LocalIpv4CheckedAtUtc);
    }

    [Theory]
    [InlineData("network_changed")]
    [InlineData("invalid_configuration")]
    public void Direct_probe_preserves_known_client_failure_reasons(string reason)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "failed";
        context.Request.Headers["X-Client-Direct-IP-Reason"] = reason;
        context.Request.Headers["X-Client-Direct-IP-Checked-At"] = Now.ToString("O");

        var details = ClientNetworkAudit.Resolve(context);

        Assert.Equal("failed", details.DirectIpStatus);
        Assert.Equal(reason, details.DirectIpReason);
        Assert.Null(details.DirectIp);
    }

    [Theory]
    [InlineData("failed", "network_changed")]
    [InlineData("unavailable", "address_not_exposed")]
    [InlineData("unsupported", "api_unavailable")]
    [InlineData("failed", "probe_error")]
    public void Local_probe_preserves_known_client_failure_reasons(string status, string reason)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Local-IP-Status"] = status;
        context.Request.Headers["X-Client-Local-IP-Reason"] = reason;
        context.Request.Headers["X-Client-Local-IP-Source"] = "webrtc";
        context.Request.Headers["X-Client-Local-IP-Checked-At"] = Now.ToString("O");

        var details = ClientNetworkAudit.Resolve(context);

        Assert.Equal(status, details.LocalIpv4Status);
        Assert.Equal(reason, details.LocalIpv4Reason);
        Assert.Null(details.LocalIpv4);
    }

    [Fact]
    public void Unknown_multiple_and_oversized_metadata_is_not_saved()
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Direct-IP-Status"] = "invented";
        context.Request.Headers["X-Client-Local-IP-Status"] = new StringValues(["success", "failed"]);
        var details = ClientNetworkAudit.Resolve(context);
        Assert.Equal("failed", details.DirectIpStatus);
        Assert.Equal("invalid_status", details.DirectIpReason);
        Assert.Equal("failed", details.LocalIpv4Status);
        Assert.Equal("invalid_status", details.LocalIpv4Reason);
        foreach (var reason in new[] { "https://private-data.example", new string('x', 1000) })
        {
            context.Request.Headers["X-Client-Direct-IP-Status"] = "failed";
            context.Request.Headers["X-Client-Direct-IP-Reason"] = reason;
            Assert.Null(ClientNetworkAudit.Resolve(context).DirectIpReason);
        }
    }

    [Theory]
    [InlineData("10.0.0.1,172.16.0.1,172.31.255.255,192.168.1.2", "10.0.0.1|172.16.0.1|172.31.255.255|192.168.1.2")]
    [InlineData("192.168.1.2,10.0.0.1,192.168.1.2,10.0.0.2", "192.168.1.2|10.0.0.1|10.0.0.2")]
    public void List_only_reports_succeed_and_preserve_first_occurrence_order(string header, string expected)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Local-IPv4s"] = header;
        var details = ClientNetworkAudit.Resolve(context);
        Assert.Equal(expected.Split('|'), details.LocalIpv4s);
        Assert.Equal(expected.Split('|')[0], details.LocalIpv4);
        Assert.Equal("success", details.LocalIpv4Status);
        Assert.Equal("client_reported", details.LocalIpv4Source);
        Assert.Equal("内网 192.168.10.1", ClientIp.Resolve(context));
    }

    [Theory]
    [InlineData("")]
    [InlineData("10.0.0.1,")]
    [InlineData(",10.0.0.1")]
    [InlineData("10.0.0.1,,192.168.1.2")]
    [InlineData("10.0.0.1, 192.168.1.2")]
    [InlineData("10.0.0.1,192.168.1.2 ")]
    [InlineData("10.0.0.1,192.168.01.2")]
    [InlineData("10.0.0.1,100.64.0.1")]
    [InlineData("10.0.0.1,172.15.0.1")]
    [InlineData("10.0.0.1,172.32.0.1")]
    [InlineData("10.0.0.1,8.8.8.8")]
    [InlineData("10.0.0.1,127.0.0.1")]
    [InlineData("10.0.0.1,169.254.1.1")]
    [InlineData("10.0.0.1,fd00::1")]
    [InlineData("10.0.0.1,::ffff:192.168.1.2")]
    [InlineData("10.0.0.1,device.local")]
    [InlineData("10.0.0.1,10.1")]
    [InlineData("10.0.0.1,0x0a000001")]
    public void Invalid_list_is_rejected_whole_and_independently_falls_back_to_single(string header)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Local-IPv4s"] = header;
        context.Request.Headers["X-Client-Local-IP-Status"] = "success";
        var rejected = ClientNetworkAudit.Resolve(context);
        Assert.Null(rejected.LocalIpv4);
        Assert.Empty(rejected.LocalIpv4s!);
        Assert.Equal("failed", rejected.LocalIpv4Status);
        Assert.Equal("invalid_ip", rejected.LocalIpv4Reason);
        context.Request.Headers["X-Client-Local-IPv4"] = "192.168.2.3";
        var fallback = ClientNetworkAudit.Resolve(context);
        Assert.Equal(new[] { "192.168.2.3" }, fallback.LocalIpv4s);
        Assert.Equal("192.168.2.3", fallback.LocalIpv4);
        Assert.Equal("success", fallback.LocalIpv4Status);
    }

    [Fact]
    public void List_enforces_raw_item_count_and_255_character_limit_before_deduplication()
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        var maximum = string.Join(',', Enumerable.Repeat("192.168.255.255", 16));
        // RFC1918 addresses have at most 15 characters; this value reaches 255 exactly.
        Assert.Equal(255, maximum.Length);
        context.Request.Headers["X-Client-Local-IPv4s"] = maximum;
        Assert.Equal(new[] { "192.168.255.255" }, ClientNetworkAudit.Resolve(context).LocalIpv4s);
        foreach (var invalid in new[] { maximum + ",", string.Join(',', Enumerable.Repeat("10.0.0.1", 17)) })
        {
            context.Request.Headers["X-Client-Local-IPv4s"] = invalid;
            Assert.Empty(ClientNetworkAudit.Resolve(context).LocalIpv4s!);
            context.Request.Headers["X-Client-Local-IPv4"] = "10.2.3.4";
            Assert.Equal(new[] { "10.2.3.4" }, ClientNetworkAudit.Resolve(context).LocalIpv4s);
            context.Request.Headers.Remove("X-Client-Local-IPv4");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("success")]
    public void Valid_list_wins_conflicting_or_invalid_single_header(string? status)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        if (status is not null) context.Request.Headers["X-Client-Local-IP-Status"] = status;
        context.Request.Headers["X-Client-Local-IPv4s"] = "10.1.2.3,192.168.1.2";
        foreach (var single in new[] { "192.168.2.3", "invalid" })
        {
            context.Request.Headers["X-Client-Local-IPv4"] = single;
            var details = ClientNetworkAudit.Resolve(context);
            Assert.Equal("10.1.2.3", details.LocalIpv4);
            Assert.Equal(new[] { "10.1.2.3", "192.168.1.2" }, details.LocalIpv4s);
            Assert.Equal("success", details.LocalIpv4Status);
        }
    }

    [Fact]
    public void Multiple_list_header_values_are_rejected_and_old_single_still_succeeds()
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Local-IPv4s"] = new StringValues(["10.1.2.3", "192.168.1.2"]);
        Assert.Empty(ClientNetworkAudit.Resolve(context).LocalIpv4s!);
        context.Request.Headers["X-Client-Local-IPv4"] = "172.16.1.2";
        Assert.Equal(new[] { "172.16.1.2" }, ClientNetworkAudit.Resolve(context).LocalIpv4s);
        context.Request.Headers.Remove("X-Client-Local-IPv4s");
        Assert.Equal(new[] { "172.16.1.2" }, ClientNetworkAudit.Resolve(context).LocalIpv4s);
    }

    [Theory]
    [InlineData("invented", "webrtc", "invalid_status")]
    [InlineData("success", "invented", "invalid_source")]
    public void Invalid_status_or_source_clears_both_local_fields(string status, string source, string reason)
    {
        using var services = Services(new NetworkTestClock(Now));
        var context = Request(services);
        context.Request.Headers["X-Client-Local-IPv4s"] = "10.1.2.3,192.168.1.2";
        context.Request.Headers["X-Client-Local-IPv4"] = "172.16.1.2";
        context.Request.Headers["X-Client-Local-IP-Status"] = status;
        context.Request.Headers["X-Client-Local-IP-Source"] = source;
        var details = ClientNetworkAudit.Resolve(context);
        Assert.Null(details.LocalIpv4);
        Assert.Empty(details.LocalIpv4s!);
        Assert.Equal("failed", details.LocalIpv4Status);
        Assert.Equal(reason, details.LocalIpv4Reason);
    }

    private static ServiceProvider Services(NetworkTestClock clock) => new ServiceCollection()
        .AddSingleton<TimeProvider>(clock)
        .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
        .AddSingleton<ClientNetworkProbeTokens>().BuildServiceProvider();

    private static DefaultHttpContext Request(IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.10.1");
        return context;
    }
}

internal sealed class NetworkTestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => UtcNow;
}
