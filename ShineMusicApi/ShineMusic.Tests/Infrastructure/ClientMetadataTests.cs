using Microsoft.AspNetCore.Http;
using ShineMusic.Common;
using ShineMusic.Service;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class ClientMetadataTests
{
    private const string AndroidChrome = "Mozilla/5.0 (Linux; Android 14; 23127PN0CC Build/UKQ1.231003.002) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Mobile Safari/537.36";
    private const string IphoneSafari = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_4 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.4 Mobile/15E148 Safari/604.1";
    private const string WindowsEdge = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36 Edg/130.0.2849.80";

    [Theory]
    [InlineData(AndroidChrome, "手机 23127PN0CC", "Android 14", "Chrome 130.0.0.0")]
    [InlineData(IphoneSafari, "iPhone（手机）", "iOS 17.4", "Safari 17.4")]
    [InlineData(WindowsEdge, "电脑", "Windows 10/11", "Edge 130.0.2849.80")]
    [InlineData("Mozilla/5.0 (iPad; CPU OS 17_5 like Mac OS X) AppleWebKit/605.1.15 Version/17.5 Mobile/15E148 Safari/604.1", "iPad（平板）", "iPadOS 17.5", "Safari 17.5")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 Version/18.0 Safari/605.1.15", "电脑", "macOS 10.15.7", "Safari 18.0")]
    public void Browsers_are_web_even_on_mobile_and_keep_the_available_details(
        string userAgent, string device, string system, string browser)
    {
        var info = ClientMetadata.Resolve(Request(userAgent));

        Assert.Equal("web", info.ClientPlatform);
        Assert.Equal("web-app", info.ClientType);
        Assert.Contains(device, info.DeviceInfo);
        Assert.Contains(system, info.DeviceInfo);
        Assert.Contains(browser, info.DeviceInfo);
    }

    [Theory]
    [InlineData("web-admin")]
    [InlineData("web-app")]
    public void Declared_web_entry_stays_web_despite_native_device_or_platform_headers(string clientType)
    {
        var request = Request(IphoneSafari);
        request.Request.Headers["X-Client-Type"] = clientType;
        request.Request.Headers["X-Client-Platform"] = "ios";
        request.Request.Headers["X-Device-Info"] = "generic device that would lose browser information";

        var info = ClientMetadata.Resolve(request);

        Assert.Equal(clientType, info.ClientType);
        Assert.Equal("web", info.ClientPlatform);
        Assert.Contains("Safari 17.4", info.DeviceInfo);
        Assert.DoesNotContain("generic device", info.DeviceInfo);
    }

    [Theory]
    [InlineData("android", "Xiaomi 14 - Android 14", "Android 14")]
    [InlineData("ios", "iPhone 15 - iOS 18.0", "iOS 18.0")]
    public void Native_app_records_platform_reported_model_and_app_version(string platform, string device, string expectedSystem)
    {
        var request = Request("native-client");
        request.Request.Headers["X-Client-Type"] = "app";
        request.Request.Headers["X-Client-Platform"] = platform;
        request.Request.Headers["X-Device-Info"] = device;
        request.Request.Headers["X-App-Version"] = "1.2.3";

        var info = ClientMetadata.Resolve(request);

        Assert.Equal(platform, info.ClientPlatform);
        Assert.Equal("app", info.ClientType);
        Assert.Contains(device, info.DeviceInfo);
        Assert.Contains(expectedSystem, info.DeviceInfo);
        Assert.Contains("App 1.2.3", info.DeviceInfo);
    }

    [Theory]
    [InlineData(AndroidChrome + " Html5Plus/1.0", "android")]
    [InlineData(IphoneSafari + " uni-app", "ios")]
    public void Native_markers_are_used_when_explicit_headers_are_missing(string userAgent, string platform)
    {
        var info = ClientMetadata.Resolve(Request(userAgent));

        Assert.Equal("app", info.ClientType);
        Assert.Equal(platform, info.ClientPlatform);
        Assert.DoesNotContain("Safari", info.DeviceInfo);
        Assert.DoesNotContain("Chrome", info.DeviceInfo);
    }

    [Theory]
    [InlineData("Pixel 9 - Android 15", "android")]
    [InlineData("iPhone 16 - iOS 18", "ios")]
    public void Existing_app_versions_can_infer_platform_from_their_device_header(string device, string platform)
    {
        var request = Request("unknown-app");
        request.Request.Headers["X-Client-Type"] = "app";
        request.Request.Headers["X-Device-Info"] = device;

        Assert.Equal(platform, ClientMetadata.Resolve(request).ClientPlatform);
    }

    [Fact]
    public void Reduced_android_user_agent_does_not_claim_placeholder_K_is_a_device_model()
    {
        var info = ClientMetadata.Resolve(Request(
            "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 Chrome/130.0.0.0 Mobile Safari/537.36"));

        Assert.Equal("web", info.ClientPlatform);
        Assert.StartsWith("手机 · Android 10 · Chrome", info.DeviceInfo);
        Assert.DoesNotContain("手机 K", info.DeviceInfo);
    }

    [Fact]
    public void Android_model_after_a_language_marker_is_retained_without_the_build_identifier()
    {
        var info = ClientMetadata.Resolve(Request(
            "Mozilla/5.0 (Linux; Android 14; en-US; SM-A5 Build/UP1A; wv) AppleWebKit/537.36 Chrome/130.0.0.0 Mobile Safari/537.36"));

        Assert.Contains("手机 SM-A5", info.DeviceInfo);
        Assert.DoesNotContain("Build/", info.DeviceInfo);
        Assert.DoesNotContain("en-US", info.DeviceInfo);
    }

    [Fact]
    public void Platform_header_can_identify_a_native_app_without_requiring_a_browser_user_agent()
    {
        var request = Request("");
        request.Request.Headers["X-Client-Platform"] = "ios";

        Assert.Equal(new RequestClientInfo("app", "ios", "iOS"), ClientMetadata.Resolve(request));
    }

    [Theory]
    [InlineData("")]
    [InlineData("curl/8.0.1")]
    [InlineData("okhttp/4.12.0")]
    public void Unknown_clients_do_not_turn_into_a_desktop_or_mobile_app(string userAgent)
    {
        var request = Request(userAgent);
        request.Request.Headers["X-Client-Type"] = "fake-platform";
        request.Request.Headers["X-Client-Platform"] = "windows";

        var info = ClientMetadata.Resolve(request);

        Assert.Equal("unknown", info.ClientType);
        Assert.Equal("unknown", info.ClientPlatform);
        Assert.Equal("unknown", info.DeviceInfo);
    }

    [Fact]
    public void Declared_app_with_no_available_device_information_is_explicitly_unknown()
    {
        var request = Request("");
        request.Request.Headers["X-Client-Type"] = "app";

        Assert.Equal(new RequestClientInfo("app", "unknown", "unknown"), ClientMetadata.Resolve(request));
    }

    [Fact]
    public void Reported_metadata_cannot_insert_new_log_lines_or_prefix_delimiters_and_is_bounded()
    {
        var request = Request("");
        request.Request.Headers["X-Client-Type"] = "app";
        request.Request.Headers["X-Client-Platform"] = "android";
        request.Request.Headers["X-Device-Info"] = "[fake]|phone\r\n\t\0\u2028\u2029" + new string('x', 400);
        request.Request.Headers["X-App-Version"] = "1.0\r\n[forged]|";

        var info = ClientMetadata.Resolve(request);

        Assert.InRange(info.DeviceInfo.Length, 1, 256);
        Assert.DoesNotContain(info.DeviceInfo, character => char.IsControl(character)
            || character is '\u2028' or '\u2029' or '[' or ']' or '|');
    }

    [Fact]
    public void The_same_snapshot_is_shared_with_the_existing_service_entrypoint()
    {
        var request = Request(AndroidChrome);
        var resolved = ClientMetadata.Resolve(request);

        Assert.Same(resolved, ClientMetadata.Resolve(request));
        Assert.Same(resolved, ClientInfo.ResolveDetails(request));
        Assert.Equal((resolved.ClientType, resolved.DeviceInfo), ClientInfo.Resolve(request));

        request.Request.Headers.UserAgent = WindowsEdge;
        Assert.Same(resolved, ClientMetadata.Resolve(request));
    }

    [Theory]
    [InlineData("CriOS/130.0.6723.37", "Chrome 130.0.6723.37")]
    [InlineData("FxiOS/132.0", "Firefox 132.0")]
    [InlineData("EdgiOS/130.0.2849.70", "Edge 130.0.2849.70")]
    public void Ios_browser_variants_do_not_get_misreported_as_safari(string browserToken, string expected)
    {
        var info = ClientMetadata.Resolve(Request($"{IphoneSafari} {browserToken}"));

        Assert.Equal("web", info.ClientPlatform);
        Assert.Contains(expected, info.DeviceInfo);
        Assert.DoesNotContain("Safari", info.DeviceInfo);
    }

    private static DefaultHttpContext Request(string userAgent)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.UserAgent = userAgent;
        return context;
    }
}
