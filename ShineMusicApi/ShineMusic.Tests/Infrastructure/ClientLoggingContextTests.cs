using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ShineMusic.Common;
using ShineMusic.Common.Logging;
using ShineMusic.Common.Middleware;
using Xunit;

namespace ShineMusic.Tests.Infrastructure;

public sealed class ClientLoggingContextTests
{
    [Fact]
    public async Task Request_context_is_available_to_outer_error_handling_and_restores_prior_values()
    {
        var previousTrace = CorrelationContext.CurrentTraceId;
        var previousIp = CorrelationContext.CurrentClientIp;
        var previousClient = CorrelationContext.CurrentClientInfo;
        var parent = new RequestClientInfo("web-app", "web", "parent device");
        CorrelationContext.CurrentTraceId = "parent-trace";
        CorrelationContext.CurrentClientIp = "203.0.113.1";
        CorrelationContext.CurrentClientInfo = parent;
        var context = Request("request-trace", "198.51.100.27", "android", "Pixel 8 - Android 15");
        var expected = new InvalidOperationException("request failure");
        var observedError = false;
        using var factory = LoggerFactory.Create(_ => { });
        var operation = new OperationLoggingMiddleware(_ => throw expected, factory);
        var outer = new RequestClientContextMiddleware(async current =>
        {
            try
            {
                await operation.InvokeAsync(current);
            }
            catch (InvalidOperationException error)
            {
                Assert.Same(expected, error);
                Assert.Equal("request-trace", CorrelationContext.CurrentTraceId);
                Assert.Equal("198.51.100.27", CorrelationContext.CurrentClientIp);
                Assert.Equal("android", CorrelationContext.CurrentClientInfo?.ClientPlatform);
                Assert.Contains("Pixel 8", CorrelationContext.CurrentClientInfo?.DeviceInfo ?? string.Empty);
                observedError = true;
            }
        });

        try
        {
            await outer.InvokeAsync(context);

            Assert.True(observedError);
            Assert.Equal("parent-trace", CorrelationContext.CurrentTraceId);
            Assert.Equal("203.0.113.1", CorrelationContext.CurrentClientIp);
            Assert.Same(parent, CorrelationContext.CurrentClientInfo);
        }
        finally
        {
            CorrelationContext.CurrentTraceId = previousTrace;
            CorrelationContext.CurrentClientIp = previousIp;
            CorrelationContext.CurrentClientInfo = previousClient;
        }
    }

    [Fact]
    public async Task Concurrent_requests_keep_their_own_platform_device_and_ip()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var requests = new[]
        {
            Request("android-trace", "198.51.100.27", "android", "Pixel 8 - Android 15"),
            Request("ios-trace", "203.0.113.42", "ios", "iPhone - iOS 18")
        };
        var previousTrace = CorrelationContext.CurrentTraceId;
        var previousIp = CorrelationContext.CurrentClientIp;
        var previousClient = CorrelationContext.CurrentClientInfo;

        async Task ExecuteAsync(HttpContext request)
        {
            var middleware = new RequestClientContextMiddleware(async current =>
            {
                if (Interlocked.Increment(ref arrived) == requests.Length) ready.SetResult();
                await release.Task;
                Assert.Equal(current.TraceIdentifier, CorrelationContext.CurrentTraceId);
                Assert.Equal(ClientIp.Resolve(current), CorrelationContext.CurrentClientIp);
                Assert.Equal(ClientMetadata.Resolve(current), CorrelationContext.CurrentClientInfo);
            });
            await middleware.InvokeAsync(request);
        }

        var running = requests.Select(ExecuteAsync).ToArray();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        release.SetResult();
        await Task.WhenAll(running);

        Assert.Equal(previousTrace, CorrelationContext.CurrentTraceId);
        Assert.Equal(previousIp, CorrelationContext.CurrentClientIp);
        Assert.Same(previousClient, CorrelationContext.CurrentClientInfo);
    }

    [Fact]
    public async Task Unhandled_exception_releases_request_context()
    {
        var previousTrace = CorrelationContext.CurrentTraceId;
        var previousIp = CorrelationContext.CurrentClientIp;
        var previousClient = CorrelationContext.CurrentClientInfo;
        var middleware = new RequestClientContextMiddleware(_ => throw new InvalidOperationException("test failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(
            Request("failed-request", "198.51.100.27", "ios", "iPhone - iOS 18")));

        Assert.Equal(previousTrace, CorrelationContext.CurrentTraceId);
        Assert.Equal(previousIp, CorrelationContext.CurrentClientIp);
        Assert.Same(previousClient, CorrelationContext.CurrentClientInfo);
    }

    [Fact]
    public async Task Detached_work_cannot_retain_completed_request_client_context()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? detached = null;
        var middleware = new RequestClientContextMiddleware(async _ =>
        {
            detached = Task.Run(async () =>
            {
                Assert.Equal("request-to-complete", CorrelationContext.CurrentTraceId);
                Assert.Equal("ios", CorrelationContext.CurrentClientInfo?.ClientPlatform);
                started.SetResult();
                await release.Task;
                Assert.Null(CorrelationContext.CurrentTraceId);
                Assert.Null(CorrelationContext.CurrentClientIp);
                Assert.Null(CorrelationContext.CurrentClientInfo);
                CorrelationContext.CurrentTraceId = "independent-job-trace";
                Assert.Equal("independent-job-trace", CorrelationContext.CurrentTraceId);
                Assert.Null(CorrelationContext.CurrentClientIp);
                Assert.Null(CorrelationContext.CurrentClientInfo);
            });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });

        try
        {
            await middleware.InvokeAsync(Request("request-to-complete", "198.51.100.27", "ios", "iPhone - iOS 18"));
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.NotNull(detached);
        await detached.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task File_logs_share_request_metadata_and_background_logs_do_not_inherit_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "ShineMusic-client-logs-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var factory = LoggerFactory.Create(builder => builder
                .SetMinimumLevel(LogLevel.Debug)
                .AddFileLogger(options => { options.LogsRoot = root; options.MaxRetentionDays = 0; })))
            {
                var operation = new OperationLoggingMiddleware(_ =>
                {
                    factory.CreateLogger("Auth.Login").LogInformation("login event");
                    factory.CreateLogger("Data.Sql").LogInformation("database event");
                    factory.CreateLogger("Business.Library").LogInformation("business event");
                    return Task.FromException(new InvalidOperationException("test failure"));
                }, factory);
                var outer = new RequestClientContextMiddleware(async context =>
                {
                    try { await operation.InvokeAsync(context); }
                    catch (InvalidOperationException)
                    {
                        // 与生产管道一致：全局异常处理在 operation 中间件之外，仍须带访问设备。
                        factory.CreateLogger("Errors.UnhandledException").LogError("error event");
                    }
                });
                await outer.InvokeAsync(Request("file-request-trace", "198.51.100.27", "android", "Pixel 8 - Android 15"));
                factory.CreateLogger("Business.Library").LogInformation("background event");
            }

            var lines = Directory.EnumerateFiles(root, "*.log", SearchOption.AllDirectories)
                .SelectMany(File.ReadAllLines).ToArray();
            foreach (var message in new[] { "login event", "database event", "business event", "error event", "Operation |", "Request start |" })
            {
                var matching = lines.Where(line => line.Contains(message, StringComparison.Ordinal)).ToArray();
                Assert.NotEmpty(matching);
                Assert.All(matching, line =>
                {
                    Assert.Contains("[trace:file-request-trace]", line);
                    Assert.Contains("Ip=198.51.100.27", line);
                    Assert.Contains("ClientType=app", line);
                    Assert.Contains("ClientPlatform=android", line);
                    Assert.Contains("DeviceInfo=", line);
                    Assert.Contains("Pixel 8", line);
                });
            }
            var background = Assert.Single(lines, line => line.Contains("background event", StringComparison.Ordinal));
            Assert.DoesNotContain("file-request-trace", background);
            Assert.DoesNotContain("198.51.100.27", background);
            Assert.DoesNotContain("Pixel 8", background);
            Assert.DoesNotContain("ClientPlatform=", background);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void File_context_values_cannot_inject_additional_log_lines_or_headers()
    {
        var root = Path.Combine(Path.GetTempPath(), "ShineMusic-client-logs-" + Guid.NewGuid().ToString("N"));
        var previousTrace = CorrelationContext.CurrentTraceId;
        var previousIp = CorrelationContext.CurrentClientIp;
        var previousClient = CorrelationContext.CurrentClientInfo;
        try
        {
            using (var factory = LoggerFactory.Create(builder => builder.AddFileLogger(options =>
                { options.LogsRoot = root; options.MaxRetentionDays = 0; })))
            {
                CorrelationContext.CurrentTraceId = "safe\r\n[forged-trace]";
                CorrelationContext.CurrentClientIp = "198.51.100.27\n[forged-ip]";
                CorrelationContext.CurrentClientInfo = new RequestClientInfo("app\n[forged-type]", "ios|forged-platform", "iPhone\r\n[forged-device]|" + new string('x', 1000));
                factory.CreateLogger("Auth.Test").LogInformation("safe event");
            }
            var line = Assert.Single(File.ReadAllLines(Assert.Single(Directory.GetFiles(Path.Combine(root, "auth")))));
            Assert.Contains("safe event", line);
            Assert.DoesNotContain("[forged-", line);
            Assert.DoesNotContain("ios|forged-platform", line);
            Assert.True(line.Length < 600);
        }
        finally
        {
            CorrelationContext.CurrentTraceId = previousTrace;
            CorrelationContext.CurrentClientIp = previousIp;
            CorrelationContext.CurrentClientInfo = previousClient;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static DefaultHttpContext Request(string trace, string ip, string platform, string device)
    {
        var context = new DefaultHttpContext();
        context.TraceIdentifier = trace;
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        context.Request.Path = "/api/v1/tracks";
        context.Request.Headers["X-Client-Type"] = "app";
        context.Request.Headers["X-Client-Platform"] = platform;
        context.Request.Headers["X-Device-Info"] = device;
        return context;
    }
}
